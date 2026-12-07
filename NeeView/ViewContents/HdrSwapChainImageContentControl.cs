using System;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using NeeView.PageFrames;

namespace NeeView
{
    /// <summary>
    /// 実験用 True HDR 表示コントロール。
    /// </summary>
    public class HdrSwapChainImageContentControl : ImageContentControl
    {
        private const int RequiredPresentedFrames = 2;
        private const int RequiredPresentedFramesAfterFirst = 1;
        private const int RequiredStablePresentedOutputFrames = 1;
        private const int HostRevealDelayFrames = 1;
        private const int FrameDiagnosticsSelectedInterval = 6;
        private const int FrameDiagnosticsBackgroundInterval = 24;
        private static readonly bool IsFrameDiagnosticsEnabled = IsFrameDiagnosticsRequested();
        private static readonly ConditionalWeakTable<BitmapSource, BrightnessSnapshot> BrightnessSnapshots = new();
        private static readonly bool IsDebugOverlayEnabled = IsDebugOverlayRequested();
        private static readonly Stopwatch DebugStopwatch = Stopwatch.StartNew();
        private static readonly object DebugPopupLock = new();
        private static Popup? _debugPopup;
        private static TextBlock? _debugPopupTextBlock;
        private static Border? _debugPopupBorder;
        private static bool _debugPopupHooked;

        private BitmapSource? _bitmapSource;
        private Rect _viewbox;
        private HdrSwapChainHost? _host;
        private bool _preferHdrPresentation;
        private string? _ultraHdrPayloadKey;
        private Rectangle? _fallbackRectangle;
        private int _pendingFallbackHideFrames;
        private bool _isRenderingHooked;
        private long _debugSequence;
        private int _currentFramePresentedCount;
        private long _pendingRequestId;
        private int _postFirstFramePresentedCount;
        private bool _hasFirstFramePresentedForCurrentRequest;
        private int _lastPresentedOutputWidth;
        private int _lastPresentedOutputHeight;
        private int _stablePresentedOutputCount;
        private bool _isReadyForDisplayRaised;
        private bool _hasPresentedFrameAtLeastOnce;
        private Visibility? _lastLoggedFallbackVisibility;
        private Visibility? _lastLoggedHostVisibility;
        private bool _isFrameDiagnosticsHooked;
        private long _frameDiagnosticsSequence;
        private double _lastFrameDiagnosticsRenderingTime = double.NaN;
        private readonly int _instanceId;

        // 作り始めた時刻。フィールドの初期化子は基底クラスのコンストラクタより先に走るので、
        // 基底クラスから呼ばれる CreateTarget の分も含めて測れる。
        private readonly long _perfCreatedAt = HdrPerfLog.Now;
        private double _perfFallbackImageMs;

        private sealed class BrightnessSnapshot
        {
            public BrightnessSnapshot(double averageLuminance, int sampleCount)
            {
                AverageLuminance = averageLuminance;
                SampleCount = sampleCount;
            }

            public double AverageLuminance { get; }
            public int SampleCount { get; }
        }

        public event EventHandler? ReadyForDisplay;

        public int PostFirstFramePresentedCount => _postFirstFramePresentedCount;

        public bool HasFirstFramePresentedForCurrentRequest => _hasFirstFramePresentedForCurrentRequest;

        public long PerfCreatedAt => _perfCreatedAt;

        /// <summary>
        /// CreateTarget で代わりの画像を作るのにかかったミリ秒。
        /// </summary>
        public double PerfFallbackImageMs => _perfFallbackImageMs;

        public HdrSwapChainImageContentControl(PageFrameElement source, ImageSource image, ViewContentSize contentSize, PageBackgroundSource backgroundSource, bool preferHdrPresentation, string? ultraHdrPayloadKey)
            : base(source, image, contentSize, backgroundSource)
        {
            _instanceId = RuntimeHelpers.GetHashCode(this);
            _preferHdrPresentation = preferHdrPresentation;
            _ultraHdrPayloadKey = ultraHdrPayloadKey;
        }

