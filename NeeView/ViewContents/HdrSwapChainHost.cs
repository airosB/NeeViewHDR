using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;
using static Vortice.Direct3D11.D3D11;
using Rect = System.Windows.Rect;
using Vector = System.Windows.Vector;

namespace NeeView
{
    internal sealed class HdrFramePresentedEventArgs : EventArgs
    {
        public HdrFramePresentedEventArgs(BitmapSource bitmap, long requestId, int outputWidth, int outputHeight)
        {
            Bitmap = bitmap;
            RequestId = requestId;
            OutputWidth = outputWidth;
            OutputHeight = outputHeight;
        }

        public BitmapSource Bitmap { get; }
        public long RequestId { get; }
        public int OutputWidth { get; }
        public int OutputHeight { get; }
    }

    /// <summary>
    /// 実験用: DXGI スワップチェーンで HDR 向け浮動小数点画像を提示するホスト。
    /// </summary>
    internal sealed class HdrSwapChainHost : HwndHost
    {
        private enum ColorSpaceApplyResult
        {
            None,
            Sdr,
            HdrScRgb,
            Hdr10,
        }

        internal static readonly bool EnableExperimentalShaderPath = IsShaderPathEnabled();
        private const int ParallelConvertThreshold = 512 * 512 * 4;
        private const int MaxPrewarmedHalfBuffers = 3;
        private static readonly object _sharedDeviceLock = new();
        private static readonly object _prewarmLock = new();
        private static readonly ConditionalWeakTable<BitmapSource, HalfBufferCache> _prewarmedHalfBuffers = new();
        private static readonly Queue<WeakReference<BitmapSource>> _prewarmOrder = new();
        private static readonly ConditionalWeakTable<BitmapSource, UltraHdrImageProcessor.UltraHdrGpuPayload> _ultraHdrPayloads = new();
        private static readonly ConcurrentDictionary<string, UltraHdrImageProcessor.UltraHdrGpuPayload> _ultraHdrPayloadByKey = new(StringComparer.Ordinal);
        private static readonly ConcurrentQueue<string> _ultraHdrPayloadKeyOrder = new();
        private const int UltraHdrPayloadKeyCacheLimit = 512;
        private static ID3D11Device? _sharedDevice;
        private static ID3D11DeviceContext? _sharedContext;
        private static int _sharedDeviceRefCount;
        // _sharedShaderPipeline と _isSharedDeviceRetained は _sharedDeviceLock の中で読み書きする。
        // _prewarmStarted は Interlocked で読み書きする。
        private static SharedShaderPipeline? _sharedShaderPipeline;
        private static bool _isSharedDeviceRetained;
        private static int _prewarmStarted;

        // スワップチェーンを載せる子ウィンドウ。WPF の描画先 (HwndSource) にはしない。
        // HwndSource にすると WPF 自身の描画面が同じウィンドウに作られ、大きくズームしたときに
        // 描画スレッドが失敗したり、黒い面が残ったりする原因になる。
        private IntPtr _hwnd;
        private IntPtr _parentHwnd;
        private ID3D11Device? _device;
        private ID3D11DeviceContext? _context;
        private IDXGISwapChain1? _swapChain;
        private ID3D11Texture2D? _sourceTexture;
        private ID3D11ShaderResourceView? _sourceShaderResourceView;
        private ID3D11Texture2D? _gainTexture;
        private ID3D11ShaderResourceView? _gainShaderResourceView;
        private BitmapSource? _sourceTextureBitmapRef;
        private bool _isSourceTextureBgra8;
        private UltraHdrImageProcessor.UltraHdrGpuPayload? _currentUltraHdrPayload;
        private string? _currentUltraHdrPayloadKey;
        private BitmapSource? _currentBitmap;
        private Int32Rect? _currentSourceRect;
        private string _lastUploadMode = "none";
        private string _lastUploadCacheInfo = "n/a";

        // 所要時間の計測（HDRPERF）に使う。
        private const int PerfPresentLogLimit = 3;
        private readonly long _perfCreatedAt = HdrPerfLog.Now;
        private double _perfShaderCompileMs;
        private int _perfPresentCount;
        private bool _isPerfShownLogged;

        private ID3D11VertexShader? _vertexShader;
        private ID3D11PixelShader? _pixelShader;
        private ID3D11Buffer? _pixelConstantBuffer;
        private ID3D11SamplerState? _samplerState;
        private bool _isShaderPipelineAvailable;
        private bool _isShaderRenderLogged;
        private bool _useHdr10Output;
        private bool _applySdrToneMap;
        private ColorSpaceApplyResult _lastColorSpaceApplyResult = ColorSpaceApplyResult.None;
        private float _paperWhiteNits = 80.0f;
        private bool _preferHdrPresentation = true;
        private bool? _swapChainHdrPreference;
        private bool _hasPresentedFrame;
        private bool _disposed;
        private long _nextRequestId;
        private long _currentRequestId;
        private string? _lastLoggedRenderPath;
        private bool _isDeferredPresentQueued;
        private int _deferredPresentRetryCount;
        private DispatcherTimer? _deferredPresentTimer;
        private string _deferredPresentReason = "unknown";
        private (int SourceWidth, int SourceHeight, int OutputWidth, int OutputHeight)? _lastLoggedAspectTuple;
        private float _lastRenderedViewportWidth;
        private float _lastRenderedViewportHeight;

        private const double AspectMismatchWarnThreshold = 0.015;

        private const int MaxDeferredPresentRetries = 24;
        private static readonly TimeSpan DeferredPresentRetryInterval = TimeSpan.FromMilliseconds(16.0);

        private enum UltraHdrPayloadCacheSource
        {
            None,
            BitmapRef,
            PayloadKey,
        }

        public event EventHandler? FirstFramePresented;
        public event EventHandler<HdrFramePresentedEventArgs>? FramePresented;

        private sealed class HalfBufferCache
        {
            public HalfBufferCache(Half[] data, uint rowPitch, int width, int height)
            {
                Data = data;
                RowPitch = rowPitch;
                Width = width;
                Height = height;
            }

            public Half[] Data { get; }
            public uint RowPitch { get; }
            public int Width { get; }
            public int Height { get; }
        }

        internal static void PrewarmSource(BitmapSource bitmap)
        {
            if (bitmap.Format != PixelFormats.Rgba128Float)
            {
                return;
            }

            if (TryGetPrewarmedHalfBuffer(bitmap, out _))
            {
                return;
            }

            try
            {
                var (halfData, rowPitch) = CreateHalfBuffer(bitmap);
                SetPrewarmedHalfBuffer(bitmap, new HalfBufferCache(halfData, rowPitch, bitmap.PixelWidth, bitmap.PixelHeight));
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR: PrewarmSource failed. {ex.Message}");
            }
        }

        internal static void RegisterUltraHdrPayload(BitmapSource bitmap, UltraHdrImageProcessor.UltraHdrGpuPayload payload)
        {
            RegisterUltraHdrPayload(bitmap, payload, null);
        }

        internal static string CreateUltraHdrPayloadKey(string? entryFullName, int width, int height)
        {
            if (string.IsNullOrWhiteSpace(entryFullName) || width <= 0 || height <= 0)
            {
                return string.Empty;
            }

            return string.Concat(entryFullName, "|", width, "x", height);
        }

        internal static void RegisterUltraHdrPayload(BitmapSource bitmap, UltraHdrImageProcessor.UltraHdrGpuPayload payload, string? payloadKey)
        {
            if (bitmap is null || payload is null)
            {
                return;
            }

            lock (_prewarmLock)
            {
                _ultraHdrPayloads.Remove(bitmap);
                _ultraHdrPayloads.Add(bitmap, payload);

                if (!string.IsNullOrEmpty(payloadKey))
                {
                    _ultraHdrPayloadByKey[payloadKey] = payload;
                    _ultraHdrPayloadKeyOrder.Enqueue(payloadKey);
                    TrimUltraHdrPayloadKeyCache();
                }
            }
        }

        private static void TrimUltraHdrPayloadKeyCache()
        {
            while (_ultraHdrPayloadByKey.Count > UltraHdrPayloadKeyCacheLimit && _ultraHdrPayloadKeyOrder.TryDequeue(out var key))
            {
                _ultraHdrPayloadByKey.TryRemove(key, out _);
            }
        }

        internal static bool HasUltraHdrPayload(BitmapSource bitmap)
        {
            return HasUltraHdrPayload(bitmap, null);
        }

        internal static bool HasUltraHdrPayload(BitmapSource bitmap, string? payloadKey)
        {
            if (bitmap is null)
            {
                return false;
            }

            lock (_prewarmLock)
            {
                if (_ultraHdrPayloads.TryGetValue(bitmap, out _))
                {
                    return true;
                }

                if (!string.IsNullOrEmpty(payloadKey))
                {
                    return _ultraHdrPayloadByKey.ContainsKey(payloadKey);
                }

                return false;
            }
        }

        internal static bool TryGetUltraHdrPayload(BitmapSource bitmap, out UltraHdrImageProcessor.UltraHdrGpuPayload? payload)
        {
            return TryGetUltraHdrPayload(bitmap, null, out payload);
        }

        internal static bool TryGetUltraHdrPayload(BitmapSource bitmap, string? payloadKey, out UltraHdrImageProcessor.UltraHdrGpuPayload? payload)
        {
            return TryGetUltraHdrPayload(bitmap, payloadKey, out payload, out _);
        }

        private static bool TryGetUltraHdrPayload(BitmapSource bitmap, string? payloadKey, out UltraHdrImageProcessor.UltraHdrGpuPayload? payload, out UltraHdrPayloadCacheSource cacheSource)
        {
            payload = null;
            cacheSource = UltraHdrPayloadCacheSource.None;

            if (bitmap is null)
            {
                return false;
            }

            lock (_prewarmLock)
            {
                if (_ultraHdrPayloads.TryGetValue(bitmap, out var resolved))
                {
                    payload = resolved;
                    cacheSource = UltraHdrPayloadCacheSource.BitmapRef;
                    return true;
                }

                if (!string.IsNullOrEmpty(payloadKey) && _ultraHdrPayloadByKey.TryGetValue(payloadKey, out resolved))
                {
                    _ultraHdrPayloads.Remove(bitmap);
                    _ultraHdrPayloads.Add(bitmap, resolved);
                    payload = resolved;
                    cacheSource = UltraHdrPayloadCacheSource.PayloadKey;
                    return true;
                }
            }

            return false;
        }

        private static bool IsShaderPathEnabled()
        {
            // Kill switch for emergency fallback without rebuild.
            var env = System.Environment.GetEnvironmentVariable("NEEVIEW_HDR_DISABLE_SHADER_PATH");
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (AppContext.TryGetSwitch("NeeView.HdrDisableShaderPath", out var disabled) && disabled)
            {
                return false;
            }

            return true;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PixelShaderConstants
        {
            public Vector4 UvRect;
            public Vector4 MapOrigin;
            public Vector4 MapAxisY;
            public Vector4 OutputParams;
            public Vector4 GainParams0;
            public Vector4 GainParams1;
        }

        /// <summary>
        /// この子ウィンドウを持つコントロールの id。HDRPERF の行をコントロールごとにまとめるのに使う。
        /// </summary>
        public int PerfOwnerId { get; set; }

        public HdrSwapChainHost()
        {
            // マウスとキーボードの操作は、下にある WPF の要素で受け取る。
            Focusable = false;
            IsHitTestVisible = false;
            Loaded += HdrSwapChainHost_Loaded;
            Unloaded += HdrSwapChainHost_Unloaded;
            IsVisibleChanged += HdrSwapChainHost_IsVisibleChanged;
        }

        private void HdrSwapChainHost_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            Trace.WriteLine($"HDRHOLD: visible-changed hwnd=0x{_hwnd.ToInt64():X}, visible={IsVisible}, shown={_hasBeenShown}, latest={ReferenceEquals(_lastShownHost, this)}, held={_isHeld}");

            // 表示中の子ウィンドウのコンテナが隠れたときが、切り替えの始まりになる。
            if (!IsVisible && _hasBeenShown && _hwnd != IntPtr.Zero)
            {
                StartTransitionTrace("visible-false", this);
            }

            if (!IsVisible || _disposed)
            {
                return;
            }

            if (_isHeld)
            {
                // 残しておいた子ウィンドウのコンテナが、また表示されることになった。
                // 隠さずにそのまま通常の表示に戻す。
                ReleaseHeldHost("visible-again");
                return;
            }

            NotifyFrameMaybeShown();
        }

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            Trace.WriteLine($"HDRDBG: BuildWindowCore actual={ActualWidth:0.##}x{ActualHeight:0.##}, parent=0x{hwndParent.Handle.ToInt64():X}");
            var perfStart = HdrPerfLog.Now;
            EnsureHostWindowClass();

            // 大きさは表示位置の計算後に決めるので、最初は 0x0 で作る。
            // WS_DISABLED を付けて、マウスの操作が親ウィンドウ（WPF 側）に届くようにする。
            var hwnd = CreateWindowEx(
                WS_EX_NOPARENTNOTIFY,
                HostWindowClassName,
                string.Empty,
                WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_DISABLED,
                0, 0, 0, 0,
                hwndParent.Handle,
                IntPtr.Zero,
                GetModuleHandle(null),
                IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            _hwnd = hwnd;
            _parentHwnd = hwndParent.Handle;

            // 新しい子ウィンドウは、重なり順のいちばん下に置く。
            // 絵が画面に出るまでは中身が無く黒く見えるので、表示中の子ウィンドウの上に来ないようにする。
            SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOREDRAW);
            if (IsParentClipChildrenDisabled)
            {
                DisableParentClipChildren(hwndParent.Handle);
            }
            _hasPresentedFrame = false;
            _hasPresentedAnyFrame = false;
            _hasBeenShown = false;
            _isAwaitingFirstShow = true;
            _liveHosts.Add(this);
            StartTransitionTrace("build-window", this);
            HdrOutputProbe.EnsureStarted(hwndParent.Handle);
            var perfWindow = HdrPerfLog.Now;
            InitializeDevice();
            var perfDevice = HdrPerfLog.Now;
            InitializeShaderPipeline();
            var perfShader = HdrPerfLog.Now;
            Trace.WriteLine($"HDRDBG: BuildWindowCore completed hwnd=0x{_hwnd.ToInt64():X}, shaderAvailable={_isShaderPipelineAvailable}");
            HdrPerfLog.Write(
                $"ctrl={PerfOwnerId} build-window sinceCreate={HdrPerfLog.Ms(_perfCreatedAt, perfStart):0.0} " +
                $"window={HdrPerfLog.Ms(perfStart, perfWindow):0.0} device={HdrPerfLog.Ms(perfWindow, perfDevice):0.0} " +
                $"shader={HdrPerfLog.Ms(perfDevice, perfShader):0.0} compile={_perfShaderCompileMs:0.0} " +
                $"total={HdrPerfLog.Ms(perfStart, perfShader):0.0}");

            if (_currentBitmap is not null)
            {
                Trace.WriteLine("HDRDBG: BuildWindowCore presenting pending bitmap.");
                PresentCurrentBitmap();
            }

            return new HandleRef(this, _hwnd);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            Trace.WriteLine($"HDRDBG: DestroyWindowCore hwnd=0x{hwnd.Handle.ToInt64():X}");

            // 表示中の子ウィンドウなら、次の画像が出るまで壊さずに残す。
            // 実際に壊すのは ReleaseHeldHost() のときになる。
            if (_isHeld || TryBeginHold("destroy"))
            {
                _isFinalReleasePending = true;
                StopGeometryTracking();
                Trace.WriteLine($"HDRHOLD: destroy deferred hwnd=0x{hwnd.Handle.ToInt64():X}");
                return;
            }

            // 切り替えの途中なら、隠れている子ウィンドウでも壊すのは切り替えが終わってからにする。
            if (_isDestroyDeferred)
            {
                StopGeometryTracking();
                EnqueueDeferredDestroy(this);
                return;
            }

