using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NeeView.PageFrames;

namespace NeeView
{
    /// <summary>
    /// 実験用 True HDR 表示コントロール。
    /// </summary>
    public class HdrSwapChainImageContentControl : ImageContentControl
    {
        private BitmapSource? _bitmapSource;
        private Rect _viewbox;
        private HdrSwapChainHost? _host;
        private bool _preferHdrPresentation;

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

            _bitmapSource = bitmap;
            _viewbox = viewbox;
            Trace.WriteLine($"HDRDBG: HdrSwapChainImageContentControl.CreateTarget size={bitmap.PixelWidth}x{bitmap.PixelHeight}, format={bitmap.Format}, viewbox={viewbox}, preferHdr={_preferHdrPresentation}");

            _host = new HdrSwapChainHost();
            _host.Loaded += (_, _) =>
            {
                Trace.WriteLine("HDRDBG: HdrSwapChainHost loaded. PresentCurrentBitmap() invoked.");
                PresentCurrentBitmap();
            };

            return new TargetElement(_host, _host);
        }

        public void UpdateImage(BitmapSource bitmapSource, Rect viewbox, bool preferHdrPresentation)
        {
            _bitmapSource = bitmapSource;
            _viewbox = viewbox;
            _preferHdrPresentation = preferHdrPresentation;
            Trace.WriteLine($"HDRDBG: HdrSwapChainImageContentControl.UpdateImage size={bitmapSource.PixelWidth}x{bitmapSource.PixelHeight}, format={bitmapSource.Format}, viewbox={viewbox}, preferHdr={_preferHdrPresentation}");
            PresentCurrentBitmap();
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
            }

            base.Dispose(disposing);
        }
    }
}