        protected override TargetElement CreateTarget(ImageSource imageSource, Rect viewbox)
        {
            if (imageSource is not BitmapSource bitmap)
            {
                var fallback = new Image() { Source = imageSource };
                return new TargetElement(fallback, fallback);
            }

            // NOTE: CreateTarget() is called from base constructor before this derived
            // constructor body runs. Do not depend on _preferHdrPresentation here.
            var initialPreferHdrPresentation = Config.Current.Image.Standard.IsHdrDisplayEnabled;
            var isHdrSource = IsHdrSource(bitmap);

            _bitmapSource = bitmap;
            _viewbox = viewbox;
            Trace.WriteLine($"HDRDBG: HdrSwapChainImageContentControl.CreateTarget size={bitmap.PixelWidth}x{bitmap.PixelHeight}, format={bitmap.Format}, viewbox={viewbox}, preferHdr={initialPreferHdrPresentation}, hdrSource={isHdrSource}");

            var perfFallbackStart = HdrPerfLog.Now;
            var transitionFallbackImage = CreateFallbackImageSource(bitmap);
            _perfFallbackImageMs = HdrPerfLog.Since(perfFallbackStart);

            _fallbackRectangle = new Rectangle()
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Fill = BrushImageContentTools.CreateImageBrush(
                    transitionFallbackImage,
                    viewbox,
                    Stretch.Uniform),
                Visibility = Visibility.Visible,
                IsHitTestVisible = false,
            };

            _host = new HdrSwapChainHost();
            // CreateTarget は派生クラスのコンストラクタより先に呼ばれ、_instanceId はまだ入っていない。
            _host.PerfOwnerId = RuntimeHelpers.GetHashCode(this);
            _host.Visibility = Visibility.Hidden;
            LogVisualStateTransition("CreateTarget");
            _host.FramePresented += (_, e) =>
            {
                // PresentBitmap() can synchronously raise FramePresented before
                // _pendingRequestId is updated at the call site. Treat only older
                // request ids as stale.
                if (e.RequestId < _pendingRequestId || !ReferenceEquals(e.Bitmap, _bitmapSource))
                {
                    Trace.WriteLine($"HDRDBG: FramePresented filtered. reqId={e.RequestId}, pendingReqId={_pendingRequestId}, bitmapMatch={ReferenceEquals(e.Bitmap, _bitmapSource)}, hdrMode={IsHdrFrameHoldMode()}");
                    UpdateDebugOverlay($"FramePresented(stale:{e.RequestId})");
                    return;
                }

                _hasPresentedFrameAtLeastOnce = true;

                OnCurrentFramePresented($"FramePresented(current:{e.RequestId})", isFirstFramePresented: false, outputWidth: e.OutputWidth, outputHeight: e.OutputHeight);
            };
            _host.FirstFramePresented += (_, _) =>
            {
                _hasPresentedFrameAtLeastOnce = true;
                OnCurrentFramePresented("FirstFramePresented", isFirstFramePresented: true);
            };
            _host.Loaded += (_, _) =>
            {
                Trace.WriteLine("HDRDBG: HdrSwapChainHost loaded. PresentCurrentBitmap() invoked.");
                UpdateDebugOverlay("HostLoaded");
                PresentCurrentBitmap();
            };
            _pendingRequestId = 0;

            var root = new Grid()
            {
                ClipToBounds = true,
            };
            root.Children.Add(new Rectangle()
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Fill = Brushes.Transparent,
            });
            root.Children.Add(_fallbackRectangle);
            root.Children.Add(_host);
            if (IsDebugOverlayEnabled)
            {
                EnsureGlobalDebugPopup();
            }
            StartFrameDiagnostics();
            UpdateDebugOverlay("CreateTarget");