            _liveHosts.Remove(this);
            if (ReferenceEquals(_lastShownHost, this))
            {
                _lastShownHost = null;
            }
            _hasPresentedFrame = false;
            _hasPresentedAnyFrame = false;
            _deferredPresentTimer?.Stop();
            _isDeferredPresentQueued = false;
            StopGeometryTracking();
            _geometry = null;
            _appliedWindowRect = null;
            ReleaseDevice();
            if (hwnd.Handle != IntPtr.Zero)
            {
                DestroyWindow(hwnd.Handle);
            }
            _hwnd = IntPtr.Zero;
        }

        #region 子ウィンドウ

        private const string HostWindowClassName = "NeeViewHdrSwapChainHostWindow";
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

        private delegate IntPtr HostWindowProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        // ネイティブ側から呼ばれる間、デリゲートが回収されないように static で持つ。
        private static readonly HostWindowProcDelegate _hostWindowProc = HostWindowProc;
        private static readonly object _hostWindowClassLock = new();
        private static bool _isHostWindowClassRegistered;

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

        private static void EnsureHostWindowClass()
        {
            lock (_hostWindowClassLock)
            {
                if (_isHostWindowClassRegistered)
                {
                    return;
                }

                var windowClass = new WNDCLASSEX()
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                    lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_hostWindowProc),
                    hInstance = GetModuleHandle(null),
                    lpszClassName = HostWindowClassName,
                };

