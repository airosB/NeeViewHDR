using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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

        private static readonly bool EnableExperimentalShaderPath = IsShaderPathEnabled();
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

        private HwndSource? _source;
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
            public Vector4 OutputParams;
            public Vector4 GainParams0;
            public Vector4 GainParams1;
        }

        protected override HandleRef BuildWindowCore(HandleRef hwndParent)
        {
            Trace.WriteLine($"HDRDBG: BuildWindowCore actual={ActualWidth:0.##}x{ActualHeight:0.##}, parent=0x{hwndParent.Handle.ToInt64():X}");
            var parameters = new HwndSourceParameters("NeeViewHdrSwapChainHost")
            {
                ParentWindow = hwndParent.Handle,
                WindowStyle = unchecked((int)(0x40000000 | 0x10000000)), // WS_CHILD | WS_VISIBLE
                Width = Math.Max(1, (int)Math.Ceiling(ActualWidth)),
                Height = Math.Max(1, (int)Math.Ceiling(ActualHeight)),
            };

            _source = new HwndSource(parameters);
            _hasPresentedFrame = false;
            InitializeDevice();
            InitializeShaderPipeline();
            Trace.WriteLine($"HDRDBG: BuildWindowCore completed hwnd=0x{_source.Handle.ToInt64():X}, shaderAvailable={_isShaderPipelineAvailable}");

            if (_currentBitmap is not null)
            {
                Trace.WriteLine("HDRDBG: BuildWindowCore presenting pending bitmap.");
                PresentCurrentBitmap();
            }

            return new HandleRef(this, _source.Handle);
        }

        protected override void DestroyWindowCore(HandleRef hwnd)
        {
            Trace.WriteLine($"HDRDBG: DestroyWindowCore hwnd=0x{hwnd.Handle.ToInt64():X}");
            _hasPresentedFrame = false;
            _deferredPresentTimer?.Stop();
            _isDeferredPresentQueued = false;
            ReleaseDevice();
            _source?.Dispose();
            _source = null;
        }

        public long PresentBitmap(BitmapSource bitmap, Int32Rect? sourceRect = null, bool preferHdrPresentation = true, string? ultraHdrPayloadKey = null)
        {
            _currentBitmap = bitmap;
            _currentSourceRect = sourceRect;
            _preferHdrPresentation = preferHdrPresentation;
            _currentUltraHdrPayloadKey = ultraHdrPayloadKey;
            _currentRequestId = unchecked(++_nextRequestId);

            if (_disposed || _source is null || _device is null || _context is null)
            {
                Trace.WriteLine($"HDRDBG: PresentBitmap skipped disposed={_disposed}, sourceNull={_source is null}, deviceNull={_device is null}, contextNull={_context is null}");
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

            if (_disposed || _source is null)
            {
                return;
            }

            if (_currentBitmap is not null)
            {
                PresentCurrentBitmap();
            }
        }

        private void PresentCurrentBitmap()
        {
            try
            {
                var watch = Stopwatch.StartNew();
                var bitmap = _currentBitmap;
                if (bitmap is null || _source is null || _device is null || _context is null)
                {
                    Trace.WriteLine($"HDRDBG: PresentCurrentBitmap skipped bitmapNull={bitmap is null}, sourceNull={_source is null}, deviceNull={_device is null}, contextNull={_context is null}");
                    return;
                }

                if (bitmap.PixelWidth <= 0 || bitmap.PixelHeight <= 0)
                {
                    return;
                }

                EnsureSourceTexture(bitmap);
                if (_sourceTexture is null)
                {
                    return;
                }

                var sourceRect = NormalizeSourceRect(_currentSourceRect, bitmap.PixelWidth, bitmap.PixelHeight);
                var presentWidth = sourceRect?.Width ?? bitmap.PixelWidth;
                var presentHeight = sourceRect?.Height ?? bitmap.PixelHeight;
                var swapChainSize = GetPreferredSwapChainSize(presentWidth, presentHeight);

                EnsureSwapChain(swapChainSize.Width, swapChainSize.Height);
                if (_swapChain is null)
                {
                    Trace.WriteLine("HDRDBG: PresentCurrentBitmap aborted because swapchain is null after EnsureSwapChain.");
                    return;
                }

                using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
                var backBufferDesc = backBuffer.Description;
                var outputWidth = (int)backBufferDesc.Width;
                var outputHeight = (int)backBufferDesc.Height;

                string renderPath;
                if (_isShaderPipelineAvailable && TryRenderWithShader(backBuffer, sourceRect, bitmap.PixelWidth, bitmap.PixelHeight, outputWidth, outputHeight))
                {
                    // Shader path rendered.
                    renderPath = _currentUltraHdrPayload is null
                        ? "shader-scrgb"
                        : "shader-ultrahdr";
                }
                else
                {
                    if (sourceRect.HasValue)
                    {
                        var rect = sourceRect.Value;
                        var box = new Box(rect.X, rect.Y, 0, rect.X + rect.Width, rect.Y + rect.Height, 1);
                        _context.CopySubresourceRegion(backBuffer, 0, 0, 0, 0, _sourceTexture, 0, box);
                    }
                    else
                    {
                        _context.CopyResource(backBuffer, _sourceTexture);
                    }

                    _lastRenderedViewportWidth = outputWidth;
                    _lastRenderedViewportHeight = outputHeight;
                    renderPath = "copy-fallback";
                }

                LogRenderPathTransition(renderPath, outputWidth, outputHeight, sourceRect);
                LogAspectDiagnostics(bitmap, sourceRect, outputWidth, outputHeight);

                _swapChain.Present(1, PresentFlags.None);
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

            if (_source is null || _device is null || _context is null)
            {
                _deferredPresentRetryCount++;
                Trace.WriteLine($"HDRDBG: DeferredPresent retry={_deferredPresentRetryCount}/{MaxDeferredPresentRetries}, reason={_deferredPresentReason}, sourceNull={_source is null}, deviceNull={_device is null}, contextNull={_context is null}");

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

        private (int Width, int Height) GetPreferredSwapChainSize(int fallbackWidth, int fallbackHeight)
        {
            if (!_isShaderPipelineAvailable)
            {
                return (fallbackWidth, fallbackHeight);
            }

            if (_source?.CompositionTarget is null)
            {
                return (fallbackWidth, fallbackHeight);
            }

            if (ActualWidth <= 0.0 || ActualHeight <= 0.0)
            {
                return (fallbackWidth, fallbackHeight);
            }

            var transform = _source.CompositionTarget.TransformToDevice;
            var point = transform.Transform(new System.Windows.Point(ActualWidth, ActualHeight));
            var width = Math.Max(1, (int)Math.Ceiling(point.X));
            var height = Math.Max(1, (int)Math.Ceiling(point.Y));

            return (width, height);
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
            if (_source?.CompositionTarget is not null && ActualWidth > 0.0 && ActualHeight > 0.0)
            {
                var transform = _source.CompositionTarget.TransformToDevice;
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

        private bool TryRenderWithShader(ID3D11Texture2D backBuffer, Int32Rect? sourceRect, int sourceWidth, int sourceHeight, int presentWidth, int presentHeight)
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

                var sampledWidth = sourceRect?.Width ?? sourceWidth;
                var sampledHeight = sourceRect?.Height ?? sourceHeight;
                var viewportX = 0.0f;
                var viewportY = 0.0f;
                var viewportWidth = (float)presentWidth;
                var viewportHeight = (float)presentHeight;

                if (sampledWidth > 0 && sampledHeight > 0 && presentWidth > 0 && presentHeight > 0)
                {
                    var sampledAspect = sampledWidth / (double)sampledHeight;
                    var outputAspect = presentWidth / (double)presentHeight;

                    if (Math.Abs(sampledAspect - outputAspect) > 0.0001)
                    {
                        if (sampledAspect > outputAspect)
                        {
                            viewportHeight = (float)(presentWidth / sampledAspect);
                            viewportY = (presentHeight - viewportHeight) * 0.5f;
                        }
                        else
                        {
                            viewportWidth = (float)(presentHeight * sampledAspect);
                            viewportX = (presentWidth - viewportWidth) * 0.5f;
                        }

                        Trace.WriteLine(
                            $"HDRCHK: fit-viewport request={_currentRequestId}, sampled={sampledWidth}x{sampledHeight}, output={presentWidth}x{presentHeight}, " +
                            $"viewport={viewportWidth:F2}x{viewportHeight:F2}@({viewportX:F2},{viewportY:F2})");
                    }
                }

                _context.ClearRenderTargetView(rtv, new Color4(0f, 0f, 0f, 0f));
                _context.RSSetViewports(new[] { new Viewport(viewportX, viewportY, viewportWidth, viewportHeight, 0.0f, 1.0f) });
                _lastRenderedViewportWidth = viewportWidth;
                _lastRenderedViewportHeight = viewportHeight;
                _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);

                _context.VSSetShader(_vertexShader);
                _context.PSSetShader(_pixelShader);

                var constants = new PixelShaderConstants()
                {
                    UvRect = new Vector4(u0, v0, u1, v1),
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

            if (!EnableExperimentalShaderPath)
            {
                Trace.WriteLine("HDR: Experimental shader path disabled. Using copy fallback path.");
                return;
            }

            if (_device is null)
            {
                return;
            }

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

            const string pixelShaderSource = @"
Texture2D inputTexture : register(t0);
Texture2D gainTexture : register(t1);
SamplerState inputSampler : register(s0);
cbuffer PixelConstants : register(b0)
{
    float4 uvRect;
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
    float2 sampleUv = lerp(uvRect.xy, uvRect.zw, uv);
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

            try
            {
                var vsByteCode = Compiler.Compile(vertexShaderSource, "main", "HdrSwapChainHost_VS", "vs_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();
                var psByteCode = Compiler.Compile(pixelShaderSource, "main", "HdrSwapChainHost_PS", "ps_5_0", ShaderFlags.OptimizationLevel3, EffectFlags.None).ToArray();

                _vertexShader = _device.CreateVertexShader(vsByteCode, null);
                _pixelShader = _device.CreatePixelShader(psByteCode, null);

                var constantBufferDesc = new BufferDescription(
                    (uint)Marshal.SizeOf<PixelShaderConstants>(),
                    BindFlags.ConstantBuffer,
                    ResourceUsage.Default,
                    CpuAccessFlags.None,
                    ResourceOptionFlags.None,
                    0);
                _pixelConstantBuffer = _device.CreateBuffer(constantBufferDesc, (SubresourceData?)null);
                _samplerState = _device.CreateSamplerState(SamplerDescription.LinearClamp);

                _isShaderPipelineAvailable = _vertexShader is not null
                    && _pixelShader is not null
                    && _pixelConstantBuffer is not null
                    && _samplerState is not null;

                Trace.WriteLine($"HDR: Shader pipeline initialization result={_isShaderPipelineAvailable}");
            }
            catch (Exception ex)
            {
                _isShaderPipelineAvailable = false;
                Trace.WriteLine($"HDR: Shader pipeline initialization failed. {ex.Message}");
            }
        }

        private static Int32Rect? NormalizeSourceRect(Int32Rect? rect, int bitmapWidth, int bitmapHeight)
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

        private static (Half[] Data, uint RowPitch) CreateHalfBuffer(BitmapSource source)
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

        private static (byte[] Data, uint RowPitch) CreateBgra8Buffer(BitmapSource source)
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

        private void EnsureSwapChain(int width, int height)
        {
            if (_source is null || _device is null)
            {
                Trace.WriteLine($"HDRDBG: EnsureSwapChain skipped sourceNull={_source is null}, deviceNull={_device is null}");
                return;
            }

            var desiredFormat = GetDesiredSwapChainFormat();

            if (_swapChain is not null)
            {
                var desc = _swapChain.Description1;
                if (desc.Format == desiredFormat)
                {
                    if (desc.Width == (uint)width && desc.Height == (uint)height)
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
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipDiscard,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.None,
            };

            _swapChain = factory.CreateSwapChainForHwnd(_device, _source.Handle, swapChainDesc);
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
                _swapChain = factory.CreateSwapChainForHwnd(_device, _source.Handle, swapChainDesc);
                Trace.WriteLine($"HDR: SwapChain recreated. format={swapChainDesc.Format}, size={width}x{height}");

                var retryResult = TrySetColorSpace(_swapChain);
                _lastColorSpaceApplyResult = retryResult;
                _swapChainHdrPreference = _preferHdrPresentation;
                Trace.WriteLine($"HDR: SwapChain fallback result={retryResult}");

            }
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
                if (resetSwapChain4 is not null)
                {
                    var noneMetadata = default(HdrMetadataHdr10);
                    resetSwapChain4.SetHDRMetaData(HdrMetadataType.None, in noneMetadata);
                }

                return ColorSpaceApplyResult.None;
            }
            catch
            {
                // Best effort only.
                return ColorSpaceApplyResult.None;
            }
        }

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
                    var metadata = CreateHdr10Metadata(profile);
                    swapChain4.SetHDRMetaData(HdrMetadataType.Hdr10, in metadata);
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
                if (metadataResetSwapChain4 is not null)
                {
                    var noneMetadata = default(HdrMetadataHdr10);
                    metadataResetSwapChain4.SetHDRMetaData(HdrMetadataType.None, in noneMetadata);
                }

                return true;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDR: scRGB SetColorSpace1 failed. error={ex.Message}");
                return false;
            }
        }

        private static bool TryGetOutputDescription(IDXGISwapChain1 swapChain, out OutputDescription1 description)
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

        private static HdrMetadataHdr10 CreateHdr10Metadata(HdrDisplayEnvironment.HdrDisplayProfile profile)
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
                if (_sharedDevice is null || _sharedContext is null)
                {
                    ID3D11Device? device;
                    ID3D11DeviceContext? context;
                    var result = D3D11CreateDevice(
                        null,
                        DriverType.Hardware,
                        DeviceCreationFlags.BgraSupport,
                        Array.Empty<FeatureLevel>(),
                        out device,
                        out context);

                    if (result.Failure || device is null || context is null)
                    {
                        device?.Dispose();
                        context?.Dispose();
                        _device = null;
                        _context = null;
                        return;
                    }

                    _sharedDevice = device;
                    _sharedContext = context;
                }

                _sharedDeviceRefCount++;
                _device = _sharedDevice;
                _context = _sharedContext;
            }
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
            _vertexShader?.Dispose();
            _vertexShader = null;
            _pixelShader?.Dispose();
            _pixelShader = null;
            _samplerState?.Dispose();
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

                if (_sharedDeviceRefCount == 0)
                {
                    _sharedContext?.Dispose();
                    _sharedContext = null;
                    _sharedDevice?.Dispose();
                    _sharedDevice = null;
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseDevice();
            base.Dispose(disposing);
        }
    }
}
