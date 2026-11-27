//#define LOCAL_DEBUG

using NeeLaboratory.Generators;
using System;
using System.Diagnostics;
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

        public FrameworkElement CreateLoadedContent(object data)
        {
            if (_disposedValue) throw new ObjectDisposedException(this.GetType().FullName);

            var viewData = data as ImageViewData ?? throw new InvalidOperationException();

            LocalDebug.WriteLine($"Create={_viewContent.Page}, {_imageControl is not null}");

            lock (_lock)
            {
                _imageControl?.Dispose();
                _imageControl = null;

                var useTrueHdrSwapChain = ShouldUseTrueHdrSwapChain(viewData.ImageSource);
                var presentationImageSource = GetSafePresentationImageSource(viewData.ImageSource, useTrueHdrSwapChain);

                if (presentationImageSource is DrawingImage)
                {
                    _imageControl = new CropImageContentControl(_viewContent.Element, presentationImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                }
                else if (useTrueHdrSwapChain)
                {
                    Trace.WriteLine("HDR: Use true HDR swap-chain presentation path.");
                    _imageControl = new HdrSwapChainImageContentControl(_viewContent.Element, presentationImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                }
                else
                {
                    _imageControl = new BrushImageContentControl(_viewContent.Element, presentationImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                }
                _imageControl.ScalingMode = ScalingMode;
                return _imageControl;
            }
        }

        private static ImageSource GetSafePresentationImageSource(ImageSource source, bool useTrueHdrSwapChain)
        {
            if (useTrueHdrSwapChain)
            {
                return source;
            }

            if (source is not BitmapSource bitmapSource)
            {
                return source;
            }

            if (bitmapSource.Format != PixelFormats.Rgba128Float)
            {
                return source;
            }

            Trace.WriteLine("HDR: AdvancedColor disabled. Convert Rgba128Float source to SDR Bgra32 for safe presentation.");
            var sdrBitmap = new FormatConvertedBitmap(bitmapSource, PixelFormats.Bgra32, null, 0);
            sdrBitmap.Freeze();
            return sdrBitmap;
        }

        private static bool ShouldUseTrueHdrSwapChain(ImageSource imageSource)
        {
            if (imageSource is not BitmapSource bitmapSource)
            {
                return false;
            }

            if (bitmapSource.Format != PixelFormats.Rgba128Float)
            {
                return false;
            }

            if (!Config.Current.Image.Standard.IsHdrDisplayEnabled)
            {
                return false;
            }

            if (!HdrDisplayEnvironment.GetCurrentProfile().IsAdvancedColorEnabled)
            {
                return false;
            }

            return TrueHdrPresentationProbe.Capability.IsReadyForSwapChainPath;
        }

    }
}
