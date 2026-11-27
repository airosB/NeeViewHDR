using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NeeView
{
    internal sealed class HdrTopLevelViewerWindow : Window
    {
        private readonly HdrSwapChainHost _host;
        private readonly BitmapSource _bitmap;
        private readonly Int32Rect? _sourceRect;

        public HdrTopLevelViewerWindow(BitmapSource bitmap, Int32Rect? sourceRect)
        {
            _bitmap = bitmap;
            _sourceRect = sourceRect;

            Title = "NeeView HDR Top-Level Viewer";
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = Brushes.Black;
            Width = Math.Clamp(bitmap.PixelWidth, 640, 1920);
            Height = Math.Clamp(bitmap.PixelHeight, 360, 1080);

            _host = new HdrSwapChainHost();
            Content = _host;

            Loaded += (_, _) => Present();
            SizeChanged += (_, _) => Present();
        }

        private void Present()
        {
            _host.PresentBitmap(_bitmap, _sourceRect);
        }

        protected override void OnClosed(EventArgs e)
        {
            _host.Dispose();
            base.OnClosed(e);
        }
    }
}
