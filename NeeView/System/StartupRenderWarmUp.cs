using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace NeeView
{
    /// <summary>
    /// 起動を速くするため、WPF の描画の準備 (描画用スレッドでの GPU デバイスの作成) を先に済ませる。
    /// </summary>
    /// <remarks>
    /// WPF はウィンドウを初めて表示するとき、最初の描画が終わるまで UI スレッドを待たせる。
    /// 最初の描画では描画用スレッドが GPU デバイスを作るので、メインウィンドウの表示が 150ms ほど止まる。
    /// そこで起動の早いうちに、別のスレッドで透明な 1x1 のウィンドウを表示して、デバイスを先に作らせる。
    /// デバイスはウィンドウの間で使い回されるが、使うウィンドウが無くなると捨てられることがあるので、
    /// メインウィンドウの表示が終わるまでこのウィンドウを閉じない。
    /// </remarks>
    internal static class StartupRenderWarmUp
    {
        private static readonly TaskCompletionSource _firstRendered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private static Dispatcher? _dispatcher;
        private static HwndSource? _source;
        private static int _stopRequested;
        private static bool _isStarted;

        /// <summary>
        /// 準備の最初の描画が終わったら完了する。準備をしていないとき、失敗したときも完了する。
        /// GPU デバイスを作るほかの処理と同時に走らせないための待ち合わせに使う
        /// </summary>
        public static Task WhenFirstRendered => _isStarted ? _firstRendered.Task : Task.CompletedTask;

        /// <summary>
        /// 別のスレッドで準備を始める
        /// </summary>
        public static void Start()
        {
            try
            {
                var thread = new Thread(Run)
                {
                    IsBackground = true,
                    Name = "StartupRenderWarmUp",
                };
                thread.SetApartmentState(ApartmentState.STA);
                _isStarted = true;
                thread.Start();
            }
            catch (Exception ex)
            {
                StartupLog.Mark($"StartupRenderWarmUp.Start failed: {ex.Message}");
                _firstRendered.TrySetResult();
            }
        }

        /// <summary>
        /// 準備用のウィンドウを閉じて、スレッドを終わらせる
        /// </summary>
        public static void Stop()
        {
            if (Interlocked.Exchange(ref _stopRequested, 1) != 0) return;

            var dispatcher = _dispatcher;
            if (dispatcher is null) return;

            try
            {
                dispatcher.BeginInvoke(() =>
                {
                    _source?.Dispose();
                    _source = null;
                    Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
                });
            }
            catch
            {
                // 終わらせられなくても、バックグラウンドのスレッドなのでプロセスの終了は妨げない
            }
        }

        private static void Run()
        {
            try
            {
                StartupLog.Mark("StartupRenderWarmUp: begin");
                _dispatcher = Dispatcher.CurrentDispatcher;

                // 画面と重ならないウィンドウは描画されないことがあるので、主ディスプレイの左上に置く。
                // 透明にし、クリックも受け取らず、アクティブにもならない。タスクバーにも出ない。
                const int WS_POPUP = unchecked((int)0x80000000);
                const int WS_VISIBLE = 0x10000000;
                const int WS_EX_TRANSPARENT = 0x00000020;
                const int WS_EX_TOOLWINDOW = 0x00000080;
                const int WS_EX_LAYERED = 0x00080000;
                const int WS_EX_NOACTIVATE = 0x08000000;

                var parameters = new HwndSourceParameters("NeeViewStartupRenderWarmUp")
                {
                    PositionX = 0,
                    PositionY = 0,
                    Width = 1,
                    Height = 1,
                    WindowStyle = WS_POPUP | WS_VISIBLE,
                    ExtendedWindowStyle = WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_LAYERED | WS_EX_NOACTIVATE,
                    UsesPerPixelOpacity = true,
                };

                _source = new HwndSource(parameters);
                _source.CompositionTarget.BackgroundColor = Colors.Transparent;
                _source.RootVisual = new System.Windows.Controls.Border() { Background = Brushes.Transparent };

                // 描画が一巡するまで、このスレッドでメッセージを処理する。
                // 最初の描画の待ちが UI スレッドではなく、このスレッドで起きるようにするのが目的
                _dispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
                StartupLog.Mark("StartupRenderWarmUp: first render done");
                _firstRendered.TrySetResult();

                // 先に Stop が呼ばれていたときは、ここで閉じる
                if (Volatile.Read(ref _stopRequested) != 0)
                {
                    _source.Dispose();
                    _source = null;
                    return;
                }

                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                StartupLog.Mark($"StartupRenderWarmUp failed: {ex.Message}");
                _source?.Dispose();
                _source = null;
            }
            finally
            {
                _firstRendered.TrySetResult();
            }
        }
    }
}
