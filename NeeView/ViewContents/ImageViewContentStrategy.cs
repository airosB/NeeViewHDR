//#define LOCAL_DEBUG

using NeeLaboratory.Generators;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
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
                var inputBitmap = viewData.ImageSource as BitmapSource;
                var useTrueHdrSwapChain = ShouldUseTrueHdrSwapChain(viewData.ImageSource);
                var presentationImageSource = GetSafePresentationImageSource(viewData.ImageSource, useTrueHdrSwapChain);
                var viewbox = _viewContent.Element.ViewSizeCalculator.GetViewBox();
                var presentBitmap = presentationImageSource as BitmapSource;
                Trace.WriteLine(
                    $"HDRDBG: CreateLoadedContent page={_viewContent.Page}, currentControl={_imageControl?.GetType().Name ?? "null"}, " +
                    $"input={inputBitmap?.Format.ToString() ?? viewData.ImageSource.GetType().Name}, present={presentBitmap?.Format.ToString() ?? presentationImageSource.GetType().Name}, " +
                    $"useTrueHdrSwapChain={useTrueHdrSwapChain}, hdrToggle={Config.Current.Image.Standard.IsHdrDisplayEnabled}, " +
                    $"viewbox={viewbox}");

                if (_imageControl is HdrSwapChainImageContentControl
                    && !Config.Current.Image.Standard.IsHdrDisplayEnabled
                    && inputBitmap is not null
                    && inputBitmap.Format == PixelFormats.Rgba128Float)
                {
                    // Skip transitional SDR-clipped frame while waiting for reload without gain map.
                    Trace.WriteLine(
                        $"HDRDBG: Skip transitional frame. Keep HDR control id={RuntimeHelpers.GetHashCode(_imageControl)}, " +
                        $"incoming={inputBitmap.Format}, size={inputBitmap.PixelWidth}x{inputBitmap.PixelHeight}");
                    return _imageControl;
                }

                if (_imageControl is HdrSwapChainImageContentControl existingHdrControl
                    && presentationImageSource is BitmapSource nextBitmap)
                {
                    var reuseReason = useTrueHdrSwapChain ? "true-hdr" : "sdr-on-existing-hdr-host";
                    Trace.WriteLine(
                        $"HDRDBG: Reuse HDR control({reuseReason}) id={RuntimeHelpers.GetHashCode(existingHdrControl)}, " +
                        $"bitmap={nextBitmap.PixelWidth}x{nextBitmap.PixelHeight}, format={nextBitmap.Format}");
                    existingHdrControl.UpdateImage(nextBitmap, viewbox, useTrueHdrSwapChain);
                    return existingHdrControl;
                }

                Trace.WriteLine($"HDRDBG: Recreate control. old={_imageControl?.GetType().Name ?? "null"}, useTrueHdrSwapChain={useTrueHdrSwapChain}");
                var oldControl = _imageControl;
                ImageContentControl nextControl;

                if (presentationImageSource is DrawingImage)
                {
                    nextControl = new CropImageContentControl(_viewContent.Element, presentationImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                }
                else if (useTrueHdrSwapChain)
                {
                    Trace.WriteLine("HDR: Use true HDR swap-chain presentation path.");
                    nextControl = new HdrSwapChainImageContentControl(_viewContent.Element, presentationImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource, true);
                }
                else
                {
                    nextControl = new BrushImageContentControl(_viewContent.Element, presentationImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                }
                _imageControl = nextControl;
                Trace.WriteLine($"HDRDBG: New control={_imageControl.GetType().Name}, id={RuntimeHelpers.GetHashCode(_imageControl)}");
                _imageControl.ScalingMode = ScalingMode;

                if (oldControl is not null && !ReferenceEquals(oldControl, _imageControl))
                {
                    Trace.WriteLine($"HDRDBG: Schedule async dispose old control={oldControl.GetType().Name}, id={RuntimeHelpers.GetHashCode(oldControl)}");
                    AppDispatcher.BeginInvoke(oldControl.Dispose);
                }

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
