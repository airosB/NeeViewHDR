using NeeLaboratory.ComponentModel;
using NeeView.PageFrames;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using Color = System.Windows.Media.Color;
using Rect = System.Windows.Rect;
using Vector = System.Windows.Vector;

namespace NeeView
{
    /// <summary>
    /// 表示エリア全体を覆う、HDR 表示用の子ウィンドウ。
    /// ページ送りでは子ウィンドウを作り直したり、出し入れしたりせず、同じスワップチェーンに次の絵を Present するだけにする。
    /// 子ウィンドウの表示、非表示、重なり順を変えると、DWM がその変化とスワップチェーンの絵を同じ更新にそろえられず、
    /// どの絵も映っていない更新（黒い画面）が挟まることがあるため。
    /// 次のページの画像の準備ができるまでは Present せず、前の絵をそのまま出しておく。
    /// ログは HDRVIEW と HDRTEX で始まり、HDRPERF と同じ時計（t=）を使う。
    /// </summary>
    internal sealed class HdrViewPresenter : HwndHost
    {
        // 描き直しの要求が止まってから、毎フレームの確認をやめるまでのフレーム数
        private const int IdleTicks = 8;

        private const int MaxSwapChainDimension = 16384;

        private readonly FrameworkElement _scanRoot;
        private readonly PageFrameBackground _background;
        private readonly HdrViewTextureCache _textureCache = new();
        private readonly List<IDisposable> _subscriptions = new();

        private IntPtr _hwnd;
        private IntPtr _parentHwnd;
        private HwndSource? _parentSource;

        // スワップチェーンの出力の色空間を決めたときに、子ウィンドウがいたモニター。
        private IntPtr _swapChainMonitor;
        private ID3D11Device? _device;
        private ID3D11DeviceContext? _context;
        private IDXGISwapChain1? _swapChain;

        // デバイスが使えなくなったときの、前のデバイスのスワップチェーン。
        // 新しいデバイスで次の絵を描けるようになるまで、子ウィンドウに前の絵を残しておくために捨てずに持つ。
        private IDXGISwapChain1? _retiredSwapChain;

        // デバイスを作り直そうとして作れなかったとき true。見張りのたびに作り直しを試す。
        private bool _isDeviceRetryPending;

        // 出力の色空間を決めたときの、モニターの表示の状態（HdrDisplayEnvironment.MonitorDisplayState.Signature）。
        // Windowsの設定（HDRの切り替え、SDRコンテンツの明るさ）が変わったかを見分けるのに使う。
        private string? _outputSignature;

        // DXGIの出力の情報と表示経路の情報で、HDRの状態が食い違ったまま決めた回数。
        // 切り替えの直後はDXGIの情報が遅れることがあるので、何回か決め直す。
        private int _outputMismatchCount;
        private const int MaxOutputMismatchRetries = 5;

        // 次に描くときに、出力の色空間を決め直すか。
        private bool _isOutputDirty;

        // SDRで出力するとき、バッファに線形の値を書くか（浮動小数点のバッファはscRGBとして扱われるため）。
        private bool _isSdrLinear;

        // Windowsの設定の変化と、デバイスが使えなくなったことを確かめる間隔。
        private const int WatchIntervalMs = 1000;
        private System.Windows.Threading.DispatcherTimer? _watchTimer;
        private bool _isWatchCostLogged;
        private ID3D11VertexShader? _vertexShader;
        private ID3D11PixelShader? _pixelShader;
        private ID3D11Buffer? _constantBuffer;
        private ID3D11SamplerState? _linearSampler;
        private ID3D11SamplerState? _pointSampler;
        private ID3D11SamplerState? _linearWrapSampler;
        private ID3D11SamplerState? _pointWrapSampler;
        private ID3D11RasterizerState? _rasterizerState;

        private OutputMode _outputMode = OutputMode.None;
        private float _paperWhiteNits = 80.0f;
        private float _displayPeakNits = 80.0f;

        private bool _isRenderingHooked;
        private int _idleTicks;
        private string? _pendingReason;
        private bool _isHidden;
        private string? _hiddenReason;
        private int _forcePresentTicks;
        private string? _lastDescription;
        private string? _lastItemIds;
        private string? _lastHoldDescription;

        // 背景の画像のテクスチャを作れなかった画像。ログを1回だけ出すために持つ。
        private BitmapSource? _failedBackgroundImage;
        private long _generation;
        private bool _disposed;
        private bool _isCovering;
        private bool _isCoverScheduled;
        private int _coverToken;
        private int _hideToken;

        // 子ウィンドウを表示してから、ページ側のWPFの画像を消すまでの待ち時間。
        // DWMが子ウィンドウを合成するまで待つ。160Hzで画面の書き換え3回分ほど。
        private const int CoveringDelayMs = 20;

        // ページ側のWPFの画像を戻してから、子ウィンドウを隠すまでの待ち時間。
        // WPFが画像を描き、自分のGPUに送り終わるまで待つ。20msでは足りず、HDR表示をオフにした瞬間に背景が1回見えた。
        private const int HideDelayMs = 60;

        // 子ウィンドウを隠す前に、表示中のページの読み込みを待つ上限と、確かめる間隔。
        private const int HideWaitLimitMs = 1000;
        private const int HideWaitPollMs = 10;

        private enum OutputMode
        {
            None,
            Sdr,
            ScRgb,
            Hdr10,
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ItemConstants
        {
            public Vector4 UvRect;
            public Vector4 MapOrigin;
            public Vector4 MapAxisY;
            public Vector4 OutputParams;

            // ゲインマップの値。xyzがチャンネルごとの値になる。
            // GainMin.wはゲインマップのチャンネル数（1か3）、GainMax.wは表示の余裕に合わせた掛け具合（0〜1）。
            public Vector4 GainMin;
            public Vector4 GainMax;
            public Vector4 GainGamma;
            public Vector4 GainOffsetSdr;
            public Vector4 GainOffsetHdr;

            // xは最近傍で拡大するとき1、yは透過のある画像のとき1、zはプロファイルのトーンカーブの表を使うとき1。
            // wは背景だけを描くとき1。
            public Vector4 Flags;

            // 画像の線形RGBから出力の線形RGB（HDR10ならBT.2020、ほかはBT.709）への行列の3行。
            public Vector4 ToOutput0;
            public Vector4 ToOutput1;
            public Vector4 ToOutput2;

            // 表示エリアの背景（HdrViewAreaBackground）。色はsRGBの値で、wは不透明度。
            // AreaParamsのxは種類（HdrViewBackgroundKind）、yは背景の画像を補間しないで読むとき1、zは背景の画像が線形の浮動小数点のとき1。
            // AreaRectのxyは模様か画像の始まる位置、zwは1マスか画像1枚の大きさ（どちらもデバイスピクセル）。
            public Vector4 AreaBack;
            public Vector4 AreaParams;
            public Vector4 AreaColor0;
            public Vector4 AreaColor1;
            public Vector4 AreaRect;

            // ページの背景（HdrViewPageBackground）。PageParamsのxは種類、yzは市松模様の1マスの大きさ（ページの背景の幅と高さに対する割合）。
            // PageMapOriginとPageMapAxisYは、子ウィンドウ内の位置からページの背景の中の位置（0〜1）への対応（MapOrigin、MapAxisYと同じ形）。
            public Vector4 PageParams;
            public Vector4 PageColor0;
            public Vector4 PageColor1;
            public Vector4 PageMapOrigin;
            public Vector4 PageMapAxisY;
        }

        // BT.709の線形RGBからBT.2020の線形RGBへの行列（ITU-R BT.2087）。
        private static readonly float[] Rec709ToBt2020 =
        {
            0.6274f, 0.3293f, 0.0433f,
            0.0691f, 0.9195f, 0.0114f,
            0.0164f, 0.0880f, 0.8956f,
        };

        private static readonly float[] Identity3x3 =
        {
            1.0f, 0.0f, 0.0f,
            0.0f, 1.0f, 0.0f,
            0.0f, 0.0f, 1.0f,
        };

        private readonly record struct SceneItem(HdrViewImageContentControl Control, HdrViewItemGeometry Geometry, HdrViewPageBackground PageBackground);

        public HdrViewPresenter(FrameworkElement scanRoot, PageFrameBackground background)
        {
            _scanRoot = scanRoot;
            _background = background;

            // マウスとキーボードの操作は、下にある WPF の要素で受け取る。
            Focusable = false;
            IsHitTestVisible = false;

            Current = this;

            _scanRoot.LayoutUpdated += ScanRoot_LayoutUpdated;
            HdrViewOverlay.Invalidated += HdrViewOverlay_Invalidated;
            PresentationSource.AddSourceChangedHandler(this, Presenter_SourceChanged);
            _textureCache.Uploaded += TextureCache_Uploaded;
            _textureCache.DeviceLost += TextureCache_DeviceLost;
            _background.BackgroundChanged += Background_BackgroundChanged;
            _subscriptions.Add(Config.Current.Background.SubscribePropertyChanged(nameof(BackgroundConfig.PageBackgroundColor), (s, e) => RequestRender("page-background")));
            _subscriptions.Add(Config.Current.Background.SubscribePropertyChanged(nameof(BackgroundConfig.IsPageBackgroundChecker), (s, e) => RequestRender("page-background")));
            _subscriptions.Add(Config.Current.ImageEffect.SubscribePropertyChanged(nameof(ImageEffectConfig.IsEnabled), (s, e) => RequestRender("effect-changed")));
            _subscriptions.Add(Config.Current.Image.Standard.SubscribePropertyChanged(nameof(ImageStandardConfig.IsHdrDisplayEnabled), (s, e) => RequestRender("hdr-toggle")));
        }

        /// <summary>
        /// いま使われている子ウィンドウ。無ければ null。
        /// </summary>
        public static HdrViewPresenter? Current { get; private set; }

        /// <summary>
        /// 画像のページを、この子ウィンドウで描くか。
        /// </summary>
        public static bool IsPresenterModeActive =>
            Current is not null
            && Config.Current.Image.Standard.IsHdrDisplayEnabled
            && TrueHdrPresentationProbe.Capability.IsReadyForSwapChainPath;

        /// <summary>
        /// 子ウィンドウが画像を描いて、表示エリアを覆っているか。
        /// 覆っているあいだ、ページ側（HdrViewImageContentControl）はWPFに画像を描かない。
        /// 子ウィンドウの下に描いても見えないうえ、WPF用の絵を用意する手間（sRGBへの変換や、WPFのGPUへの転送）がかかるため。
        /// </summary>
        public static bool IsCoveringImages => Current is { } presenter && presenter._isCovering;

        /// <summary>
        /// IsCoveringImagesが変わったときに呼ばれる。
        /// </summary>
        public static event EventHandler? CoveringChanged;

        private void SetCovering(bool covering)
        {
            if (_isCovering == covering)
            {
                return;
            }

            _isCovering = covering;
            Write($"covering {(covering ? "on" : "off")}");
            CoveringChanged?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// 子ウィンドウの絵が画面に出たころに、ページ側のWPFの画像を消す。
        /// 表示した直後はDWMがまだ子ウィンドウを合成していないことがあるので、少し待つ。
        /// </summary>
        private void ScheduleCovering()
        {
            if (_isCovering || _isCoverScheduled)
            {
                return;
            }

            _isCoverScheduled = true;
            var token = ++_coverToken;
            RunAfter(CoveringDelayMs, () =>
            {
                if (token != _coverToken)
                {
                    return;
                }

                _isCoverScheduled = false;
                if (!_disposed && !_isHidden)
                {
                    SetCovering(true);
                }
            });
        }

        private void RunAfter(int milliseconds, Action action)
        {
            var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(milliseconds),
            };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                action();
            };
            timer.Start();
        }

        #region 子ウィンドウ

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            // 子ウィンドウが親のウィンドウごと壊されると、DestroyWindowCoreを通らずにもう一度ここが呼ばれる。
            // 表示エリアの付け替えではHwndHostが子ウィンドウを壊さずに預けるので、ふだんは起きない。
            // 起きたときは、前の子ウィンドウのスワップチェーンと、借りていたデバイスを先に返す。
            if (_device is not null || _swapChain is not null)
            {
                Write($"window rebuild old=0x{_hwnd.ToInt64():X} parent=0x{hwndParent.Handle.ToInt64():X}");
                ReleaseGraphics();
            }

            StartupLog.Mark("HdrViewPresenter.BuildWindowCore begin");
            _parentHwnd = hwndParent.Handle;
            _hwnd = CreateChildWindow(_parentHwnd);
            StartupLog.Mark("HdrViewPresenter.BuildWindowCore: CreateChildWindow done");
            _overlayHoles = new();
            PrepareParentWindow(_parentHwnd);
            StartupLog.Mark("HdrViewPresenter.BuildWindowCore: PrepareParentWindow done");
            AcquireDevice();
            StartupLog.Mark("HdrViewPresenter.BuildWindowCore: AcquireDevice done");
            StartWatch();
            StartupLog.Mark("HdrViewPresenter.BuildWindowCore: StartWatch done");

            Write($"window build hwnd=0x{_hwnd.ToInt64():X} parent=0x{_parentHwnd.ToInt64():X} device={_device is not null} pipeline={_pixelShader is not null}");
            RequestRender("build");
            return new HandleRef(this, _hwnd);
        }

        /// <summary>
        /// 共有のデバイスを借りて、シェーダーを用意する。
        /// </summary>
        private bool AcquireDevice()
        {
            if (!HdrSharedDevice.TryAcquire(out var device, out var context))
            {
                return false;
            }

            _device = device;
            _context = context;
            StartupLog.Mark("HdrViewPresenter.AcquireDevice: TryAcquire done");
            CreatePipeline();
            StartupLog.Mark("HdrViewPresenter.AcquireDevice: CreatePipeline done");
            _textureCache.SetDevice(_device);
            return true;
        }

        /// <summary>
        /// 子ウィンドウを置く親のウィンドウの準備。作ったときと、親を付け替えたときに呼ぶ。
        /// </summary>
        private void PrepareParentWindow(IntPtr parentHwnd)
        {
            // 子ウィンドウを隠したときに、その下を WPF が描くようにする。
            if (IsParentClipChildrenDisabled)
            {
                DisableParentClipChildren(parentHwnd);
            }

            // HDRの状態とSDRの白の明るさは、この子ウィンドウのいるモニターで調べる。
            // スワップチェーンの出力のモニター（DXGIのGetContainingOutput）も、子ウィンドウの位置で決まるため。
            HdrDisplayEnvironment.SetViewWindow(_hwnd);
            StartupLog.Mark("HdrViewPresenter.PrepareParentWindow: HdrDisplayEnvironment.SetViewWindow done");
            HdrOutputProbe.EnsureStarted(parentHwnd);
            AttachParentHook(parentHwnd);
        }

        /// <summary>
        /// 親のウィンドウの動きを受け取る。ウィンドウが別のモニターに移ったら、出力の色空間を決め直すため。
        /// </summary>
        private void AttachParentHook(IntPtr parentHwnd)
        {
            DetachParentHook();
            _parentSource = HwndSource.FromHwnd(parentHwnd);
            _parentSource?.AddHook(ParentWndProc);
        }

        private void DetachParentHook()
        {
            // 前の親（閉じた別ウィンドウなど）は、もう破棄されていることがある。
            if (_parentSource is { IsDisposed: false } source)
            {
                source.RemoveHook(ParentWndProc);
            }

            _parentSource = null;
        }

        private IntPtr ParentWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            switch (msg)
            {
                case WM_WINDOWPOSCHANGED:
                    // ウィンドウを動かしても、WPFのレイアウトは変わらないので描き直しの要求が来ない。
                    // ここで子ウィンドウのいるモニターを確かめ、変わっていたら描き直しを求める（描く前にRecheckOutputで決め直す）。
                    if (IsMonitorChanged())
                    {
                        RequestRender("monitor-changed");
                    }
                    break;

                case WM_DISPLAYCHANGE:
                    // 解像度や、WindowsのHDRの切り替えなど。DXGIの情報が追いつくのが遅れても、見張り（OnWatch）で決め直す。
                    Write($"display message msg=WM_DISPLAYCHANGE bpp={wParam.ToInt64()} size={lParam.ToInt64() & 0xFFFF}x{(lParam.ToInt64() >> 16) & 0xFFFF}");
                    MarkOutputDirty("display-change");
                    break;

                case WM_SETTINGCHANGE:
                    // SDRコンテンツの明るさを変えたときに届くかは確かめていない。届かなくても見張りで気づく。
                    CheckDisplayState("setting-change");
                    break;

                case WM_DPICHANGED:
                    Write($"display message msg=WM_DPICHANGED dpi={wParam.ToInt64() & 0xFFFF}");
                    RequestRender("dpi-changed");
                    break;
            }

