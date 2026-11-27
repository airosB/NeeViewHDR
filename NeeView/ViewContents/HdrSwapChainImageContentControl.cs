using System;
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
        private const int RequiredPresentedFramesAfterFirst = 6;
        private const int HostRevealDelayFrames = 1;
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
        private Rectangle? _fallbackRectangle;
        private int _pendingFallbackHideFrames;
        private bool _isRenderingHooked;
        private long _debugSequence;
        private int _currentFramePresentedCount;
        private long _pendingRequestId;
        private int _postFirstFramePresentedCount;
        private bool _hasFirstFramePresentedForCurrentRequest;
        private bool _isReadyForDisplayRaised;
        private readonly int _instanceId;

        public event EventHandler? ReadyForDisplay;

        public HdrSwapChainImageContentControl(PageFrameElement source, ImageSource image, ViewContentSize contentSize, PageBackgroundSource backgroundSource, bool preferHdrPresentation)
            : base(source, image, contentSize, backgroundSource)
        {
            _instanceId = RuntimeHelpers.GetHashCode(this);
            _preferHdrPresentation = preferHdrPresentation;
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

            _bitmapSource = bitmap;
            _viewbox = viewbox;
            Trace.WriteLine($"HDRDBG: HdrSwapChainImageContentControl.CreateTarget size={bitmap.PixelWidth}x{bitmap.PixelHeight}, format={bitmap.Format}, viewbox={viewbox}, preferHdr={initialPreferHdrPresentation}");

            var transitionFallbackImage = CreateFallbackImageSource(bitmap);

            _fallbackRectangle = new Rectangle()
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Fill = transitionFallbackImage is null
                    ? Brushes.Transparent
                    : BrushImageContentTools.CreateImageBrush(transitionFallbackImage, viewbox, Stretch.Uniform),
                Visibility = Visibility.Visible,
                IsHitTestVisible = false,
            };

            _host = new HdrSwapChainHost();
            _host.Visibility = Visibility.Hidden;
            _host.FramePresented += (_, e) =>
            {
                // PresentBitmap() can synchronously raise FramePresented before
                // _pendingRequestId is updated at the call site. Treat only older
                // request ids as stale.
                if (e.RequestId < _pendingRequestId || !ReferenceEquals(e.Bitmap, _bitmapSource))
                {
                    UpdateDebugOverlay($"FramePresented(stale:{e.RequestId})");
                    return;
                }

                OnCurrentFramePresented($"FramePresented(current:{e.RequestId})", isFirstFramePresented: false);
            };
            _host.FirstFramePresented += (_, _) =>
            {
                OnCurrentFramePresented("FirstFramePresented", isFirstFramePresented: true);
            };
            _host.Loaded += (_, _) =>
            {
                Trace.WriteLine("HDRDBG: HdrSwapChainHost loaded. PresentCurrentBitmap() invoked.");
                UpdateDebugOverlay("HostLoaded");
                PresentCurrentBitmap();
            };
            _pendingRequestId = _host.PresentBitmap(bitmap, CreatePresentationSourceRect(bitmap), initialPreferHdrPresentation);

            var root = new Grid();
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
            UpdateDebugOverlay("CreateTarget");

            // The fallback can intentionally keep the previous frame and may have
            // different dimensions than the current image. Do not use it as scaling target.
            return new TargetElement(root, root);
        }

        public void UpdateImage(BitmapSource bitmapSource, Rect viewbox, bool preferHdrPresentation)
        {
            _bitmapSource = bitmapSource;
            _viewbox = viewbox;
            _preferHdrPresentation = preferHdrPresentation;
            UpdateFallback(bitmapSource, viewbox);
            CancelFallbackHide();
            _currentFramePresentedCount = 0;
            _postFirstFramePresentedCount = 0;
            _hasFirstFramePresentedForCurrentRequest = false;
            _isReadyForDisplayRaised = false;

            if (IsHdrFrameHoldMode())
            {
                if (_fallbackRectangle is not null)
                {
                    _fallbackRectangle.Visibility = Visibility.Collapsed;
                }
                if (_host is not null)
                {
                    // Keep the previous swap-chain frame visible until the next frame is actually presented.
                    _host.Visibility = Visibility.Visible;
                }
                UpdateDebugOverlay("UpdateImage(HDR-overlay-hold)");
            }
            else
            {
                if (_fallbackRectangle is not null)
                {
                    _fallbackRectangle.Visibility = Visibility.Visible;
                }
                if (_host is not null)
                {
                    _host.Visibility = Visibility.Hidden;
                }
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

            if (_preferHdrPresentation && bitmapSource.Format == PixelFormats.Rgba128Float)
            {
                // HDR transition path keeps the previous swap-chain frame and does not
                // show SDR-converted fallback to avoid clipped highlights.
                _fallbackRectangle.Fill = Brushes.Transparent;
                return;
            }

            var fallbackImage = CreateFallbackImageSource(bitmapSource);
            _fallbackRectangle.Fill = BrushImageContentTools.CreateImageBrush(fallbackImage, viewbox, Stretch.Uniform);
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

            if (_fallbackRectangle is not null)
            {
                _fallbackRectangle.Visibility = Visibility.Collapsed;
            }
            if (_host is not null)
            {
                _host.Visibility = Visibility.Visible;
            }
            UpdateDebugOverlay("RevealHostAndHideFallback");

            CancelFallbackHide();
        }

        private void OnCurrentFramePresented(string stage)
        {
            OnCurrentFramePresented(stage, isFirstFramePresented: false);
        }

        private void OnCurrentFramePresented(string stage, bool isFirstFramePresented)
        {
            if (IsHdrFrameHoldMode())
            {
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

                UpdateDebugOverlay($"{stage}[HDR-hold:{_currentFramePresentedCount}/post:{_postFirstFramePresentedCount}]");

                if (!_hasFirstFramePresentedForCurrentRequest)
                {
                    return;
                }

                if (_postFirstFramePresentedCount < RequiredPresentedFramesAfterFirst)
                {
                    return;
                }

                if (_fallbackRectangle is not null)
                {
                    _fallbackRectangle.Visibility = Visibility.Collapsed;
                }
                if (_host is not null)
                {
                    _host.Visibility = Visibility.Visible;
                }

                if (!_isReadyForDisplayRaised)
                {
                    _isReadyForDisplayRaised = true;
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
                && _bitmapSource is not null;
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
            _pendingRequestId = _host.PresentBitmap(_bitmapSource, CreatePresentationSourceRect(_bitmapSource), _preferHdrPresentation);
        }

        private void UpdateDebugOverlay(string stage)
        {
            var hostVisible = _host?.Visibility.ToString() ?? "null";
            var fallbackVisible = _fallbackRectangle?.Visibility.ToString() ?? "null";
            var sizeText = _bitmapSource is null ? "null" : $"{_bitmapSource.PixelWidth}x{_bitmapSource.PixelHeight}";
            var sequence = ++_debugSequence;
            var ms = DebugStopwatch.Elapsed.TotalMilliseconds;

            WindowTitle.SetDebugSuffix($"HDRDBG id={_instanceId} {ms:F1}ms #{sequence} {stage} bmp={sizeText} fb={fallbackVisible} host={hostVisible} p={_currentFramePresentedCount} req={_pendingRequestId}");

            if (!IsDebugOverlayEnabled || _debugPopupTextBlock is null)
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
            return true;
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
                WindowTitle.SetDebugSuffix("HDRDBG disposed");
                CancelFallbackHide();
                _host?.Dispose();
                _host = null;
                _fallbackRectangle = null;
            }

            base.Dispose(disposing);
        }
    }
}
