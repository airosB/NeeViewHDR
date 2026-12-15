//#define LOCAL_DEBUG

using NeeLaboratory.Generators;
using System;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NeeView
{
    [LocalDebug]
    public partial class ImageViewContentStrategy : IDisposable, IViewContentStrategy, IHasImageSource, IHasScalingMode
    {
        private readonly ViewContent _viewContent;
        private ImageContentControl? _imageControl;
        private bool _disposedValue;
        private BitmapScalingMode? _scalingMode;
        private readonly System.Threading.Lock _lock = new();

        public ImageViewContentStrategy(ViewContent viewContent)
        {
            _viewContent = viewContent;
        }


        public ImageSource? ImageSource => _imageControl?.ImageSource;

        public BitmapScalingMode? ScalingMode
        {
            get { return _scalingMode; }
            set
            {
                if (_scalingMode != value)
                {
                    _scalingMode = value;
                    if (_imageControl != null)
                    {
                        _imageControl.ScalingMode = _scalingMode;
                    }
                }
            }
        }


        protected virtual void Dispose(bool disposing)
        {
            if (!_disposedValue)
            {
                if (disposing)
                {
                    _imageControl?.Dispose();
                }
                _disposedValue = true;
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }


        public void OnSourceChanged()
        {
            if (_disposedValue) return;

            _viewContent.RequestLoadViewSource(CancellationToken.None);
        }

        public void NotifyRenderTransformChanged()
        {
            if (_disposedValue) return;

            (_imageControl as HdrViewImageContentControl)?.NotifyRenderTransformChanged();
        }

        public FrameworkElement CreateLoadedContent(object data)
        {
            if (_disposedValue) throw new ObjectDisposedException(this.GetType().FullName);

            var viewData = data as ImageViewData ?? throw new InvalidOperationException();

            LocalDebug.WriteLine($"Create={_viewContent.Page}, {_imageControl is not null}");

            lock (_lock)
            {
                var oldControl = _imageControl;

                if (viewData.ImageSource is DrawingImage)
                {
                    _imageControl = new CropImageContentControl(_viewContent.Element, viewData.ImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                }
                else if (HdrViewPresenter.IsPresenterModeActive && viewData.ImageSource is BitmapSource bitmap)
                {
                    // HDR 表示では、表示エリア全体を覆う子ウィンドウで描く。HDR でない画像も同じ子ウィンドウで描き、子ウィンドウを出し入れしない。
                    var payloadKey = UltraHdrPayloadStore.CreateKey(_viewContent.ArchiveEntry.EntryFullName, bitmap.PixelWidth, bitmap.PixelHeight);
                    _imageControl = new HdrViewImageContentControl(_viewContent.Element, bitmap, _viewContent.ViewContentSize, _viewContent.BackgroundSource, payloadKey, _viewContent.Page?.ToString() ?? "?");
                }
                else
                {
                    _imageControl = new BrushImageContentControl(_viewContent.Element, viewData.ImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                }
                _imageControl.ScalingMode = ScalingMode;

                // 前の中身は、新しい中身に置き換わってから捨てる。
                if (oldControl is not null && !ReferenceEquals(oldControl, _imageControl))
                {
                    AppDispatcher.BeginInvoke(oldControl.Dispose);
                }

                return _imageControl;
            }
        }

    }
}
