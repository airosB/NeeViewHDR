using System;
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
        private static readonly bool EnableTopLevelViewer = IsTopLevelViewerEnabled();

        private BitmapSource? _bitmapSource;
        private Rect _viewbox;
        private HdrTopLevelViewerWindow? _topLevelViewerWindow;

        public HdrSwapChainImageContentControl(PageFrameElement source, ImageSource image, ViewContentSize contentSize, PageBackgroundSource backgroundSource)
            : base(source, image, contentSize, backgroundSource)
        {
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

            var host = new HdrSwapChainHost();
            host.Loaded += (_, _) =>
            {
                if (_bitmapSource is not null)
                {
                    var sourceRect = CreatePresentationSourceRect(_bitmapSource);
                    host.PresentBitmap(_bitmapSource, sourceRect);

                    if (EnableTopLevelViewer)
                    {
                        EnsureTopLevelViewer(_bitmapSource, sourceRect);
                    }
                }
            };

            return new TargetElement(host, host);
        }

        private static bool IsTopLevelViewerEnabled()
        {
            var env = System.Environment.GetEnvironmentVariable("NEEVIEW_HDR_OPEN_TOPLEVEL_VIEWER");
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (AppContext.TryGetSwitch("NeeView.HdrOpenTopLevelViewer", out var enabled) && enabled)
            {
                return true;
            }

            return false;
        }

        private void EnsureTopLevelViewer(BitmapSource bitmap, Int32Rect? sourceRect)
        {
            if (_topLevelViewerWindow is not null)
            {
                return;
            }

            _topLevelViewerWindow = new HdrTopLevelViewerWindow(bitmap, sourceRect)
            {
                Owner = App.Current.MainWindow,
            };
            _topLevelViewerWindow.Closed += (_, _) => _topLevelViewerWindow = null;
            _topLevelViewerWindow.Show();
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
                _topLevelViewerWindow?.Close();
                _topLevelViewerWindow = null;

                if (this.Content is Grid grid)
                {
                    foreach (var child in grid.Children)
                    {
                        if (child is HdrSwapChainHost host)
                        {
                            host.Dispose();
                        }
                    }
                }
            }

            base.Dispose(disposing);
        }
    }
}
