using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NeeView
{
    /// <summary>
    /// ウィンドウのタイトルやアイコンが変わるときに、ウィンドウが一瞬「見えない」状態にならないようにする。
    /// WindowChrome は WM_SETTEXT と WM_SETICON のたびに、標準のタイトルバーが描き直されないよう、
    /// WS_VISIBLE を外してから標準の処理に渡し、また付け直す。
    /// その一瞬に DWM が画面を合成すると、子ウィンドウ（HDR 表示のスワップチェーン）だけが合成されず、
    /// 下にある WPF の絵が見える。ページ送りではタイトルが変わるので、そのたびに黒やちらつきの原因になっていた。
    /// ここでは WindowChrome より先にこのメッセージを受け取り、WS_VISIBLE は外さずに、
    /// タイトルバーの印（WS_CAPTION の一部）を一瞬外して標準の処理に渡す。標準の処理は WS_CAPTION のときだけタイトルバーを描き直す。
    /// NEEVIEW_HDR_KEEP_CHROME_SETTEXT=1（AppContext: NeeView.HdrKeepChromeSetText）で、この処理をやめて WindowChrome に任せる。
    /// ログは HDRWIN で始まる。
    /// </summary>
    internal static class HdrWindowTextGuard
    {
        private static readonly bool IsDisabled = HdrSwapChainHost.IsSwitchEnabled("NEEVIEW_HDR_KEEP_CHROME_SETTEXT", "NeeView.HdrKeepChromeSetText");

        private const int WM_SETTEXT = 0x000C;
        private const int WM_SETICON = 0x0080;
        private const int WM_STYLECHANGING = 0x007C;
        private const int GWL_STYLE = -16;
        private const long WS_VISIBLE = 0x10000000;
        private const long WS_CAPTION = 0x00C00000;
        private const long WS_DLGFRAME = 0x00400000;

        [StructLayout(LayoutKind.Sequential)]
        private struct STYLESTRUCT
        {
            public uint styleOld;
            public uint styleNew;
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        /// <summary>
        /// ウィンドウにこの処理を付ける。
        /// フックはあとから付けたものが先に呼ばれるので、WindowChrome がフックを付けたあと（Loaded）に付ける。
        /// </summary>
        public static void Attach(Window window)
        {
            if (window.IsLoaded)
            {
                AddHook(window);
            }
            else
            {
                window.Loaded += Window_Loaded;
            }
        }

        private static void Window_Loaded(object sender, RoutedEventArgs e)
        {
            var window = (Window)sender;
            window.Loaded -= Window_Loaded;
            AddHook(window);
        }

        private static void AddHook(Window window)
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero || HwndSource.FromHwnd(hwnd) is not HwndSource source)
            {
                return;
            }

            source.AddHook(WndProc);
            HdrPerfLog.WriteTagged("HDRWIN", $"attached hwnd=0x{hwnd.ToInt64():X} window={window.GetType().Name} disabled={IsDisabled}");
        }

        private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (msg)
            {
                case WM_SETTEXT:
                case WM_SETICON:
                    if (IsDisabled || !Config.Current.Image.Standard.IsHdrDisplayEnabled)
                    {
                        return IntPtr.Zero;
                    }

                    var style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
                    var hasCaption = (style & WS_CAPTION) == WS_CAPTION;
                    if (hasCaption)
                    {
                        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style & ~WS_DLGFRAME));
                    }

                    var result = DefWindowProc(hwnd, msg, wParam, lParam);

                    if (hasCaption)
                    {
                        SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
                    }

                    handled = true;
                    HdrPerfLog.WriteTagged("HDRWIN", $"{(msg == WM_SETTEXT ? "settext" : "seticon")} handled caption={hasCaption}");
                    return result;

                case WM_STYLECHANGING:
                    // 誰かが WS_VISIBLE を外そうとしたときに記録する（WindowChrome に先を越されていないかの確認）。
                    if (wParam.ToInt64() == GWL_STYLE && lParam != IntPtr.Zero)
                    {
                        var change = Marshal.PtrToStructure<STYLESTRUCT>(lParam);
                        if ((change.styleOld & WS_VISIBLE) != 0 && (change.styleNew & WS_VISIBLE) == 0)
                        {
                            HdrPerfLog.WriteTagged("HDRWIN", $"visible-removed old=0x{change.styleOld:X8} new=0x{change.styleNew:X8}");
                        }
                    }

                    return IntPtr.Zero;
            }

            return IntPtr.Zero;
        }
    }
}
