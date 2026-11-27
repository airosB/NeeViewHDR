using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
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
        private static readonly object _transitionFallbackLock = new();
        private static ImageSource? _lastTransitionFallbackImageSource;

        private BitmapSource? _bitmapSource;
        private Rect _viewbox;
        private HdrSwapChainHost? _host;
        private bool _preferHdrPresentation;
        private Rectangle? _fallbackRectangle;

        public HdrSwapChainImageContentControl(PageFrameElement source, ImageSource image, ViewContentSize contentSize, PageBackgroundSource backgroundSource, bool preferHdrPresentation)
            : base(source, image, contentSize, backgroundSource)
        {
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
            var initialPreferHdrPresentation = bitmap.Format == PixelFormats.Rgba128Float
                && Config.Current.Image.Standard.IsHdrDisplayEnabled
                && HdrDisplayEnvironment.GetCurrentProfile().IsAdvancedColorEnabled;

            _bitmapSource = bitmap;
            _viewbox = viewbox;
            Trace.WriteLine($"HDRDBG: HdrSwapChainImageContentControl.CreateTarget size={bitmap.PixelWidth}x{bitmap.PixelHeight}, format={bitmap.Format}, viewbox={viewbox}, preferHdr={initialPreferHdrPresentation}");

            var transitionFallbackImage = GetTransitionFallbackImage(bitmap);

            _fallbackRectangle = new Rectangle()
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Fill = BrushImageContentTools.CreateImageBrush(transitionFallbackImage, viewbox, Stretch.Fill),
            };

            _host = new HdrSwapChainHost();
            _host.Visibility = Visibility.Hidden;
            _host.FirstFramePresented += (_, _) =>
            {
                if (_host is not null)
                {
                    _host.Visibility = Visibility.Visible;
                }
            };
            _host.Loaded += (_, _) =>
            {
                Trace.WriteLine("HDRDBG: HdrSwapChainHost loaded. PresentCurrentBitmap() invoked.");
                PresentCurrentBitmap();
            };
            _host.PresentBitmap(bitmap, CreatePresentationSourceRect(bitmap), initialPreferHdrPresentation);

            var root = new Grid();
            root.Children.Add(new Rectangle()
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                Fill = Brushes.Black,
            });
            root.Children.Add(_fallbackRectangle);
            root.Children.Add(_host);

            // The fallback can intentionally keep the previous frame and may have
            // different dimensions than the current image. Do not use it as scaling target.
            return new TargetElement(root, root);
        }

        public void UpdateImage(BitmapSource bitmapSource, Rect viewbox, bool preferHdrPresentation)
        {
            _bitmapSource = bitmapSource;
            _viewbox = viewbox;
            _preferHdrPresentation = preferHdrPresentation;
            // Keep showing the previous frame until the host presents the next HDR frame.
            StoreTransitionFallbackImage(bitmapSource);
            Trace.WriteLine($"HDRDBG: HdrSwapChainImageContentControl.UpdateImage size={bitmapSource.PixelWidth}x{bitmapSource.PixelHeight}, format={bitmapSource.Format}, viewbox={viewbox}, preferHdr={_preferHdrPresentation}");
            PresentCurrentBitmap();
        }

        private static ImageSource GetTransitionFallbackImage(BitmapSource currentBitmap)
        {
            lock (_transitionFallbackLock)
            {
                var nextFallback = CreateFallbackImageSource(currentBitmap);
                var fallbackToShow = _lastTransitionFallbackImageSource ?? nextFallback;
                _lastTransitionFallbackImageSource = nextFallback;
                return fallbackToShow;
            }
        }

        private static void StoreTransitionFallbackImage(BitmapSource bitmap)
        {
            lock (_transitionFallbackLock)
            {
                _lastTransitionFallbackImageSource = CreateFallbackImageSource(bitmap);
            }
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
            _host.PresentBitmap(_bitmapSource, CreatePresentationSourceRect(_bitmapSource), _preferHdrPresentation);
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
                _host?.Dispose();
                _host = null;
                _fallbackRectangle = null;
            }

            base.Dispose(disposing);
        }
    }
}
