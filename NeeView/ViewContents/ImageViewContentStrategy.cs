//#define LOCAL_DEBUG

using NeeLaboratory.Generators;
using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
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
        private Grid? _hdrTransitionOverlayRoot;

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
                    if (_hdrTransitionOverlayRoot is not null)
                    {
                        foreach (var child in _hdrTransitionOverlayRoot.Children)
                        {
                            if (child is ImageContentControl imageControl)
                            {
                                imageControl.Dispose();
                            }
                        }
                        _hdrTransitionOverlayRoot.Children.Clear();
                    }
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

                if (_imageControl is HdrSwapChainImageContentControl existingHdrControl
                    && useTrueHdrSwapChain
                    && presentationImageSource is BitmapSource nextBitmap)
                {
                    var reuseReason = "true-hdr";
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

                if (useTrueHdrSwapChain
                    && oldControl is HdrSwapChainImageContentControl previousHdrControl
                    && _imageControl is HdrSwapChainImageContentControl nextHdrControl
                    && !ReferenceEquals(oldControl, _imageControl))
                {
                    Trace.WriteLine($"HDRDBG: HDR transition overlay previous={RuntimeHelpers.GetHashCode(previousHdrControl)} next={RuntimeHelpers.GetHashCode(nextHdrControl)}");
                    return CreateHdrTransitionOverlay(previousHdrControl, nextHdrControl);
                }

                if (oldControl is not null && !ReferenceEquals(oldControl, _imageControl))
                {
                    if (oldControl is HdrSwapChainImageContentControl)
                    {
                        Trace.WriteLine($"HDRDBG: Dispose old HDR control immediately id={RuntimeHelpers.GetHashCode(oldControl)}");
                        oldControl.Dispose();
                    }
                    else
                    {
                        Trace.WriteLine($"HDRDBG: Schedule async dispose old control={oldControl.GetType().Name}, id={RuntimeHelpers.GetHashCode(oldControl)}");
                        AppDispatcher.BeginInvoke(oldControl.Dispose);
                    }
                }

                return _imageControl;
            }
        }

        private static ImageSource GetSafePresentationImageSource(ImageSource source, bool useTrueHdrSwapChain)
        {
            return source;
        }

        private FrameworkElement CreateHdrTransitionOverlay(HdrSwapChainImageContentControl previousControl, HdrSwapChainImageContentControl nextControl)
        {
            _hdrTransitionOverlayRoot ??= new Grid();
            _hdrTransitionOverlayRoot.Children.Clear();
            _hdrTransitionOverlayRoot.Children.Add(previousControl);
            _hdrTransitionOverlayRoot.Children.Add(nextControl);
            nextControl.Opacity = 0.0;

            EventHandler? readyHandler = null;
            readyHandler = (_, _) =>
            {
                nextControl.ReadyForDisplay -= readyHandler;
                nextControl.Opacity = 1.0;

                if (_hdrTransitionOverlayRoot is not null)
                {
                    _hdrTransitionOverlayRoot.Children.Clear();
                    _hdrTransitionOverlayRoot.Children.Add(nextControl);
                }

                Trace.WriteLine($"HDRDBG: HDR transition committed next={RuntimeHelpers.GetHashCode(nextControl)}");
                AppDispatcher.BeginInvoke(previousControl.Dispose);
            };
            nextControl.ReadyForDisplay += readyHandler;

            return _hdrTransitionOverlayRoot;
        }

        private static bool ShouldUseTrueHdrSwapChain(ImageSource imageSource)
        {
            if (imageSource is not BitmapSource bitmapSource)
            {
                return false;
            }

            if (!Config.Current.Image.Standard.IsHdrDisplayEnabled)
            {
                return false;
            }

            if (!TrueHdrPresentationProbe.Capability.IsReadyForSwapChainPath)
            {
                return false;
            }

            if (bitmapSource.Format == PixelFormats.Rgba128Float)
            {
                return true;
            }

            return HdrSwapChainHost.HasUltraHdrPayload(bitmapSource);
        }

    }
}