            // The fallback can intentionally keep the previous frame and may have
            // different dimensions than the current image. Do not use it as scaling target.
            return new TargetElement(root, root);
        }

        public void NotifyRenderTransformChanged()
        {
            // 位置の追いかけはホスト側で毎フレームまとめて行う。
            _host?.RequestGeometryUpdate();
        }

        public void UpdateImage(BitmapSource bitmapSource, Rect viewbox, bool preferHdrPresentation, string? ultraHdrPayloadKey)
        {
            _bitmapSource = bitmapSource;
            _viewbox = viewbox;
            _preferHdrPresentation = preferHdrPresentation;
            _ultraHdrPayloadKey = ultraHdrPayloadKey;
            var keepPreviousFallback = IsHdrFrameHoldMode() && _hasPresentedFrameAtLeastOnce;
            var useUniformFallbackStretch = _preferHdrPresentation;
            // Always refresh fallback to the current source to avoid stale previous-image hold
            // when rapid switching stops on a different page.
            UpdateFallback(bitmapSource, viewbox);
            SetFallbackStretch(useUniformFallbackStretch ? Stretch.Uniform : Stretch.Fill);
            CancelFallbackHide();
            _currentFramePresentedCount = 0;
            _postFirstFramePresentedCount = 0;
            _hasFirstFramePresentedForCurrentRequest = false;
            _lastPresentedOutputWidth = 0;
            _lastPresentedOutputHeight = 0;
            _stablePresentedOutputCount = 0;
            _isReadyForDisplayRaised = false;

            if (keepPreviousFallback)
            {
                // Keep fallback visible until the next frame is actually ready.
                // Showing the stale swapchain host while layout is changing can cause temporary aspect distortion.
                SetVisualState(Visibility.Visible, Visibility.Hidden, "UpdateImage(HDR-overlay-hold-fallback)");
                UpdateDebugOverlay("UpdateImage(HDR-overlay-hold-fallback)");
            }
            else
            {
                SetVisualState(Visibility.Visible, Visibility.Hidden, "UpdateImage(SDR-fallback)");
                UpdateDebugOverlay("UpdateImage(SDR-fallback)");
            }

            Trace.WriteLine($"HDRDBG: HdrSwapChainImageContentControl.UpdateImage size={bitmapSource.PixelWidth}x{bitmapSource.PixelHeight}, format={bitmapSource.Format}, viewbox={viewbox}, preferHdr={_preferHdrPresentation}");
            PresentCurrentBitmap();
        }

        private void UpdateFallback(BitmapSource bitmapSource, Rect viewbox)
        {
            if (_fallbackRectangle is null)
            {
                return;
            }

            var fallbackImage = CreateFallbackImageSource(bitmapSource);
            _fallbackRectangle.Fill = BrushImageContentTools.CreateImageBrush(fallbackImage, viewbox, Stretch.Fill);
        }

        private void SetFallbackStretch(Stretch stretch)
        {
            if (_fallbackRectangle?.Fill is not ImageBrush imageBrush)
            {
                return;
            }

            imageBrush.Stretch = stretch;
        }

        private void ScheduleFallbackHide()
        {
            if (_fallbackRectangle is null || _host is null)
            {
                return;
            }

            _pendingFallbackHideFrames = HostRevealDelayFrames;
            UpdateDebugOverlay($"ScheduleHostReveal({HostRevealDelayFrames})");
            if (_isRenderingHooked)
            {
                return;
            }

            CompositionTarget.Rendering += OnRendering;
            _isRenderingHooked = true;
        }

        private void CancelFallbackHide()
        {
            _pendingFallbackHideFrames = 0;
            if (!_isRenderingHooked)
            {
                return;
            }

            CompositionTarget.Rendering -= OnRendering;
            _isRenderingHooked = false;
            UpdateDebugOverlay("CancelFallbackHide");
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            if (_pendingFallbackHideFrames > 0)
            {
                _pendingFallbackHideFrames--;
            }

            if (_pendingFallbackHideFrames > 0)
            {
                return;
            }

            if (_host is not null)
            {
                _host.Visibility = Visibility.Visible;
            }
            if (_fallbackRectangle is not null)
            {
                _fallbackRectangle.Visibility = Visibility.Collapsed;
            }
            LogVisualStateTransition("RevealHostAndHideFallback");
            UpdateDebugOverlay("RevealHostAndHideFallback");

            CancelFallbackHide();
        }

        private void OnCurrentFramePresented(string stage)
        {
            OnCurrentFramePresented(stage, isFirstFramePresented: false, outputWidth: 0, outputHeight: 0);
        }

        private void OnCurrentFramePresented(string stage, bool isFirstFramePresented, int outputWidth = 0, int outputHeight = 0)
        {
            Trace.WriteLine($"HDRDBG: OnCurrentFramePresented stage={stage}, hdrMode={IsHdrFrameHoldMode()}, isFirst={isFirstFramePresented}, output={outputWidth}x{outputHeight}, stable={_stablePresentedOutputCount}, postFirst={_postFirstFramePresentedCount}, hasFirst={_hasFirstFramePresentedForCurrentRequest}, ready={_isReadyForDisplayRaised}, req={_pendingRequestId}");
            if (IsHdrFrameHoldMode())
            {
                if (_isReadyForDisplayRaised)
                {
                    return;
                }

                _currentFramePresentedCount++;
                if (isFirstFramePresented)
                {
                    _hasFirstFramePresentedForCurrentRequest = true;
                    _postFirstFramePresentedCount = 0;
                }

                if (_hasFirstFramePresentedForCurrentRequest)
                {
                    _postFirstFramePresentedCount++;
                }

                if (outputWidth > 0 && outputHeight > 0)
                {
                    if (_lastPresentedOutputWidth == outputWidth && _lastPresentedOutputHeight == outputHeight)
                    {
                        _stablePresentedOutputCount++;
                    }
                    else
                    {
                        _lastPresentedOutputWidth = outputWidth;
                        _lastPresentedOutputHeight = outputHeight;
                        _stablePresentedOutputCount = 1;
                    }
                }

                UpdateDebugOverlay($"{stage}[HDR-hold:{_currentFramePresentedCount}/post:{_postFirstFramePresentedCount}]");

                if (!_hasFirstFramePresentedForCurrentRequest)
                {
                    return;
                }

                if (_postFirstFramePresentedCount < RequiredPresentedFramesAfterFirst)
                {
                    return;
                }

                if (_stablePresentedOutputCount < RequiredStablePresentedOutputFrames)
                {
                    Trace.WriteLine($"HDRDBG: Keep fallback until output stabilizes. req={_pendingRequestId}, stable={_stablePresentedOutputCount}/{RequiredStablePresentedOutputFrames}, output={_lastPresentedOutputWidth}x{_lastPresentedOutputHeight}");
                    return;
                }

                if (_host is not null)
                {
                    _host.Visibility = Visibility.Visible;
                }
                if (_fallbackRectangle is not null)
                {
                    _fallbackRectangle.Visibility = Visibility.Collapsed;
                }
                LogVisualStateTransition("HDR-hold ready-host-only");
                Trace.WriteLine($"HDRDBG: Reveal host in HDR-hold without fallback overlap. req={_pendingRequestId}, presented={_currentFramePresentedCount}, postFirst={_postFirstFramePresentedCount}");

                if (!_isReadyForDisplayRaised)
                {
                    _isReadyForDisplayRaised = true;
                    HdrPerfLog.Write($"ctrl={_instanceId} ready sinceCreate={HdrPerfLog.Since(_perfCreatedAt):0.0} presented={_currentFramePresentedCount}");
                    ReadyForDisplay?.Invoke(this, EventArgs.Empty);
                }
                return;
            }

            _currentFramePresentedCount++;
            UpdateDebugOverlay($"{stage}[{_currentFramePresentedCount}]");

            if (_currentFramePresentedCount < RequiredPresentedFrames)
            {
                return;
            }

            ScheduleFallbackHide();
        }

        private bool IsHdrFrameHoldMode()
        {
            return _preferHdrPresentation
                && _bitmapSource is not null
                && IsHdrSource(_bitmapSource);
        }

        private bool IsHdrSource(BitmapSource bitmapSource)
        {
            if (bitmapSource.Format == PixelFormats.Rgba128Float)
            {
                return true;
            }

            return HdrSwapChainHost.HasUltraHdrPayload(bitmapSource, _ultraHdrPayloadKey);
        }

        private static ImageSource CreateFallbackImageSource(BitmapSource bitmapSource)
        {
            if (bitmapSource.Format != PixelFormats.Rgba128Float)
            {
                return bitmapSource;
            }

            var sdrBitmap = new FormatConvertedBitmap(bitmapSource, PixelFormats.Bgra32, null, 0);
            sdrBitmap.Freeze();
            return sdrBitmap;
        }

        private void PresentCurrentBitmap()
        {
            if (_host is null || _bitmapSource is null)
            {
                Trace.WriteLine($"HDRDBG: PresentCurrentBitmap skipped. hostNull={_host is null}, bitmapNull={_bitmapSource is null}");
                return;
            }

            Trace.WriteLine($"HDRDBG: PresentCurrentBitmap forward to host. size={_bitmapSource.PixelWidth}x{_bitmapSource.PixelHeight}, format={_bitmapSource.Format}");
            UpdateDebugOverlay("PresentCurrentBitmap");
            _pendingRequestId = _host.PresentBitmap(_bitmapSource, CreatePresentationSourceRect(_bitmapSource), _preferHdrPresentation, _ultraHdrPayloadKey);
        }

        private void SetVisualState(Visibility fallbackVisibility, Visibility hostVisibility, string stage)
        {
            if (_fallbackRectangle is not null)
            {
                _fallbackRectangle.Visibility = fallbackVisibility;
            }

            if (_host is not null)
            {
                _host.Visibility = hostVisibility;
            }

            LogVisualStateTransition(stage);
        }

        private void LogVisualStateTransition(string stage)
        {
            if (_fallbackRectangle is null || _host is null)
            {
                return;
            }

            var fallbackVisibility = _fallbackRectangle.Visibility;
            var hostVisibility = _host.Visibility;
            if (_lastLoggedFallbackVisibility == fallbackVisibility && _lastLoggedHostVisibility == hostVisibility)
            {
                return;
            }

            _lastLoggedFallbackVisibility = fallbackVisibility;
            _lastLoggedHostVisibility = hostVisibility;
            var sizeText = _bitmapSource is null ? "null" : $"{_bitmapSource.PixelWidth}x{_bitmapSource.PixelHeight}";
            Trace.WriteLine($"HDRVIS: {stage} id={_instanceId}, fb={fallbackVisibility}, host={hostVisibility}, req={_pendingRequestId}, bmp={sizeText}, preferHdr={_preferHdrPresentation}");
        }

        private void UpdateDebugOverlay(string stage)
        {
            if (!IsDebugOverlayEnabled)
            {
                return;
            }

            var hostVisible = _host?.Visibility.ToString() ?? "null";
            var fallbackVisible = _fallbackRectangle?.Visibility.ToString() ?? "null";
            var sizeText = _bitmapSource is null ? "null" : $"{_bitmapSource.PixelWidth}x{_bitmapSource.PixelHeight}";
            var sequence = ++_debugSequence;
            var ms = DebugStopwatch.Elapsed.TotalMilliseconds;

            WindowTitle.SetDebugSuffix($"HDRDBG id={_instanceId} {ms:F1}ms #{sequence} {stage} bmp={sizeText} fb={fallbackVisible} host={hostVisible} p={_currentFramePresentedCount} req={_pendingRequestId}");

            if (_debugPopupTextBlock is null)
            {
                return;
            }

            var sb = new StringBuilder(160);
            sb.Append("HDRDBG ");
            sb.Append("id=");
            sb.Append(_instanceId);
            sb.Append(' ');
            sb.Append(ms.ToString("F1"));
            sb.Append("ms #");
            sb.Append(sequence);
            sb.AppendLine();
            sb.Append("Stage: ");
            sb.AppendLine(stage);
            sb.Append("Bitmap: ");
            sb.AppendLine(sizeText);
            sb.Append("Fallback: ");
            sb.AppendLine(fallbackVisible);
            sb.Append("Host: ");
            sb.AppendLine(hostVisible);
            sb.Append("HideFrames: ");
            sb.AppendLine(_pendingFallbackHideFrames.ToString());
            sb.Append("Presented: ");
            sb.AppendLine(_currentFramePresentedCount.ToString());
            sb.Append("Request: ");
            sb.Append(_pendingRequestId);

            _debugPopupTextBlock.Text = sb.ToString();
            RepositionGlobalDebugPopup();
        }

        private void StartFrameDiagnostics()
        {
            if (!IsFrameDiagnosticsEnabled || _isFrameDiagnosticsHooked)
            {
                return;
            }

            CompositionTarget.Rendering += OnFrameDiagnosticsRendering;
            _isFrameDiagnosticsHooked = true;
        }

        private void StopFrameDiagnostics()
        {
            if (!_isFrameDiagnosticsHooked)
            {
                return;
            }

            CompositionTarget.Rendering -= OnFrameDiagnosticsRendering;
            _isFrameDiagnosticsHooked = false;
        }

        private void OnFrameDiagnosticsRendering(object? sender, EventArgs e)
        {
            if (!IsFrameDiagnosticsEnabled)
            {
                return;
            }

            var sequence = unchecked(++_frameDiagnosticsSequence);
            var renderingTime = e is RenderingEventArgs renderingEventArgs
                ? renderingEventArgs.RenderingTime.TotalMilliseconds
                : -1.0;

            if (!ShouldEmitFrameDiagnosticsLog(renderingTime, out var container))
            {
                return;
            }

            var (avgLuma, sampleCount) = GetAverageLuminance(_bitmapSource);
            var fallbackVisibility = _fallbackRectangle?.Visibility.ToString() ?? "null";
            var hostVisibility = _host?.Visibility.ToString() ?? "null";
            var pathPosition = GetPathPosition();
            var containerState = GetContainerState(container);

            Trace.WriteLine(
                $"HDRFRAME: id={_instanceId}, seq={sequence}, t={renderingTime:F2}ms, " +
                $"luma={(double.IsNaN(avgLuma) ? "nan" : avgLuma.ToString("F4"))}, samples={sampleCount}, " +
                $"path={pathPosition}, controlVis={Visibility}, controlOpacity={Opacity:F2}, " +
                $"fb={fallbackVisibility}, host={hostVisibility}, req={_pendingRequestId}, container={containerState}");
        }

        private bool ShouldEmitFrameDiagnosticsLog(double renderingTime, out PageFrameContainer? container)
        {
            container = FindContainer();

            // Guard against duplicate Rendering callbacks in a single timing tick.
            if (renderingTime >= 0.0 && Math.Abs(renderingTime - _lastFrameDiagnosticsRenderingTime) < 0.0001)
            {
                return false;
            }

            _lastFrameDiagnosticsRenderingTime = renderingTime;

            var interval = FrameDiagnosticsBackgroundInterval;
            if (container is not null)
            {
                var isSelectedVisible = container.Activity.IsSelected && container.Activity.IsVisible;
                var isTransitioning = !container.IsStable
                    || _fallbackRectangle?.Visibility == Visibility.Visible
                    || _host?.Visibility != Visibility.Visible;

                if (isSelectedVisible || isTransitioning)
                {
                    interval = FrameDiagnosticsSelectedInterval;
                }
            }

            if (interval <= 1)
            {
                return true;
            }

            return (_frameDiagnosticsSequence % interval) == 0;
        }

        private string GetPathPosition()
        {
            var fallbackVisible = _fallbackRectangle?.Visibility == Visibility.Visible;
            var hostVisible = _host?.Visibility == Visibility.Visible;

            if (fallbackVisible && hostVisible)
            {
                return "fallback+host";
            }

            if (hostVisible)
            {
                return "host-front";
            }

            if (fallbackVisible)
            {
                return "fallback-front";
            }

            return "none";
        }

        private string GetContainerState(PageFrameContainer? container)
        {
            return container is null
                ? "none"
                : $"vis={container.Visibility},op={container.Opacity:F2},stable={container.IsStable},hit={container.IsHitTestVisible},selected={container.Activity.IsSelected},activityVisible={container.Activity.IsVisible}";
        }

        private PageFrameContainer? FindContainer()
        {
            DependencyObject? current = this;
            while (current is not null)
            {
                if (current is PageFrameContainer container)
                {
                    return container;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        private static (double averageLuminance, int sampleCount) GetAverageLuminance(BitmapSource? bitmap)
        {
            if (bitmap is null)
            {
                return (double.NaN, 0);
            }

            if (BrightnessSnapshots.TryGetValue(bitmap, out var cached))
            {
                return (cached.AverageLuminance, cached.SampleCount);
            }

            var computed = ComputeAverageLuminance(bitmap);
            BrightnessSnapshots.Add(bitmap, computed);
            return (computed.AverageLuminance, computed.SampleCount);
        }

        private static BrightnessSnapshot ComputeAverageLuminance(BitmapSource bitmap)
        {
            try
            {
                BitmapSource sampleSource = bitmap;
                if (sampleSource.Format != PixelFormats.Bgra32 && sampleSource.Format != PixelFormats.Pbgra32)
                {
                    sampleSource = new FormatConvertedBitmap(sampleSource, PixelFormats.Bgra32, null, 0);
                }

                var width = sampleSource.PixelWidth;
                var height = sampleSource.PixelHeight;
                if (width <= 0 || height <= 0)
                {
                    return new BrightnessSnapshot(double.NaN, 0);
                }

                var stepX = Math.Max(1, width / 64);
                var stepY = Math.Max(1, height / 64);
                var stride = width * 4;
                var rowBuffer = ArrayPool<byte>.Shared.Rent(stride);

                try
                {
                    double sum = 0.0;
                    int count = 0;

                    for (int y = 0; y < height; y += stepY)
                    {
                        sampleSource.CopyPixels(new Int32Rect(0, y, width, 1), rowBuffer, stride, 0);

                        for (int x = 0; x < width; x += stepX)
                        {
                            var index = x * 4;
                            var b = rowBuffer[index + 0] / 255.0;
                            var g = rowBuffer[index + 1] / 255.0;
                            var r = rowBuffer[index + 2] / 255.0;
                            var luma = 0.2126 * r + 0.7152 * g + 0.0722 * b;
                            sum += luma;
                            count++;
                        }
                    }

                    if (count <= 0)
                    {
                        return new BrightnessSnapshot(double.NaN, 0);
                    }

                    return new BrightnessSnapshot(sum / count, count);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rowBuffer);
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDRFRAME: luminance computation failed. {ex.Message}");
                return new BrightnessSnapshot(double.NaN, 0);
            }
        }

        private static void EnsureGlobalDebugPopup()
        {
            lock (DebugPopupLock)
            {
                if (_debugPopup is null)
                {
                    _debugPopupTextBlock = new TextBlock()
                    {
                        Foreground = Brushes.Lime,
                        FontSize = 12.0,
                        FontFamily = new FontFamily("Consolas"),
                        IsHitTestVisible = false,
                        TextWrapping = TextWrapping.NoWrap,
                    };

                    _debugPopupBorder = new Border()
                    {
                        Background = new SolidColorBrush(Color.FromArgb(176, 0, 0, 0)),
                        Padding = new Thickness(6, 4, 6, 4),
                        Child = _debugPopupTextBlock,
                        IsHitTestVisible = false,
                    };

                    _debugPopup = new Popup()
                    {
                        AllowsTransparency = true,
                        Placement = PlacementMode.Absolute,
                        StaysOpen = true,
                        IsHitTestVisible = false,
                        Child = _debugPopupBorder,
                    };
                }

                if (!_debugPopupHooked)
                {
                    MainWindow.Current.LocationChanged += (_, _) => RepositionGlobalDebugPopup();
                    MainWindow.Current.SizeChanged += (_, _) => RepositionGlobalDebugPopup();
                    MainWindow.Current.StateChanged += (_, _) => RepositionGlobalDebugPopup();
                    _debugPopupHooked = true;
                }

                RepositionGlobalDebugPopup();
                _debugPopup.IsOpen = true;
            }
        }

        private static void RepositionGlobalDebugPopup()
        {
            if (_debugPopup is null || _debugPopupBorder is null)
            {
                return;
            }

            var window = MainWindow.Current;
            if (!window.IsVisible || window.ActualWidth <= 0 || window.ActualHeight <= 0)
            {
                return;
            }

            _debugPopupBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = _debugPopupBorder.DesiredSize;
            var topLeft = window.PointToScreen(new Point(0, 0));
            _debugPopup.HorizontalOffset = topLeft.X + Math.Max(8.0, window.ActualWidth - size.Width - 16.0);
            _debugPopup.VerticalOffset = topLeft.Y + 44.0;
        }

        private static bool IsDebugOverlayRequested()
        {
            var env = System.Environment.GetEnvironmentVariable("NEEVIEW_HDR_DEBUG_OVERLAY");
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (AppContext.TryGetSwitch("NeeView.HdrDebugOverlay", out var enabled) && enabled)
            {
                return true;
            }

            return false;
        }

        private static bool IsFrameDiagnosticsRequested()
        {
            var env = System.Environment.GetEnvironmentVariable("NEEVIEW_HDR_FRAME_DIAGNOSTICS");
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (AppContext.TryGetSwitch("NeeView.HdrFrameDiagnostics", out var enabled) && enabled)
            {
                return true;
            }

            return false;
        }

        private Int32Rect? CreatePresentationSourceRect(BitmapSource bitmap)
        {
            if (_viewbox.IsEmpty)
            {
                return null;
            }

            var x = Math.Clamp(_viewbox.X, 0.0, 1.0);
            var y = Math.Clamp(_viewbox.Y, 0.0, 1.0);
            var width = Math.Clamp(_viewbox.Width, 0.0, 1.0 - x);
            var height = Math.Clamp(_viewbox.Height, 0.0, 1.0 - y);

            if (width <= 0.0 || height <= 0.0)
            {
                return null;
            }

            if (x <= 0.0 && y <= 0.0 && width >= 0.9999 && height >= 0.9999)
            {
                return null;
            }

            var pixelX = (int)Math.Floor(x * bitmap.PixelWidth);
            var pixelY = (int)Math.Floor(y * bitmap.PixelHeight);
            var pixelWidth = Math.Max(1, (int)Math.Ceiling(width * bitmap.PixelWidth));
            var pixelHeight = Math.Max(1, (int)Math.Ceiling(height * bitmap.PixelHeight));

            if (pixelX + pixelWidth > bitmap.PixelWidth)
            {
                pixelWidth = bitmap.PixelWidth - pixelX;
            }

            if (pixelY + pixelHeight > bitmap.PixelHeight)
            {
                pixelHeight = bitmap.PixelHeight - pixelY;
            }

            if (pixelWidth <= 0 || pixelHeight <= 0)
            {
                return null;
            }

            return new Int32Rect(pixelX, pixelY, pixelWidth, pixelHeight);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Trace.WriteLine("HDRDBG: HdrSwapChainImageContentControl.Dispose");
                if (IsDebugOverlayEnabled)
                {
                    WindowTitle.SetDebugSuffix("HDRDBG disposed");
                }
                CancelFallbackHide();
                StopFrameDiagnostics();
                _host?.Dispose();
                _host = null;
                _fallbackRectangle = null;
            }

            base.Dispose(disposing);
        }
    }
}