            return IntPtr.Zero;
        }

        #region Windowsの設定の変化とデバイスの消失

        private void StartWatch()
        {
            if (_watchTimer is not null)
            {
                return;
            }

            _watchTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, Dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(WatchIntervalMs),
            };
            _watchTimer.Tick += (s, e) => OnWatch();
            _watchTimer.Start();
        }

        private void StopWatch()
        {
            _watchTimer?.Stop();
            _watchTimer = null;
        }

        /// <summary>
        /// 一定の間隔で、デバイスが使えるかと、モニターの表示の状態が変わっていないかを確かめる。
        /// 何も描いていないあいだにデバイスが使えなくなったり、Windowsの設定が変わったりしても気づけるようにする。
        /// </summary>
        private void OnWatch()
        {
            if (_disposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            var start = HdrPerfLog.Now;
            if (_isDeviceRetryPending)
            {
                RetryAcquireDevice();
            }
            else
            {
                CheckDeviceLost("watch");
            }

            CheckDisplayState("watch");

            var elapsed = HdrPerfLog.Since(start);
            if (!_isWatchCostLogged || elapsed >= 5.0)
            {
                _isWatchCostLogged = true;
                Write($"watch elapsed={elapsed:0.00}");
            }
        }

        /// <summary>
        /// モニターの表示の状態が、出力の色空間を決めたときと違えば、決め直して描き直す。
        /// </summary>
        private void CheckDisplayState(string reason)
        {
            if (_swapChain is null || _hwnd == IntPtr.Zero || _isOutputDirty)
            {
                return;
            }

            var monitor = MonitorFromWindow(_hwnd, MonitorDefaultToNearest);
            if (monitor != _swapChainMonitor)
            {
                // 別のモニターに移ったときは、ParentWndProcとEvaluateで決め直す。
                return;
            }

            if (!HdrDisplayEnvironment.TryGetMonitorDisplayState(monitor, out var state, out _))
            {
                return;
            }

            if (!string.Equals(state.Signature, _outputSignature, StringComparison.Ordinal))
            {
                Write($"display state changed reason={reason} before=({_outputSignature ?? "none"}) after=({state.Signature})");
                MarkOutputDirty(reason);
            }
        }

        /// <summary>
        /// 次に描くときに出力の色空間を決め直し、絵の中身が同じでも描き直す。
        /// </summary>
        private void MarkOutputDirty(string reason)
        {
            if (_swapChain is null)
            {
                // スワップチェーンを作るときに決めるので、ここでは何もしない。
                return;
            }

            _isOutputDirty = true;
            _lastDescription = null;
            RequestRender(reason);
        }

        private void TextureCache_DeviceLost()
        {
            // 作業用のスレッドから呼ばれる。デバイスの作り直しは UI スレッドで行う。
            Dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    CheckDeviceLost("upload");
                }
            });
        }

        /// <summary>
        /// デバイスが使えなくなっていたら、作り直す。作り直したら true を返す。
        /// </summary>
        private bool CheckDeviceLost(string where, int hr = 0)
        {
            if (_device is null)
            {
                return false;
            }

            var isLostCode = hr == Vortice.DXGI.ResultCode.DeviceRemoved.Code
                || hr == Vortice.DXGI.ResultCode.DeviceReset.Code
                || hr == Vortice.DXGI.ResultCode.DeviceHung.Code;
            if (!isLostCode && !HdrViewTextureCache.IsDeviceRemoved(_device))
            {
                return false;
            }

            RecoverDevice(where, hr);
            return true;
        }

        /// <summary>
        /// 使えなくなったデバイスと、それで作ったもの（シェーダー、テクスチャ）を捨て、新しいデバイスで作り直す。
        /// </summary>
        /// <remarks>
        /// 前のスワップチェーンはすぐには捨てず、新しいデバイスで次の絵を描くときに捨てる（EnsureSwapChain）。
        /// 先に捨てると、テクスチャを作り直しているあいだ、子ウィンドウに何も映らなくなるため。
        /// 前のスワップチェーンの絵がそのあいだも映っているかは、GPUとDWMの動きによる（確かめていない）。
        /// </remarks>
        private void RecoverDevice(string where, int hr)
        {
            var lost = _device!;
            int removedReason;
            try
            {
                removedReason = lost.DeviceRemovedReason.Code;
            }
            catch
            {
                removedReason = 0;
            }

            Write($"device lost where={where} hr=0x{hr:X8} removedReason=0x{removedReason:X8}");

            _textureCache.SetDevice(null);
            _textureCache.Clear();
            if (_swapChain is not null)
            {
                _retiredSwapChain?.Dispose();
                _retiredSwapChain = _swapChain;
                _swapChain = null;
            }

            _swapChainMonitor = IntPtr.Zero;
            _outputMode = OutputMode.None;
            _outputSignature = null;
            _isOutputDirty = false;
            DisposePipeline();
            _device = null;
            _context = null;
            HdrSharedDevice.ReportLost(lost);
            HdrSharedDevice.Release();

            _lastDescription = null;
            _lastItemIds = null;
            RetryAcquireDevice();
        }

        /// <summary>
        /// デバイスを借り直す。借りられなければ、見張りのたびに試す。
        /// 借りられないあいだは、子ウィンドウを隠してWPFで描く（Evaluateのno-pipeline）。
        /// </summary>
        private void RetryAcquireDevice()
        {
            var wasPending = _isDeviceRetryPending;
            var acquired = AcquireDevice();
            if (acquired && _pixelShader is null)
            {
                // シェーダーを作れなかった。デバイスを返して、次の見張りでやり直す。
                _textureCache.SetDevice(null);
                DisposePipeline();
                _device = null;
                _context = null;
                HdrSharedDevice.Release();
                acquired = false;
            }

            _isDeviceRetryPending = !acquired;

            // 作れないあいだは毎回同じログになるので、最初の1回と、作れたときだけ書く。
            if (acquired || !wasPending)
            {
                Write($"device recreated success={acquired}");
            }

            if (acquired)
            {
                RequestRender("device-recreated");
            }
        }

        #endregion

        /// <summary>
        /// 子ウィンドウのいるモニターが、スワップチェーンの色空間を決めたときと違うか。
        /// </summary>
        private bool IsMonitorChanged()
        {
            return _swapChain is not null && _hwnd != IntPtr.Zero && MonitorFromWindow(_hwnd, MonitorDefaultToNearest) != _swapChainMonitor;
        }

        private void Presenter_SourceChanged(object? sender, SourceChangedEventArgs e)
        {
            // HwndHost自身の処理（親の付け替え）は、基底クラスが先に登録しているので先に終わっている。
            CheckParent("source-changed");
        }

        /// <summary>
        /// 親のウィンドウが変わっていたら、新しい親の準備をして、絵を出し直す。
        /// </summary>
        /// <remarks>
        /// 表示エリアを別ウィンドウにする（MainViewWindow）ときと、メインウィンドウに戻すとき、
        /// HwndHostは子ウィンドウを作り直さず、SetParentで親を付け替える。BuildWindowCoreは呼ばれない。
        /// 付け替えのあいだ（WPFの木から外れているあいだ）は、HwndHostが子ウィンドウを隠して、通知用の見えないウィンドウに預けている。
        /// そのときは、まだ新しい親が決まっていないので何もしない。
        /// </remarks>
        private void CheckParent(string reason)
        {
            if (_disposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            if (PresentationSource.FromVisual(this) is not HwndSource source || source.Handle == IntPtr.Zero)
            {
                return;
            }

            var parent = GetParent(_hwnd);
            if (parent != source.Handle || parent == _parentHwnd)
            {
                return;
            }

            var previous = _parentHwnd;
            _parentHwnd = parent;
            PrepareParentWindow(parent);

            // 預けているあいだは隠れていたので、DWMは前の絵を合成していない。表示に戻ったあと数フレームはPresentし直す。
            // 別のモニターに移っていれば、描く前に出力の色空間も決め直す（Evaluate）。
            _lastDescription = null;
            if (!_isHidden)
            {
                _forcePresentTicks = 2;
            }

            Write($"window reparent parent=0x{parent.ToInt64():X} previous=0x{previous.ToInt64():X} reason={reason} hidden={_isHidden}");
            RequestRender("reparent");
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            Write($"window destroy hwnd=0x{hwnd.Handle.ToInt64():X}");
            StopRendering();
            StopWatch();
            DetachParentHook();
            ReleaseGraphics();
            if (hwnd.Handle != IntPtr.Zero)
            {
                DestroyWindow(hwnd.Handle);
            }
            _hwnd = IntPtr.Zero;
        }

        protected override void OnWindowPositionChanged(Rect rcBoundingBox)
        {
            base.OnWindowPositionChanged(rcBoundingBox);
            CheckParent("window-pos");
            UpdateOverlayRegion("window-pos");
            RequestRender("window-pos");
        }

        #region 重なる部品の切り抜き

        // 子ウィンドウの形の外枠。子ウィンドウの大きさが変わっても作り直さなくて済むよう、十分に大きくとる。
        // 子ウィンドウの外の部分は、どのみち描かれない。
        private const int OverlayRegionExtent = 1 << 16;

        /// <summary>
        /// 子ウィンドウから切り抜く四角。位置は子ウィンドウの左上からのピクセル。Radiusは角の丸みのピクセルで、0なら角を丸めない。
        /// </summary>
        private readonly record struct OverlayHole(int X, int Y, int Width, int Height, int Radius);

        // いま子ウィンドウから切り抜いている四角。切り抜いていなければ空。
        private List<OverlayHole> _overlayHoles = new();

        private void HdrViewOverlay_Invalidated(object? sender, EventArgs e)
        {
            UpdateOverlayRegion("overlay");
        }

        /// <summary>
        /// 印の付いた部品（HdrViewOverlay）のうち、見えていて子ウィンドウと重なるものの四角を、子ウィンドウの形から切り抜く。
        /// 切り抜いた部分には、親ウィンドウに WPF が描いた部品が見える。親の WS_CLIPCHILDREN を外しているので、子ウィンドウの下も WPF が描いている。
        /// 部品の後ろには画像は出ない（子ウィンドウが覆っているあいだ、ページ側は WPF に画像を描かないため）。
        /// 切り抜きは、部品が出たり消えたりしたときだけ変わる。ページ送りでは変わらない。
        /// </summary>
        private void UpdateOverlayRegion(string reason)
        {
            if (_disposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            var holes = CollectOverlayHoles();
            if (holes.SequenceEqual(_overlayHoles))
            {
                return;
            }

            if (!ApplyOverlayRegion(holes))
            {
                return;
            }

            _overlayHoles = holes;
            var description = holes.Count == 0 ? "none" : string.Join(";", holes.Select(x => $"{x.X},{x.Y},{x.Width}x{x.Height}" + (x.Radius > 0 ? $"r{x.Radius}" : "")));
            Write($"region holes=[{description}] reason={reason}");
        }

        private List<OverlayHole> CollectOverlayHoles()
        {
            var holes = new List<OverlayHole>();
            if (!IsVisible || PresentationSource.FromVisual(this) is not HwndSource source || source.CompositionTarget is null)
            {
                return holes;
            }

            var toDevice = source.CompositionTarget.TransformToDevice;
            var bounds = new Rect(RenderSize);
            foreach (var element in HdrViewOverlay.GetElements())
            {
                if (!element.IsVisible || element.ActualWidth <= 0.0 || element.ActualHeight <= 0.0 || IsTransparent(element))
                {
                    continue;
                }

                // 別のウィンドウにある部品は重ならない（表示エリアを別ウィンドウにしたときのメインウィンドウのメニューなど）。
                if (!ReferenceEquals(PresentationSource.FromVisual(element), source))
                {
                    continue;
                }

                Rect rect;
                try
                {
                    rect = element.TransformToVisual(this).TransformBounds(new Rect(element.RenderSize));
                }
                catch (InvalidOperationException)
                {
                    continue;
                }

                rect.Intersect(bounds);
                if (rect.IsEmpty || rect.Width <= 0.0 || rect.Height <= 0.0)
                {
                    continue;
                }

                // 部品はレイアウトの丸め（UseLayoutRounding）でピクセルにそろっているので、近いピクセルに丸める。
                // 外側へ広げると、部品の縁に子ウィンドウの下の背景が 1 ピクセル見えてしまう。
                rect.Transform(toDevice);
                var left = (int)Math.Round(rect.Left);
                var top = (int)Math.Round(rect.Top);
                var right = (int)Math.Round(rect.Right);
                var bottom = (int)Math.Round(rect.Bottom);
                var radius = (int)Math.Round(HdrViewOverlay.GetCornerRadius(element) * toDevice.M11);
                if (right > left && bottom > top)
                {
                    holes.Add(new OverlayHole(left, top, right - left, bottom - top, Math.Max(radius, 0)));
                }
            }

            return holes;
        }

        /// <summary>
        /// 部品自身か先祖の不透明度が 0 か。通知はフェードで消えたあとも、文字が消されるまでは表示のまま残るため。
        /// </summary>
        private static bool IsTransparent(FrameworkElement element)
        {
            for (DependencyObject? node = element; node is not null; node = VisualTreeHelper.GetParent(node))
            {
                if (node is UIElement uiElement && uiElement.Opacity <= 0.0)
                {
                    return true;
                }
            }

            return false;
        }

        private bool ApplyOverlayRegion(List<OverlayHole> holes)
        {
            if (holes.Count == 0)
            {
                if (SetWindowRgn(_hwnd, IntPtr.Zero, true) == 0)
                {
                    Write($"region clear failed error={Marshal.GetLastWin32Error()}");
                    return false;
                }

                return true;
            }

            var region = CreateRectRgn(0, 0, OverlayRegionExtent, OverlayRegionExtent);
            if (region == IntPtr.Zero)
            {
                Write("region create failed");
                return false;
            }

            foreach (var hole in holes)
            {
                var holeRegion = hole.Radius > 0
                    ? CreateRoundRectRgn(hole.X, hole.Y, hole.X + hole.Width, hole.Y + hole.Height, hole.Radius * 2, hole.Radius * 2)
                    : CreateRectRgn(hole.X, hole.Y, hole.X + hole.Width, hole.Y + hole.Height);
                if (holeRegion == IntPtr.Zero)
                {
                    continue;
                }

                CombineRgn(region, region, holeRegion, RGN_DIFF);
                DeleteObject(holeRegion);
            }

            // 成功したら、形の持ち主はシステムになるので消さない。
            if (SetWindowRgn(_hwnd, region, true) == 0)
            {
                Write($"region set failed error={Marshal.GetLastWin32Error()}");
                DeleteObject(region);
                return false;
            }

            return true;
        }

        private const int RGN_DIFF = 4;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);

        [DllImport("gdi32.dll")]
        private static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        #endregion

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                _scanRoot.LayoutUpdated -= ScanRoot_LayoutUpdated;
                HdrViewOverlay.Invalidated -= HdrViewOverlay_Invalidated;
                PresentationSource.RemoveSourceChangedHandler(this, Presenter_SourceChanged);
                DetachParentHook();
                foreach (var subscription in _subscriptions)
                {
                    subscription.Dispose();
                }
                _subscriptions.Clear();
                _textureCache.Uploaded -= TextureCache_Uploaded;
                _textureCache.DeviceLost -= TextureCache_DeviceLost;
                _background.BackgroundChanged -= Background_BackgroundChanged;
                StopRendering();
                StopWatch();
                _coverToken++;
                _hideToken++;
                if (ReferenceEquals(Current, this))
                {
                    Current = null;
                }

                SetCovering(false);
            }

            base.Dispose(disposing);
        }

        private void ReleaseGraphics()
        {
            _textureCache.SetDevice(null);
            _textureCache.Clear();
            DisposeSwapChain();
            DisposePipeline();
            _lastDescription = null;
            _isDeviceRetryPending = false;

            if (_device is not null)
            {
                _device = null;
                _context = null;
                HdrSharedDevice.Release();
            }
        }

        private void DisposeSwapChain()
        {
            _swapChain?.Dispose();
            _swapChain = null;
            _retiredSwapChain?.Dispose();
            _retiredSwapChain = null;
            _swapChainMonitor = IntPtr.Zero;
            _outputMode = OutputMode.None;
            _outputSignature = null;
            _isOutputDirty = false;
        }

        private void DisposePipeline()
        {
            _constantBuffer?.Dispose();
            _constantBuffer = null;
            _vertexShader?.Dispose();
            _vertexShader = null;
            _pixelShader?.Dispose();
            _pixelShader = null;
            _linearSampler?.Dispose();
            _linearSampler = null;
            _pointSampler?.Dispose();
            _pointSampler = null;
            _linearWrapSampler?.Dispose();
            _linearWrapSampler = null;
            _pointWrapSampler?.Dispose();
            _pointWrapSampler = null;
            _rasterizerState?.Dispose();
            _rasterizerState = null;
        }

        // スワップチェーンを載せる子ウィンドウ。WPF の描画先（HwndSource）にはしない。
        // HwndSource にすると WPF 自身の描画面が同じウィンドウに作られ、大きくズームしたときに
        // 描画スレッドが失敗したり、黒い面が残ったりする原因になる。
        private const string ChildWindowClassName = "NeeViewHdrViewPresenterWindow";

        private const uint WS_CHILD = 0x40000000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WS_DISABLED = 0x08000000;
        private const uint WS_CLIPSIBLINGS = 0x04000000;
        private const uint WS_EX_NOPARENTNOTIFY = 0x00000004;
        private const uint WM_ERASEBKGND = 0x0014;
        private const uint WM_MOUSEACTIVATE = 0x0021;
        private const uint WM_NCHITTEST = 0x0084;
        private const int HTTRANSPARENT = -1;
        private const int MA_NOACTIVATE = 3;
        private const int ERROR_CLASS_ALREADY_EXISTS = 1410;
        private const int GWL_STYLE = -16;
        private const long WS_CLIPCHILDREN = 0x02000000;

        // 親ウィンドウの WS_CLIPCHILDREN を外し、子ウィンドウの下も WPF に毎回描かせる。
        // 付いたままだと子ウィンドウの下は描き直されず、子ウィンドウを隠した瞬間に、
        // 親ウィンドウの描画面に残った古い絵（前に表示した SDR 画像など）が見えてしまう。
        // 外すと、ほかの子ウィンドウ（動画再生など）の上に WPF が描いてしまうおそれがあるので、
        // 戻したいときは NEEVIEW_HDR_PARENT_KEEP_CLIPCHILDREN=1 で付けたままにできる。
        // 一度外したら、HDR 表示をやめても元には戻さない。
        private static readonly bool IsParentClipChildrenDisabled = !HdrSwitch.IsEnabled("NEEVIEW_HDR_PARENT_KEEP_CLIPCHILDREN", "NeeView.HdrParentKeepClipChildren");

        private delegate IntPtr ChildWindowProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // ネイティブ側から呼ばれる間、デリゲートが回収されないように static で持つ。
        private static readonly ChildWindowProcDelegate _childWindowProc = ChildWindowProc;
        private static readonly object _childWindowClassLock = new();
        private static bool _isChildWindowClassRegistered;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASSEX
        {
            public uint cbSize;
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            public string? lpszMenuName;
            public string lpszClassName;
            public IntPtr hIconSm;
        }

        [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

        [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        private static void EnsureChildWindowClass()
        {
            lock (_childWindowClassLock)
            {
                if (_isChildWindowClassRegistered)
                {
                    return;
                }

                var windowClass = new WNDCLASSEX()
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_childWindowProc),
                    hInstance = GetModuleHandle(null),
                    lpszClassName = ChildWindowClassName,
                };

                if (RegisterClassEx(ref windowClass) == 0)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != ERROR_CLASS_ALREADY_EXISTS)
                    {
                        throw new System.ComponentModel.Win32Exception(error);
                    }
                }

                _isChildWindowClassRegistered = true;
            }
        }

        private static IntPtr CreateChildWindow(IntPtr parentHwnd)
        {
            EnsureChildWindowClass();
            var hwnd = CreateWindowEx(
                WS_EX_NOPARENTNOTIFY,
                ChildWindowClassName,
                string.Empty,
                WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_DISABLED,
                0, 0, 0, 0,
                parentHwnd,
                IntPtr.Zero,
                GetModuleHandle(null),
                IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            return hwnd;
        }

        private static IntPtr ChildWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case WM_NCHITTEST:
                    // マウスの当たり判定を素通りさせ、下にある親ウィンドウに操作を渡す。
                    return new IntPtr(HTTRANSPARENT);
                case WM_MOUSEACTIVATE:
                    return new IntPtr(MA_NOACTIVATE);
                case WM_ERASEBKGND:
                    // 背景はスワップチェーンが描くので、GDI での塗りつぶしはしない。
                    return new IntPtr(1);
            }

            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        private static void DisableParentClipChildren(IntPtr parentHwnd)
        {
            var style = GetWindowLongPtr(parentHwnd, GWL_STYLE).ToInt64();
            if ((style & WS_CLIPCHILDREN) == 0)
            {
                Write($"parent has no WS_CLIPCHILDREN parent=0x{parentHwnd.ToInt64():X}");
                return;
            }

            SetWindowLongPtr(parentHwnd, GWL_STYLE, new IntPtr(style & ~WS_CLIPCHILDREN));
            Write($"parent WS_CLIPCHILDREN removed parent=0x{parentHwnd.ToInt64():X}");
        }

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out Win32Rect lpRect);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        private const uint MonitorDefaultToNearest = 2;
        private const int WM_WINDOWPOSCHANGED = 0x0047;
        private const int WM_SETTINGCHANGE = 0x001A;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DPICHANGED = 0x02E0;

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Rect
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        #endregion

        #region テクスチャの先読み

        /// <summary>
        /// 画像のテクスチャを先に作っておくよう頼む。どのスレッドから呼んでもよい。
        /// 画像のデコードが終わったところで呼ぶと、ページが表示されるときには用意できている。
        /// </summary>
        /// <param name="page">画像のページ。ブックのページでなければ null</param>
        public static void RequestPrefetch(BitmapSource bitmap, string? payloadKey, string label, PageContent? page)
        {
            if (!IsPresenterModeActive)
            {
                return;
            }

            Current?._textureCache.Request(bitmap, payloadKey, label, demand: false, page);
        }

        /// <summary>
        /// 表示に使う画像のテクスチャを作るよう頼む。先読みより先に作る。
        /// </summary>
        public void RequestTexture(BitmapSource bitmap, string? payloadKey, string label, PageContent? page = null)
        {
            _textureCache.Request(bitmap, payloadKey, label, demand: true, page);
        }

        private void TextureCache_Uploaded()
        {
            // 作業用のスレッドから呼ばれる。テクスチャを捨てるのも描くのも UI スレッドで行う。
            Dispatcher.BeginInvoke(() =>
            {
                if (_disposed)
                {
                    return;
                }

                TrimTextures();
                _textureCache.WriteMemory("upload");
                RequestRender("upload");
            });
        }

        /// <summary>
        /// 上限を超えたテクスチャを捨てる。UI スレッドで呼ぶ。
        /// </summary>
        /// <remarks>
        /// D3D11 は、Release されたテクスチャのメモリを、すぐには返さない（GPU が使い終わったかを確かめてから返す、遅延破棄）。
        /// 確かめるのは描画の命令を GPU に送るとき（Flush、Present）なので、ページ送りでしか描かないこの子ウィンドウでは、
        /// 捨てた分が返らずに 1GB 以上たまることがあった。捨てたときは、描画のパイプラインから画像を外して Flush する（0.1ms ほど）。
        /// IDXGIDevice3.Trim も足すと 50〜90MB ほど減るが、UI スレッドで 2〜15ms かかり、次のテクスチャを作るのも遅くなる（17ms から 22ms）ので行わない。
        /// </remarks>
        private void TrimTextures()
        {
            var evicted = _textureCache.Trim();
            if (!evicted || _context is null || _device is null)
            {
                return;
            }

            _context.PSSetShaderResources(0, new ID3D11ShaderResourceView[4]);
            _context.Flush();
            _textureCache.WriteMemory("release");
        }

        private void Background_BackgroundChanged(object? sender, EventArgs e)
        {
            // 背景の画像は、描くときを待たずに作り始める。
            if (IsPresenterModeActive && _background.Bg2Brush is ImageBrush { ImageSource: BitmapSource image } && image.IsFrozen)
            {
                RequestTexture(image, null, "background");
            }

            RequestRender("background");
        }

        #endregion

        #region 描き直しの要求

        /// <summary>
        /// 描き直しを求める。次のフレームから、変化が止まるまで毎フレーム確かめる。
        /// </summary>
        public void RequestRender(string reason)
        {
            if (_disposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            _idleTicks = 0;
            _pendingReason ??= reason;
            if (!_isRenderingHooked)
            {
                CompositionTarget.Rendering += OnRendering;
                _isRenderingHooked = true;
            }
        }

        private void StopRendering()
        {
            if (_isRenderingHooked)
            {
                CompositionTarget.Rendering -= OnRendering;
                _isRenderingHooked = false;
            }
        }

        private void ScanRoot_LayoutUpdated(object? sender, EventArgs e)
        {
            // LayoutUpdatedは、このUIスレッドのどの要素のレイアウトが変わっても来る。
            // 自動で隠れるメニューなどの表示が切り替わったときも来るので、ここで切り抜きを合わせる。
            UpdateOverlayRegion("layout");
            RequestRender("layout");
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            var reason = _pendingReason ?? "tick";
            _pendingReason = null;

            bool changed;
            try
            {
                changed = Evaluate(reason);
            }
            catch (Exception ex)
            {
                Write($"error {ex.GetType().Name}: {ex.Message}");
                changed = CheckDeviceLost("exception", ex.HResult);
            }

            if (changed || _forcePresentTicks > 0)
            {
                _idleTicks = 0;
                return;
            }

            if (++_idleTicks >= IdleTicks)
            {
                StopRendering();
            }
        }

        #endregion

        #region 画面の組み立て

        /// <summary>
        /// 表示中のページを集めて、子ウィンドウに描くか、前の絵を保つか、子ウィンドウを隠すかを決める。
        /// </summary>
        /// <returns>表示が変わったとき true</returns>
        private bool Evaluate(string reason)
        {
            if (_hwnd == IntPtr.Zero)
            {
                return false;
            }

            // 表示エリアの付け替えの途中で、WPFの木から外れているあいだは何もしない。
            // 表示中のページが無いように見えるが、ここで子ウィンドウを隠すと、新しい親ではWPFのSDRの画像が先に出てしまう。
            if (PresentationSource.FromVisual(this) is null)
            {
                return false;
            }

            CheckParent("evaluate");

            var items = new List<HdrViewImageContentControl>();
            var pending = new List<string>();
            string? nonPresentable = null;
            var visibleCount = CollectScene(items, pending, ref nonPresentable);

            string? hideReason = null;
            if (!IsPresenterModeActive)
            {
                hideReason = "inactive";
            }
            else if (_device is null || _pixelShader is null)
            {
                hideReason = "no-pipeline";
            }
            else if (Config.Current.ImageEffect.IsEnabled)
            {
                hideReason = "effect";
            }
            else if (nonPresentable is not null)
            {
                hideReason = $"nonpresentable({nonPresentable})";
            }
            else if (visibleCount == 0)
            {
                hideReason = "empty";
            }

            if (hideReason is not null)
            {
                return SetHidden(hideReason);
            }

            // 準備中のページがあるあいだは、前の絵をそのまま出しておく。
            if (pending.Count > 0)
            {
                var holdDescription = string.Join(",", pending);
                if (!string.Equals(holdDescription, _lastHoldDescription, StringComparison.Ordinal))
                {
                    _lastHoldDescription = holdDescription;
                    Write($"hold gen={_generation} reason={reason} pending=[{holdDescription}]");
                }

                return false;
            }

            _lastHoldDescription = null;

            if (!GetClientRect(_hwnd, out var client))
            {
                return false;
            }

            var width = client.right - client.left;
            var height = client.bottom - client.top;
            if (width <= 0 || height <= 0)
            {
                return false;
            }

            var dpi = VisualTreeHelper.GetDpi(this);
            var dpiScale = new Vector(dpi.DpiScaleX, dpi.DpiScaleY);
            var stopAt = VisualTreeHelper.GetParent(this) ?? _scanRoot;

            var scene = new List<SceneItem>();
            foreach (var item in items)
            {
                if (item.TryGetGeometry(this, stopAt, dpiScale, out var geometry))
                {
                    scene.Add(new SceneItem(item, geometry, item.GetPageBackground(this, dpiScale)));
                }
            }

            // 表示中のページはあるのに描ける画像が無い（削除したページの表示を止めた直後など）ときは、
            // 背景だけの絵を出さず、前の絵をそのまま出しておく。
            if (scene.Count == 0 && items.Count > 0)
            {
                var holdDescription = "no-geometry:" + string.Join(",", items.Select(e => e.PageName));
                if (!string.Equals(holdDescription, _lastHoldDescription, StringComparison.Ordinal))
                {
                    _lastHoldDescription = holdDescription;
                    Write($"hold gen={_generation} reason={reason} pending=[{holdDescription}]");
                }

                return false;
            }

            var background = HdrViewBackground.CreateArea(_background, _background.Bg1Brush, _background.Bg2Brush, this, dpiScale);
            if (background.Image is not null && ReferenceEquals(background.Image, _failedBackgroundImage))
            {
                background = background.WithoutImage();
            }

            var description = Describe(width, height, background, scene);

            // 別のモニターに移ったときと、Windowsの設定が変わったときは、絵の中身が同じでも出力の色空間を決め直して描き直す。
            var monitorChanged = IsMonitorChanged();
            var outputDirty = monitorChanged || _isOutputDirty;
            if (!_isHidden && _forcePresentTicks <= 0 && !outputDirty && string.Equals(description, _lastDescription, StringComparison.Ordinal))
            {
                return false;
            }

            // テクスチャを用意する。まだできていなければ、前の絵を出したままできるのを待つ。
            var perfStart = HdrPerfLog.Now;
            var textures = new List<HdrViewTexture>();
            var waiting = new List<string>();
            foreach (var item in scene)
            {
                var texture = _textureCache.TryGet(item.Control.Bitmap, item.Control.PayloadKey, item.Control.PageName, out var failed);
                if (failed)
                {
                    return SetHidden("upload-failed");
                }

                if (texture is null)
                {
                    waiting.Add(item.Control.PageName);
                    continue;
                }

                textures.Add(texture);
            }

            // 背景の画像のテクスチャも、ページの画像と同じく、できるまで前の絵を出したまま待つ。
            // 作れなかったときは、背景の画像を描かずに下の単色だけで描く（背景のためにHDR表示をやめない）。
            HdrViewTexture? backgroundTexture = null;
            if (background.Image is BitmapSource backgroundImage)
            {
                backgroundTexture = _textureCache.TryGet(backgroundImage, null, "background", out var backgroundFailed);
                if (backgroundFailed)
                {
                    Write($"background image failed size={backgroundImage.PixelWidth}x{backgroundImage.PixelHeight}");
                    _failedBackgroundImage = backgroundImage;
                    background = background.WithoutImage();
                    description = Describe(width, height, background, scene);
                }
                else if (backgroundTexture is null)
                {
                    waiting.Add("background");
                }
            }

            if (waiting.Count > 0)
            {
                var reserved = scene.Select(e => e.Control.Bitmap).ToList();
                if (background.Image is not null)
                {
                    reserved.Add(background.Image);
                }

                _textureCache.Reserve(reserved);
                var holdDescription = "texture:" + string.Join(",", waiting);
                if (!string.Equals(holdDescription, _lastHoldDescription, StringComparison.Ordinal))
                {
                    _lastHoldDescription = holdDescription;
                    Write($"hold gen={_generation} reason={reason} pending=[{holdDescription}]");
                }

                return false;
            }

            // 表示中の絵が使っているテクスチャは捨てない。
            _textureCache.Pin(backgroundTexture is null ? textures : textures.Append(backgroundTexture));
            _textureCache.SetCurrentPages(scene.Select(e => e.Control.PageContent));
            TrimTextures();
            var perfTexture = HdrPerfLog.Now;

            if (outputDirty)
            {
                RecheckOutput(reason, force: _isOutputDirty);
            }

            if (!Render(width, height, background, backgroundTexture, scene, textures))
            {
                if (CheckDeviceLost("render"))
                {
                    return true;
                }

                return SetHidden("render-failed");
            }

            var itemIds = string.Join(",", scene.Select(e => RuntimeHelpers.GetHashCode(e.Control)));
            var isNewItemSet = !string.Equals(itemIds, _lastItemIds, StringComparison.Ordinal);
            var perfRender = HdrPerfLog.Now;
            var present = _swapChain!.Present(isNewItemSet ? 1u : 0u, PresentFlags.None);
            var perfPresent = HdrPerfLog.Now;

            if (present.Failure)
            {
                // DXGI_ERROR_DEVICE_REMOVED、DXGI_ERROR_DEVICE_RESET など。デバイスを作り直し、テクスチャがそろってから描き直す。
                if (CheckDeviceLost("present", present.Code))
                {
                    return true;
                }

                Write($"present failed hr=0x{present.Code:X8}");
            }

            if (isNewItemSet)
            {
                _generation++;
                var itemText = string.Join(",", scene.Zip(textures, (e, t) => $"{RuntimeHelpers.GetHashCode(e.Control)}:{e.Control.PageName}:{t.Kind}:{t.Width}x{t.Height}"));
                Write($"present gen={_generation} reason={reason} items=[{itemText}] out={_outputMode} size={width}x{height} bg={background.FrontKind} texture={HdrPerfLog.Ms(perfStart, perfTexture):0.0} render={HdrPerfLog.Ms(perfTexture, perfRender):0.0} present={HdrPerfLog.Ms(perfRender, perfPresent):0.0} hr=0x{present.Code:X8}");
                HdrPerfLog.Write($"view-present gen={_generation} items={scene.Count}");
            }

            _lastDescription = description;
            _lastItemIds = itemIds;

            if (_forcePresentTicks > 0)
            {
                _forcePresentTicks--;
            }

            if (_isHidden)
            {
                // 隠しているあいだに次の絵を出してから、子ウィンドウを表示する。
                // 隠れている子ウィンドウの絵は DWM が合成しないので、表示したあと数フレームは Present し直す。
                _isHidden = false;
                _hiddenReason = null;
                _forcePresentTicks = 2;
                _hideToken++;
                Visibility = Visibility.Visible;
                Write($"mode visible gen={_generation}");
            }

            ScheduleCovering();
            return true;
        }

        /// <summary>
        /// 表示中のページの中身を集める。
        /// </summary>
        /// <remarks>
        /// 子ウィンドウと重ならないページ（パノラマで画面の外にあるページなど）は、数には入れるが、待つ対象にも描く対象にもしない。
        /// 入れると、見えないページの読み込みやテクスチャを待って絵が止まるうえに、テクスチャの上限を超えて作り直しをくり返すことがある。
        /// 数に入れるのは、画像を画面の外までパンしたときに子ウィンドウを隠さないため（背景だけの絵を出す）。
        /// </remarks>
        /// <returns>表示中のページの数</returns>
        private int CollectScene(List<HdrViewImageContentControl> items, List<string> pending, ref string? nonPresentable)
        {
            var count = 0;
            var viewRect = new Rect(RenderSize);
            var stack = new Stack<DependencyObject>();
            stack.Push(_scanRoot);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current is UIElement element && !element.IsVisible)
                {
                    continue;
                }

                if (current is ViewContent viewContent)
                {
                    if (viewContent.Element.IsDummy)
                    {
                        continue;
                    }

                    count++;
                    if (!IsInView(viewContent, viewRect))
                    {
                        continue;
                    }

                    if (viewContent.State == ViewContentState.Loading || viewContent.State == ViewContentState.None)
                    {
                        pending.Add(viewContent.Page?.ToString() ?? "?");
                    }
                    else if (viewContent.Content is HdrViewImageContentControl control)
                    {
                        items.Add(control);
                    }
                    else
                    {
                        nonPresentable ??= viewContent.Content?.GetType().Name ?? "null";
                    }

                    continue;
                }

                var childCount = VisualTreeHelper.GetChildrenCount(current);
                for (var i = childCount - 1; i >= 0; i--)
                {
                    stack.Push(VisualTreeHelper.GetChild(current, i));
                }
            }

            return count;
        }

        /// <summary>
        /// ページが子ウィンドウと重なっているか。
        /// </summary>
        /// <remarks>
        /// 子ウィンドウの大きさがまだ決まっていないときと、位置を求められないときは、重なっているものとして扱う（見えるページを待たずに描かないため）。
        /// </remarks>
        private bool IsInView(ViewContent viewContent, Rect viewRect)
        {
            if (viewRect.Width <= 0.0 || viewRect.Height <= 0.0)
            {
                return true;
            }

            try
            {
                var bounds = viewContent.TransformToVisual(this).TransformBounds(new Rect(viewContent.RenderSize));
                return bounds.IntersectsWith(viewRect);
            }
            catch (InvalidOperationException)
            {
                return true;
            }
        }

        private bool SetHidden(string reason)
        {
            if (_isHidden && string.Equals(_hiddenReason, reason, StringComparison.Ordinal))
            {
                return false;
            }

            var wasHidden = _isHidden;
            _isHidden = true;
            _hiddenReason = reason;
            _lastDescription = null;
            _lastItemIds = null;
            _forcePresentTicks = 0;
            Write($"mode hidden reason={reason}");

            _coverToken++;
            _isCoverScheduled = false;
            if (!wasHidden)
            {
                var token = ++_hideToken;
                _ = HideAfterWpfImageReadyAsync(token);
            }
            else if (Visibility != Visibility.Visible)
            {
                // 子ウィンドウはもう隠れている。まだ隠している途中なら、隠したときにHideAfterWpfImageReadyAsyncが捨てる。
                SetCovering(false);
                ReleaseIfInactive();
            }

            return true;
        }

        /// <summary>
        /// ページ側のWPFの画像を用意してから、子ウィンドウを隠す。
        /// </summary>
        /// <remarks>
        /// 先に隠すと、WPFの画像が出るまでのあいだ背景が見える。次の順で進める。
        /// 1. 表示中のページの読み込みが終わるまで待つ。HDR表示をオフにすると、表示中のページをSDR用にデコードし直すため。
        ///    上限はHideWaitLimitMs。読み込みに失敗したまま、子ウィンドウの絵が残り続けないようにする。
        /// 2. 広色域の画像は、WPFに描く絵（sRGBへの変換）を描くときまで作っていないので、作業用のスレッドで先に作る。
        /// 3. WPFの画像を戻し、WPFが描いてGPUに送り終わるころ（HideDelayMs）に子ウィンドウを隠す。
        /// 待っているあいだは子ウィンドウが前の絵を出したままなので、待つ時間が長くても見た目は変わらない。
        /// </remarks>
        private async Task HideAfterWpfImageReadyAsync(int token)
        {
            var start = HdrPerfLog.Now;
            var controls = new List<HdrViewImageContentControl>();
            var pending = new List<string>();
            while (true)
            {
                if (token != _hideToken || !_isHidden || _disposed)
                {
                    return;
                }

                controls.Clear();
                pending.Clear();
                string? nonPresentable = null;
                CollectScene(controls, pending, ref nonPresentable);
                if (pending.Count == 0)
                {
                    break;
                }

                if (HdrPerfLog.Since(start) >= HideWaitLimitMs)
                {
                    Write($"hide wait limit pending=[{string.Join(",", pending)}]");
                    break;
                }

                await Task.Delay(HideWaitPollMs);
            }

            var loaded = HdrPerfLog.Now;
            try
            {
                await Task.WhenAll(controls.Select(e => e.PrepareWpfImageAsync()));
            }
            catch (Exception ex)
            {
                Write($"hide prepare failed {ex.GetType().Name}: {ex.Message}");
            }

            if (token != _hideToken || !_isHidden || _disposed)
            {
                return;
            }

            SetCovering(false);
            Write($"hide wpf-ready items={controls.Count} load={HdrPerfLog.Ms(start, loaded):0.0} prepare={HdrPerfLog.Since(loaded):0.0}");
            RunAfter(HideDelayMs, () =>
            {
                if (token == _hideToken && _isHidden && !_disposed)
                {
                    Visibility = Visibility.Hidden;
                    Write($"window hidden reason={_hiddenReason} elapsed={HdrPerfLog.Since(start):0.0}");
                    ReleaseIfInactive();
                }
            });
        }

        /// <summary>
        /// HDR表示をやめたときは、テクスチャとスワップチェーンを捨てる。
        /// </summary>
        private void ReleaseIfInactive()
        {
            if (_hiddenReason != "inactive")
            {
                return;
            }

            _textureCache.Clear();
            DisposeSwapChain();
        }

        private static string Describe(int width, int height, HdrViewAreaBackground background, List<SceneItem> scene)
        {
            var builder = new StringBuilder();
            builder.Append(width).Append('x').Append(height).Append('|');
            background.AppendDescription(builder);
            foreach (var item in scene)
            {
                var g = item.Geometry;
                builder.Append('|').Append(RuntimeHelpers.GetHashCode(item.Control)).Append(':')
                    .Append(g.TopLeft.X.ToString("0.00")).Append(',').Append(g.TopLeft.Y.ToString("0.00")).Append(':')
                    .Append(g.TopRight.X.ToString("0.00")).Append(',').Append(g.TopRight.Y.ToString("0.00")).Append(':')
                    .Append(g.BottomLeft.X.ToString("0.00")).Append(',').Append(g.BottomLeft.Y.ToString("0.00")).Append(':')
                    .Append(g.Clip.IsEmpty ? "empty" : $"{g.Clip.X:0},{g.Clip.Y:0},{g.Clip.Width:0},{g.Clip.Height:0}")
                    .Append(':').Append(item.Control.IsNearestNeighbor ? 'p' : 'l');
                item.PageBackground.AppendDescription(builder);
            }

            return builder.ToString();
        }

        #endregion

        #region 描画

        private bool Render(int width, int height, HdrViewAreaBackground background, HdrViewTexture? backgroundTexture, List<SceneItem> scene, List<HdrViewTexture> textures)
        {
            if (_device is null || _context is null)
            {
                return false;
            }

            EnsureSwapChain(width, height);
            if (_swapChain is null)
            {
                return false;
            }

            using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
            using var rtv = _device.CreateRenderTargetView(backBuffer, null);
            _context.OMSetRenderTargets(rtv, null);
            _context.ClearRenderTargetView(rtv, EncodeBackground(background.Back));
            _context.RSSetViewports(new[] { new Viewport(0.0f, 0.0f, width, height, 0.0f, 1.0f) });
            _context.RSSetState(_rasterizerState);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_vertexShader);
            _context.PSSetShader(_pixelShader);
            _context.PSSetSamplers(0, new[] { _linearSampler!, _pointSampler!, _linearWrapSampler!, _pointWrapSampler! });
            _context.PSSetConstantBuffer(0, _constantBuffer);

            // 表示エリアの背景の値。画像を描くときも、透過のある画像の下の色を求めるのに使う。
            var frameConstants = new ItemConstants()
            {
                OutputParams = new Vector4((float)_outputMode, _paperWhiteNits, _isSdrLinear ? 1.0f : 0.0f, 0.0f),
                AreaBack = HdrViewBackground.ToSrgbVector(background.Back),
                AreaParams = new Vector4((float)background.FrontKind, background.IsPointSampled ? 1.0f : 0.0f, backgroundTexture?.Kind == 0 ? 1.0f : 0.0f, 0.0f),
                AreaColor0 = HdrViewBackground.ToSrgbVector(background.Front0),
                AreaColor1 = HdrViewBackground.ToSrgbVector(background.Front1),
                AreaRect = new Vector4((float)background.Origin.X, (float)background.Origin.Y, (float)background.CellSize.Width, (float)background.CellSize.Height),
            };

            // 背景の画像のテクスチャが無いときは、画像を描かずに下の単色だけにする。
            if (backgroundTexture is null && (background.FrontKind == HdrViewBackgroundKind.Image || background.FrontKind == HdrViewBackgroundKind.ImageTile))
            {
                frameConstants.AreaParams.X = (float)HdrViewBackgroundKind.None;
            }

            // 背景の画像が無いときは、シェーダーは読まないが、前の絵の背景の画像を付けたままにしないよう、ページの画像を付けておく。
            if ((backgroundTexture ?? textures.FirstOrDefault()) is HdrViewTexture backgroundSlot)
            {
                _context.PSSetShaderResource(3, backgroundSlot.BaseView);
            }

            // 背景を描く。単色だけなら、塗りつぶしで済んでいる。
            if (frameConstants.AreaParams.X > 0.5f)
            {
                var backgroundConstants = frameConstants;
                backgroundConstants.Flags = new Vector4(0.0f, 0.0f, 0.0f, 1.0f);
                _context.RSSetScissorRect(new Vortice.RawRect(0, 0, width, height));
                _context.UpdateSubresource(in backgroundConstants, _constantBuffer!, 0, 0, 0, null);
                _context.Draw(3, 0);
            }

            for (var i = 0; i < scene.Count; i++)
            {
                var item = scene[i];
                var texture = textures[i];
                var g = item.Geometry;

                var clip = g.Clip;
                clip.Intersect(new Rect(0, 0, width, height));
                if (clip.IsEmpty || clip.Width < 0.5 || clip.Height < 0.5)
                {
                    continue;
                }

                var left = (int)Math.Floor(clip.Left);
                var top = (int)Math.Floor(clip.Top);
                var right = (int)Math.Ceiling(clip.Right);
                var bottom = (int)Math.Ceiling(clip.Bottom);
                _context.RSSetScissorRect(new Vortice.RawRect(left, top, right, bottom));

                if (!TryCreateMapping(g, width, height, out var mapOrigin, out var mapAxisY))
                {
                    continue;
                }

                var sourceRect = item.Control.SourceRect;
                var uvRect = sourceRect is Int32Rect r
                    ? new Vector4(r.X / (float)texture.Width, r.Y / (float)texture.Height, (r.X + r.Width) / (float)texture.Width, (r.Y + r.Height) / (float)texture.Height)
                    : new Vector4(0.0f, 0.0f, 1.0f, 1.0f);

                var payload = texture.Payload;
                var constants = frameConstants;
                constants.UvRect = uvRect;
                constants.MapOrigin = mapOrigin;
                constants.MapAxisY = mapAxisY;
                constants.OutputParams.W = texture.Kind;
                constants.Flags = new Vector4(item.Control.IsNearestNeighbor ? 1.0f : 0.0f, item.Control.HasAlpha ? 1.0f : 0.0f, texture.LutView is not null ? 1.0f : 0.0f, 0.0f);
                SetPageBackground(ref constants, item.PageBackground, width, height);

                var toOutput = GetOutputMatrix(texture.ColorProfile);
                constants.ToOutput0 = new Vector4(toOutput[0], toOutput[1], toOutput[2], 0.0f);
                constants.ToOutput1 = new Vector4(toOutput[3], toOutput[4], toOutput[5], 0.0f);
                constants.ToOutput2 = new Vector4(toOutput[6], toOutput[7], toOutput[8], 0.0f);

                if (payload is not null)
                {
                    constants.GainMin = new Vector4(payload.GainMapMinRgb, texture.GainChannels);
                    constants.GainMax = new Vector4(payload.GainMapMaxRgb, GetGainMapWeight(payload));
                    constants.GainGamma = new Vector4(Vector3.Max(payload.GammaRgb, new Vector3(0.0001f)), 0.0f);
                    constants.GainOffsetSdr = new Vector4(payload.OffsetSdrRgb, 0.0f);
                    constants.GainOffsetHdr = new Vector4(payload.OffsetHdrRgb, 0.0f);
                }

                _context.UpdateSubresource(in constants, _constantBuffer!, 0, 0, 0, null);
                _context.PSSetShaderResource(0, texture.BaseView);
                _context.PSSetShaderResource(1, texture.GainView ?? texture.BaseView);
                _context.PSSetShaderResource(2, texture.LutView ?? texture.BaseView);
                _context.Draw(3, 0);
            }

            return true;
        }

        /// <summary>
        /// 透過画像の下に敷くページの背景の値を入れる。位置を求められないときは敷かない。
        /// </summary>
        private static void SetPageBackground(ref ItemConstants constants, HdrViewPageBackground page, int width, int height)
        {
            constants.PageParams = default;
            if (page.Kind == HdrViewBackgroundKind.None)
            {
                return;
            }

            var geometry = new HdrViewItemGeometry(page.TopLeft, page.TopRight, page.BottomLeft, Rect.Empty);
            if (!TryCreateMapping(geometry, width, height, out var mapOrigin, out var mapAxisY))
            {
                return;
            }

            constants.PageParams = new Vector4((float)page.Kind, (float)page.CellSize.X, (float)page.CellSize.Y, 0.0f);
            constants.PageColor0 = HdrViewBackground.ToSrgbVector(page.Color0);
            constants.PageColor1 = HdrViewBackground.ToSrgbVector(page.Color1);
            constants.PageMapOrigin = mapOrigin;
            constants.PageMapAxisY = mapAxisY;
        }

        /// <summary>
        /// 子ウィンドウ内の位置 (0〜1) から、画像内の位置 (0〜1) への対応を求める。
        /// 画像の角の座標から逆算するので、回転や反転があっても正しく描ける。
        /// </summary>
        private static bool TryCreateMapping(HdrViewItemGeometry g, int viewportWidth, int viewportHeight, out Vector4 mapOrigin, out Vector4 mapAxisY)
        {
            mapOrigin = default;
            mapAxisY = default;

            var axisX = g.TopRight - g.TopLeft;
            var axisY = g.BottomLeft - g.TopLeft;
            var det = axisX.X * axisY.Y - axisX.Y * axisY.X;
            if (Math.Abs(det) <= 1e-9)
            {
                return false;
            }

            var tlx = g.TopLeft.X;
            var tly = g.TopLeft.Y;
            var s0 = (axisY.Y * -tlx - axisY.X * -tly) / det;
            var t0 = (-axisX.Y * -tlx + axisX.X * -tly) / det;
            var dsdx = viewportWidth * axisY.Y / det;
            var dtdx = viewportWidth * -axisX.Y / det;
            var dsdy = viewportHeight * -axisY.X / det;
            var dtdy = viewportHeight * axisX.X / det;
            mapOrigin = new Vector4((float)s0, (float)t0, (float)dsdx, (float)dtdx);
            mapAxisY = new Vector4((float)dsdy, (float)dtdy, 0.0f, 0.0f);
            return true;
        }

        /// <summary>
        /// 背景色を、出力の形式（HDR10 の PQ、scRGB、SDR）に合わせた値にする。
        /// 画像の SDR の白と同じ明るさ（_paperWhiteNits）を、背景の白にする。
        /// </summary>
        private Color4 EncodeBackground(Color color)
        {
            var srgb = new Vector3(color.R / 255.0f, color.G / 255.0f, color.B / 255.0f);
            var linear = new Vector3(SrgbToLinear(srgb.X), SrgbToLinear(srgb.Y), SrgbToLinear(srgb.Z));
            switch (_outputMode)
            {
                case OutputMode.Hdr10:
                    var r2020 = 0.6274f * linear.X + 0.3293f * linear.Y + 0.0433f * linear.Z;
                    var g2020 = 0.0691f * linear.X + 0.9195f * linear.Y + 0.0114f * linear.Z;
                    var b2020 = 0.0164f * linear.X + 0.0880f * linear.Y + 0.8956f * linear.Z;
                    return new Color4(LinearNitsToPq(r2020 * _paperWhiteNits), LinearNitsToPq(g2020 * _paperWhiteNits), LinearNitsToPq(b2020 * _paperWhiteNits), 1.0f);

                case OutputMode.ScRgb:
                    var scale = _paperWhiteNits / 80.0f;
                    return new Color4(linear.X * scale, linear.Y * scale, linear.Z * scale, 1.0f);

                default:
                    // SDRの出力。浮動小数点のバッファ（scRGB）には線形の値、ほかはsRGBの値のまま書く。
                    return _isSdrLinear
                        ? new Color4(linear.X, linear.Y, linear.Z, 1.0f)
                        : new Color4(srgb.X, srgb.Y, srgb.Z, 1.0f);
            }
        }

        private static float SrgbToLinear(float c)
        {
            return c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
        }

        private static float LinearNitsToPq(float nits)
        {
            const float m1 = 2610.0f / 16384.0f;
            const float m2 = 2523.0f / 32.0f;
            const float c1 = 3424.0f / 4096.0f;
            const float c2 = 2413.0f / 128.0f;
            const float c3 = 2392.0f / 128.0f;
            var x = Math.Clamp(nits / 10000.0f, 0.0f, 1.0f);
            var xm1 = MathF.Pow(x, m1);
            return MathF.Pow((c1 + c2 * xm1) / (1.0f + c3 * xm1), m2);
        }

        #endregion

        #region スワップチェーン

        /// <summary>
        /// スワップチェーンを用意する。
        /// バッファは子ウィンドウの左上に合わせて表示され、拡大縮小はされない (Scaling.None)。
        /// そのためバッファは子ウィンドウ以上の大きさがあればよく、足りないときだけ大きくする。
        /// </summary>
        private void EnsureSwapChain(int width, int height)
        {
            if (_device is null || _context is null || _hwnd == IntPtr.Zero)
            {
                return;
            }

            if (_swapChain is not null)
            {
                var desc = _swapChain.Description1;
                if (desc.Width >= (uint)width && desc.Height >= (uint)height)
                {
                    return;
                }

                // ResizeBuffers の前に、バッファへの参照をすべて外しておく。
                _context.ClearState();
                _context.Flush();
                var newWidth = Math.Min(MaxSwapChainDimension, Math.Max(width, (int)desc.Width));
                var newHeight = Math.Min(MaxSwapChainDimension, Math.Max(height, (int)desc.Height));
                var result = _swapChain.ResizeBuffers(0, (uint)newWidth, (uint)newHeight, Format.Unknown, SwapChainFlags.None);
                if (result.Success)
                {
                    Write($"swapchain resized {desc.Width}x{desc.Height} -> {newWidth}x{newHeight}");
                    _outputMode = ApplyColorSpace(_swapChain, MonitorFromWindow(_hwnd, MonitorDefaultToNearest));
                    return;
                }

                Write($"swapchain resize failed hr=0x{result.Code:X8}");
                if (CheckDeviceLost("resize", result.Code))
                {
                    return;
                }

                _swapChain.Dispose();
                _swapChain = null;
            }

            // デバイスを作り直したあとは、ここで前のデバイスのスワップチェーンを捨てる。
            // 1つの子ウィンドウに、flip modelのスワップチェーンは1つしか作れない。
            if (_retiredSwapChain is not null)
            {
                _retiredSwapChain.Dispose();
                _retiredSwapChain = null;
                Write("swapchain retired one disposed");
            }

            using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();

            // バッファの形式は、子ウィンドウのいるモニターがHDRならHDR10用、そうでなければ浮動小数点にする。
            // あとでWindowsの設定が変わっても、どちらの形式もHDRとSDRの両方に出せる（ApplyColorSpace）。
            var monitor = MonitorFromWindow(_hwnd, MonitorDefaultToNearest);
            var isHdrMonitor = HdrDisplayEnvironment.TryGetOutputDescription(monitor, out var monitorOutput)
                ? IsHdrOutputColorSpace(monitorOutput.ColorSpace)
                : HdrDisplayEnvironment.GetCurrentProfile().IsAdvancedColorEnabled;
            var swapChainDesc = new SwapChainDescription1()
            {
                Width = (uint)Math.Min(MaxSwapChainDimension, width),
                Height = (uint)Math.Min(MaxSwapChainDimension, height),
                Format = isHdrMonitor ? Format.R10G10B10A2_UNorm : Format.R16G16B16A16_Float,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.None,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.None,
            };

            _swapChain = factory.CreateSwapChainForHwnd(_device, _hwnd, swapChainDesc);
            _outputMode = ApplyColorSpace(_swapChain, monitor);
            if (swapChainDesc.Format == Format.R10G10B10A2_UNorm && _outputMode != OutputMode.Hdr10)
            {
                // HDR10 にできなかったときは、浮動小数点のバッファで scRGB を試す。
                _swapChain.Dispose();
                swapChainDesc.Format = Format.R16G16B16A16_Float;
                _swapChain = factory.CreateSwapChainForHwnd(_device, _hwnd, swapChainDesc);
                _outputMode = ApplyColorSpace(_swapChain, monitor);
            }

            _swapChainMonitor = monitor;
            Write($"swapchain created format={swapChainDesc.Format} size={swapChainDesc.Width}x{swapChainDesc.Height} out={_outputMode} sdrLinear={_isSdrLinear} paperWhite={_paperWhiteNits:0.0} peak={_displayPeakNits:0.0} headroom={GetDisplayHeadroomLog2():0.###}");
        }

        /// <summary>
        /// 子ウィンドウのいるモニターが、スワップチェーンを作ったときと変わっていたら（forceのときは変わっていなくても）、
        /// 出力の色空間、SDRの白の明るさ、モニターの最大の明るさを決め直す。
        /// 別のモニターに移ったときと、Windowsの設定（HDRの切り替え、SDRコンテンツの明るさ）が変わったときに呼ぶ。
        /// </summary>
        /// <remarks>
        /// スワップチェーンは作り直さない。作り直すと、捨ててから次のPresentまでのあいだに子ウィンドウの絵が無くなるため。
        /// バッファの形式はどちらのモニターでも使える組み合わせになる（HDR10の形式はSDRの出力にも使え、浮動小数点の形式はscRGBにも使える）。
        /// HDRでないモニターでは、子ウィンドウのままSDRで出力する。
        /// </remarks>
        private void RecheckOutput(string reason, bool force)
        {
            if (_swapChain is null || _hwnd == IntPtr.Zero)
            {
                return;
            }

            var monitor = MonitorFromWindow(_hwnd, MonitorDefaultToNearest);
            if (monitor == _swapChainMonitor && !force)
            {
                return;
            }

            var previous = _outputMode;
            var previousPaperWhite = _paperWhiteNits;
            _swapChainMonitor = monitor;
            _outputMode = ApplyColorSpace(_swapChain, monitor);
            Write($"output rechecked reason={reason} monitor=0x{monitor.ToInt64():X} out={previous}->{_outputMode} sdrLinear={_isSdrLinear} paperWhite={previousPaperWhite:0.0}->{_paperWhiteNits:0.0} peak={_displayPeakNits:0.0} headroom={GetDisplayHeadroomLog2():0.###}");
        }

        /// <summary>
        /// 画像の線形RGBから出力の線形RGBへの行列。HDR10はBT.2020、scRGBとSDRはBT.709の原色になる。
        /// プロファイルが無い画像はsRGB（BT.709の原色）として扱う。
        /// </summary>
        private float[] GetOutputMatrix(HdrSourceColorProfile? profile)
        {
            if (_outputMode == OutputMode.Hdr10)
            {
                return profile?.ToBt2020 ?? Rec709ToBt2020;
            }

            return profile?.ToRec709 ?? Identity3x3;
        }

        /// <summary>
        /// 表示の余裕。SDRの白に対して、モニターが何倍まで明るくできるかのlog2になる。
        /// </summary>
        private float GetDisplayHeadroomLog2()
        {
            if (_outputMode != OutputMode.Hdr10 && _outputMode != OutputMode.ScRgb)
            {
                return 0.0f;
            }

            return MathF.Max(MathF.Log2(_displayPeakNits / _paperWhiteNits), 0.0f);
        }

        /// <summary>
        /// ゲインマップをどれだけ掛けるか（0〜1）。表示の余裕とHDRCapacityMin / Maxから決める（Ultra HDRの仕様）。
        /// モニターが出せない明るさまでゲインを掛けると、明るい色がモニター側でチャンネルごとに頭打ちになり、白っぽくなる。
        /// </summary>
        private float GetGainMapWeight(UltraHdrImageProcessor.UltraHdrGpuPayload payload)
        {
            var headroom = GetDisplayHeadroomLog2();
            var min = (float)payload.HdrCapacityMin;
            var max = (float)payload.HdrCapacityMax;
            if (max <= min)
            {
                return headroom >= max ? 1.0f : 0.0f;
            }

            return Math.Clamp((headroom - min) / (max - min), 0.0f, 1.0f);
        }

        /// <summary>
        /// モニターの今の状態を読み、スワップチェーンの出力の色空間を決める。
        /// SDRの白の明るさ（_paperWhiteNits）とモニターの最大の明るさ（_displayPeakNits）も決める。
        /// </summary>
        /// <remarks>
        /// HDRかどうかは、DXGIの出力の色空間で決める。スワップチェーンから辿れる出力（GetContainingOutput）は、
        /// デバイスを作ったときのfactoryが覚えている情報で、WindowsでHDRを切り替えても古いままなので使わない。
        /// HDRとSDRのモニターが混ざっていても、子ウィンドウのいるモニターだけを見る。
        /// </remarks>
        private OutputMode ApplyColorSpace(IDXGISwapChain1 swapChain, IntPtr monitor)
        {
            _isOutputDirty = false;
            _isSdrLinear = false;

            var hasState = HdrDisplayEnvironment.TryGetMonitorDisplayState(monitor, out var state, out var stateDetail);
            var hasOutput = HdrDisplayEnvironment.TryGetOutputDescription(monitor, out var outputDescription);
            var outputIsHdr = hasOutput
                ? IsHdrOutputColorSpace(outputDescription.ColorSpace)
                : hasState ? state.IsHdrEnabled : HdrDisplayEnvironment.GetCurrentProfile().IsAdvancedColorEnabled;

            // HDRの出力では、SDRの白をWindowsの「SDRコンテンツの明るさ」に合わせる。SDRの出力では、1.0がモニターの白になる。
            _paperWhiteNits = outputIsHdr ? (hasState ? state.SdrWhiteNits : 203.0f) : 80.0f;
            _displayPeakNits = hasOutput && outputDescription.MaxLuminance > 0.0f ? outputDescription.MaxLuminance : (outputIsHdr ? 1000.0f : 80.0f);

            // 表示経路の情報とDXGIの情報が食い違うときは、切り替えの途中でDXGIが遅れている可能性がある。
            // 記録する状態を空にしておき、見張り（CheckDisplayState）で何回か決め直す。
            var isMismatch = hasState && hasOutput && state.IsHdrEnabled != outputIsHdr;
            if (isMismatch && _outputMismatchCount < MaxOutputMismatchRetries)
            {
                _outputMismatchCount++;
                _outputSignature = null;
            }
            else
            {
                _outputMismatchCount = 0;
                _outputSignature = hasState ? state.Signature : null;
            }

            var stateText = hasState ? state.ToString() : $"unavailable({stateDetail})";
            var outputText = hasOutput
                ? $"colorspace={outputDescription.ColorSpace} bits={outputDescription.BitsPerColor} maxNits={outputDescription.MaxLuminance:0.0} minNits={outputDescription.MinLuminance:0.0000} maxFullFrameNits={outputDescription.MaxFullFrameLuminance:0.0}"
                : "colorspace=unavailable";
            Write($"output {outputText} state=({stateText}) hdr={outputIsHdr} mismatch={isMismatch}");

            try
            {
                using var swapChain3 = swapChain.QueryInterfaceOrNull<IDXGISwapChain3>();
                if (swapChain3 is null)
                {
                    return OutputMode.None;
                }

                var format = swapChain.Description1.Format;
                using var swapChain4 = swapChain.QueryInterfaceOrNull<IDXGISwapChain4>();

                if (outputIsHdr && format == Format.R10G10B10A2_UNorm)
                {
                    var hdr10 = ColorSpaceType.RgbFullG2084NoneP2020;
                    if ((swapChain3.CheckColorSpaceSupport(hdr10) & SwapChainColorSpaceSupportFlags.Present) != 0)
                    {
                        swapChain3.SetColorSpace1(hdr10);
                        if (swapChain4 is not null)
                        {
                            if (IsHdr10MetadataSkipped)
                            {
                                ClearHdrMetadata(swapChain4);
                            }
                            else
                            {
                                // メタデータの明るさは、今までと同じ決め方（10ビット以上なら1000nits）のままにする。
                                // モニターが受け取ったメタデータで明るさの合わせ方を変えることがあり、見え方を変えないため。
                                var metadataPeak = (hasState ? state.BitsPerColorChannel : 10) >= 10 ? 1000.0f : 600.0f;
                                var metadata = CreateHdr10Metadata(metadataPeak);
                                swapChain4.SetHDRMetaData(HdrMetadataType.Hdr10, in metadata);
                            }
                        }

                        return OutputMode.Hdr10;
                    }
                }

                // 浮動小数点のバッファは、HDRでもSDRでもscRGB（線形、1.0がSDRの白）で出す。
                // SDRのモニターでは、DWMが0〜1の範囲に収めて出す。
                if (format == Format.R16G16B16A16_Float)
                {
                    var scrgb = ColorSpaceType.RgbFullG10NoneP709;
                    if ((swapChain3.CheckColorSpaceSupport(scrgb) & SwapChainColorSpaceSupportFlags.Present) != 0)
                    {
                        swapChain3.SetColorSpace1(scrgb);
                        ClearHdrMetadata(swapChain4);
                        if (outputIsHdr)
                        {
                            return OutputMode.ScRgb;
                        }

                        _isSdrLinear = true;
                        return OutputMode.Sdr;
                    }

                    Write("colorspace scRGB not supported");
                    _isSdrLinear = true;
                    return OutputMode.Sdr;
                }

                var sdr = ColorSpaceType.RgbFullG22NoneP709;
                if ((swapChain3.CheckColorSpaceSupport(sdr) & SwapChainColorSpaceSupportFlags.Present) != 0)
                {
                    swapChain3.SetColorSpace1(sdr);
                    ClearHdrMetadata(swapChain4);
                }
                else
                {
                    Write($"colorspace sRGB not supported format={format}");
                }
            }
            catch (Exception ex)
            {
                Write($"colorspace failed {ex.Message}");
            }

            return OutputMode.Sdr;
        }

        // 調査用。スワップチェーンに HDR10 のメタデータを設定しない。
        // メタデータを受け取ったモニターが明るさを調整し直していないかを確かめるのに使う。
        private static readonly bool IsHdr10MetadataSkipped = HdrSwitch.IsEnabled("NEEVIEW_HDR_SKIP_HDR10_METADATA", "NeeView.HdrSkipHdr10Metadata");

        private static bool IsHdrOutputColorSpace(ColorSpaceType colorSpace)
        {
            if (colorSpace == ColorSpaceType.RgbFullG10NoneP709)
            {
                return true;
            }

            var text = colorSpace.ToString();
            return text.Contains("G2084", StringComparison.OrdinalIgnoreCase)
                || text.Contains("G10", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// スワップチェーンの HDR のメタデータを外す。
        /// 外すときは大きさ 0 と null を渡す。HdrMetadataHdr10 の大きさを渡すと E_INVALIDARG で失敗する。
        /// 失敗しても色空間の設定には影響しないので、ここで止める。
        /// </summary>
        private static void ClearHdrMetadata(IDXGISwapChain4? swapChain4)
        {
            if (swapChain4 is null)
            {
                return;
            }

            try
            {
                swapChain4.SetHDRMetaData(HdrMetadataType.None, 0, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                Write($"clearing HDR metadata failed {ex.Message}");
            }
        }

        private static HdrMetadataHdr10 CreateHdr10Metadata(float peakNits)
        {
            var metadata = new HdrMetadataHdr10();

            // BT.2020 の原色と D65 の白色点。CIE 1931 の x,y を 50000 倍した値。
            metadata.RedPrimary[0] = 35400;
            metadata.RedPrimary[1] = 14600;
            metadata.GreenPrimary[0] = 8500;
            metadata.GreenPrimary[1] = 39850;
            metadata.BluePrimary[0] = 6550;
            metadata.BluePrimary[1] = 2300;
            metadata.WhitePoint[0] = 15635;
            metadata.WhitePoint[1] = 16450;

            metadata.MaxMasteringLuminance = (uint)Math.Clamp((int)Math.Round(peakNits), 400, 4000);
            metadata.MinMasteringLuminance = 50; // 0.005nits（単位は 0.0001nits）
            metadata.MaxContentLightLevel = (ushort)Math.Clamp((int)Math.Round(peakNits), 400, ushort.MaxValue);
            metadata.MaxFrameAverageLightLevel = (ushort)Math.Clamp((int)Math.Round(peakNits * 0.5f), 200, ushort.MaxValue);

            return metadata;
        }

        #endregion

        #region シェーダー

        private void CreatePipeline()
        {
            if (_device is null)
            {
                return;
            }

            try
            {
                var (vsByteCode, psByteCode) = GetShaderByteCode();
                _vertexShader = _device.CreateVertexShader(vsByteCode, null);
                _pixelShader = _device.CreatePixelShader(psByteCode, null);
                _linearSampler = _device.CreateSamplerState(SamplerDescription.LinearClamp);
                _pointSampler = _device.CreateSamplerState(SamplerDescription.PointClamp);
                _linearWrapSampler = _device.CreateSamplerState(SamplerDescription.LinearWrap);
                _pointWrapSampler = _device.CreateSamplerState(SamplerDescription.PointWrap);
                _rasterizerState = _device.CreateRasterizerState(new RasterizerDescription(CullMode.None, FillMode.Solid) { ScissorEnable = true });
                _constantBuffer = _device.CreateBuffer(new BufferDescription(
                    (uint)Marshal.SizeOf<ItemConstants>(),
                    BindFlags.ConstantBuffer,
                    ResourceUsage.Default,
                    CpuAccessFlags.None,
                    ResourceOptionFlags.None,
                    0));
            }
            catch (Exception ex)
            {
                Write($"pipeline failed {ex.Message}");
                _vertexShader?.Dispose();
                _vertexShader = null;
                _pixelShader?.Dispose();
                _pixelShader = null;
            }
        }

        private static readonly System.Threading.Lock _shaderByteCodeLock = new();
        private static Task<(byte[] Vertex, byte[] Pixel)>? _shaderByteCodeTask;

        /// <summary>
        /// シェーダーのコンパイルを別のスレッドで始める。
        /// </summary>
        /// <remarks>
        /// コンパイルに 70ms ほどかかり、子ウィンドウを作るとき (起動中のメインウィンドウの表示) に UI スレッドを止めていた。
        /// GPU のデバイスは要らないので、起動の早いうちに始めておく。2 回目以降の呼び出しでは何もしない。
        /// </remarks>
        public static void PrecompileShaders()
        {
            lock (_shaderByteCodeLock)
            {
                _shaderByteCodeTask ??= Task.Run(CompileShaders);
            }
        }

        /// <summary>
        /// コンパイル済みのシェーダーを受け取る。コンパイルが終わっていなければ、終わるまで待つ。
        /// コンパイルに失敗していたときは、その例外を投げる
        /// </summary>
        private static (byte[] Vertex, byte[] Pixel) GetShaderByteCode()
        {
            PrecompileShaders();
            var task = _shaderByteCodeTask!;
            if (!task.IsCompleted)
            {
                using var span = StartupLog.Span("HdrViewPresenter.GetShaderByteCode: wait");
                return task.GetAwaiter().GetResult();
            }
            return task.GetAwaiter().GetResult();
        }

        private static (byte[] Vertex, byte[] Pixel) CompileShaders()
        {
            using var span = StartupLog.Span("HdrViewPresenter.CompileShaders (background)");
            var vsByteCode = Compiler.Compile(VertexShaderSource, "main", "HdrViewPresenter_VS", "vs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();
            var psByteCode = Compiler.Compile(PixelShaderSource, "main", "HdrViewPresenter_PS", "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();
            return (vsByteCode, psByteCode);
        }

        private const string VertexShaderSource = @"
struct PS_INPUT
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;
};

PS_INPUT main(uint vertexId : SV_VertexID)
{
    float2 pos;
    if (vertexId == 0)
    {
        pos = float2(-1.0, -1.0);
    }
    else if (vertexId == 1)
    {
        pos = float2(-1.0, 3.0);
    }
    else
    {
        pos = float2(3.0, -1.0);
    }

    PS_INPUT output;
    output.pos = float4(pos, 0.0, 1.0);
    output.uv = float2((pos.x + 1.0) * 0.5, 1.0 - (pos.y + 1.0) * 0.5);
    return output;
}";

        // シェーダーのソースには ASCII 以外の文字を入れない。
        // 日本語のコメントがあるとコンパイラに渡る長さがずれ、ソースの末尾が切れてコンパイルに失敗する。
        // outputParams.x: 0 None, 1 Sdr, 2 ScRgb, 3 Hdr10 (OutputMode)
        // outputParams.z: SDRの出力を浮動小数点のバッファ（scRGB、線形）に書くとき1 (_isSdrLinear)
        // outputParams.w: 0 linear float, 1 encoded 8/16bit, 2 Ultra HDR (encoded 8bit + gain map) (HdrViewTexture.Kind)
        // flags.w: 背景だけを描くとき1
        // areaParams.x、pageParams.x: 0 None, 1 Solid, 2 Checker, 3 Image, 4 ImageTile (HdrViewBackgroundKind)
        private const string PixelShaderSource = @"
Texture2D baseTexture : register(t0);
Texture2D gainTexture : register(t1);
Texture2D trcTexture : register(t2);
Texture2D backTexture : register(t3);
SamplerState linearSampler : register(s0);
SamplerState pointSampler : register(s1);
SamplerState linearWrapSampler : register(s2);
SamplerState pointWrapSampler : register(s3);
cbuffer ItemConstants : register(b0)
{
    float4 uvRect;
    float4 mapOrigin;
    float4 mapAxisY;
    float4 outputParams;
    float4 gainMin;
    float4 gainMax;
    float4 gainGamma;
    float4 gainOffsetSdr;
    float4 gainOffsetHdr;
    float4 flags;
    float4 toOutput0;
    float4 toOutput1;
    float4 toOutput2;
    float4 areaBack;
    float4 areaParams;
    float4 areaColor0;
    float4 areaColor1;
    float4 areaRect;
    float4 pageParams;
    float4 pageColor0;
    float4 pageColor1;
    float4 pageMapOrigin;
    float4 pageMapAxisY;
};

static const float TrcLutSize = 4096.0;

float3 SrgbToLinear(float3 c)
{
    float3 low = c / 12.92;
    float3 high = pow((c + 0.055) / 1.055, 2.4);
    return lerp(low, high, step(0.04045, c));
}

float3 LinearToSrgb(float3 c)
{
    float3 low = c * 12.92;
    float3 high = 1.055 * pow(c, 1.0 / 2.4) - 0.055;
    return lerp(low, high, step(0.0031308, c));
}

// Tone curve of the embedded ICC profile (one table per channel in r, g, b).
float3 ProfileToLinear(float3 c)
{
    float3 x = saturate(c) * ((TrcLutSize - 1.0) / TrcLutSize) + (0.5 / TrcLutSize);
    return float3(
        trcTexture.SampleLevel(linearSampler, float2(x.r, 0.5), 0).r,
        trcTexture.SampleLevel(linearSampler, float2(x.g, 0.5), 0).g,
        trcTexture.SampleLevel(linearSampler, float2(x.b, 0.5), 0).b);
}

float3 Rec709ToRec2020(float3 c)
{
    return float3(
        dot(c, float3(0.6274, 0.3293, 0.0433)),
        dot(c, float3(0.0691, 0.9195, 0.0114)),
        dot(c, float3(0.0164, 0.0880, 0.8956)));
}

float3 LinearNitsToPq(float3 nits)
{
    const float m1 = 2610.0 / 16384.0;
    const float m2 = 2523.0 / 32.0;
    const float c1 = 3424.0 / 4096.0;
    const float c2 = 2413.0 / 128.0;
    const float c3 = 2392.0 / 128.0;

    float3 x = saturate(nits / 10000.0);
    float3 xm1 = pow(x, m1);
    float3 num = c1 + c2 * xm1;
    float3 den = 1.0 + c3 * xm1;
    return pow(num / den, m2);
}

// Alpha blending in encoded sRGB values (the same as WPF).
float3 BlendSrgb(float3 under, float4 over)
{
    return lerp(under, over.rgb, saturate(over.a));
}

// Checker pattern. The cell at the origin and every other cell from it use color1 (the color drawn on top).
float4 Checker(float2 p, float2 cell, float4 color0, float4 color1)
{
    int2 index = (int2)floor(p / cell);
    return ((index.x + index.y) & 1) == 0 ? color1 : color0;
}

// Background of the view area at a pixel (device pixels from the top-left of the window), in encoded sRGB.
float3 AreaBackground(float2 position)
{
    float3 color = areaBack.rgb;
    float kind = areaParams.x;
    if (kind < 0.5)
    {
        return color;
    }

    if (kind < 1.5)
    {
        return BlendSrgb(color, areaColor0);
    }

    float2 p = position - areaRect.xy;
    if (kind < 2.5)
    {
        return BlendSrgb(color, Checker(p, areaRect.zw, areaColor0, areaColor1));
    }

    float2 t = p / areaRect.zw;
    float4 sampled = float4(0.0, 0.0, 0.0, 0.0);
    if (kind > 3.5)
    {
        if (areaParams.y > 0.5)
        {
            sampled = backTexture.SampleLevel(pointWrapSampler, t, 0);
        }
        else
        {
            sampled = backTexture.SampleLevel(linearWrapSampler, t, 0);
        }
    }
    else
    {
        if (t.x < 0.0 || t.x > 1.0 || t.y < 0.0 || t.y > 1.0)
        {
            return color;
        }

        sampled = backTexture.SampleLevel(linearSampler, t, 0);
    }

    if (areaParams.z > 0.5)
    {
        sampled.rgb = LinearToSrgb(saturate(sampled.rgb));
    }

    return BlendSrgb(color, sampled);
}

// Color under a transparent image: the page background (if any) over the view area background, in encoded sRGB.
float3 UnderImage(float2 position, float2 uv)
{
    float3 color = AreaBackground(position);
    if (pageParams.x < 0.5)
    {
        return color;
    }

    float2 p = pageMapOrigin.xy + uv.x * pageMapOrigin.zw + uv.y * pageMapAxisY.xy;
    if (p.x < 0.0 || p.x > 1.0 || p.y < 0.0 || p.y > 1.0)
    {
        return color;
    }

    float4 page = pageColor0;
    if (pageParams.x > 1.5)
    {
        page = Checker(p, pageParams.yz, pageColor0, pageColor1);
    }

    return BlendSrgb(color, page);
}

// Encoded sRGB to linear RGB in the output primaries (BT.2020 for HDR10, BT.709 for the others).
float3 SrgbToOutputLinear(float3 c)
{
    float3 linearColor = SrgbToLinear(c);
    if (outputParams.x > 2.5)
    {
        linearColor = Rec709ToRec2020(linearColor);
    }

    return linearColor;
}

float4 EncodeOutput(float3 outputLinear)
{
    float mode = outputParams.x;
    float paperWhiteNits = max(outputParams.y, 80.0);
    if (mode > 2.5)
    {
        return float4(LinearNitsToPq(max(outputLinear, 0.0) * paperWhiteNits), 1.0);
    }

    if (mode > 1.5)
    {
        // scRGB: 1.0 is 80 nits.
        return float4(outputLinear * (paperWhiteNits / 80.0), 1.0);
    }

    // SDR output: clip to SDR white (the same as WPF does).
    // outputParams.z: 1 when the buffer is float (scRGB, linear), 0 when it is sRGB encoded.
    // Encode with the inverse of SrgbToLinear, so SDR images come out unchanged.
    outputLinear = saturate(outputLinear);
    if (outputParams.z > 0.5)
    {
        return float4(outputLinear, 1.0);
    }

    return float4(LinearToSrgb(outputLinear), 1.0);
}

float4 main(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    // flags.w: draw only the background of the view area over the whole window.
    if (flags.w > 0.5)
    {
        return EncodeOutput(SrgbToOutputLinear(AreaBackground(position.xy)));
    }

    // uv: position in the window. Map it to the image; outside the image keep the background.
    float2 st = mapOrigin.xy + uv.x * mapOrigin.zw + uv.y * mapAxisY.xy;
    if (st.x < 0.0 || st.x > 1.0 || st.y < 0.0 || st.y > 1.0)
    {
        discard;
    }

    float2 sampleUv = lerp(uvRect.xy, uvRect.zw, st);
    float4 sampled;
    if (flags.x > 0.5)
    {
        sampled = baseTexture.Sample(pointSampler, sampleUv);
    }
    else
    {
        sampled = baseTexture.Sample(linearSampler, sampleUv);
    }

    float kind = outputParams.w;
    bool hasAlpha = flags.y > 0.5;
    bool useProfile = flags.z > 0.5;

    // Color under the transparent parts of the image, in encoded sRGB.
    float3 underSrgb = float3(0.0, 0.0, 0.0);
    if (hasAlpha)
    {
        underSrgb = UnderImage(position.xy, uv);
    }

    // Linear RGB in the primaries of the source image.
    // Without a profile the source is sRGB; then alpha is blended in the encoded values (same as WPF).
    float3 sourceLinear;
    if (kind < 0.5)
    {
        sourceLinear = max(sampled.rgb, 0.0);
    }
    else
    {
        float3 encoded = saturate(sampled.rgb);
        if (hasAlpha && !useProfile)
        {
            encoded = lerp(underSrgb, encoded, saturate(sampled.a));
        }

        sourceLinear = useProfile ? ProfileToLinear(encoded) : SrgbToLinear(encoded);

        if (kind > 1.5)
        {
            // Ultra HDR gain map, applied in the color space of the base image (per channel when the gain map has 3 channels).
            // gainMin.w: gain map channel count. gainMax.w: weight from the display headroom (0..1).
            float4 gainSample = gainTexture.Sample(linearSampler, sampleUv);
            float3 gainValue = gainMin.w > 1.5 ? gainSample.rgb : gainSample.rrr;
            float3 recovery = pow(saturate(gainValue), 1.0 / max(gainGamma.rgb, 0.0001));
            float3 logBoost = lerp(gainMin.rgb, gainMax.rgb, recovery);
            float3 scale = exp2(logBoost * gainMax.w);
            sourceLinear = max((sourceLinear + gainOffsetSdr.rgb) * scale - gainOffsetHdr.rgb, 0.0);
            sourceLinear = min(sourceLinear, 125.0);
        }
    }

    // Convert to the output primaries (BT.2020 for HDR10, BT.709 for scRGB and SDR).
    // scRGB keeps colors outside BT.709 as negative values, so the gamut is not clipped.
    float3 outputLinear = float3(
        dot(toOutput0.xyz, sourceLinear),
        dot(toOutput1.xyz, sourceLinear),
        dot(toOutput2.xyz, sourceLinear));

    if (hasAlpha && (useProfile || kind < 0.5))
    {
        outputLinear = lerp(SrgbToOutputLinear(underSrgb), outputLinear, saturate(sampled.a));
    }

    return EncodeOutput(outputLinear);
}";

        #endregion

        private static void Write(string message)
        {
            HdrPerfLog.WriteTagged("HDRVIEW", message);
        }
    }

    /// <summary>
    /// 子ウィンドウで描く画像のテクスチャ。
    /// </summary>
    internal sealed class HdrViewTexture : IDisposable
    {
        public HdrViewTexture(ID3D11Texture2D baseTexture, ID3D11ShaderResourceView baseView, ID3D11Texture2D? gainTexture, ID3D11ShaderResourceView? gainView, int kind, UltraHdrImageProcessor.UltraHdrGpuPayload? payload, int width, int height, long bytes)
        {
            BaseTexture = baseTexture;
            BaseView = baseView;
            GainTexture = gainTexture;
            GainView = gainView;
            Kind = kind;
            Payload = payload;
            Width = width;
            Height = height;
            Bytes = bytes;
        }

        public ID3D11Texture2D BaseTexture { get; }
        public ID3D11ShaderResourceView BaseView { get; }
        public ID3D11Texture2D? GainTexture { get; }
        public ID3D11ShaderResourceView? GainView { get; }

        /// <summary>
        /// 0: 浮動小数点（線形）、1: sRGB の 8 ビット、2: Ultra HDR（sRGB の 8 ビットとゲインマップ）
        /// </summary>
        public int Kind { get; }

        public UltraHdrImageProcessor.UltraHdrGpuPayload? Payload { get; }

        /// <summary>
        /// ゲインマップのチャンネル数。1ならR8、3ならBGRAのテクスチャになる。ゲインマップが無ければ0。
        /// </summary>
        public int GainChannels { get; init; }

        /// <summary>
        /// 画像のプロファイル。nullならsRGBとして扱う。
        /// </summary>
        public HdrSourceColorProfile? ColorProfile { get; init; }

        /// <summary>
        /// プロファイルのトーンカーブの表（HdrSourceColorProfile.TrcLutSize x 1）。ColorProfileがnullなら無い。
        /// </summary>
        public ID3D11Texture2D? LutTexture { get; init; }
        public ID3D11ShaderResourceView? LutView { get; init; }

        public int Width { get; }
        public int Height { get; }
        public long Bytes { get; }
        public long LastUsed { get; set; }

        public void Dispose()
        {
            BaseView.Dispose();
            BaseTexture.Dispose();
            GainView?.Dispose();
            GainTexture?.Dispose();
            LutView?.Dispose();
            LutTexture?.Dispose();
        }
    }

    /// <summary>
    /// 子ウィンドウで描く画像のテクスチャを、画像（BitmapSource）ごとに持っておく。
    /// テクスチャは作業用のスレッド 1 本で作る。画像のデコードが終わった時点で先に作り始め（先読み）、
    /// ページが表示されるときには用意できているようにする。UI スレッドではテクスチャを作らない。
    /// 前のページに戻ったときに作り直さずに済むよう、いくつか残しておく。
    /// 画像は弱い参照で持ち、使われなくなった画像のテクスチャは捨てる。
    /// </summary>
    /// <remarks>
    /// 上限を超えたときは、表示中のページから遠いページのテクスチャから捨てる。
    /// 先読みは表示中のページに近い順に届くので、作った順（古い順）に捨てると、次に表示するページから捨ててしまう。
    /// 先読みのページ数（PreLoadSize）が上限より多いと、先読みしたテクスチャが表示の前にすべて捨てられ、ページ送りのたびに作り直していた。
    /// 上限に達しているときに、残っているどのテクスチャよりも遠いページの先読みが届いたら、作らずに後回しにする（IsDeferred）。
    /// 表示中のページが変わったら、後回しにしたものを近い順に作り直す。
    /// </remarks>
    internal sealed class HdrViewTextureCache
    {
        // 残しておく数と大きさの上限
        private const int MaxEntries = 10;
        private const long MaxBytes = 768L * 1024 * 1024;

        private sealed class Entry
        {
            public Entry(BitmapSource bitmap, string? payloadKey, string label, string source)
            {
                Bitmap = new WeakReference<BitmapSource>(bitmap);
                PayloadKey = payloadKey;
                Label = label;
                Source = source;
            }

            public WeakReference<BitmapSource> Bitmap { get; }
            public string? PayloadKey { get; }
            public string Label { get; set; }
            public string Source { get; set; }
            public HdrViewTexture? Texture { get; set; }
            public bool IsQueued { get; set; }
            public bool IsUploading { get; set; }
            public bool IsFailed { get; set; }
            public long LastUsed { get; set; }
            public long RequestedAt { get; set; }

            /// <summary>
            /// 画像のページ。分からなければ null。ページの番号は並べ替えで変わるので、使うときに読む。
            /// </summary>
            public WeakReference<PageContent>? Page { get; set; }

            public int PageIndex => Page is not null && Page.TryGetTarget(out var page) ? page.Index : -1;

            /// <summary>
            /// 表示に必要なものとして頼まれた。先読みより先に作り、上限を理由に後回しにしない。
            /// </summary>
            public bool IsDemand { get; set; }

            /// <summary>
            /// 先読みを、上限に達していたので作らずに後回しにした。
            /// </summary>
            public bool IsDeferred { get; set; }
        }

        private readonly object _lock = new();
        private readonly List<Entry> _entries = new();
        private readonly LinkedList<Entry> _queue = new();
        private readonly HashSet<HdrViewTexture> _pinned = new();
        private readonly HashSet<Entry> _reserved = new();
        private ID3D11Device? _device;
        private bool _isWorkerRunning;
        private int _version;
        private long _clock;

        // 表示中のページの番号の範囲。分からなければ -1。
        private int _currentFirst = -1;
        private int _currentLast = -1;

        // 表示中のページのブック。ほかのブックのページは、最も遠いものとして扱う。
        // 閉じたブックを残さないよう、弱い参照で持つ。
        private WeakReference<BookMemoryService>? _currentBook;

        // デバイスが使えなくなったことに作業用のスレッドが気づいたとき true。SetDeviceで新しいデバイスを渡すまで、テクスチャを作らない。
        private bool _isDeviceLost;

        /// <summary>
        /// テクスチャができたときに、作業用のスレッドから呼ばれる。
        /// </summary>
        public event Action? Uploaded;

        /// <summary>
        /// テクスチャを作っている途中で、デバイスが使えなくなっていることに気づいたときに、作業用のスレッドから呼ばれる。
        /// </summary>
        public event Action? DeviceLost;

        /// <summary>
        /// テクスチャを作るデバイス。null のあいだは作らない。
        /// </summary>
        public void SetDevice(ID3D11Device? device)
        {
            lock (_lock)
            {
                if (!ReferenceEquals(_device, device))
                {
                    // 前のデバイスで作っている途中のテクスチャは、できても使わない。
                    _version++;
                }

                _device = device;
                _isDeviceLost = false;
            }
        }

        /// <summary>
        /// テクスチャを作るよう頼む。すでにある、または作っている途中なら何もしない。
        /// 表示に必要なもの（demand）は、先読みより先に作る。
        /// </summary>
        public void Request(BitmapSource bitmap, string? payloadKey, string label, bool demand, PageContent? page = null)
        {
            if (!bitmap.IsFrozen)
            {
                // 凍結されていない画像は、ほかのスレッドから読めない。
                HdrPerfLog.WriteTagged("HDRTEX", $"skip not-frozen label={label}");
                return;
            }

            lock (_lock)
            {
                if (_device is null)
                {
                    return;
                }

                var entry = Find(bitmap);
                if (entry is null)
                {
                    entry = new Entry(bitmap, payloadKey, label, demand ? "demand" : "prefetch") { RequestedAt = HdrPerfLog.Now };
                    _entries.Add(entry);
                }

                if (page is not null)
                {
                    entry.Page = new WeakReference<PageContent>(page);
                }

                if (demand)
                {
                    entry.IsDemand = true;
                    entry.IsDeferred = false;
                }
                else if (entry.IsDeferred)
                {
                    // 後回しにしたものは、表示中のページが変わったときに作り直す。
                    return;
                }

                if (entry.Texture is not null || entry.IsUploading || entry.IsFailed)
                {
                    if (demand)
                    {
                        entry.Label = label;
                    }
                    return;
                }

                if (entry.IsQueued)
                {
                    if (demand)
                    {
                        entry.Label = label;
                        _queue.Remove(entry);
                        _queue.AddFirst(entry);
                    }
                    return;
                }

                Enqueue(entry, demand);
            }
        }

        private void Enqueue(Entry entry, bool first)
        {
            entry.IsQueued = true;
            if (first)
            {
                _queue.AddFirst(entry);
            }
            else
            {
                _queue.AddLast(entry);
            }

            if (!_isWorkerRunning)
            {
                _isWorkerRunning = true;
                System.Threading.Tasks.Task.Run(RunWorker);
            }
        }

        /// <summary>
        /// 表示中のページを伝える。UI スレッドで呼ぶ。
        /// 変わったときは、後回しにしていた先読みを作り直すよう頼む（近いものから作るかどうかは作業用のスレッドで決める）。
        /// </summary>
        public void SetCurrentPages(IEnumerable<PageContent> pages)
        {
            var first = -1;
            var last = -1;
            BookMemoryService? book = null;
            foreach (var page in pages)
            {
                var index = page.Index;
                first = first < 0 ? index : Math.Min(first, index);
                last = Math.Max(last, index);
                book = page.BookMemoryService;
            }

            lock (_lock)
            {
                if (first == _currentFirst && last == _currentLast && ReferenceEquals(book, GetCurrentBook()))
                {
                    return;
                }

                _currentFirst = first;
                _currentLast = last;
                _currentBook = book is null ? null : new WeakReference<BookMemoryService>(book);

                // 今の上限の中に入れるものだけを、近い順に作り直す。
                var deferred = _entries
                    .Where(e => e.IsDeferred && !e.IsQueued && e.Bitmap.TryGetTarget(out _))
                    .OrderBy(GetDistance)
                    .Take(MaxEntries)
                    .ToList();
                foreach (var entry in deferred)
                {
                    if (!ShouldUploadPrefetch(entry))
                    {
                        break;
                    }

                    entry.IsDeferred = false;
                    Enqueue(entry, false);
                }
            }
        }

        private BookMemoryService? GetCurrentBook()
        {
            return _currentBook is not null && _currentBook.TryGetTarget(out var book) ? book : null;
        }

        /// <summary>
        /// 表示中のページからの距離。分からないものは最も遠いものとして扱う。
        /// </summary>
        private int GetDistance(Entry entry)
        {
            if (_currentFirst < 0 || entry.Page is null || !entry.Page.TryGetTarget(out var page) || !ReferenceEquals(page.BookMemoryService, GetCurrentBook()))
            {
                return int.MaxValue;
            }

            var index = page.Index;
            if (index < _currentFirst)
            {
                return _currentFirst - index;
            }

            if (index > _currentLast)
            {
                return index - _currentLast;
            }

            return 0;
        }

        /// <summary>
        /// 上限を超えたときに捨てる候補。表示中のページから最も遠いもの、同じ距離なら使った時期の古いもの。
        /// </summary>
        private Entry? FindEvictionCandidate()
        {
            Entry? candidate = null;
            var candidateDistance = -1;
            foreach (var entry in _entries)
            {
                if (entry.Texture is null || _pinned.Contains(entry.Texture) || _reserved.Contains(entry))
                {
                    continue;
                }

                var distance = GetDistance(entry);
                if (candidate is null || distance > candidateDistance || (distance == candidateDistance && entry.LastUsed < candidate.LastUsed))
                {
                    candidate = entry;
                    candidateDistance = distance;
                }
            }

            return candidate;
        }

        /// <summary>
        /// 先読みを今作るか。上限に達していて、残っているどのテクスチャよりも遠いページなら作らない。lock の中で呼ぶ。
        /// </summary>
        private bool ShouldUploadPrefetch(Entry entry)
        {
            var count = 0;
            long bytes = 0;
            foreach (var e in _entries)
            {
                if (e.Texture is not null)
                {
                    count++;
                    bytes += e.Texture.Bytes;
                }
                else if (e.IsUploading)
                {
                    count++;
                }
            }

            if (count < MaxEntries && bytes < MaxBytes)
            {
                return true;
            }

            var candidate = FindEvictionCandidate();
            return candidate is not null && GetDistance(entry) < GetDistance(candidate);
        }

        /// <summary>
        /// 描くためのテクスチャを返す。まだ無ければ作るよう頼み、null を返す。
        /// </summary>
        /// <param name="failed">作れなかったとき true</param>
        public HdrViewTexture? TryGet(BitmapSource bitmap, string? payloadKey, string label, out bool failed)
        {
            lock (_lock)
            {
                var entry = Find(bitmap);
                if (entry?.Texture is HdrViewTexture texture)
                {
                    entry.LastUsed = ++_clock;
                    failed = false;
                    return texture;
                }

                if (entry?.IsFailed == true || !bitmap.IsFrozen)
                {
                    failed = true;
                    return null;
                }
            }

            failed = false;
            Request(bitmap, payloadKey, label, demand: true);
            return null;
        }

        /// <summary>
        /// 表示中の絵が使っているテクスチャを、捨てないようにする。UI スレッドで呼ぶ。
        /// 次の絵のために取っておいたもの（Reserve）は、ここで取り消す。
        /// </summary>
        public void Pin(IEnumerable<HdrViewTexture> textures)
        {
            lock (_lock)
            {
                _pinned.Clear();
                _reserved.Clear();
                foreach (var texture in textures)
                {
                    _pinned.Add(texture);
                }
            }
        }

        /// <summary>
        /// 次の絵に使う画像のテクスチャを、すべてそろうまで捨てないようにする。まだ作っている途中のものも、できた時点で守られる。UI スレッドで呼ぶ。
        /// </summary>
        /// <remarks>
        /// 表示中の絵の分（Pin）は捨てられないので、上限を超えると次の絵の分から捨てられる。
        /// 守らないと、作っては捨てるのをくり返して、いつまでもそろわないことがある（パノラマで多くのページが見えているときなど）。
        /// そのあいだは上限を超えてもよい。超えるのは、表示中の絵と次の絵の 2 組分まで。
        /// </remarks>
        public void Reserve(IEnumerable<BitmapSource> bitmaps)
        {
            lock (_lock)
            {
                _reserved.Clear();
                foreach (var bitmap in bitmaps)
                {
                    if (Find(bitmap) is Entry entry)
                    {
                        _reserved.Add(entry);
                    }
                }
            }
        }

        /// <summary>
        /// 使われなくなった画像のテクスチャと、上限を超えた分を、表示中のページから遠いものから捨てる。UI スレッドで呼ぶ。
        /// 描画の途中で捨てないよう、描画と同じ UI スレッドだけで捨てる。
        /// </summary>
        /// <returns>捨てたテクスチャがあれば true</returns>
        public bool Trim()
        {
            var evicted = false;
            lock (_lock)
            {
                for (var i = _entries.Count - 1; i >= 0; i--)
                {
                    var entry = _entries[i];
                    if (!entry.Bitmap.TryGetTarget(out _) && !entry.IsUploading && (entry.Texture is null || !_pinned.Contains(entry.Texture)))
                    {
                        evicted |= RemoveAt(i, "dead");
                    }
                }

                while (true)
                {
                    var count = _entries.Count(e => e.Texture is not null);
                    var bytes = _entries.Sum(e => e.Texture?.Bytes ?? 0);
                    if (count <= MaxEntries && bytes <= MaxBytes)
                    {
                        break;
                    }

                    var candidate = FindEvictionCandidate();
                    if (candidate is null)
                    {
                        break;
                    }

                    // 画像が残っているあいだは、近くに戻ってきたときに作り直せるよう、後回しにしたものとして残す。
                    evicted |= DisposeTexture(candidate, "far");
                    candidate.IsDeferred = true;
                    candidate.IsDemand = false;
                }
            }

            return evicted;
        }

        private long _lastMemoryLogUsage;
        private int _lastMemoryLogCount;

        /// <summary>
        /// テクスチャの合計と、このプロセスが GPU で使っている量（DXGI の QueryVideoMemoryInfo）をログに出す。数か量が変わったときだけ出す。
        /// </summary>
        public void WriteMemory(string reason)
        {
            ID3D11Device? device;
            int count;
            long bytes;
            lock (_lock)
            {
                device = _device;
                count = _entries.Count(e => e.Texture is not null);
                bytes = _entries.Sum(e => e.Texture?.Bytes ?? 0);
            }

            if (device is null)
            {
                return;
            }

            try
            {
                using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgiDevice.GetAdapter();
                using var adapter3 = adapter.QueryInterface<IDXGIAdapter3>();
                var local = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
                var nonLocal = adapter3.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal);
                var usage = (long)local.CurrentUsage;
                if (count == _lastMemoryLogCount && Math.Abs(usage - _lastMemoryLogUsage) < 8L * 1024 * 1024)
                {
                    return;
                }

                _lastMemoryLogCount = count;
                _lastMemoryLogUsage = usage;
                const long MB = 1024 * 1024;
                HdrPerfLog.WriteTagged("HDRMEM", $"{reason} textures={count} texBytes={bytes / MB}MB local={usage / MB}MB nonLocal={(long)nonLocal.CurrentUsage / MB}MB budget={(long)local.Budget / MB}MB gcHeap={GC.GetTotalMemory(false) / MB}MB");
            }
            catch (Exception ex)
            {
                HdrPerfLog.WriteTagged("HDRMEM", $"query failed {ex.GetType().Name}: {ex.Message}");
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _version++;
                foreach (var entry in _entries)
                {
                    entry.Texture?.Dispose();
                    entry.Texture = null;
                }

                _entries.Clear();
                _queue.Clear();
                _pinned.Clear();
                _reserved.Clear();
                _currentFirst = -1;
                _currentLast = -1;
                _currentBook = null;
            }
        }

        private Entry? Find(BitmapSource bitmap)
        {
            foreach (var entry in _entries)
            {
                if (entry.Bitmap.TryGetTarget(out var target) && ReferenceEquals(target, bitmap))
                {
                    return entry;
                }
            }

            return null;
        }

        private bool DisposeTexture(Entry entry, string reason)
        {
            _reserved.Remove(entry);
            if (entry.Texture is HdrViewTexture texture)
            {
                HdrPerfLog.WriteTagged("HDRTEX", $"evict reason={reason} label={entry.Label} page={entry.PageIndex} current={_currentFirst}-{_currentLast} size={texture.Width}x{texture.Height} entries={_entries.Count}");
                texture.Dispose();
                entry.Texture = null;
                return true;
            }

            return false;
        }

        private bool RemoveAt(int index, string reason)
        {
            var entry = _entries[index];
            _entries.RemoveAt(index);
            if (entry.IsQueued)
            {
                _queue.Remove(entry);
            }

            return DisposeTexture(entry, reason);
        }

        /// <summary>
        /// 次に作るものを待ち行列から取り出す。表示に必要なものを先に、先読みは表示中のページに近いものから。lock の中で呼ぶ。
        /// </summary>
        private Entry TakeNext()
        {
            var node = _queue.First!;
            if (!node.Value.IsDemand)
            {
                for (var n = node.Next; n is not null; n = n.Next)
                {
                    if (n.Value.IsDemand || GetDistance(n.Value) < GetDistance(node.Value))
                    {
                        node = n;
                        if (n.Value.IsDemand)
                        {
                            break;
                        }
                    }
                }
            }

            _queue.Remove(node);
            return node.Value;
        }

        private void RunWorker()
        {
            while (true)
            {
                Entry entry;
                BitmapSource? bitmap;
                ID3D11Device? device;
                int version;
                lock (_lock)
                {
                    if (_queue.First is null)
                    {
                        _isWorkerRunning = false;
                        return;
                    }

                    entry = TakeNext();
                    entry.IsQueued = false;
                    if (!entry.Bitmap.TryGetTarget(out bitmap) || _device is null || _isDeviceLost)
                    {
                        continue;
                    }

                    if (!entry.IsDemand && !ShouldUploadPrefetch(entry))
                    {
                        entry.IsDeferred = true;
                        HdrPerfLog.WriteTagged("HDRTEX", $"defer label={entry.Label} page={entry.PageIndex} current={_currentFirst}-{_currentLast}");
                        continue;
                    }

                    // 作っているあいだにUIスレッドがデバイスを捨てても使い続けられるよう、自分用の参照を持つ。
                    entry.IsUploading = true;
                    device = _device.QueryInterface<ID3D11Device>();
                    version = _version;
                }

                HdrViewTexture? texture = null;
                var deviceLost = false;
                var start = HdrPerfLog.Now;
                try
                {
                    texture = Upload(device, bitmap, entry.PayloadKey);
                }
                catch (Exception ex)
                {
                    deviceLost = IsDeviceRemoved(device);
                    HdrPerfLog.WriteTagged("HDRTEX", $"upload failed label={entry.Label} deviceLost={deviceLost} {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    device.Dispose();
                }

                lock (_lock)
                {
                    entry.IsUploading = false;
                    if (deviceLost)
                    {
                        // 画像が悪いわけではないので、作れなかった印は付けない。新しいデバイスで作り直す。
                        if (version == _version)
                        {
                            _isDeviceLost = true;
                        }
                    }
                    else if (texture is null)
                    {
                        entry.IsFailed = true;
                    }
                    else if (version != _version || !_entries.Contains(entry))
                    {
                        // 作っているあいだに捨てられた。
                        texture.Dispose();
                        texture = null;
                    }
                    else
                    {
                        entry.Texture = texture;
                        entry.LastUsed = ++_clock;
                    }
                }

                if (texture is not null)
                {
                    HdrPerfLog.WriteTagged("HDRTEX", $"upload source={entry.Source} label={entry.Label} page={entry.PageIndex} kind={texture.Kind} gain={texture.GainChannels} size={texture.Width}x{texture.Height} bytes={texture.Bytes / (1024 * 1024)}MB elapsed={HdrPerfLog.Since(start):0.0} sinceRequest={HdrPerfLog.Since(entry.RequestedAt):0.0}");
                }

                if (deviceLost)
                {
                    DeviceLost?.Invoke();
                }
                else
                {
                    Uploaded?.Invoke();
                }
            }
        }

        /// <summary>
        /// デバイスが使えなくなっているか（GPUのリセット、ドライバーの更新など）。
        /// </summary>
        public static bool IsDeviceRemoved(ID3D11Device device)
        {
            try
            {
                return device.DeviceRemovedReason.Failure;
            }
            catch
            {
                return true;
            }
        }

        private static HdrViewTexture Upload(ID3D11Device device, BitmapSource bitmap, string? payloadKey)
        {
            // sRGBでないプロファイルの画像は、変換していない画素とトーンカーブの表を送り、GPUで色空間を変える。
            var source = bitmap;
            ID3D11Texture2D? lutTexture = null;
            ID3D11ShaderResourceView? lutView = null;
            if (HdrSourceColorProfile.TryGet(bitmap, out var raw, out var colorProfile))
            {
                source = raw;
                var lutRowPitch = (uint)(HdrSourceColorProfile.TrcLutSize * 4 * sizeof(float));
                (lutTexture, lutView) = CreateTexture(device, colorProfile.TrcLut, lutRowPitch, HdrSourceColorProfile.TrcLutSize, 1, Format.R32G32B32A32_Float);
            }
            else
            {
                colorProfile = null;
            }

            try
            {
                if (UltraHdrPayloadStore.TryGet(bitmap, payloadKey, out var payload) && payload is not null)
                {
                    var (baseTexture, baseView, baseBytes) = CreateEncodedTexture(device, source);
                    var gain = payload.GainMapBitmap;
                    if (payload.IsMultiChannel)
                    {
                        // RGBのゲインマップは、チャンネルごとに別のゲインを持つので3チャンネルのまま送る。
                        var (gainTexture, gainView, gainBytes) = CreateBgra8Texture(device, gain);
                        return new HdrViewTexture(baseTexture, baseView, gainTexture, gainView, 2, payload, bitmap.PixelWidth, bitmap.PixelHeight, baseBytes + gainBytes)
                        {
                            GainChannels = 3,
                            ColorProfile = colorProfile,
                            LutTexture = lutTexture,
                            LutView = lutView,
                        };
                    }
                    else
                    {
                        var gainRowPitch = (uint)gain.PixelWidth;
                        var gainBuffer = new byte[gain.PixelWidth * gain.PixelHeight];
                        gain.CopyPixels(gainBuffer, (int)gainRowPitch, 0);
                        var (gainTexture, gainView) = CreateTexture(device, gainBuffer, gainRowPitch, gain.PixelWidth, gain.PixelHeight, Format.R8_UNorm);
                        return new HdrViewTexture(baseTexture, baseView, gainTexture, gainView, 2, payload, bitmap.PixelWidth, bitmap.PixelHeight, baseBytes + gainBuffer.Length)
                        {
                            GainChannels = 1,
                            ColorProfile = colorProfile,
                            LutTexture = lutTexture,
                            LutView = lutView,
                        };
                    }
                }

                if (source.Format == PixelFormats.Rgba128Float)
                {
                    lutView?.Dispose();
                    lutTexture?.Dispose();
                    var (halfData, rowPitch) = CreateHalfBuffer(source);
                    var (texture, view) = CreateTexture(device, halfData, rowPitch, source.PixelWidth, source.PixelHeight, Format.R16G16B16A16_Float);
                    return new HdrViewTexture(texture, view, null, null, 0, null, source.PixelWidth, source.PixelHeight, (long)rowPitch * source.PixelHeight);
                }

                var (sdrTexture, sdrView, sdrBytes) = CreateEncodedTexture(device, source);
                return new HdrViewTexture(sdrTexture, sdrView, null, null, 1, null, bitmap.PixelWidth, bitmap.PixelHeight, sdrBytes)
                {
                    ColorProfile = colorProfile,
                    LutTexture = lutTexture,
                    LutView = lutView,
                };
            }
            catch
            {
                lutView?.Dispose();
                lutTexture?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// トーンカーブで符号化された画素（sRGBや、プロファイルの色空間の8ビットか16ビット）のテクスチャを作る。
        /// 16ビットの画像は16ビットのまま送る。8ビットに丸めると、なめらかな階調に段が付く。
        /// </summary>
        private static (ID3D11Texture2D Texture, ID3D11ShaderResourceView View, long Bytes) CreateEncodedTexture(ID3D11Device device, BitmapSource bitmap)
        {
            if (bitmap.Format.BitsPerPixel <= 32 || bitmap.Format == PixelFormats.Rgba128Float || bitmap.Format == PixelFormats.Prgba128Float || bitmap.Format == PixelFormats.Rgb128Float)
            {
                return CreateBgra8Texture(device, bitmap);
            }

            var rgba64 = bitmap.Format == PixelFormats.Rgba64 ? bitmap : new FormatConvertedBitmap(bitmap, PixelFormats.Rgba64, null, 0);
            var rowPitch = checked((uint)(rgba64.PixelWidth * 8));
            var data = new ushort[checked(rgba64.PixelWidth * 4 * rgba64.PixelHeight)];
            rgba64.CopyPixels(data, (int)rowPitch, 0);
            var (texture, view) = CreateTexture(device, data, rowPitch, rgba64.PixelWidth, rgba64.PixelHeight, Format.R16G16B16A16_UNorm);
            return (texture, view, (long)rowPitch * rgba64.PixelHeight);
        }

        private static (ID3D11Texture2D Texture, ID3D11ShaderResourceView View, long Bytes) CreateBgra8Texture(ID3D11Device device, BitmapSource bitmap)
        {
            var (data, rowPitch) = CreateBgra8Buffer(bitmap);
            var (texture, view) = CreateTexture(device, data, rowPitch, bitmap.PixelWidth, bitmap.PixelHeight, Format.B8G8R8A8_UNorm);
            return (texture, view, data.Length);
        }

        // これより多い要素の変換は、複数のスレッドに分ける
        private const int ParallelConvertThreshold = 512 * 512 * 4;

        /// <summary>
        /// 32ビットのfloatの画素（scRGB）を、16ビットのfloatに変換する。
        /// </summary>
        private static (Half[] Data, uint RowPitch) CreateHalfBuffer(BitmapSource source)
        {
            var pixelCount = source.PixelWidth * source.PixelHeight;
            var componentCount = pixelCount * 4;
            var sourceData = System.Buffers.ArrayPool<float>.Shared.Rent(componentCount);
            var halfData = new Half[componentCount];

            try
            {
                source.CopyPixels(sourceData, source.PixelWidth * sizeof(float) * 4, 0);

                if (componentCount >= ParallelConvertThreshold)
                {
                    Parallel.For(0, componentCount, i =>
                    {
                        halfData[i] = (Half)sourceData[i];
                    });
                }
                else
                {
                    for (int i = 0; i < componentCount; i++)
                    {
                        halfData[i] = (Half)sourceData[i];
                    }
                }

                var rowPitch = checked((uint)(source.PixelWidth * sizeof(ushort) * 4));
                return (halfData, rowPitch);
            }
            finally
            {
                System.Buffers.ArrayPool<float>.Shared.Return(sourceData, clearArray: false);
            }
        }

        private static (byte[] Data, uint RowPitch) CreateBgra8Buffer(BitmapSource source)
        {
            var bitmap = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var rowPitch = checked((uint)(bitmap.PixelWidth * 4));
            var buffer = new byte[checked((int)(rowPitch * (uint)bitmap.PixelHeight))];
            bitmap.CopyPixels(buffer, (int)rowPitch, 0);
            return (buffer, rowPitch);
        }

        private static (ID3D11Texture2D Texture, ID3D11ShaderResourceView View) CreateTexture<T>(ID3D11Device device, T[] data, uint rowPitch, int width, int height, Format format) where T : unmanaged
        {
            var desc = new Texture2DDescription()
            {
                Width = (uint)width,
                Height = (uint)height,
                ArraySize = 1,
                MipLevels = 1,
                Format = format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            };

            var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                var initial = new SubresourceData(handle.AddrOfPinnedObject(), rowPitch, rowPitch * (uint)height);
                var texture = device.CreateTexture2D(desc, new[] { initial });
                var view = device.CreateShaderResourceView(texture, null);
                return (texture, view);
            }
            finally
            {
                handle.Free();
            }
        }
    }
}