                if (RegisterClassEx(ref windowClass) == 0)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error != ERROR_CLASS_ALREADY_EXISTS)
                    {
                        throw new Win32Exception(error);
                    }
                }

                _isHostWindowClassRegistered = true;
            }
        }

        /// <summary>
        /// 表示エリア全体を覆う子ウィンドウ（HdrViewPresenter）用に、同じウィンドウクラスで子ウィンドウを作る。
        /// マウスの操作を親に通す性質も、このクラスのものになる。
        /// </summary>
        internal static IntPtr CreatePresenterChildWindow(IntPtr parentHwnd)
        {
            EnsureHostWindowClass();
            var hwnd = CreateWindowEx(
                WS_EX_NOPARENTNOTIFY,
                HostWindowClassName,
                string.Empty,
                WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_DISABLED,
                0, 0, 0, 0,
                parentHwnd,
                IntPtr.Zero,
                GetModuleHandle(null),
                IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return hwnd;
        }

        internal static void DestroyPresenterChildWindow(IntPtr hwnd)
        {
            if (hwnd != IntPtr.Zero)
            {
                DestroyWindow(hwnd);
            }
        }

        private static IntPtr HostWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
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

        #endregion

        #region 切り替え中の子ウィンドウの引き継ぎ

        // 子ウィンドウが重なっている部分は WPF が描き直さないので、親ウィンドウの描画面には
        // 子ウィンドウが乗る前に最後に描いた絵（前に表示した SDR 画像など）が残っている。
        // 前の子ウィンドウを隠してから次の子ウィンドウが最初の絵を出すまでのあいだ、それが見えてしまう。
        // そこで、隠れようとした子ウィンドウはその位置で最後の絵のまま残し、
        // 次の子ウィンドウが絵を出してから隠す。

        // 待ち時間は、フレーム数ではなくミリ秒で決める。
        // WPF の描画のフレームはモニターのリフレッシュレート（60Hz、160Hz など）で間隔が変わり、
        // 処理が重なると数 ms おきに続けて来ることもあるので、フレーム数では画面の書き換えを待てない。

        // 次の子ウィンドウの絵が画面に出たかを、DXGI のフレーム統計で確かめられないときに待つ時間
        private const double HoldOnScreenFallbackMs = 50.0;

        // フレーム統計で確かめられるときでも、Present からこれより長くは待たない。
        // 記録される回は、どれも 45ms 以内に記録されていた。
        // 記録されない回は、待っても（同じ絵をもう一度 Present しても）記録されなかったので、長く待たない。
        private const double HoldOnScreenLimitMs = 60.0;

        // 絵を出す前の子ウィンドウが無い状態がこの時間続いたら隠す（次の画像が SDR のときなど）
        private const double HoldNoPendingMs = 34.0;

        // 残しておく長さの上限
        private const double HoldMaxMs = 600.0;

        private static readonly IntPtr HWND_BOTTOM = new(1);

        private const uint SWP_HIDEWINDOW = 0x0080;
        private const uint SWP_NOREDRAW = 0x0008;
        private const int SW_HIDE = 0;

        // 親ウィンドウの WS_CLIPCHILDREN を外し、子ウィンドウの下も WPF に毎回描かせる。
        // 付いたままだと子ウィンドウの下は描き直されず、子ウィンドウを隠した瞬間に、
        // 親ウィンドウの描画面に残った古い絵（前に表示した SDR 画像など）が見えてしまう。
        // 外すと、ほかの子ウィンドウ（動画再生など）の上に WPF が描いてしまうおそれがあるので、
        // 戻したいときは NEEVIEW_HDR_PARENT_KEEP_CLIPCHILDREN=1 で付けたままにできる。
        // 一度外したら、HDR 表示をやめても元には戻さない。
        internal static readonly bool IsParentClipChildrenDisabled = !IsSwitchEnabled("NEEVIEW_HDR_PARENT_KEEP_CLIPCHILDREN", "NeeView.HdrParentKeepClipChildren");

        // 調査用。スワップチェーンに HDR10 のメタデータを設定しない。
        // メタデータを受け取ったモニターが明るさを調整し直していないかを確かめるのに使う。
        internal static readonly bool IsHdr10MetadataSkipped = IsSwitchEnabled("NEEVIEW_HDR_SKIP_HDR10_METADATA", "NeeView.HdrSkipHdr10Metadata");

        private const int GWL_STYLE = -16;
        private const long WS_CLIPCHILDREN = 0x02000000;

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        internal static bool IsSwitchEnabled(string environmentVariable, string appContextSwitch)
        {
            var env = System.Environment.GetEnvironmentVariable(environmentVariable);
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return AppContext.TryGetSwitch(appContextSwitch, out var enabled) && enabled;
        }

        internal static void DisableParentClipChildren(IntPtr parentHwnd)
        {
            var style = GetWindowLongPtr(parentHwnd, GWL_STYLE).ToInt64();
            if ((style & WS_CLIPCHILDREN) == 0)
            {
                Trace.WriteLine($"HDRHOLD: parent has no WS_CLIPCHILDREN parent=0x{parentHwnd.ToInt64():X}");
                return;
            }

            SetWindowLongPtr(parentHwnd, GWL_STYLE, new IntPtr(style & ~WS_CLIPCHILDREN));
            Trace.WriteLine($"HDRHOLD: parent WS_CLIPCHILDREN removed parent=0x{parentHwnd.ToInt64():X}");
        }

        private static readonly HashSet<HdrSwapChainHost> _liveHosts = new();
        private static HdrSwapChainHost? _heldHost;

        // いちばん新しく、絵を出した状態で表示された子ウィンドウ
        private static HdrSwapChainHost? _lastShownHost;
        private static bool _isHoldRenderingHooked;
        private static int _holdFrames;
        private static long _holdStartedAt;

        // 絵を出す前の子ウィンドウが無くなった時刻。0 のときは、絵を出す前の子ウィンドウがある。
        private static long _holdNoPendingSince;

        // 残している子ウィンドウを隠す前に、絵が画面に出るのを待っている子ウィンドウ
        private static HdrSwapChainHost? _holdWaitHost;
        private static string _holdWaitReason = "next-shown";

        private bool _isHeld;
        private bool _isFinalReleasePending;
        private bool _hasPresentedAnyFrame;
        private bool _hasBeenShown;

        // 最後に Present した絵の番号（IDXGISwapChain.LastPresentCount）と、その時刻
        private uint _lastPresentId;
        private long _lastPresentAt;

        // 最後に Present した絵が画面に出たことを、すでに確かめたか
        private bool _isLastPresentOnScreen;


        // 新しい画像を受け取ってから、まだ一度も絵を出した状態で表示されていない
        private bool _isAwaitingFirstShow;

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        /// <summary>
        /// 表示中の子ウィンドウなら、隠さずに残す状態にする。
        /// </summary>
        /// <returns>残す状態になったとき true</returns>
        private bool TryBeginHold(string reason)
        {
            if (_isHeld || _disposed || _hwnd == IntPtr.Zero || _parentHwnd == IntPtr.Zero)
            {
                TraceHoldRefused(reason, $"held={_isHeld} disposed={_disposed} hwndNull={_hwnd == IntPtr.Zero} parentNull={_parentHwnd == IntPtr.Zero}");
                return false;
            }

            // 一度表示されて絵が見えている子ウィンドウだけを残す。
            if (!_hasBeenShown || !_hasPresentedAnyFrame || _swapChain is null)
            {
                TraceHoldRefused(reason, $"shown={_hasBeenShown} presented={_hasPresentedAnyFrame} swapChainNull={_swapChain is null}");
                return false;
            }

            if (_appliedWindowRect is not Int32Rect rect || rect.Width <= 0 || rect.Height <= 0 || !IsWindowVisible(_hwnd))
            {
                TraceHoldRefused(reason, $"applied={FormatRect(_appliedWindowRect)} windowVisible={IsWindowVisible(_hwnd)}");
                return false;
            }

            // あとから表示された子ウィンドウがすでに見えているときも、すぐには隠さない。
            // Present が終わっても、DWM がその絵を画面に出すのは次以降の画面の書き換えになる。
            // その前に隠すと、まだ中身の出ていない新しい子ウィンドウが黒く見えてしまう。
            // このときは、新しい子ウィンドウの絵が画面に出たのを確かめてから隠す。
            var newerShown = _lastShownHost is HdrSwapChainHost lastShown && !ReferenceEquals(lastShown, this) && lastShown.IsShowingFrame()
                ? lastShown
                : null;

            if (_heldHost is not null && !ReferenceEquals(_heldHost, this))
            {
                // 同時に残すのは 1 つだけにする。新しく隠れるほうが直前まで見えていた絵になる。
                _heldHost.ReleaseHeldHost("replaced");
            }

            _isHeld = true;
            _heldHost = this;
            _holdFrames = 0;
            _holdStartedAt = HdrPerfLog.Now;
            _holdNoPendingSince = 0;
            _holdWaitHost = null;
            StopGeometryTracking();
            Trace.WriteLine($"HDRHOLD: begin reason={reason}, hwnd=0x{_hwnd.ToInt64():X}, rect=({rect.X},{rect.Y},{rect.Width}x{rect.Height}), newerShown={newerShown is not null}");

            // 残している子ウィンドウは、いちばん上に置く。
            // 新しい子ウィンドウは、絵が画面に出るまで中身が無く黒く見えるので、その上に出さない。
            // 新しい絵が画面に出たのを確かめてから、こちらを隠して下の新しい絵を見せる。
            // すでにいちばん上なら、重なり順は触らない。表示中の子ウィンドウへの操作は少ないほうがよい。
            if (GetWindow(_parentHwnd, GW_CHILD) != _hwnd)
            {
                SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOREDRAW);
            }

            StartTransitionTrace($"hold-begin:{reason}", this);

            if (newerShown is not null)
            {
                _holdWaitHost = newerShown;
                _holdWaitReason = "overlap";
            }

            if (!_isHoldRenderingHooked)
            {
                CompositionTarget.Rendering += OnHoldRendering;
                _isHoldRenderingHooked = true;
            }

            return true;
        }

        /// <summary>
        /// 子ウィンドウが絵を出した状態で表示されたかを確認し、残している子ウィンドウに知らせる。
        /// </summary>
        private void NotifyFrameMaybeShown()
        {
            if (_disposed || _isHeld || _hwnd == IntPtr.Zero || !IsVisible || !_hasPresentedAnyFrame)
            {
                return;
            }

            if (_appliedWindowRect is not Int32Rect rect || rect.Width <= 0 || rect.Height <= 0)
            {
                return;
            }

            if (!_isPerfShownLogged)
            {
                _isPerfShownLogged = true;
                HdrPerfLog.Write($"ctrl={PerfOwnerId} shown sinceCreate={HdrPerfLog.Since(_perfCreatedAt):0.0} held={_heldHost?.PerfOwnerId ?? 0}");
            }

            _hasBeenShown = true;
            _isAwaitingFirstShow = false;
            _lastShownHost = this;

            if (_heldHost is null || ReferenceEquals(_heldHost, this))
            {
                return;
            }

            if (_holdWaitHost is null)
            {
                // 残している子ウィンドウの下で、この子ウィンドウの絵が画面に出るのを待ってから隠す。
                // ここでは上に出さない。絵が画面に出る前に上に出すと、その形で黒く見えてしまう。
                _holdWaitHost = this;
                _holdWaitReason = "next-shown";
                Trace.WriteLine($"HDRHOLD: next shown hwnd=0x{_hwnd.ToInt64():X}, held=0x{_heldHost._hwnd.ToInt64():X}, frames={_holdFrames}");
            }
        }

        /// <summary>
        /// 最後に Present した絵が、画面に出たか。
        /// DXGI のフレーム統計で確かめる。確かめられないときは、Present から一定の時間が過ぎたら出たものとみなす。
        /// </summary>
        /// <param name="how">判断の根拠（ログ用）</param>
        private bool IsLastPresentOnScreen(out string how)
        {
            if (_isLastPresentOnScreen)
            {
                how = "known";
                return true;
            }

            if (_swapChain is null || _lastPresentAt == 0)
            {
                how = "no-present";
                return false;
            }

            var elapsed = HdrPerfLog.Since(_lastPresentAt);
            string statsState;
            try
            {
                var result = _swapChain.GetFrameStatistics(out var stats);
                if (result.Success && stats.PresentCount <= _lastPresentId + 1000u)
                {
                    // stats.PresentCount は、画面に出た最後の絵の番号になる。
                    var displayed = stats.PresentCount >= _lastPresentId;
                    if (displayed || elapsed >= HoldOnScreenLimitMs)
                    {
                        _isLastPresentOnScreen = true;
                        how = $"{(displayed ? "stats" : "limit")} displayed={stats.PresentCount} id={_lastPresentId} refresh={stats.PresentRefreshCount} elapsed={elapsed:0.0}";
                        return true;
                    }

                    how = $"stats-waiting displayed={stats.PresentCount} id={_lastPresentId} elapsed={elapsed:0.0}";
                    return false;
                }

                if (result.Success)
                {
                    // 番号の数え方が違う（起動からの通し番号など）ときは比べられないので、時間で判断する。
                    statsState = $"incomparable displayed={stats.PresentCount} id={_lastPresentId}";
                }
                else
                {
                    statsState = $"stats-failed hr=0x{result.Code:X8}";
                }
            }
            catch (Exception ex)
            {
                statsState = $"stats-error {ex.GetType().Name}";
            }

            if (elapsed >= HoldOnScreenFallbackMs)
            {
                _isLastPresentOnScreen = true;
                how = $"fallback {statsState} elapsed={elapsed:0.0}";
                return true;
            }

            how = $"fallback-waiting {statsState} elapsed={elapsed:0.0}";
            return false;
        }

        /// <summary>
        /// 絵を出した状態で、画面に見えているか。
        /// </summary>
        private bool IsShowingFrame()
        {
            return !_disposed
                && !_isHeld
                && _hwnd != IntPtr.Zero
                && _hasBeenShown
                && IsVisible
                && _appliedWindowRect is Int32Rect rect && rect.Width > 0 && rect.Height > 0
                && IsWindowVisible(_hwnd);
        }

        /// <summary>
        /// 絵を出す前の子ウィンドウがあるか。あるあいだは、残している子ウィンドウを隠さずに待つ。
        /// </summary>
        private static bool HasPendingHost()
        {
            foreach (var host in _liveHosts)
            {
                if (host._isHeld || host._disposed || host._hwnd == IntPtr.Zero || !host._isAwaitingFirstShow || !host.IsLoaded)
                {
                    continue;
                }

                // ホスト自身は準備ができるまで Hidden なので、その親が見えているかで判断する。
                // 隠れたコンテナの中のホストは数えない。
                if (VisualTreeHelper.GetParent(host) is UIElement parent && parent.IsVisible)
                {
                    return true;
                }
            }

            return false;
        }

        private static void OnHoldRendering(object? sender, EventArgs e)
        {
            var held = _heldHost;
            if (held is null)
            {
                CompositionTarget.Rendering -= OnHoldRendering;
                _isHoldRenderingHooked = false;
                return;
            }

            _holdFrames++;

            // HwndHost が別の親（待避用のウィンドウ）に移したときは、もう画面に出ていない。
            if (held._hwnd == IntPtr.Zero || GetParent(held._hwnd) != held._parentHwnd)
            {
                held.ReleaseHeldHost("reparented");
                return;
            }

            var holdElapsed = HdrPerfLog.Since(_holdStartedAt);

            if (_holdWaitHost is HdrSwapChainHost waiting)
            {
                if (!waiting.IsShowingFrame())
                {
                    // 待っていた子ウィンドウが隠れたか、無くなった。次の子ウィンドウを待ち直す。
                    Trace.WriteLine($"HDRHOLD: wait cancelled hwnd=0x{waiting._hwnd.ToInt64():X}, held=0x{held._hwnd.ToInt64():X}, frames={_holdFrames}");
                    _holdWaitHost = null;
                }
                else if (waiting.IsLastPresentOnScreen(out var how))
                {
                    Trace.WriteLine($"HDRHOLD: next on screen hwnd=0x{waiting._hwnd.ToInt64():X}, held=0x{held._hwnd.ToInt64():X}, {how}, frames={_holdFrames}, holdElapsed={holdElapsed:0.0}");
                    HdrPerfLog.Write($"ctrl={waiting.PerfOwnerId} on-screen {how}");
                    held.ReleaseHeldHost(_holdWaitReason);
                    return;
                }
                else
                {
                    if (IsTransitionTraceActive)
                    {
                        HdrPerfLog.WriteTagged("HDRTRACE", $"ctrl={waiting.PerfOwnerId} wait-on-screen {how} frame={_transitionTraceFrame}");
                    }


                    if (holdElapsed < HoldMaxMs)
                    {
                        return;
                    }
                }
            }

            if (holdElapsed >= HoldMaxMs)
            {
                held.ReleaseHeldHost("timeout");
                return;
            }

            if (HasPendingHost())
            {
                _holdNoPendingSince = 0;
                return;
            }

            if (_holdNoPendingSince == 0)
            {
                _holdNoPendingSince = HdrPerfLog.Now;
            }

            if (HdrPerfLog.Since(_holdNoPendingSince) >= HoldNoPendingMs)
            {
                held.ReleaseHeldHost("no-pending");
            }
        }

        /// <summary>
        /// 残していた子ウィンドウを、本来の状態（隠す、位置を合わせ直す、または壊す）に戻す。
        /// </summary>
        private void ReleaseHeldHost(string reason)
        {
            if (!_isHeld)
            {
                return;
            }

            _isHeld = false;
            if (ReferenceEquals(_heldHost, this))
            {
                _heldHost = null;
                _holdWaitHost = null;
            }

            // 隠したあとに、また残す状態に入らないようにする。次に表示されたら残せるようになる。
            _hasBeenShown = false;

            var heldRect = _appliedWindowRect;
            var hwnd = _hwnd;
            var holdElapsed = HdrPerfLog.Since(_holdStartedAt);
            Trace.WriteLine($"HDRHOLD: release reason={reason}, hwnd=0x{hwnd.ToInt64():X}, frames={_holdFrames}, elapsed={holdElapsed:0.0}, finalRelease={_isFinalReleasePending}");
            HdrPerfLog.Write($"ctrl={PerfOwnerId} hold-release reason={reason} frames={_holdFrames} elapsed={holdElapsed:0.0}");

            if (_isFinalReleasePending)
            {
                _isFinalReleasePending = false;
                _liveHosts.Remove(this);
                if (ReferenceEquals(_lastShownHost, this))
                {
                    _lastShownHost = null;
                }
                _hwnd = IntPtr.Zero;
                _geometry = null;
                _appliedWindowRect = null;
                _hasPresentedFrame = false;
                _hasPresentedAnyFrame = false;
                ReleaseDevice();
                if (hwnd != IntPtr.Zero)
                {
                    DestroyWindow(hwnd);
                }
            }
            else if (hwnd != IntPtr.Zero)
            {
                if (!IsVisible)
                {
                    ShowWindow(hwnd, SW_HIDE);
                }
                else
                {
                    // 位置を計算し直して、必要なら描き直してもらう。見えない位置なら 0x0 になる。
                    _geometry = null;
                    if (!UpdatePresentationGeometry())
                    {
                        ApplyWindowRect(PresentationGeometry.CreateEmpty(0, 0));
                    }
                    RequestGeometryUpdate();
                }
            }

            // 子ウィンドウがどいた部分を、親ウィンドウに描き直してもらう。
            if (heldRect is Int32Rect rect && rect.Width > 0 && rect.Height > 0 && _parentHwnd != IntPtr.Zero)
            {
                var invalid = new Win32Rect()
                {
                    left = rect.X,
                    top = rect.Y,
                    right = rect.X + rect.Width,
                    bottom = rect.Y + rect.Height,
                };
                InvalidateRect(_parentHwnd, ref invalid, false);
            }
        }

        #endregion

        #region 切り替え中の破棄の後回し

        // 切り替えの途中（前の子ウィンドウを残している、または次の子ウィンドウの絵が画面に出るのを待っている）は、
        // 隠れている古い子ウィンドウを壊すのも後回しにする。
        // 子ウィンドウを壊すと DWM はウィンドウの並びを組み直すので、
        // 表示中の子ウィンドウが一瞬合成されず、画像の領域が黒くなる原因の候補になっている。

        // 切り替えが終わったかを確かめる間隔
        private static readonly TimeSpan DeferredDestroyInterval = TimeSpan.FromMilliseconds(150);

        private static readonly List<HdrSwapChainHost> _deferredDestroyHosts = new();
        private static DispatcherTimer? _deferredDestroyTimer;

        private bool _isDestroyDeferred;

        private static bool IsTransitionInProgress()
        {
            return _heldHost is not null || _holdWaitHost is not null || HasPendingHost();
        }

        private static void EnqueueDeferredDestroy(HdrSwapChainHost host)
        {
            _deferredDestroyHosts.Add(host);
            HdrPerfLog.WriteTagged("HDRTRACE", $"ctrl={host.PerfOwnerId} destroy-deferred hwnd=0x{host._hwnd.ToInt64():X} pending={_deferredDestroyHosts.Count} frame={_transitionTraceFrame}");

            if (_deferredDestroyTimer is null)
            {
                _deferredDestroyTimer = new DispatcherTimer(DispatcherPriority.Background)
                {
                    Interval = DeferredDestroyInterval,
                };
                _deferredDestroyTimer.Tick += OnDeferredDestroyTick;
            }

            _deferredDestroyTimer.Start();
        }

        private static void OnDeferredDestroyTick(object? sender, EventArgs e)
        {
            if (IsTransitionInProgress())
            {
                return;
            }

            _deferredDestroyTimer?.Stop();
            var hosts = _deferredDestroyHosts.ToArray();
            _deferredDestroyHosts.Clear();
            foreach (var host in hosts)
            {
                host.FinishDeferredDestroy();
            }
        }

        private void FinishDeferredDestroy()
        {
            if (!_isDestroyDeferred)
            {
                return;
            }

            _isDestroyDeferred = false;
            var hwnd = _hwnd;
            HdrPerfLog.WriteTagged("HDRTRACE", $"ctrl={PerfOwnerId} destroy-finished hwnd=0x{hwnd.ToInt64():X} frame={_transitionTraceFrame}");
            _liveHosts.Remove(this);
            if (ReferenceEquals(_lastShownHost, this))
            {
                _lastShownHost = null;
            }
            _hasPresentedFrame = false;
            _hasPresentedAnyFrame = false;
            _deferredPresentTimer?.Stop();
            _isDeferredPresentQueued = false;
            _geometry = null;
            _appliedWindowRect = null;
            ReleaseDevice();
            if (hwnd != IntPtr.Zero)
            {
                DestroyWindow(hwnd);
            }
            _hwnd = IntPtr.Zero;
        }

        #endregion

        #region 切り替えの観測ログ（HDRTRACE）

        // 切り替えの前後で、子ウィンドウが実際に画面に出ているかを毎フレーム記録する。
        // 黒い画面が見える瞬間があれば、どの子ウィンドウも出ていないフレーム（onScreen=0）か、
        // 絵を出す前の子ウィンドウがいちばん上に乗っているフレームとして現れるはず。
        // 記録するのは、前のフレームから状態が変わったときだけにする。

        // 1 回のきっかけで記録を続けるフレーム数
        private const int TransitionTraceFrames = 90;

        private const uint GW_HWNDNEXT = 2;
        private const uint GW_CHILD = 5;

        private static int _transitionTraceRemaining;
        private static int _transitionTraceFrame;
        private static bool _isTransitionTraceHooked;
        private static string? _lastTransitionTraceState;

        private static bool IsTransitionTraceActive => _transitionTraceRemaining > 0;

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out Win32Rect lpRect);

        [DllImport("user32.dll")]
        private static extern int MapWindowPoints(IntPtr hWndFrom, IntPtr hWndTo, ref Win32Rect lpPoints, uint cPoints);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        /// <summary>
        /// 記録を始める。記録中に呼ばれたときは、そこから数え直して延ばす。
        /// </summary>
        private static void StartTransitionTrace(string trigger, HdrSwapChainHost host)
        {
            if (!IsTransitionTraceActive)
            {
                _transitionTraceFrame = 0;
                _lastTransitionTraceState = null;
            }

            _transitionTraceRemaining = TransitionTraceFrames;
            HdrPerfLog.WriteTagged("HDRTRACE", $"ctrl={host.PerfOwnerId} trace-start trigger={trigger} hwnd=0x{host._hwnd.ToInt64():X} frame={_transitionTraceFrame} {DescribeHostWindows()}");

            if (!_isTransitionTraceHooked)
            {
                CompositionTarget.Rendering += OnTransitionTraceRendering;
                _isTransitionTraceHooked = true;
            }
        }

        private static void OnTransitionTraceRendering(object? sender, EventArgs e)
        {
            _transitionTraceFrame++;
            var state = DescribeHostWindows();
            if (!string.Equals(state, _lastTransitionTraceState, StringComparison.Ordinal))
            {
                _lastTransitionTraceState = state;
                HdrPerfLog.WriteTagged("HDRTRACE", $"frame={_transitionTraceFrame} {state}");
            }

            _transitionTraceRemaining--;
            if (_transitionTraceRemaining <= 0)
            {
                HdrPerfLog.WriteTagged("HDRTRACE", $"trace-end frame={_transitionTraceFrame}");
                CompositionTarget.Rendering -= OnTransitionTraceRendering;
                _isTransitionTraceHooked = false;
            }
        }

        /// <summary>
        /// 子ウィンドウの状態を、親ウィンドウの中の重なり順（上から）に並べた文字列にする。
        /// ctrl: コントロールの id、wv: ウィンドウが表示状態か、r: 親ウィンドウの中での実際の位置と大きさ、
        /// ui: WPF 側で見えているか、shown: 絵を出した状態で表示されたことがあるか、held: 残している途中か、
        /// presented: 一度でも Present したか。
        /// </summary>
        private static string DescribeHostWindows()
        {
            var ordered = new List<HdrSwapChainHost>();
            var remaining = new List<HdrSwapChainHost>();
            foreach (var host in _liveHosts)
            {
                if (host._hwnd != IntPtr.Zero)
                {
                    remaining.Add(host);
                }
            }

            // 重なり順は親ウィンドウごとに決まるので、最初に見つかった親ウィンドウでたどる。
            var parent = remaining.Count > 0 ? remaining[0]._parentHwnd : IntPtr.Zero;
            if (parent != IntPtr.Zero)
            {
                for (var child = GetWindow(parent, GW_CHILD); child != IntPtr.Zero && remaining.Count > 0; child = GetWindow(child, GW_HWNDNEXT))
                {
                    var index = remaining.FindIndex(e => e._hwnd == child);
                    if (index >= 0)
                    {
                        ordered.Add(remaining[index]);
                        remaining.RemoveAt(index);
                    }
                }
            }

            // 親ウィンドウの下に見つからなかったもの（待避用のウィンドウに移されたものなど）は最後に並べる。
            remaining.Sort((a, b) => a.PerfOwnerId.CompareTo(b.PerfOwnerId));
            ordered.AddRange(remaining);

            var builder = new System.Text.StringBuilder();
            var onScreen = 0;
            foreach (var host in ordered)
            {
                var windowVisible = IsWindowVisible(host._hwnd);
                var actual = GetActualChildRect(host);
                var isOnScreen = windowVisible && GetParent(host._hwnd) == host._parentHwnd && actual is Int32Rect a && a.Width > 0 && a.Height > 0;
                if (isOnScreen)
                {
                    onScreen++;
                }

                // 画面に出ている子ウィンドウだけ、スワップチェーンの出し方を調べる。
                var mode = isOnScreen ? $" cm={host.DescribeCompositionMode()}" : string.Empty;
                builder.Append($" [ctrl={host.PerfOwnerId} hwnd=0x{host._hwnd.ToInt64():X} wv={(windowVisible ? 1 : 0)} r={FormatRect(actual)} ui={(host.IsVisible ? 1 : 0)} shown={(host._hasBeenShown ? 1 : 0)} held={(host._isHeld ? 1 : 0)} presented={(host._hasPresentedAnyFrame ? 1 : 0)}{mode}]");
            }

            return $"onScreen={onScreen}{builder}";
        }

        /// <summary>
        /// スワップチェーンの絵が、どの方法で画面に出ているか。
        /// Composed は DWM が合成している状態、Overlay は GPU の別の層（MPO）で重ねている状態になる。
        /// 後ろの数は、画面に出た最後の絵の番号。取れないときは理由を返す。
        /// </summary>
        private string DescribeCompositionMode()
        {
            if (_swapChain is null)
            {
                return "none";
            }

            try
            {
                using var media = _swapChain.QueryInterfaceOrNull<IDXGISwapChainMedia>();
                if (media is null)
                {
                    return "no-media";
                }

                var stats = media.FrameStatisticsMedia;
                return $"{stats.CompositionMode}/{stats.PresentCount}";
            }
            catch (SharpGen.Runtime.SharpGenException ex)
            {
                return $"hr=0x{ex.ResultCode.Code:X8}";
            }
            catch (Exception ex)
            {
                return ex.GetType().Name;
            }
        }

        /// <summary>
        /// 子ウィンドウの実際の位置と大きさ（親ウィンドウのクライアント座標）。
        /// _appliedWindowRect は要求した値なので、実際の値とずれていないかを見るのに使う。
        /// </summary>
        private static Int32Rect? GetActualChildRect(HdrSwapChainHost host)
        {
            if (host._hwnd == IntPtr.Zero || !GetWindowRect(host._hwnd, out var rect))
            {
                return null;
            }

            var parent = GetParent(host._hwnd);
            if (parent != IntPtr.Zero)
            {
                MapWindowPoints(IntPtr.Zero, parent, ref rect, 2);
            }

            return new Int32Rect(rect.left, rect.top, rect.right - rect.left, rect.bottom - rect.top);
        }

        private static string FormatRect(Int32Rect? rect)
        {
            return rect is Int32Rect r ? $"({r.X},{r.Y},{r.Width}x{r.Height})" : "none";
        }

        /// <summary>
        /// 子ウィンドウを残せなかった理由を記録する。
        /// 絵を出したことの無い子ウィンドウは残す対象ではないので、記録しない。
        /// </summary>
        private void TraceHoldRefused(string reason, string detail)
        {
            if (!_hasPresentedAnyFrame)
            {
                return;
            }

            HdrPerfLog.WriteTagged("HDRTRACE", $"ctrl={PerfOwnerId} hold-refused reason={reason} hwnd=0x{_hwnd.ToInt64():X} {detail} frame={_transitionTraceFrame}");
        }

        private void TraceWindowPosChanging(IntPtr hwnd, uint requestedFlags, string decision)
        {
            HdrPerfLog.WriteTagged("HDRTRACE", $"ctrl={PerfOwnerId} poschanging hwnd=0x{hwnd.ToInt64():X} flags=0x{requestedFlags:X} decision={decision} ui={IsVisible} shown={_hasBeenShown} held={_isHeld} presented={_hasPresentedAnyFrame} frame={_transitionTraceFrame}");
        }

        #endregion

        public long PresentBitmap(BitmapSource bitmap, Int32Rect? sourceRect = null, bool preferHdrPresentation = true, string? ultraHdrPayloadKey = null)
        {
            if (_isHeld && !_disposed)
            {
                // 残しておいた子ウィンドウに別の画像が来たときは、引き継ぎをやめて通常の表示に戻す。
                ReleaseHeldHost("new-request");
            }

            _isAwaitingFirstShow = true;
            _currentBitmap = bitmap;
            _currentSourceRect = sourceRect;
            _preferHdrPresentation = preferHdrPresentation;
            _currentUltraHdrPayloadKey = ultraHdrPayloadKey;
            _currentRequestId = unchecked(++_nextRequestId);

            if (_disposed || _hwnd == IntPtr.Zero || _device is null || _context is null)
            {
                Trace.WriteLine($"HDRDBG: PresentBitmap skipped disposed={_disposed}, hwndNull={_hwnd == IntPtr.Zero}, deviceNull={_device is null}, contextNull={_context is null}");
                ScheduleDeferredPresent("PresentBitmapSkipped");
                return _currentRequestId;
            }

            Trace.WriteLine($"HDRDBG: PresentBitmap request size={bitmap.PixelWidth}x{bitmap.PixelHeight}, format={bitmap.Format}, sourceRect={sourceRect?.ToString() ?? "null"}, preferHdr={_preferHdrPresentation}");
            try
            {
                PresentCurrentBitmap();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR: PresentBitmap failed. {ex.Message}");
            }
            return _currentRequestId;
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            Trace.WriteLine($"HDRDBG: OnRenderSizeChanged new={sizeInfo.NewSize.Width:0.##}x{sizeInfo.NewSize.Height:0.##}");

            if (_disposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            if (_currentBitmap is not null)
            {
                PresentCurrentBitmap();
            }
        }

        #region 表示位置

        /// <summary>
        /// 子ウィンドウの位置と、その中での画像の配置。
        /// 座標はすべて親ウィンドウのクライアント領域のデバイスピクセルで、
        /// 角の座標は子ウィンドウの左上を原点にした値になる。
        /// </summary>
        private readonly struct PresentationGeometry
        {
            public PresentationGeometry(Int32Rect window, int clipWidth, int clipHeight, Point topLeft, Point topRight, Point bottomLeft, int outputWidth, int outputHeight)
            {
                Window = window;
                ClipWidth = clipWidth;
                ClipHeight = clipHeight;
                TopLeft = topLeft;
                TopRight = topRight;
                BottomLeft = bottomLeft;
                OutputWidth = outputWidth;
                OutputHeight = outputHeight;
            }

            /// <summary>子ウィンドウの位置と大きさ。画面に見えている部分だけになる</summary>
            public Int32Rect Window { get; }

            /// <summary>切り抜き範囲の大きさ。子ウィンドウが取りうる最大の大きさになる</summary>
            public int ClipWidth { get; }
            public int ClipHeight { get; }

            /// <summary>画像の左上・右上・左下の角の位置</summary>
            public Point TopLeft { get; }
            public Point TopRight { get; }
            public Point BottomLeft { get; }

            /// <summary>ズームを含まないレイアウト上の大きさ。表示準備の判定に使う</summary>
            public int OutputWidth { get; }
            public int OutputHeight { get; }

            public bool IsWindowEmpty => Window.Width <= 0 || Window.Height <= 0;

            public static PresentationGeometry CreateEmpty(int outputWidth, int outputHeight)
            {
                return new PresentationGeometry(new Int32Rect(0, 0, 0, 0), 0, 0, default, default, default, outputWidth, outputHeight);
            }

            public bool IsSameAs(PresentationGeometry other)
            {
                const double epsilon = 0.01;
                return Window == other.Window
                    && ClipWidth == other.ClipWidth
                    && ClipHeight == other.ClipHeight
                    && OutputWidth == other.OutputWidth
                    && OutputHeight == other.OutputHeight
                    && (TopLeft - other.TopLeft).Length < epsilon
                    && (TopRight - other.TopRight).Length < epsilon
                    && (BottomLeft - other.BottomLeft).Length < epsilon;
            }
        }

        // D3D11 のテクスチャの一辺の上限
        private const int MaxSwapChainDimension = 16384;

        // 変化が止まってから追跡をやめるまでのフレーム数
        private const int GeometryTrackingIdleFrames = 8;

        private PresentationGeometry? _geometry;
        private Int32Rect? _appliedWindowRect;
        private bool _isGeometryTrackingHooked;
        private int _geometryTrackingIdleCount;
        private readonly List<Transform> _watchedTransforms = new();

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Rect { public int left; public int top; public int right; public int bottom; }

        [DllImport("user32.dll", SetLastError = false)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll", SetLastError = false)]
        private static extern bool GetClientRect(IntPtr hWnd, out Win32Rect lpRect);

        [DllImport("user32.dll", SetLastError = false)]
        private static extern bool InvalidateRect(IntPtr hWnd, ref Win32Rect lpRect, bool bErase);

        private const uint SWP_NOZORDER = 0x0004;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOCOPYBITS = 0x0100;

        protected override void OnWindowPositionChanged(System.Windows.Rect rcBoundingBox)
        {
            // base はレイアウト上の矩形にウィンドウを合わせるだけで、切り抜きを考えないので呼ばない。
            // 位置と大きさは UpdatePresentationGeometry() ですべて決める。
            UpdatePresentationGeometry();
        }

        /// <summary>
        /// ズーム・パンなどの変化を受けて、子ウィンドウの位置を追いかける。
        /// 変化はアニメーションで少しずつ進むことがあるので、止まるまで毎フレーム確認する。
        /// </summary>
        public void RequestGeometryUpdate()
        {
            if (_disposed || _hwnd == IntPtr.Zero)
            {
                return;
            }

            _geometryTrackingIdleCount = 0;
            if (_isGeometryTrackingHooked)
            {
                return;
            }

            CompositionTarget.Rendering += OnGeometryTrackingRendering;
            _isGeometryTrackingHooked = true;
        }

        private void StopGeometryTracking()
        {
            if (!_isGeometryTrackingHooked)
            {
                return;
            }

            CompositionTarget.Rendering -= OnGeometryTrackingRendering;
            _isGeometryTrackingHooked = false;
        }

        private void OnGeometryTrackingRendering(object? sender, EventArgs e)
        {
            if (_disposed || _hwnd == IntPtr.Zero)
            {
                StopGeometryTracking();
                return;
            }

            if (UpdatePresentationGeometry())
            {
                _geometryTrackingIdleCount = 0;
                return;
            }

            _geometryTrackingIdleCount++;
            if (_geometryTrackingIdleCount >= GeometryTrackingIdleFrames)
            {
                StopGeometryTracking();
            }
        }

        // 祖先の RenderTransform の変化を監視する。
        // ページ送りのスクロールなど、ここに通知が来ない変化もこれで拾う。
        private void WatchAncestorTransforms()
        {
            UnwatchAncestorTransforms();

            for (DependencyObject? current = this; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is UIElement element && element.RenderTransform is Transform transform && !transform.IsFrozen)
                {
                    transform.Changed += OnWatchedTransformChanged;
                    _watchedTransforms.Add(transform);
                }
            }
        }

        private void UnwatchAncestorTransforms()
        {
            foreach (var transform in _watchedTransforms)
            {
                transform.Changed -= OnWatchedTransformChanged;
            }
            _watchedTransforms.Clear();
        }

        private void OnWatchedTransformChanged(object? sender, EventArgs e)
        {
            RequestGeometryUpdate();
        }

        private void HdrSwapChainHost_Loaded(object sender, RoutedEventArgs e)
        {
            WatchAncestorTransforms();
            RequestGeometryUpdate();
        }

        private void HdrSwapChainHost_Unloaded(object sender, RoutedEventArgs e)
        {
            UnwatchAncestorTransforms();
            StopGeometryTracking();
        }

        /// <summary>
        /// 表示位置を計算し直し、変わっていれば描き直す。
        /// </summary>
        /// <returns>表示位置が変わったとき true</returns>
        private bool UpdatePresentationGeometry()
        {
            if (_disposed || _hwnd == IntPtr.Zero || _isHeld)
            {
                return false;
            }

            if (!TryComputePresentationGeometry(out var geometry))
            {
                return false;
            }

            if (_geometry is PresentationGeometry current && current.IsSameAs(geometry))
            {
                return false;
            }

            _geometry = geometry;

            if (_currentBitmap is not null && _device is not null && _context is not null)
            {
                // 描き直しの中でウィンドウも動かす。
                PresentCurrentBitmap(syncInterval: 0);
            }
            else
            {
                ApplyWindowRect(geometry);
            }

            return true;
        }

        /// <summary>
        /// 子ウィンドウの位置と、その中での画像の配置を計算する。
        /// 子ウィンドウは、画像のうち祖先の切り抜きと親ウィンドウの範囲に収まる部分だけにする。
        /// こうすると、ウィンドウがビューの外にはみ出さず、極端にズームしても大きくなりすぎない。
        /// </summary>
        private bool TryComputePresentationGeometry(out PresentationGeometry geometry)
        {
            geometry = default;

            if (_parentHwnd == IntPtr.Zero || ActualWidth <= 0.0 || ActualHeight <= 0.0)
            {
                return false;
            }

            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget is null || source.RootVisual is not Visual root)
            {
                return false;
            }

            var toDevice = source.CompositionTarget.TransformToDevice;
            if (VisualTreeHelper.GetTransform(root) is Transform rootTransform)
            {
                toDevice = rootTransform.Value * toDevice;
            }

            GeneralTransform toRoot;
            try
            {
                toRoot = TransformToAncestor(root);
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            // 画像の縦横比を保ったまま、コントロールの中央に収めた矩形
            var hostWidth = ActualWidth;
            var hostHeight = ActualHeight;
            var imageX = 0.0;
            var imageY = 0.0;
            var imageWidth = hostWidth;
            var imageHeight = hostHeight;
            var (sampledWidth, sampledHeight) = GetSampledSize();
            if (sampledWidth > 0 && sampledHeight > 0)
            {
                var sampledAspect = sampledWidth / (double)sampledHeight;
                var hostAspect = hostWidth / hostHeight;
                if (Math.Abs(sampledAspect - hostAspect) > 0.0001)
                {
                    if (sampledAspect > hostAspect)
                    {
                        imageHeight = hostWidth / sampledAspect;
                        imageY = (hostHeight - imageHeight) * 0.5;
                    }
                    else
                    {
                        imageWidth = hostHeight * sampledAspect;
                        imageX = (hostWidth - imageWidth) * 0.5;
                    }
                }
            }

            Point ToDevice(Point point) => toDevice.Transform(toRoot.Transform(point));

            var topLeft = ToDevice(new Point(imageX, imageY));
            var topRight = ToDevice(new Point(imageX + imageWidth, imageY));
            var bottomLeft = ToDevice(new Point(imageX, imageY + imageHeight));
            var bottomRight = ToDevice(new Point(imageX + imageWidth, imageY + imageHeight));

            var imageBounds = new Rect(topLeft, topRight);
            imageBounds.Union(bottomLeft);
            imageBounds.Union(bottomRight);

            // 切り抜き範囲は、親ウィンドウのクライアント領域から始めて、祖先の切り抜きと重ねていく。
            if (!GetClientRect(_parentHwnd, out var clientRect))
            {
                return false;
            }

            var clip = new Rect(0, 0, Math.Max(0, clientRect.right - clientRect.left), Math.Max(0, clientRect.bottom - clientRect.top));
            for (DependencyObject? current = this; current is not null && !clip.IsEmpty; current = VisualTreeHelper.GetParent(current))
            {
                if (current is not Visual visual)
                {
                    break;
                }

                var clipBounds = VisualTreeHelper.GetClip(visual)?.Bounds;
                if (clipBounds is null && visual is UIElement element && element.ClipToBounds)
                {
                    clipBounds = new Rect(element.RenderSize);
                }

                if (clipBounds is Rect bounds)
                {
                    if (bounds.IsEmpty)
                    {
                        clip = Rect.Empty;
                        break;
                    }

                    var rootBounds = ReferenceEquals(visual, root) ? bounds : visual.TransformToAncestor(root).TransformBounds(bounds);
                    rootBounds.Transform(toDevice);
                    clip.Intersect(rootBounds);
                }

                if (ReferenceEquals(current, root))
                {
                    break;
                }
            }

            var layoutSize = toDevice.Transform(new Vector(hostWidth, hostHeight));
            var outputWidth = Math.Max(1, (int)Math.Ceiling(Math.Abs(layoutSize.X)));
            var outputHeight = Math.Max(1, (int)Math.Ceiling(Math.Abs(layoutSize.Y)));

            var visible = imageBounds;
            visible.Intersect(clip);
            if (clip.IsEmpty || visible.IsEmpty)
            {
                geometry = PresentationGeometry.CreateEmpty(outputWidth, outputHeight);
                return true;
            }

            var left = (int)Math.Round(visible.Left);
            var top = (int)Math.Round(visible.Top);
            var right = (int)Math.Round(visible.Right);
            var bottom = (int)Math.Round(visible.Bottom);
            var width = Math.Min(MaxSwapChainDimension, right - left);
            var height = Math.Min(MaxSwapChainDimension, bottom - top);
            if (width <= 0 || height <= 0)
            {
                geometry = PresentationGeometry.CreateEmpty(outputWidth, outputHeight);
                return true;
            }

            var origin = new Vector(left, top);
            geometry = new PresentationGeometry(
                new Int32Rect(left, top, width, height),
                Math.Min(MaxSwapChainDimension, (int)Math.Round(clip.Width)),
                Math.Min(MaxSwapChainDimension, (int)Math.Round(clip.Height)),
                topLeft - origin,
                topRight - origin,
                bottomLeft - origin,
                outputWidth,
                outputHeight);
            return true;
        }

        private (int Width, int Height) GetSampledSize()
        {
            var bitmap = _currentBitmap;
            if (bitmap is null || bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
            {
                return (0, 0);
            }

            var sourceRect = NormalizeSourceRect(_currentSourceRect, bitmap.PixelWidth, bitmap.PixelHeight);
            return (sourceRect?.Width ?? bitmap.PixelWidth, sourceRect?.Height ?? bitmap.PixelHeight);
        }

        /// <summary>
        /// 子ウィンドウを指定の位置に動かす。
        /// 元いた場所は親ウィンドウに描き直してもらい、黒い跡が残らないようにする。
        /// </summary>
        private void ApplyWindowRect(PresentationGeometry geometry)
        {
            if (_hwnd == IntPtr.Zero)
            {
                return;
            }

            if (_isHeld)
            {
                return;
            }

            var rect = geometry.Window;
            if (_appliedWindowRect is Int32Rect applied && applied == rect)
            {
                return;
            }

            // 見えなくなる方向の変化なら、次の画像が出るまでいまの位置で残しておく。
            if (geometry.IsWindowEmpty && TryBeginHold("empty-rect"))
            {
                return;
            }

            Trace.WriteLine($"HDRDBG: ApplyWindowRect pos=({rect.X},{rect.Y}) size={rect.Width}x{rect.Height}, hwnd=0x{_hwnd.ToInt64():X}, shown={_hasBeenShown}, latest={ReferenceEquals(_lastShownHost, this)}");
            if (IsTransitionTraceActive)
            {
                HdrPerfLog.WriteTagged("HDRTRACE", $"ctrl={PerfOwnerId} apply-rect hwnd=0x{_hwnd.ToInt64():X} from={FormatRect(_appliedWindowRect)} to={FormatRect(rect)} windowVisible={IsWindowVisible(_hwnd)} ui={IsVisible} frame={_transitionTraceFrame}");
            }
            var previousRect = _appliedWindowRect;

            // WndProc の WM_WINDOWPOSCHANGING でこの値を使うので、SetWindowPos より先に更新する。
            _appliedWindowRect = rect;
            SetWindowPos(_hwnd, IntPtr.Zero, rect.X, rect.Y, Math.Max(0, rect.Width), Math.Max(0, rect.Height), SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOCOPYBITS);

            if (previousRect is Int32Rect previous && previous.Width > 0 && previous.Height > 0 && _parentHwnd != IntPtr.Zero)
            {
                var invalid = new Win32Rect()
                {
                    left = previous.X,
                    top = previous.Y,
                    right = previous.X + previous.Width,
                    bottom = previous.Y + previous.Height,
                };
                InvalidateRect(_parentHwnd, ref invalid, false);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINDOWPOS
        {
            public IntPtr hwnd;
            public IntPtr hwndInsertAfter;
            public int x;
            public int y;
            public int cx;
            public int cy;
            public uint flags;
        }

        private const int WM_WINDOWPOSCHANGING = 0x0046;
        private const int WM_WINDOWPOSCHANGED = 0x0047;
        private const uint SWP_SHOWWINDOW = 0x0040;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;

        protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_WINDOWPOSCHANGING && lParam != IntPtr.Zero)
            {
                // HwndHost は WM_WINDOWPOSCHANGING で、ウィンドウの位置と大きさを
                // レイアウト上の矩形にズームをかけただけのもの（切り抜き前）に書き換えてしまう。
                // そうなると描いた内容とウィンドウの位置がずれ、黒い領域やタイトルバーへのはみ出しが起きる。
                // ここで base を呼ばずに、自分で計算した位置と大きさを入れる。
                // まだ位置が決まっていないときは 0x0 にして、何も見えないようにする。
                var rect = _appliedWindowRect ?? new Int32Rect(0, 0, 0, 0);
                var windowPos = Marshal.PtrToStructure<WINDOWPOS>(lParam);

                // コンテナが隠れると、HwndHost は子ウィンドウも隠そうとする。
                // 表示中なら隠さずに残し、次の画像が出てから隠す。
                var requestedFlags = windowPos.flags;
                if ((windowPos.flags & SWP_HIDEWINDOW) != 0)
                {
                    string decision;
                    if (!_isHeld && !_disposed && IsVisible)
                    {
                        // HwndHost の ShowWindowAsync は後から届くので、作った直後の Hidden のときの要求が
                        // 表示されたあとに届くことがある。いまは見えているはずなので、古い要求として無視する。
                        windowPos.flags &= ~SWP_HIDEWINDOW;
                        Trace.WriteLine($"HDRHOLD: stale hide ignored hwnd=0x{hwnd.ToInt64():X}");
                        decision = "stale-ignored";
                    }
                    else if (_isHeld)
                    {
                        windowPos.flags &= ~SWP_HIDEWINDOW;
                        decision = "kept-held";
                    }
                    else if (TryBeginHold("hide"))
                    {
                        windowPos.flags &= ~SWP_HIDEWINDOW;
                        decision = "hold-begun";
                    }
                    else
                    {
                        decision = "hidden";
                    }

                    TraceWindowPosChanging(hwnd, requestedFlags, decision);
                }
                else if ((windowPos.flags & SWP_SHOWWINDOW) != 0)
                {
                    TraceWindowPosChanging(hwnd, requestedFlags, "show");
                }

                var target = new Int32Rect(rect.X, rect.Y, Math.Max(0, rect.Width), Math.Max(0, rect.Height));
                if (GetActualChildRect(this) is Int32Rect actual && actual == target)
                {
                    // 位置も大きさも変わらないときは、動かさない。
                    // 隠す要求を止めたときなどに SWP_NOCOPYBITS を付けて同じ位置に置き直すと、
                    // 中身を捨てる指示になる。表示中の画像の領域が一瞬黒くなる原因の候補なので避ける。
                    windowPos.flags |= SWP_NOMOVE | SWP_NOSIZE;
                }
                else
                {
                    windowPos.x = target.X;
                    windowPos.y = target.Y;
                    windowPos.cx = target.Width;
                    windowPos.cy = target.Height;
                    windowPos.flags &= ~(SWP_NOMOVE | SWP_NOSIZE);
                    windowPos.flags |= SWP_NOCOPYBITS;
                }

                Marshal.StructureToPtr(windowPos, lParam, false);
                handled = true;
                return IntPtr.Zero;
            }

            if (msg == WM_WINDOWPOSCHANGED && lParam != IntPtr.Zero)
            {
                var changed = Marshal.PtrToStructure<WINDOWPOS>(lParam);
                if ((changed.flags & (SWP_HIDEWINDOW | SWP_SHOWWINDOW)) != 0)
                {
                    // 表示と非表示が、実際にどちらで決まったか。
                    HdrPerfLog.WriteTagged("HDRTRACE", $"ctrl={PerfOwnerId} poschanged hwnd=0x{hwnd.ToInt64():X} flags=0x{changed.flags:X} rect=({changed.x},{changed.y},{changed.cx}x{changed.cy}) windowVisible={IsWindowVisible(hwnd)} held={_isHeld}");
                }
            }

            return base.WndProc(hwnd, msg, wParam, lParam, ref handled);
        }

        #endregion

        private void PresentCurrentBitmap(int syncInterval = 1)
        {
            try
            {
                var watch = Stopwatch.StartNew();
                var perfStart = HdrPerfLog.Now;
                var bitmap = _currentBitmap;
                if (bitmap is null || _hwnd == IntPtr.Zero || _device is null || _context is null)
                {
                    Trace.WriteLine($"HDRDBG: PresentCurrentBitmap skipped bitmapNull={bitmap is null}, hwndNull={_hwnd == IntPtr.Zero}, deviceNull={_device is null}, contextNull={_context is null}");
                    return;
                }

                if (_isHeld)
                {
                    // 残しているあいだは、最後に出した絵をそのまま見せておく。
                    return;
                }

                if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
                {
                    return;
                }

                EnsureSourceTexture(bitmap);
                var perfTexture = HdrPerfLog.Now;
                if (_sourceTexture is null)
                {
                    return;
                }

                var sourceRect = NormalizeSourceRect(_currentSourceRect, bitmap.PixelWidth, bitmap.PixelHeight);
                var presentWidth = sourceRect?.Width ?? bitmap.PixelWidth;
                var presentHeight = sourceRect?.Height ?? bitmap.PixelHeight;

                // 表示位置はその都度計算し直す。まだ計算できないときは、ウィンドウを 0x0 にしておく。
                var geometry = TryComputePresentationGeometry(out var computed)
                    ? computed
                    : PresentationGeometry.CreateEmpty(presentWidth, presentHeight);

                // 見えなくなるときは、描き直す前に止める。描き直すとスワップチェーンの中身が変わってしまう。
                if (geometry.IsWindowEmpty && TryBeginHold("empty-rect"))
                {
                    return;
                }

                _geometry = geometry;

                // 一度絵を出した子ウィンドウが見えない位置に移るときは、描き直さずにウィンドウを 0x0 にするだけにする。
                // 描き直して Present すると、0x0 になる前の一瞬その絵が出てしまうことがある。
                // まだ絵を出していない子ウィンドウは、表示準備の判定のために従来どおり描く。
                if (geometry.IsWindowEmpty && _hasPresentedAnyFrame)
                {
                    ApplyWindowRect(geometry);
                    return;
                }

                var perfSwapChainStart = HdrPerfLog.Now;
                var swapChainBefore = _swapChain;
                EnsureSwapChain(Math.Max(1, geometry.Window.Width), Math.Max(1, geometry.Window.Height), geometry.ClipWidth, geometry.ClipHeight);
                var perfSwapChainEnd = HdrPerfLog.Now;
                if (_swapChain is null)
                {
                    Trace.WriteLine("HDRDBG: PresentCurrentBitmap aborted because swapchain is null after EnsureSwapChain.");
                    ApplyWindowRect(geometry);
                    return;
                }

                using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                var backBufferDesc = backBuffer.Description;

                // 表示準備の判定には、ズームで変わらないレイアウト上の大きさを渡す。
                var outputWidth = geometry.OutputWidth;
                var outputHeight = geometry.OutputHeight;

                string renderPath;
                if (_isShaderPipelineAvailable && TryRenderWithShader(backBuffer, sourceRect, bitmap.PixelWidth, bitmap.PixelHeight, geometry))
                {
                    // Shader path rendered.
                    renderPath = _currentUltraHdrPayload is null
                        ? "shader-scrgb"
                        : "shader-ultrahdr";
                }
                else
                {
                    // シェーダーが使えないときは拡大縮小せずに左上へ写すだけになる。
                    var rect = sourceRect ?? new Int32Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight);
                    var copyWidth = Math.Min(rect.Width, (int)backBufferDesc.Width);
                    var copyHeight = Math.Min(rect.Height, (int)backBufferDesc.Height);
                    var box = new Box(rect.X, rect.Y, 0, rect.X + copyWidth, rect.Y + copyHeight, 1);
                    _context.CopySubresourceRegion(backBuffer, 0, 0, 0, 0, _sourceTexture, 0, box);

                    _lastRenderedViewportWidth = copyWidth;
                    _lastRenderedViewportHeight = copyHeight;
                    renderPath = "copy-fallback";
                }

                var perfRendered = HdrPerfLog.Now;
                LogRenderPathTransition(renderPath, outputWidth, outputHeight, sourceRect);
                LogAspectDiagnostics(bitmap, sourceRect, outputWidth, outputHeight);

                // ウィンドウを先に正しい大きさにしてから Present する。
                // 先に Present すると、その絵は動かす前の大きさ（最初は 0x0）のウィンドウに向けたものになり、
                // 大きくなったウィンドウには次の Present まで中身が無く、黒く見えてしまう。
                var perfPresentStart = HdrPerfLog.Now;
                ApplyWindowRect(geometry);
                _swapChain.Present((uint)syncInterval, PresentFlags.None);
                var perfPresented = HdrPerfLog.Now;

                // 残している子ウィンドウを隠すときに、この絵が画面に出たかを確かめるのに使う。
                _lastPresentId = _swapChain.LastPresentCount;
                _lastPresentAt = perfPresented;
                _isLastPresentOnScreen = false;
                if (IsTransitionTraceActive)
                {
                    HdrPerfLog.WriteTagged("HDRTRACE", $"ctrl={PerfOwnerId} present hwnd=0x{_hwnd.ToInt64():X} rect={FormatRect(_appliedWindowRect)} sync={syncInterval} id={_lastPresentId} frame={_transitionTraceFrame}");
                }
                if (_perfPresentCount < PerfPresentLogLimit)
                {
                    _perfPresentCount++;
                    HdrPerfLog.Write(
                        $"ctrl={PerfOwnerId} present n={_perfPresentCount} sinceCreate={HdrPerfLog.Ms(_perfCreatedAt, perfStart):0.0} " +
                        $"texture={HdrPerfLog.Ms(perfStart, perfTexture):0.0} upload={_lastUploadMode} " +
                        $"swapchain={HdrPerfLog.Ms(perfSwapChainStart, perfSwapChainEnd):0.0} swapchainCreated={!ReferenceEquals(swapChainBefore, _swapChain)} " +
                        $"render={HdrPerfLog.Ms(perfSwapChainEnd, perfRendered):0.0} present={HdrPerfLog.Ms(perfPresentStart, perfPresented):0.0} " +
                        $"total={HdrPerfLog.Ms(perfStart, perfPresented):0.0} path={renderPath}");
                }
                _hasPresentedAnyFrame = true;
                NotifyFrameMaybeShown();
                _deferredPresentRetryCount = 0;
                _isDeferredPresentQueued = false;
                _deferredPresentTimer?.Stop();
                Trace.WriteLine($"HDR: PresentCurrentBitmap done request={_currentRequestId}, elapsed={watch.ElapsedMilliseconds}ms, uploadMode={_lastUploadMode}, cache={_lastUploadCacheInfo}");
                FramePresented?.Invoke(this, new HdrFramePresentedEventArgs(bitmap, _currentRequestId, outputWidth, outputHeight));
                if (!_hasPresentedFrame)
                {
                    var isReadyToShow = IsReadyToShowFirstFrame();
                    if (isReadyToShow)
                    {
                        _hasPresentedFrame = true;
                        Trace.WriteLine($"HDRDBG: FirstFramePresented result={_lastColorSpaceApplyResult}, preferHdr={_preferHdrPresentation}");
                        FirstFramePresented?.Invoke(this, EventArgs.Empty);
                    }
                    else
                    {
                        Trace.WriteLine($"HDRDBG: FirstFramePresented deferred result={_lastColorSpaceApplyResult}, preferHdr={_preferHdrPresentation}");
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR: PresentCurrentBitmap failed. {ex.Message}");
                ScheduleDeferredPresent("PresentCurrentBitmapFailed");
            }
        }

        private void ScheduleDeferredPresent(string reason)
        {
            if (_disposed)
            {
                return;
            }

            if (_deferredPresentRetryCount >= MaxDeferredPresentRetries)
            {
                return;
            }

            _deferredPresentReason = reason;
            EnsureDeferredPresentTimer();

            if (_deferredPresentTimer is null)
            {
                return;
            }

            if (_isDeferredPresentQueued)
            {
                return;
            }

            _isDeferredPresentQueued = true;
            _deferredPresentTimer.Start();
        }

        private void EnsureDeferredPresentTimer()
        {
            if (_deferredPresentTimer is not null)
            {
                return;
            }

            _deferredPresentTimer = new DispatcherTimer(DeferredPresentRetryInterval, DispatcherPriority.Render, OnDeferredPresentTimerTick, Dispatcher);
            _deferredPresentTimer.Stop();
        }

        private void OnDeferredPresentTimerTick(object? sender, EventArgs e)
        {
            _deferredPresentTimer?.Stop();
            _isDeferredPresentQueued = false;

            if (_disposed || _currentBitmap is null)
            {
                return;
            }

            if (_hwnd == IntPtr.Zero || _device is null || _context is null)
            {
                _deferredPresentRetryCount++;
                Trace.WriteLine($"HDRDBG: DeferredPresent retry={_deferredPresentRetryCount}/{MaxDeferredPresentRetries}, reason={_deferredPresentReason}, hwndNull={_hwnd == IntPtr.Zero}, deviceNull={_device is null}, contextNull={_context is null}");

                if (_deferredPresentRetryCount >= MaxDeferredPresentRetries)
                {
                    Trace.WriteLine($"HDRDBG: DeferredPresent give up reason={_deferredPresentReason}");
                    return;
                }

                ScheduleDeferredPresent("DeferredNotReady");
                return;
            }

            Trace.WriteLine($"HDRDBG: DeferredPresent execute reason={_deferredPresentReason}");
            PresentCurrentBitmap();
        }

        // WPF の論理座標から、親ウィンドウのデバイスピクセルへの変換。
        private Matrix? GetTransformToDevice()
        {
            return PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice;
        }

        private void LogRenderPathTransition(string renderPath, int outputWidth, int outputHeight, Int32Rect? sourceRect)
        {
            if (_lastLoggedRenderPath == renderPath)
            {
                return;
            }

            _lastLoggedRenderPath = renderPath;
            Trace.WriteLine(
                $"HDRPATH: mode={renderPath}, request={_currentRequestId}, output={outputWidth}x{outputHeight}, sourceRect={(sourceRect?.ToString() ?? "null")}, " +
                $"preferHdr={_preferHdrPresentation}, colorSpace={_lastColorSpaceApplyResult}, shader={_isShaderPipelineAvailable}");
        }

        private void LogAspectDiagnostics(BitmapSource bitmap, Int32Rect? sourceRect, int outputWidth, int outputHeight)
        {
            var sourceWidth = sourceRect?.Width ?? bitmap.PixelWidth;
            var sourceHeight = sourceRect?.Height ?? bitmap.PixelHeight;

            var sourceAspect = GetAspect(sourceWidth, sourceHeight);
            var outputAspect = GetAspect(outputWidth, outputHeight);
            var renderedViewportAspect = GetAspect((int)Math.Round(_lastRenderedViewportWidth), (int)Math.Round(_lastRenderedViewportHeight));

            var viewportWidth = 0;
            var viewportHeight = 0;
            if (GetTransformToDevice() is Matrix transform && ActualWidth > 0.0 && ActualHeight > 0.0)
            {
                var viewport = transform.Transform(new System.Windows.Point(ActualWidth, ActualHeight));
                viewportWidth = Math.Max(1, (int)Math.Ceiling(viewport.X));
                viewportHeight = Math.Max(1, (int)Math.Ceiling(viewport.Y));
            }

            var viewportAspect = GetAspect(viewportWidth, viewportHeight);
            var sourceOutputRatioError = GetRelativeAspectError(sourceAspect, outputAspect);
            var sourceRenderedRatioError = GetRelativeAspectError(sourceAspect, renderedViewportAspect > 0.0 ? renderedViewportAspect : outputAspect);
            var outputViewportRatioError = GetRelativeAspectError(outputAspect, viewportAspect);

            var currentTuple = (sourceWidth, sourceHeight, outputWidth, outputHeight);
            var isTupleChanged = _lastLoggedAspectTuple != currentTuple;
            var isMismatch = sourceRenderedRatioError >= AspectMismatchWarnThreshold;
            if (isTupleChanged || isMismatch)
            {
                _lastLoggedAspectTuple = currentTuple;
                Trace.WriteLine(
                    $"HDRCHK: host={RuntimeHelpers.GetHashCode(this)}, request={_currentRequestId}, src={sourceWidth}x{sourceHeight}, " +
                    $"output={outputWidth}x{outputHeight}, viewport={(viewportWidth > 0 && viewportHeight > 0 ? $"{viewportWidth}x{viewportHeight}" : "unknown")}, " +
                    $"renderViewport={_lastRenderedViewportWidth:F2}x{_lastRenderedViewportHeight:F2}, " +
                    $"srcAspect={sourceAspect:F6}, outAspect={outputAspect:F6}, renderAspect={renderedViewportAspect:F6}, viewportAspect={viewportAspect:F6}, " +
                    $"srcOutErr={sourceOutputRatioError:F4}, srcRenderErr={sourceRenderedRatioError:F4}, outViewportErr={outputViewportRatioError:F4}, sourceRect={(sourceRect?.ToString() ?? "null")}, preferHdr={_preferHdrPresentation}");
            }

            if (isMismatch)
            {
                Trace.WriteLine(
                    $"HDRCHK: aspect-mismatch-warning host={RuntimeHelpers.GetHashCode(this)}, request={_currentRequestId}, " +
                    $"src={sourceWidth}x{sourceHeight}, output={outputWidth}x{outputHeight}, renderViewport={_lastRenderedViewportWidth:F2}x{_lastRenderedViewportHeight:F2}, ratioErr={sourceRenderedRatioError:F4}, threshold={AspectMismatchWarnThreshold:F4}");
            }
        }

        private static double GetAspect(int width, int height)
        {
            if (width <= 0 || height <= 0)
            {
                return 0.0;
            }

            return width / (double)height;
        }

        private static double GetRelativeAspectError(double expectedAspect, double actualAspect)
        {
            if (expectedAspect <= 0.0 || actualAspect <= 0.0)
            {
                return 0.0;
            }

            return Math.Abs(expectedAspect - actualAspect) / expectedAspect;
        }

        private bool IsReadyToShowFirstFrame()
        {
            if (!_preferHdrPresentation)
            {
                return true;
            }

            return _lastColorSpaceApplyResult == ColorSpaceApplyResult.Hdr10
                || _lastColorSpaceApplyResult == ColorSpaceApplyResult.HdrScRgb;
        }

        private bool TryRenderWithShader(ID3D11Texture2D backBuffer, Int32Rect? sourceRect, int sourceWidth, int sourceHeight, PresentationGeometry geometry)
        {
            if (_context is null || _device is null || _sourceShaderResourceView is null || _vertexShader is null || _pixelShader is null || _pixelConstantBuffer is null || _samplerState is null)
            {
                return false;
            }

            try
            {
                var watch = Stopwatch.StartNew();
                var u0 = 0.0f;
                var v0 = 0.0f;
                var u1 = 1.0f;
                var v1 = 1.0f;

                if (sourceRect.HasValue)
                {
                    var rect = sourceRect.Value;
                    u0 = rect.X / (float)sourceWidth;
                    v0 = rect.Y / (float)sourceHeight;
                    u1 = (rect.X + rect.Width) / (float)sourceWidth;
                    v1 = (rect.Y + rect.Height) / (float)sourceHeight;
                }

                using var rtv = _device.CreateRenderTargetView(backBuffer, null);

                _context.OMSetRenderTargets(rtv, null);

                // バッファは子ウィンドウより大きいことがあり、左上の子ウィンドウ分だけを使う。
                var viewportWidth = Math.Max(1, geometry.Window.Width);
                var viewportHeight = Math.Max(1, geometry.Window.Height);

                // 子ウィンドウ内の位置 (0〜1) から、画像内の位置 (0〜1) への対応を求める。
                // 画像の角の座標から逆算するので、回転や反転があっても正しく描ける。
                // 極端にズームしても、頂点座標が大きくならず精度が落ちにくい。
                var mapOrigin = new Vector4(-1.0f, -1.0f, 0.0f, 0.0f);
                var mapAxisY = Vector4.Zero;
                if (!geometry.IsWindowEmpty)
                {
                    var axisX = geometry.TopRight - geometry.TopLeft;
                    var axisY = geometry.BottomLeft - geometry.TopLeft;
                    var det = axisX.X * axisY.Y - axisX.Y * axisY.X;
                    if (Math.Abs(det) > 1e-9)
                    {
                        var tlx = geometry.TopLeft.X;
                        var tly = geometry.TopLeft.Y;
                        var s0 = (axisY.Y * -tlx - axisY.X * -tly) / det;
                        var t0 = (-axisX.Y * -tlx + axisX.X * -tly) / det;
                        var dsdx = viewportWidth * axisY.Y / det;
                        var dtdx = viewportWidth * -axisX.Y / det;
                        var dsdy = viewportHeight * -axisY.X / det;
                        var dtdy = viewportHeight * axisX.X / det;
                        mapOrigin = new Vector4((float)s0, (float)t0, (float)dsdx, (float)dtdx);
                        mapAxisY = new Vector4((float)dsdy, (float)dtdy, 0.0f, 0.0f);
                    }

                    _lastRenderedViewportWidth = (float)axisX.Length;
                    _lastRenderedViewportHeight = (float)axisY.Length;
                }

                _context.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 0f));
                _context.RSSetViewports(new[] { new Viewport(0.0f, 0.0f, viewportWidth, viewportHeight, 0.0f, 1.0f) });
                _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

                _context.VSSetShader(_vertexShader);
                _context.PSSetShader(_pixelShader);

                var constants = new PixelShaderConstants()
                {
                    UvRect = new Vector4(u0, v0, u1, v1),
                    MapOrigin = mapOrigin,
                    MapAxisY = mapAxisY,
                    OutputParams = new Vector4(
                        _useHdr10Output ? 1.0f : 0.0f,
                        _paperWhiteNits,
                        _applySdrToneMap ? 1.0f : 0.0f,
                        _isSourceTextureBgra8 ? 1.0f : 0.0f),
                    GainParams0 = _currentUltraHdrPayload is null
                        ? Vector4.Zero
                        : new Vector4(
                            (float)_currentUltraHdrPayload.GainMapMin,
                            (float)_currentUltraHdrPayload.GainMapMax,
                            (float)Math.Max(_currentUltraHdrPayload.Gamma, 0.0001),
                            (float)_currentUltraHdrPayload.OffsetSdr),
                    GainParams1 = _currentUltraHdrPayload is null
                        ? Vector4.Zero
                        : new Vector4(
                            (float)_currentUltraHdrPayload.OffsetHdr,
                            1.0f,
                            0.0f,
                            0.0f),
                };
                _context.UpdateSubresource(in constants, _pixelConstantBuffer, 0, 0, 0, null);
                _context.PSSetConstantBuffer(0, _pixelConstantBuffer);

                _context.PSSetShaderResource(0, _sourceShaderResourceView);
                if (_gainShaderResourceView is not null)
                {
                    _context.PSSetShaderResource(1, _gainShaderResourceView);
                }
                else
                {
                    _context.PSSetShaderResources(1, Array.Empty<ID3D11ShaderResourceView>());
                }
                _context.PSSetSamplers(0, new[] { _samplerState });
                _context.Draw(3, 0);

                // Unbind SRV to avoid lifetime hazards when source texture is recreated.
                _context.PSSetShaderResources(0, Array.Empty<ID3D11ShaderResourceView>());
                _context.PSSetShaderResources(1, Array.Empty<ID3D11ShaderResourceView>());

                if (!_isShaderRenderLogged)
                {
                    _isShaderRenderLogged = true;
                    Trace.WriteLine("HDR: Shader render succeeded.");
                }

                Trace.WriteLine($"HDR: Shader render frame elapsed={watch.ElapsedMilliseconds}ms, ultraHdr={_currentUltraHdrPayload is not null}, hdr10={_useHdr10Output}");

                return true;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR: Shader render failed. Fallback to copy path. {ex.Message}");
                return false;
            }
        }

        private void InitializeShaderPipeline()
        {
            _isShaderPipelineAvailable = false;
            _perfShaderCompileMs = 0.0;

            if (!EnableExperimentalShaderPath)
            {
                Trace.WriteLine("HDR: Experimental shader path disabled. Using copy fallback path.");
                return;
            }

            if (_device is null)
            {
                return;
            }

            // シェーダーとサンプラーは全ホストで共有する。定数バッファは描画ごとに中身を書き換えるので、ホストごとに持つ。
            var shared = GetOrCreateSharedShaderPipeline(_device, out _perfShaderCompileMs);
            if (shared is null)
            {
                return;
            }

            try
            {
                _vertexShader = shared.VertexShader;
                _pixelShader = shared.PixelShader;
                _samplerState = shared.SamplerState;

                var constantBufferDesc = new BufferDescription(
                    (uint)Marshal.SizeOf<PixelShaderConstants>(),
                    BindFlags.ConstantBuffer,
                    ResourceUsage.Default,
                    CpuAccessFlags.None,
                    ResourceOptionFlags.None,
                    0);
                _pixelConstantBuffer = _device.CreateBuffer(constantBufferDesc, (SubresourceData?)null);

                _isShaderPipelineAvailable = _pixelConstantBuffer is not null;
                Trace.WriteLine($"HDR: Shader pipeline initialization result={_isShaderPipelineAvailable}, sharedCompiled={_perfShaderCompileMs > 0.0}");
            }
            catch (Exception ex)
            {
                _isShaderPipelineAvailable = false;
                Trace.WriteLine($"HDR: Shader pipeline initialization failed. {ex.Message}");
            }
        }

        /// <summary>
        /// 共有のシェーダーを返す。まだ無ければ、ここでコンパイルして作る。
        /// compileMs には、今回コンパイルしたときだけその時間が入る（作り済みなら 0）。
        /// </summary>
        private static SharedShaderPipeline? GetOrCreateSharedShaderPipeline(ID3D11Device device, out double compileMs)
        {
            compileMs = 0.0;
            lock (_sharedDeviceLock)
            {
                // 共有のシェーダーは共有のデバイスで作ったものだけを使い回す。
                if (!ReferenceEquals(device, _sharedDevice))
                {
                    Trace.WriteLine("HDR: Shader pipeline skipped because the device is not the shared device.");
                    return null;
                }

                if (_sharedShaderPipeline is null)
                {
                    var start = HdrPerfLog.Now;
                    _sharedShaderPipeline = CreateSharedShaderPipeline(device);
                    compileMs = HdrPerfLog.Since(start);
                }

                return _sharedShaderPipeline;
            }
        }

        private static SharedShaderPipeline? CreateSharedShaderPipeline(ID3D11Device device)
        {
            const string vertexShaderSource = @"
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
            const string pixelShaderSource = @"
Texture2D inputTexture : register(t0);
Texture2D gainTexture : register(t1);
SamplerState inputSampler : register(s0);
cbuffer PixelConstants : register(b0)
{
    float4 uvRect;
    float4 mapOrigin;
    float4 mapAxisY;
    float4 outputParams;
    float4 gainParams0;
    float4 gainParams1;
};

float3 SrgbToLinear(float3 c)
{
    float3 low = c / 12.92;
    float3 high = pow((c + 0.055) / 1.055, 2.4);
    return lerp(low, high, step(0.04045, c));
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

float4 main(float4 position : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    // uv: position in the child window. Map it to the image and paint black outside.
    float2 st = mapOrigin.xy + uv.x * mapOrigin.zw + uv.y * mapAxisY.xy;
    if (st.x < 0.0 || st.x > 1.0 || st.y < 0.0 || st.y > 1.0)
    {
        return float4(0.0, 0.0, 0.0, 1.0);
    }

    float2 sampleUv = lerp(uvRect.xy, uvRect.zw, st);
    float4 sampled = inputTexture.Sample(inputSampler, sampleUv);
    float3 linear709 = max(sampled.rgb, 0.0);

    if (gainParams1.y > 0.5)
    {
        if (outputParams.w > 0.5)
        {
            linear709 = SrgbToLinear(saturate(sampled.rgb));
        }

        float gainValue = gainTexture.Sample(inputSampler, sampleUv).r;
        float gainMin = gainParams0.x;
        float gainMax = gainParams0.y;
        float gamma = max(gainParams0.z, 0.0001);
        float offsetSdr = gainParams0.w;
        float offsetHdr = gainParams1.x;

        float weight = gamma == 1.0 ? gainValue : pow(gainValue, gamma);
        float gainLog2 = gainMin + (gainMax - gainMin) * weight;
        float scale = exp2(gainLog2);
        linear709 = max((linear709 + offsetSdr) * scale - offsetHdr, 0.0);

        // Keep highlight details for HDR path.
        linear709 = min(linear709, 125.0);
    }

    if (outputParams.x > 0.5)
    {
        // Input is linear SDR-relative; map 1.0 to paper-white nits for HDR10 output.
        float paperWhiteNits = max(outputParams.y, 80.0);
        float3 nits2020 = Rec709ToRec2020(linear709) * paperWhiteNits;
        return float4(LinearNitsToPq(nits2020), sampled.a);
    }

    if (outputParams.z > 0.5)
    {
        // SDR output path: compress highlights only when the signal exceeds SDR white,
        // then gamma-encode for G22 SDR swapchain color spaces.
        float peak = max(linear709.r, max(linear709.g, linear709.b));
        if (peak > 1.0)
        {
            linear709 = linear709 / (1.0 + linear709);
        }

        float3 sdrEncoded = pow(saturate(linear709), 1.0 / 2.2);
        return float4(sdrEncoded, sampled.a);
    }

    return sampled;
}";

            ID3D11VertexShader? vertexShader = null;
            ID3D11PixelShader? pixelShader = null;
            ID3D11SamplerState? samplerState = null;
            try
            {
                var vsByteCode = Compiler.Compile(vertexShaderSource, "main", "HdrSwapChainHost_VS", "vs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();
                var psByteCode = Compiler.Compile(pixelShaderSource, "main", "HdrSwapChainHost_PS", "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();

                vertexShader = device.CreateVertexShader(vsByteCode, null);
                pixelShader = device.CreatePixelShader(psByteCode, null);
                samplerState = device.CreateSamplerState(SamplerDescription.LinearClamp);

                if (vertexShader is null || pixelShader is null || samplerState is null)
                {
                    throw new InvalidOperationException("Shader object creation returned null.");
                }

                Trace.WriteLine("HDR: Shared shader pipeline created.");
                return new SharedShaderPipeline(vertexShader, pixelShader, samplerState);
            }
            catch (Exception ex)
            {
                vertexShader?.Dispose();
                pixelShader?.Dispose();
                samplerState?.Dispose();
                Trace.WriteLine($"HDR: Shared shader pipeline creation failed. {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 全ホストで共有するシェーダーとサンプラー。共有のデバイスと一緒に作り、一緒に捨てる。
        /// </summary>
        private sealed class SharedShaderPipeline : IDisposable
        {
            public SharedShaderPipeline(ID3D11VertexShader vertexShader, ID3D11PixelShader pixelShader, ID3D11SamplerState samplerState)
            {
                VertexShader = vertexShader;
                PixelShader = pixelShader;
                SamplerState = samplerState;
            }

            public ID3D11VertexShader VertexShader { get; }
            public ID3D11PixelShader PixelShader { get; }
            public ID3D11SamplerState SamplerState { get; }

            public void Dispose()
            {
                VertexShader.Dispose();
                PixelShader.Dispose();
                SamplerState.Dispose();
            }
        }

        internal static Int32Rect? NormalizeSourceRect(Int32Rect? rect, int bitmapWidth, int bitmapHeight)
        {
            if (!rect.HasValue)
            {
                return null;
            }

            var value = rect.Value;
            if (value.Width <= 0 || value.Height <= 0)
            {
                return null;
            }

            var x = Math.Clamp(value.X, 0, bitmapWidth - 1);
            var y = Math.Clamp(value.Y, 0, bitmapHeight - 1);
            var width = Math.Clamp(value.Width, 1, bitmapWidth - x);
            var height = Math.Clamp(value.Height, 1, bitmapHeight - y);

            if (x == 0 && y == 0 && width == bitmapWidth && height == bitmapHeight)
            {
                return null;
            }

            return new Int32Rect(x, y, width, height);
        }

        private static bool TryGetPrewarmedHalfBuffer(BitmapSource bitmap, out HalfBufferCache? cache)
        {
            lock (_prewarmLock)
            {
                if (_prewarmedHalfBuffers.TryGetValue(bitmap, out cache)
                    && cache.Width == bitmap.PixelWidth
                    && cache.Height == bitmap.PixelHeight)
                {
                    return true;
                }

                cache = null;
                return false;
            }
        }

        private static void SetPrewarmedHalfBuffer(BitmapSource bitmap, HalfBufferCache cache)
        {
            lock (_prewarmLock)
            {
                _prewarmedHalfBuffers.Remove(bitmap);
                _prewarmedHalfBuffers.Add(bitmap, cache);
                _prewarmOrder.Enqueue(new WeakReference<BitmapSource>(bitmap));

                while (_prewarmOrder.Count > MaxPrewarmedHalfBuffers)
                {
                    var oldest = _prewarmOrder.Dequeue();
                    if (oldest.TryGetTarget(out var oldBitmap))
                    {
                        _prewarmedHalfBuffers.Remove(oldBitmap);
                    }
                }
            }
        }

        internal static (Half[] Data, uint RowPitch) CreateHalfBuffer(BitmapSource source)
        {
            var pixelCount = source.PixelWidth * source.PixelHeight;
            var componentCount = pixelCount * 4;
            var sourceData = ArrayPool<float>.Shared.Rent(componentCount);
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
                ArrayPool<float>.Shared.Return(sourceData, clearArray: false);
            }
        }

        internal static (byte[] Data, uint RowPitch) CreateBgra8Buffer(BitmapSource source)
        {
            var bitmap = source.Format == System.Windows.Media.PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, System.Windows.Media.PixelFormats.Bgra32, null, 0);
            var rowPitch = checked((uint)(bitmap.PixelWidth * 4));
            var buffer = new byte[checked((int)(rowPitch * (uint)bitmap.PixelHeight))];
            bitmap.CopyPixels(buffer, (int)rowPitch, 0);
            return (buffer, rowPitch);
        }

        private void EnsureSourceTexture(BitmapSource bitmap)
        {
            if (_device is null)
            {
                return;
            }

            var hasUltraHdrPayload = TryGetUltraHdrPayload(bitmap, _currentUltraHdrPayloadKey, out var payload, out var payloadCacheSource);
            if (ReferenceEquals(_sourceTextureBitmapRef, bitmap) && _sourceTexture is not null && (!hasUltraHdrPayload || _gainTexture is not null))
            {
                _lastUploadMode = _isSourceTextureBgra8 ? "UltraHDR" : "scRGB-half";
                _lastUploadCacheInfo = hasUltraHdrPayload
                    ? $"texture-reuse,payload={payloadCacheSource}"
                    : "texture-reuse,payload=None";
                Trace.WriteLine($"HDRCACHE: request={_currentRequestId}, mode={_lastUploadMode}, {_lastUploadCacheInfo}");
                return;
            }

            var uploadWatch = Stopwatch.StartNew();
            _sourceShaderResourceView?.Dispose();
            _sourceShaderResourceView = null;
            _sourceTexture?.Dispose();
            _sourceTexture = null;
            _gainShaderResourceView?.Dispose();
            _gainShaderResourceView = null;
            _gainTexture?.Dispose();
            _gainTexture = null;
            _currentUltraHdrPayload = null;
            _isSourceTextureBgra8 = false;

            if (hasUltraHdrPayload)
            {
                var (bgraData, bgraRowPitch) = CreateBgra8Buffer(bitmap);

                var sourceDesc = new Texture2DDescription()
                {
                    Width = checked((uint)bitmap.PixelWidth),
                    Height = checked((uint)bitmap.PixelHeight),
                    ArraySize = 1,
                    MipLevels = 1,
                    Format = Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None,
                };

                var sourceHandle = GCHandle.Alloc(bgraData, GCHandleType.Pinned);
                try
                {
                    var sourceBox = new SubresourceData(sourceHandle.AddrOfPinnedObject(), bgraRowPitch, bgraRowPitch * (uint)bitmap.PixelHeight);
                    _sourceTexture = _device.CreateTexture2D(sourceDesc, new[] { sourceBox });
                    _sourceShaderResourceView = _device.CreateShaderResourceView(_sourceTexture, null);
                }
                finally
                {
                    sourceHandle.Free();
                }

                var gain = payload!.GainMapBitmap.Format == PixelFormats.Gray8
                    ? payload.GainMapBitmap
                    : new FormatConvertedBitmap(payload.GainMapBitmap, PixelFormats.Gray8, null, 0);
                var gainRowPitch = checked((uint)gain.PixelWidth);
                var gainBuffer = new byte[gain.PixelWidth * gain.PixelHeight];
                gain.CopyPixels(gainBuffer, (int)gainRowPitch, 0);

                var gainDesc = new Texture2DDescription()
                {
                    Width = checked((uint)gain.PixelWidth),
                    Height = checked((uint)gain.PixelHeight),
                    ArraySize = 1,
                    MipLevels = 1,
                    Format = Format.R8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Default,
                    BindFlags = BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None,
                };

                var gainHandle = GCHandle.Alloc(gainBuffer, GCHandleType.Pinned);
                try
                {
                    var gainBox = new SubresourceData(gainHandle.AddrOfPinnedObject(), gainRowPitch, gainRowPitch * (uint)gain.PixelHeight);
                    _gainTexture = _device.CreateTexture2D(gainDesc, new[] { gainBox });
                    _gainShaderResourceView = _device.CreateShaderResourceView(_gainTexture, null);
                }
                finally
                {
                    gainHandle.Free();
                }

                _currentUltraHdrPayload = payload;
                _isSourceTextureBgra8 = true;
                _sourceTextureBitmapRef = bitmap;
                _lastUploadMode = "UltraHDR";
                _lastUploadCacheInfo = $"texture-recreate,payload={payloadCacheSource}";
                Trace.WriteLine($"HDRCACHE: request={_currentRequestId}, mode={_lastUploadMode}, {_lastUploadCacheInfo}");
                Trace.WriteLine($"HDR: GPU upload mode=UltraHDR base={bitmap.PixelWidth}x{bitmap.PixelHeight}, gain={gain.PixelWidth}x{gain.PixelHeight}, elapsed={uploadWatch.ElapsedMilliseconds}ms");
                return;
            }

            var source = bitmap.Format == System.Windows.Media.PixelFormats.Rgba128Float
                ? bitmap
                : new FormatConvertedBitmap(bitmap, System.Windows.Media.PixelFormats.Rgba128Float, null, 0);

            Half[] halfData;
            uint rowPitch;
            var prewarmState = "n/a";
            if (ReferenceEquals(source, bitmap) && TryGetPrewarmedHalfBuffer(bitmap, out var prewarmed) && prewarmed is not null)
            {
                halfData = prewarmed.Data;
                rowPitch = prewarmed.RowPitch;
                prewarmState = "hit";
            }
            else
            {
                (halfData, rowPitch) = CreateHalfBuffer(source);
                prewarmState = ReferenceEquals(source, bitmap) ? "miss" : "not-applicable";
                if (ReferenceEquals(source, bitmap))
                {
                    SetPrewarmedHalfBuffer(bitmap, new HalfBufferCache(halfData, rowPitch, source.PixelWidth, source.PixelHeight));
                    prewarmState = "miss->store";
                }
            }

            var desc = new Texture2DDescription()
            {
                Width = checked((uint)source.PixelWidth),
                Height = checked((uint)source.PixelHeight),
                ArraySize = 1,
                MipLevels = 1,
                Format = Format.R16G16B16A16_Float,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None,
            };

            var handle = GCHandle.Alloc(halfData, GCHandleType.Pinned);
            try
            {
                var dataBox = new SubresourceData(handle.AddrOfPinnedObject(), rowPitch, rowPitch * (uint)source.PixelHeight);
                _sourceTexture = _device.CreateTexture2D(desc, new[] { dataBox });
                _sourceShaderResourceView = _device.CreateShaderResourceView(_sourceTexture, null);
                _sourceTextureBitmapRef = bitmap;
                _isSourceTextureBgra8 = false;
                _lastUploadMode = "scRGB-half";
                _lastUploadCacheInfo = $"texture-recreate,prewarm={prewarmState}";
                Trace.WriteLine($"HDRCACHE: request={_currentRequestId}, mode={_lastUploadMode}, {_lastUploadCacheInfo}");
                Trace.WriteLine($"HDR: GPU upload mode=scRGB-half size={source.PixelWidth}x{source.PixelHeight}, elapsed={uploadWatch.ElapsedMilliseconds}ms");
            }
            finally
            {
                handle.Free();
            }
        }

        /// <summary>
        /// スワップチェーンを用意する。
        /// バッファは子ウィンドウの左上に合わせて表示され、拡大縮小はされない (Scaling.None)。
        /// そのためバッファは子ウィンドウ以上の大きさがあればよく、足りないときだけ大きくする。
        /// 大きくするときは切り抜き範囲の大きさまで一度に広げ、ズーム中に何度も作り直さないようにする。
        /// </summary>
        private void EnsureSwapChain(int width, int height, int growWidth, int growHeight)
        {
            if (_hwnd == IntPtr.Zero || _device is null)
            {
                Trace.WriteLine($"HDRDBG: EnsureSwapChain skipped hwndNull={_hwnd == IntPtr.Zero}, deviceNull={_device is null}");
                return;
            }

            var desiredFormat = GetDesiredSwapChainFormat();

            if (_swapChain is not null)
            {
                var desc = _swapChain.Description1;
                if (desc.Format == desiredFormat)
                {
                    if (desc.Width >= (uint)width && desc.Height >= (uint)height)
                    {
                        if (_swapChainHdrPreference != _preferHdrPresentation)
                        {
                            Trace.WriteLine($"HDRDBG: Reuse swapchain and update colorspace. preferHdr={_preferHdrPresentation}");
                            _lastColorSpaceApplyResult = TrySetColorSpace(_swapChain);
                            _swapChainHdrPreference = _preferHdrPresentation;
                        }
                        else if (ShouldRetryHdrColorSpace())
                        {
                            var retryResult = TrySetColorSpace(_swapChain);
                            if (retryResult != _lastColorSpaceApplyResult)
                            {
                                Trace.WriteLine($"HDR: Reuse swapchain HDR colorspace retried. prev={_lastColorSpaceApplyResult}, next={retryResult}");
                            }

                            _lastColorSpaceApplyResult = retryResult;
                            _swapChainHdrPreference = _preferHdrPresentation;
                        }

                        return;
                    }

                    if (TryGrowSwapChain(_swapChain, desc, width, height, growWidth, growHeight))
                    {
                        return;
                    }
                }

                Trace.WriteLine($"HDRDBG: Recreate swapchain old={desc.Format}:{desc.Width}x{desc.Height} -> new={desiredFormat}:{width}x{height}");
                _swapChain.Dispose();
                _swapChain = null;
            }

            using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();

            var swapChainDesc = new SwapChainDescription1()
            {
                Width = checked((uint)width),
                Height = checked((uint)height),
                Format = desiredFormat,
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
            Trace.WriteLine($"HDR: SwapChain created. format={desiredFormat}, size={width}x{height}");

            var colorSpaceResult = TrySetColorSpace(_swapChain);
            _lastColorSpaceApplyResult = colorSpaceResult;
            _swapChainHdrPreference = _preferHdrPresentation;
            if (desiredFormat == Format.R10G10B10A2_UNorm
                && colorSpaceResult != ColorSpaceApplyResult.Hdr10
                && colorSpaceResult != ColorSpaceApplyResult.HdrScRgb)
            {
                Trace.WriteLine($"HDR: R10 swapchain did not enter HDR path (result={colorSpaceResult}). Retrying with R16G16B16A16_Float.");

                _swapChain.Dispose();
                _swapChain = null;

                swapChainDesc.Format = Format.R16G16B16A16_Float;
                _swapChain = factory.CreateSwapChainForHwnd(_device, _hwnd, swapChainDesc);
                Trace.WriteLine($"HDR: SwapChain recreated. format={swapChainDesc.Format}, size={width}x{height}");

                var retryResult = TrySetColorSpace(_swapChain);
                _lastColorSpaceApplyResult = retryResult;
                _swapChainHdrPreference = _preferHdrPresentation;
                Trace.WriteLine($"HDR: SwapChain fallback result={retryResult}");

            }
        }

        private bool TryGrowSwapChain(IDXGISwapChain1 swapChain, SwapChainDescription1 desc, int width, int height, int growWidth, int growHeight)
        {
            if (_context is null)
            {
                return false;
            }

            var newWidth = Math.Min(MaxSwapChainDimension, Math.Max(width, Math.Max((int)desc.Width, growWidth)));
            var newHeight = Math.Min(MaxSwapChainDimension, Math.Max(height, Math.Max((int)desc.Height, growHeight)));

            // ResizeBuffers の前に、バッファへの参照をすべて外しておく。
            _context.ClearState();
            _context.Flush();

            var result = swapChain.ResizeBuffers(0, (uint)newWidth, (uint)newHeight, Format.Unknown, SwapChainFlags.None);
            if (result.Failure)
            {
                Trace.WriteLine($"HDR: SwapChain resize failed. {desc.Width}x{desc.Height} -> {newWidth}x{newHeight}, result={result}");
                return false;
            }

            Trace.WriteLine($"HDR: SwapChain resized. {desc.Width}x{desc.Height} -> {newWidth}x{newHeight}");
            _lastColorSpaceApplyResult = TrySetColorSpace(swapChain);
            _swapChainHdrPreference = _preferHdrPresentation;
            return true;
        }

        private bool ShouldRetryHdrColorSpace()
        {
            if (!_preferHdrPresentation)
            {
                return false;
            }

            return _lastColorSpaceApplyResult != ColorSpaceApplyResult.Hdr10
                && _lastColorSpaceApplyResult != ColorSpaceApplyResult.HdrScRgb;
        }

        private Format GetDesiredSwapChainFormat()
        {
            var profile = HdrDisplayEnvironment.GetCurrentProfile();

            // HDR10(PQ) path requires shader conversion and works best with 10-bit UNorm back buffer.
            if (profile.IsAdvancedColorEnabled && _isShaderPipelineAvailable)
            {
                return Format.R10G10B10A2_UNorm;
            }

            return Format.R16G16B16A16_Float;
        }

        private ColorSpaceApplyResult TrySetColorSpace(IDXGISwapChain1 swapChain)
        {
            _useHdr10Output = false;
            _applySdrToneMap = false;

            try
            {
                using var swapChain3 = swapChain.QueryInterfaceOrNull<IDXGISwapChain3>();
                if (swapChain3 is null)
                {
                    return ColorSpaceApplyResult.None;
                }

                var profile = HdrDisplayEnvironment.GetCurrentProfile();
                var isHdrPresentationActive = _preferHdrPresentation && profile.IsAdvancedColorEnabled;
                var hdr10ColorSpace = ColorSpaceType.RgbFullG2084NoneP2020;
                var scrgbColorSpace = isHdrPresentationActive
                    ? ColorSpaceType.RgbFullG10NoneP709
                    : ColorSpaceType.RgbFullG22NoneP709;
                var swapChainFormat = swapChain.Description1.Format;
                _paperWhiteNits = MathF.Max(profile.PaperWhiteNits, 80.0f);

                if (TryGetOutputDescription(swapChain, out var outputDescription))
                {
                    var outputIsHdr = IsHdrOutputColorSpace(outputDescription.ColorSpace);
                    if (!outputIsHdr || !isHdrPresentationActive)
                    {
                        _applySdrToneMap = true;
                    }

                    Trace.WriteLine($"HDR: Output info colorspace={outputDescription.ColorSpace}, bits={outputDescription.BitsPerColor}, maxNits={outputDescription.MaxLuminance:F1}, minNits={outputDescription.MinLuminance:F4}");
                }

                if (isHdrPresentationActive && swapChainFormat == Format.R10G10B10A2_UNorm)
                {
                    if (TryApplyHdr10ColorSpace(swapChain3, swapChain, profile, hdr10ColorSpace))
                    {
                        return ColorSpaceApplyResult.Hdr10;
                    }
                }
                else if (isHdrPresentationActive && _isShaderPipelineAvailable)
                {
                    Trace.WriteLine($"HDR: Skip HDR10 colorspace trial because swapchain format={swapChainFormat} is not HDR10 format.");
                }

                if (TryApplyScRgbColorSpace(swapChain3, swapChain, scrgbColorSpace))
                {
                    return profile.IsAdvancedColorEnabled
                        ? ColorSpaceApplyResult.HdrScRgb
                        : ColorSpaceApplyResult.Sdr;
                }

                Trace.WriteLine($"HDR: SwapChain colorspace {scrgbColorSpace} not supported or failed.");

                using var resetSwapChain4 = swapChain.QueryInterfaceOrNull<IDXGISwapChain4>();
                ClearHdrMetadata(resetSwapChain4);

                return ColorSpaceApplyResult.None;
            }
            catch
            {
                // Best effort only.
                return ColorSpaceApplyResult.None;
            }
        }

        internal static bool IsHdrOutputColorSpace(ColorSpaceType colorSpace)
        {
            if (colorSpace == ColorSpaceType.RgbFullG10NoneP709)
            {
                return true;
            }

            var text = colorSpace.ToString();
            return text.Contains("G2084", StringComparison.OrdinalIgnoreCase)
                || text.Contains("G10", StringComparison.OrdinalIgnoreCase);
        }

        private bool TryApplyHdr10ColorSpace(IDXGISwapChain3 swapChain3, IDXGISwapChain1 swapChain, HdrDisplayEnvironment.HdrDisplayProfile profile, ColorSpaceType hdr10ColorSpace)
        {
            try
            {
                var hdr10Support = swapChain3.CheckColorSpaceSupport(hdr10ColorSpace);
                if ((hdr10Support & SwapChainColorSpaceSupportFlags.Present) == 0)
                {
                    Trace.WriteLine($"HDR: HDR10 colorspace not supported. support={hdr10Support}");
                    return false;
                }

                swapChain3.SetColorSpace1(hdr10ColorSpace);

                using var swapChain4 = swapChain.QueryInterfaceOrNull<IDXGISwapChain4>();
                if (swapChain4 is not null)
                {
                    if (IsHdr10MetadataSkipped)
                    {
                        // 調査用。HDR10 のメタデータを設定せず、設定していない状態にする。
                        ClearHdrMetadata(swapChain4);
                        Trace.WriteLine("HDR: HDR10 metadata skipped by NEEVIEW_HDR_SKIP_HDR10_METADATA.");
                    }
                    else
                    {
                        var metadata = CreateHdr10Metadata(profile);
                        swapChain4.SetHDRMetaData(HdrMetadataType.Hdr10, in metadata);
                    }
                }

                _useHdr10Output = _isShaderPipelineAvailable;
                Trace.WriteLine($"HDR: SwapChain colorspace set to {hdr10ColorSpace}, useHdr10Output={_useHdr10Output}, paperWhiteNits={_paperWhiteNits:0.0}");
                return true;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR: HDR10 SetColorSpace1 failed. error={ex.Message}");
                return false;
            }
        }

        private static bool TryApplyScRgbColorSpace(IDXGISwapChain3 swapChain3, IDXGISwapChain1 swapChain, ColorSpaceType scrgbColorSpace)
        {
            try
            {
                var support = swapChain3.CheckColorSpaceSupport(scrgbColorSpace);
                if ((support & SwapChainColorSpaceSupportFlags.Present) == 0)
                {
                    Trace.WriteLine($"HDR: SwapChain colorspace {scrgbColorSpace} not supported for Present. support={support}");
                    return false;
                }

                swapChain3.SetColorSpace1(scrgbColorSpace);
                Trace.WriteLine($"HDR: SwapChain colorspace set to {scrgbColorSpace}");

                using var metadataResetSwapChain4 = swapChain.QueryInterfaceOrNull<IDXGISwapChain4>();
                ClearHdrMetadata(metadataResetSwapChain4);

                return true;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR: scRGB SetColorSpace1 failed. error={ex.Message}");
                return false;
            }
        }

        internal static bool TryGetOutputDescription(IDXGISwapChain1 swapChain, out OutputDescription1 description)
        {
            description = default;

            try
            {
                using var output = swapChain.GetContainingOutput();
                if (output is null)
                {
                    return false;
                }

                using var output6 = output.QueryInterfaceOrNull<IDXGIOutput6>();
                if (output6 is null)
                {
                    return false;
                }

                description = output6.Description1;
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// スワップチェーンの HDR のメタデータを外す。
        /// 外すときは大きさ 0 と null を渡す。HdrMetadataHdr10 の大きさを渡すと E_INVALIDARG で失敗する。
        /// 失敗しても色空間の設定には影響しないので、ここで止める。
        /// </summary>
        internal static void ClearHdrMetadata(IDXGISwapChain4? swapChain4)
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
                Trace.WriteLine($"HDR: Clearing HDR metadata failed. error={ex.Message}");
            }
        }

        internal static HdrMetadataHdr10 CreateHdr10Metadata(HdrDisplayEnvironment.HdrDisplayProfile profile)
        {
            var metadata = new HdrMetadataHdr10();

            // Rec.2020 primaries, D65 white point in CIE 1931 x,y scaled by 50000.
            metadata.RedPrimary[0] = 35400;
            metadata.RedPrimary[1] = 14600;
            metadata.GreenPrimary[0] = 8500;
            metadata.GreenPrimary[1] = 39850;
            metadata.BluePrimary[0] = 6550;
            metadata.BluePrimary[1] = 2300;
            metadata.WhitePoint[0] = 15635;
            metadata.WhitePoint[1] = 16450;

            metadata.MaxMasteringLuminance = (uint)Math.Clamp((int)Math.Round(profile.PeakBrightnessNits), 400, 4000);
            metadata.MinMasteringLuminance = 50; // 0.005 nits (0.0001 nit units)
            metadata.MaxContentLightLevel = (ushort)Math.Clamp((int)Math.Round(profile.PeakBrightnessNits), 400, ushort.MaxValue);
            metadata.MaxFrameAverageLightLevel = (ushort)Math.Clamp((int)Math.Round(profile.PeakBrightnessNits * 0.5f), 200, ushort.MaxValue);

            return metadata;
        }

        private void InitializeDevice()
        {
            lock (_sharedDeviceLock)
            {
                if (!TryEnsureSharedDevice())
                {
                    _device = null;
                    _context = null;
                    return;
                }

                _sharedDeviceRefCount++;
                _device = _sharedDevice;
                _context = _sharedContext;
            }
        }

        /// <summary>
        /// 表示エリア全体を覆う子ウィンドウ（HdrViewPresenter）が、共有のデバイスを借りる。
        /// 借りているあいだは捨てられない。返すときは ReleaseSharedDeviceReference を呼ぶ。
        /// </summary>
        internal static bool TryAcquireSharedDevice(out ID3D11Device? device, out ID3D11DeviceContext? context)
        {
            lock (_sharedDeviceLock)
            {
                if (!TryEnsureSharedDevice())
                {
                    device = null;
                    context = null;
                    return false;
                }

                _sharedDeviceRefCount++;
                device = _sharedDevice;
                context = _sharedContext;
                return true;
            }
        }

        internal static void ReleaseSharedDeviceReference()
        {
            lock (_sharedDeviceLock)
            {
                _sharedDeviceRefCount = Math.Max(0, _sharedDeviceRefCount - 1);
                if (_sharedDeviceRefCount == 0 && !_isSharedDeviceRetained)
                {
                    DisposeSharedDevice();
                }
            }
        }

        /// <summary>
        /// 共有のデバイスが無ければ作る。_sharedDeviceLock の中で呼ぶ。
        /// </summary>
        private static bool TryEnsureSharedDevice()
        {
            if (_sharedDevice is not null && _sharedContext is not null)
            {
                return true;
            }

            var result = D3D11CreateDevice(
                null,
                DriverType.Hardware,
                DeviceCreationFlags.BgraSupport,
                Array.Empty<FeatureLevel>(),
                out ID3D11Device? device,
                out ID3D11DeviceContext? context);

            if (result.Failure || device is null || context is null)
            {
                device?.Dispose();
                context?.Dispose();
                Trace.WriteLine($"HDR: Shared device creation failed. result={result}");
                return false;
            }

            _sharedDevice = device;
            _sharedContext = context;
            return true;
        }

        /// <summary>
        /// HDR 表示で最初の画像を出す前に、共有のデバイスとシェーダーを別のスレッドで作っておく。
        /// 起動時の確認から引き継いだデバイスがあれば、それを使う。
        /// 1 回だけ動く（ReleaseRetainedDeviceIfUnused のあとは、また動く）。
        /// 作ったデバイスは、子ウィンドウが無くなっても、ReleaseRetainedDeviceIfUnused を呼ぶまで捨てずに持っておく。
        /// </summary>
        public static void Prewarm()
        {
            if (Interlocked.Exchange(ref _prewarmStarted, 1) != 0)
            {
                return;
            }

            Task.Run(() =>
            {
                try
                {
                    var start = HdrPerfLog.Now;
                    double deviceMs;
                    var compileMs = 0.0;
                    ID3D11Device? device;
                    lock (_sharedDeviceLock)
                    {
                        _isSharedDeviceRetained = true;
                        var deviceStart = HdrPerfLog.Now;
                        if (!TryEnsureSharedDevice())
                        {
                            return;
                        }
                        deviceMs = HdrPerfLog.Since(deviceStart);
                        device = _sharedDevice;
                    }

                    if (EnableExperimentalShaderPath && device is not null)
                    {
                        GetOrCreateSharedShaderPipeline(device, out compileMs);
                    }

                    HdrPerfLog.Write($"prewarm device={deviceMs:0.0} shader={compileMs:0.0} total={HdrPerfLog.Since(start):0.0}");
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"HDR: Prewarm failed. {ex.Message}");
                }
            });
        }

        private void ReleaseDevice()
        {
            _swapChain?.Dispose();
            _swapChain = null;

            _sourceShaderResourceView?.Dispose();
            _sourceShaderResourceView = null;
            _sourceTexture?.Dispose();
            _sourceTexture = null;
            _gainShaderResourceView?.Dispose();
            _gainShaderResourceView = null;
            _gainTexture?.Dispose();
            _gainTexture = null;

            _sourceTextureBitmapRef = null;
            _currentUltraHdrPayload = null;
            _currentUltraHdrPayloadKey = null;
            _isSourceTextureBgra8 = false;
            _currentBitmap = null;
            _currentSourceRect = null;

            _pixelConstantBuffer?.Dispose();
            _pixelConstantBuffer = null;
            // シェーダーとサンプラーは共有なので、ここでは参照を外すだけにする。捨てるのは共有のデバイスと一緒。
            _vertexShader = null;
            _pixelShader = null;
            _samplerState = null;
            _isShaderPipelineAvailable = false;
            _isShaderRenderLogged = false;
            _useHdr10Output = false;
            _applySdrToneMap = false;
            _lastColorSpaceApplyResult = ColorSpaceApplyResult.None;
            _paperWhiteNits = 80.0f;
            _preferHdrPresentation = true;
            _lastLoggedRenderPath = null;
            _swapChainHdrPreference = null;
            _deferredPresentRetryCount = 0;
            _deferredPresentReason = "unknown";
            _isDeferredPresentQueued = false;
            _deferredPresentTimer?.Stop();

            lock (_sharedDeviceLock)
            {
                if (_device is not null)
                {
                    _sharedDeviceRefCount = Math.Max(0, _sharedDeviceRefCount - 1);
                }

                _context = null;
                _device = null;

                // 前もって作っておいたデバイスは、次の画像ですぐ使えるよう捨てずに残す。
                if (_sharedDeviceRefCount == 0 && !_isSharedDeviceRetained)
                {
                    DisposeSharedDevice();
                }
            }
        }

        /// <summary>
        /// 共有のデバイスと、それで作った共有のシェーダーを捨てる。_sharedDeviceLock の中で呼ぶ。
        /// </summary>
        private static void DisposeSharedDevice()
        {
            _sharedShaderPipeline?.Dispose();
            _sharedShaderPipeline = null;
            _sharedContext?.Dispose();
            _sharedContext = null;
            _sharedDevice?.Dispose();
            _sharedDevice = null;
        }

        /// <summary>
        /// 起動時の確認（TrueHdrPresentationProbe）で作ったデバイスを、共有のデバイスとして引き継ぐ。
        /// 引き継いだら true を返す。そのときデバイスを捨てるのはこちらの役目になる。
        /// 起動が終わるまでは捨てずに持ち、HDR 表示を使うかどうかは ReleaseRetainedDeviceIfUnused で決める。
        /// </summary>
        public static bool TryAdoptDevice(ID3D11Device device, ID3D11DeviceContext context)
        {
            lock (_sharedDeviceLock)
            {
                if (_sharedDevice is not null)
                {
                    return false;
                }

                _sharedDevice = device;
                _sharedContext = context;
                _isSharedDeviceRetained = true;
                Trace.WriteLine("HDR: Adopted the probe device as the shared device.");
                return true;
            }
        }

        /// <summary>
        /// HDR 表示を使わないときに呼ぶ。持ち続けていた共有のデバイスを、使っている子ウィンドウが無ければ捨てる。
        /// 使っている子ウィンドウがあれば、最後の 1 つが無くなったときに捨てる。
        /// </summary>
        public static void ReleaseRetainedDeviceIfUnused()
        {
            lock (_sharedDeviceLock)
            {
                _isSharedDeviceRetained = false;
                // また HDR 表示をオンにしたときに、もう一度準備できるようにする。
                Interlocked.Exchange(ref _prewarmStarted, 0);
                if (_sharedDeviceRefCount == 0 && _sharedDevice is not null)
                {
                    DisposeSharedDevice();
                    Trace.WriteLine("HDR: Released the retained shared device because HDR display is disabled.");
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            // 表示中なら、次の画像が出るまでスワップチェーンを残す。
            // 解放は ReleaseHeldHost() でまとめて行う。
            var isHeld = _isHeld || TryBeginHold("dispose");

            _disposed = true;
            StopGeometryTracking();
            UnwatchAncestorTransforms();
            if (isHeld)
            {
                _isFinalReleasePending = true;
            }
            else if (_hwnd != IntPtr.Zero && !IsWindowVisible(_hwnd) && IsTransitionInProgress())
            {
                // スワップチェーンの解放とウィンドウの破棄は、DestroyWindowCore で後回しにする。
                _isDestroyDeferred = true;
            }
            else
            {
                _liveHosts.Remove(this);
                ReleaseDevice();
            }
            base.Dispose(disposing);
        }
    }
}
