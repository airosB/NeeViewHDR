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
using NeeView.PageFrames;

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
        private const bool ForceHdrFrontOverlayGreenForDebug = false;
        private const int HdrCommitDelayRenderFrames = 2;
        private const int HdrCommitMinPostFirstFrames = 1;
        private const int HdrCommitMaxWaitRenderFrames = 10;
        private const int HdrCommitWatchdogRenderFrames = 48;
        private static readonly bool IsHdrFrontOverlayGreenEnabled = ForceHdrFrontOverlayGreenForDebug || IsHdrFrontOverlayGreenRequested();
        private long _latestHdrTransitionGeneration;
        private long _visibleHdrTransitionGeneration;
        private readonly int _strategyId;

        public ImageViewContentStrategy(ViewContent viewContent)
        {
            _viewContent = viewContent;
            _strategyId = RuntimeHelpers.GetHashCode(this);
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

        public void NotifyRenderTransformChanged()
        {
            if (_disposedValue) return;

            (_imageControl as HdrSwapChainImageContentControl)?.NotifyRenderTransformChanged();
            (_imageControl as HdrViewImageContentControl)?.NotifyRenderTransformChanged();
        }

        public FrameworkElement CreateLoadedContent(object data)
        {
            if (_disposedValue) throw new ObjectDisposedException(this.GetType().FullName);

            var viewData = data as ImageViewData ?? throw new InvalidOperationException();

            LocalDebug.WriteLine($"Create={_viewContent.Page}, {_imageControl is not null}");

            lock (_lock)
            {
                var inputBitmap = viewData.ImageSource as BitmapSource;
                var payloadKey = CreateUltraHdrPayloadKey(inputBitmap);
                var useTrueHdrSwapChain = ShouldUseTrueHdrSwapChain(viewData.ImageSource, payloadKey, out var hdrEligibilityReason);
                Trace.WriteLine($"HDRDBG: Swapchain eligibility reason={hdrEligibilityReason}, payloadKeyNull={string.IsNullOrEmpty(payloadKey)}, currentControl={_imageControl?.GetType().Name ?? "null"}");
                useTrueHdrSwapChain = useTrueHdrSwapChain || ShouldContinueHdrSwapChain(_imageControl, viewData.ImageSource, useTrueHdrSwapChain);
                var presentationImageSource = GetSafePresentationImageSource(viewData.ImageSource, useTrueHdrSwapChain);
                var viewbox = _viewContent.Element.ViewSizeCalculator.GetViewBox();
                var presentBitmap = presentationImageSource as BitmapSource;
                Trace.WriteLine(
                    $"HDRDBG: CreateLoadedContent page={_viewContent.Page}, currentControl={_imageControl?.GetType().Name ?? "null"}, " +
                    $"input={inputBitmap?.Format.ToString() ?? viewData.ImageSource.GetType().Name}, present={presentBitmap?.Format.ToString() ?? presentationImageSource.GetType().Name}, " +
                    $"useTrueHdrSwapChain={useTrueHdrSwapChain}, hdrToggle={Config.Current.Image.Standard.IsHdrDisplayEnabled}, " +
                    $"viewbox={viewbox}");

                Trace.WriteLine($"HDRDBG: Recreate control. old={_imageControl?.GetType().Name ?? "null"}, useTrueHdrSwapChain={useTrueHdrSwapChain}");
                var oldControl = _imageControl;
                ImageContentControl nextControl;

                if (presentationImageSource is DrawingImage)
                {
                    nextControl = new CropImageContentControl(_viewContent.Element, presentationImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                }
                else if (HdrViewPresenter.IsPresenterModeActive && presentationImageSource is BitmapSource presenterBitmap)
                {
                    // 表示エリア全体を覆う子ウィンドウで描く。HDR でない画像も同じ子ウィンドウで描き、子ウィンドウを出し入れしない。
                    nextControl = new HdrViewImageContentControl(_viewContent.Element, presenterBitmap, _viewContent.ViewContentSize, _viewContent.BackgroundSource, payloadKey, _viewContent.Page?.ToString() ?? "?");
                    useTrueHdrSwapChain = false;
                }
                else if (useTrueHdrSwapChain)
                {
                    Trace.WriteLine("HDR: Use true HDR swap-chain presentation path.");
                    var perfStart = HdrPerfLog.Now;
                    var hdrControl = new HdrSwapChainImageContentControl(_viewContent.Element, presentationImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource, true, payloadKey);
                    HdrPerfLog.Write($"ctrl={RuntimeHelpers.GetHashCode(hdrControl)} create ctor={HdrPerfLog.Since(perfStart):0.0} fallbackImage={hdrControl.PerfFallbackImageMs:0.0} prev={oldControl?.GetType().Name ?? "null"} size={presentBitmap?.PixelWidth ?? 0}x{presentBitmap?.PixelHeight ?? 0} page={_viewContent.Page}");
                    nextControl = hdrControl;
                }
                else
                {
                    nextControl = new BrushImageContentControl(_viewContent.Element, presentationImageSource, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                }
                _imageControl = nextControl;
                Trace.WriteLine($"HDRDBG: New control={_imageControl.GetType().Name}, id={RuntimeHelpers.GetHashCode(_imageControl)}");
                _imageControl.ScalingMode = ScalingMode;

                if (useTrueHdrSwapChain
                    && oldControl is ImageContentControl previousControl
                    && _imageControl is HdrSwapChainImageContentControl nextHdrControl
                    && !ReferenceEquals(oldControl, _imageControl))
                {
                    Trace.WriteLine($"HDRDBG: HDR transition overlay previous={RuntimeHelpers.GetHashCode(previousControl)}({previousControl.GetType().Name}) next={RuntimeHelpers.GetHashCode(nextHdrControl)}");
                    return CreateHdrTransitionOverlay(previousControl, nextHdrControl);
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

        private FrameworkElement CreateHdrTransitionOverlay(ImageContentControl previousControl, HdrSwapChainImageContentControl nextControl)
        {
            var generationId = unchecked(++_latestHdrTransitionGeneration);

            FrameworkElement? previousOverlay = null;
            FrameworkElement? nextBackplate = null;
            var backplateSourceText = "disabled";

            _hdrTransitionOverlayRoot = new Grid();
            if (nextBackplate is not null)
            {
                _hdrTransitionOverlayRoot.Children.Add(nextBackplate);
            }
            _hdrTransitionOverlayRoot.Children.Add(nextControl);
            if (nextBackplate is not null)
            {
                Panel.SetZIndex(nextBackplate, 0);
                nextBackplate.Visibility = Visibility.Visible;
                nextBackplate.Opacity = 1.0;
            }
            Panel.SetZIndex(nextControl, 1);
            nextControl.Visibility = Visibility.Visible;
            nextControl.Opacity = 1.0;
            Trace.WriteLine($"HDRDBG: HDR transition layers prepared prev=disabled nextBackplate={RuntimeHelpers.GetHashCode(nextBackplate)}(source={backplateSourceText}) next={RuntimeHelpers.GetHashCode(nextControl)}");

            Trace.WriteLine($"HDRGEN: sid={_strategyId}, requested generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, next={RuntimeHelpers.GetHashCode(nextControl)}");

            var isCommitted = false;

            bool IsLatestGeneration()
            {
                return generationId == _latestHdrTransitionGeneration;
            }

            void ReleaseTransitionResources()
            {
                AppDispatcher.BeginInvoke(() =>
                {
                    if (_hdrTransitionOverlayRoot is not null)
                    {
                        if (previousOverlay is not null)
                        {
                            _hdrTransitionOverlayRoot.Children.Remove(previousOverlay);
                        }
                        if (nextBackplate is not null)
                        {
                            _hdrTransitionOverlayRoot.Children.Remove(nextBackplate);
                        }
                    }

                    if (previousOverlay is IDisposable disposableOverlay)
                    {
                        disposableOverlay.Dispose();
                    }
                    if (nextBackplate is IDisposable disposableBackplate)
                    {
                        disposableBackplate.Dispose();
                    }
                    previousControl.Dispose();
                });
            }

            void CommitTransition(string reason)
            {
                if (isCommitted)
                {
                    return;
                }

                if (!IsLatestGeneration())
                {
                    Trace.WriteLine($"HDRGEN: sid={_strategyId}, stale commit ignored generation={generationId}, latest={_latestHdrTransitionGeneration}, reason={reason}");
                    return;
                }

                isCommitted = true;
                var containerState = GetContainerState(nextControl);
                var isContainerActive = containerState.IsSelected && containerState.IsVisible;

                if (!isContainerActive)
                {
                    Trace.WriteLine($"HDRGEN: sid={_strategyId}, inactive-commit-suppressed generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, reason={reason}, container={containerState.StateText}");
                    ReleaseTransitionResources();
                    return;
                }

                _visibleHdrTransitionGeneration = generationId;
                if (previousOverlay is not null)
                {
                    previousOverlay.Opacity = 0.0;
                    previousOverlay.Visibility = Visibility.Collapsed;
                }

                Trace.WriteLine($"HDRDBG: HDR transition committed reason={reason}, next={RuntimeHelpers.GetHashCode(nextControl)}, postFirst={nextControl.PostFirstFramePresentedCount}, generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, sid={_strategyId}, container={containerState.StateText}");
                Trace.WriteLine($"HDRGEN: sid={_strategyId}, committed generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, selected={containerState.IsSelected}, activityVisible={containerState.IsVisible}");
                HdrPerfLog.Write($"ctrl={RuntimeHelpers.GetHashCode(nextControl)} committed sinceCreate={HdrPerfLog.Since(nextControl.PerfCreatedAt):0.0} reason={reason}");
                ReleaseTransitionResources();
            }

            EventHandler? readyHandler = null;
            readyHandler = (_, _) =>
            {
                nextControl.ReadyForDisplay -= readyHandler;
                if (!IsLatestGeneration())
                {
                    Trace.WriteLine($"HDRGEN: sid={_strategyId}, invalidated-late-ready generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, next={RuntimeHelpers.GetHashCode(nextControl)}");
                    return;
                }

                Trace.WriteLine($"HDRGEN: sid={_strategyId}, ready generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, next={RuntimeHelpers.GetHashCode(nextControl)}");
                Trace.WriteLine($"HDRDBG: HDR transition ready. delayFrames={HdrCommitDelayRenderFrames}, postFirst={nextControl.PostFirstFramePresentedCount}, next={RuntimeHelpers.GetHashCode(nextControl)}, generation={generationId}");
                RunAfterRenderFrames(HdrCommitDelayRenderFrames, () =>
                {
                    if (!IsLatestGeneration())
                    {
                        Trace.WriteLine($"HDRGEN: sid={_strategyId}, invalidated-before-stability generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, next={RuntimeHelpers.GetHashCode(nextControl)}");
                        return;
                    }

                    RunWhenHdrPresentationStable(nextControl, () =>
                    {
                        CommitTransition("ready");
                    });
                });
            };
            nextControl.ReadyForDisplay += readyHandler;

            RunAfterRenderFrames(HdrCommitWatchdogRenderFrames, () =>
            {
                if (isCommitted)
                {
                    return;
                }

                var containerState = GetContainerState(nextControl);
                var postFirst = nextControl.PostFirstFramePresentedCount;

                if (!IsLatestGeneration())
                {
                    nextControl.ReadyForDisplay -= readyHandler;
                    Trace.WriteLine($"HDRGEN: sid={_strategyId}, invalidated-watchdog generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, next={RuntimeHelpers.GetHashCode(nextControl)}, postFirst={postFirst}");
                    ReleaseTransitionResources();
                    return;
                }

                Trace.WriteLine($"HDRDBG: HDR transition watchdog observed timeout. forcedCommit=false, next={RuntimeHelpers.GetHashCode(nextControl)}, postFirst={postFirst}, container={containerState.StateText}, generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, sid={_strategyId}");
                Trace.WriteLine($"HDRGEN: sid={_strategyId}, watchdog-timeout generation={generationId}, latest={_latestHdrTransitionGeneration}, visible={_visibleHdrTransitionGeneration}, forcedCommit=false");

                // watchdog is telemetry-only for visibility decisions.
                // Do not force commit; just release stale transition resources.
                ReleaseTransitionResources();
            });

            return _hdrTransitionOverlayRoot;
        }

        private FrameworkElement CreateOverlayElement(ImageSource source, bool isFrontOverlay)
        {
            var safeSource = CreateSafeOverlayImageSource(source);

            if (isFrontOverlay && IsHdrFrontOverlayGreenEnabled)
            {
                Trace.WriteLine("HDRDBG: Front overlay forced to solid green for blackout source debugging.");
                return new Border()
                {
                    Background = Brushes.Lime,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    IsHitTestVisible = false,
                };
            }

            return CreateOverlayControl(safeSource);
        }

        private ImageContentControl CreateOverlayControl(ImageSource source)
        {
            if (source is DrawingImage)
            {
                var crop = new CropImageContentControl(_viewContent.Element, source, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
                crop.ScalingMode = ScalingMode;
                return crop;
            }

            ImageContentControl brush = new BrushImageContentControl(_viewContent.Element, source, _viewContent.ViewContentSize, _viewContent.BackgroundSource);
            brush.ScalingMode = ScalingMode;
            return brush;
        }

        private static ImageSource CreateSafeOverlayImageSource(ImageSource source)
        {
            if (source is not BitmapSource bitmapSource)
            {
                return source;
            }

            try
            {
                // Snapshot overlay source to decouple from live decode/GPU resource timing.
                BitmapSource copySource = bitmapSource;
                if (copySource.Format != PixelFormats.Bgra32 && copySource.Format != PixelFormats.Pbgra32)
                {
                    copySource = new FormatConvertedBitmap(copySource, PixelFormats.Bgra32, null, 0);
                }

                var width = copySource.PixelWidth;
                var height = copySource.PixelHeight;
                if (width <= 0 || height <= 0)
                {
                    return source;
                }

                var stride = width * 4;
                var pixels = new byte[stride * height];
                copySource.CopyPixels(pixels, stride, 0);

                var snapshot = BitmapSource.Create(
                    width,
                    height,
                    copySource.DpiX <= 0 ? 96.0 : copySource.DpiX,
                    copySource.DpiY <= 0 ? 96.0 : copySource.DpiY,
                    PixelFormats.Bgra32,
                    null,
                    pixels,
                    stride);

                snapshot.Freeze();
                return snapshot;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDRDBG: CreateSafeOverlayImageSource snapshot fallback. {ex.Message}");
                return source;
            }
        }

        private static ImageSource? CreateOverlayVisualSnapshot(FrameworkElement element)
        {
            try
            {
                var width = Math.Max(element.ActualWidth, element.RenderSize.Width);
                var height = Math.Max(element.ActualHeight, element.RenderSize.Height);
                if (width <= 0 || height <= 0)
                {
                    var desired = element.DesiredSize;
                    width = Math.Max(width, desired.Width);
                    height = Math.Max(height, desired.Height);
                }

                var pixelWidth = (int)Math.Ceiling(width);
                var pixelHeight = (int)Math.Ceiling(height);
                if (pixelWidth <= 0 || pixelHeight <= 0)
                {
                    Trace.WriteLine("HDRDBG: CreateOverlayVisualSnapshot skipped. size unresolved.");
                    return null;
                }

                var renderTarget = new RenderTargetBitmap(pixelWidth, pixelHeight, 96.0, 96.0, PixelFormats.Pbgra32);
                renderTarget.Render(element);
                renderTarget.Freeze();
                return renderTarget;
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"HDRDBG: CreateOverlayVisualSnapshot fallback. {ex.Message}");
                return null;
            }
        }

        private static (bool IsSelected, bool IsVisible, string StateText) GetContainerState(FrameworkElement element)
        {
            DependencyObject? current = element;
            while (current is not null)
            {
                if (current is PageFrameContainer container)
                {
                    var isSelected = container.Activity.IsSelected;
                    var isVisible = container.Activity.IsVisible;
                    var stateText = $"vis={container.Visibility},op={container.Opacity:F2},stable={container.IsStable},selected={isSelected},activityVisible={isVisible}";
                    return (isSelected, isVisible, stateText);
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return (false, false, "none");
        }

        private string? CreateUltraHdrPayloadKey(BitmapSource? bitmapSource)
        {
            if (bitmapSource is null)
            {
                return null;
            }

            return HdrSwapChainHost.CreateUltraHdrPayloadKey(_viewContent.ArchiveEntry.EntryFullName, bitmapSource.PixelWidth, bitmapSource.PixelHeight);
        }

        private static bool ShouldUseTrueHdrSwapChain(ImageSource imageSource, string? payloadKey, out string reason)
        {
            if (imageSource is not BitmapSource bitmapSource)
            {
                reason = "not-bitmap";
                return false;
            }

            if (!Config.Current.Image.Standard.IsHdrDisplayEnabled)
            {
                reason = "hdr-toggle-disabled";
                return false;
            }

            if (!TrueHdrPresentationProbe.Capability.IsReadyForSwapChainPath)
            {
                reason = "swapchain-capability-not-ready";
                return false;
            }

            if (bitmapSource.Format == PixelFormats.Rgba128Float)
            {
                reason = "scRGB-float";
                return true;
            }

            if (HdrSwapChainHost.HasUltraHdrPayload(bitmapSource, payloadKey))
            {
                reason = "ultrahdr-payload";
                return true;
            }

            reason = $"payload-missing(format={bitmapSource.Format})";
            return false;
        }

        private static bool ShouldContinueHdrSwapChain(ImageContentControl? currentControl, ImageSource imageSource, bool isHdrPresentationSource)
        {
            if (currentControl is not HdrSwapChainImageContentControl)
            {
                return false;
            }

            if (imageSource is not BitmapSource)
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

            if (!isHdrPresentationSource)
            {
                Trace.WriteLine($"HDRDBG: Suppress swapchain continuation for non-ready HDR source. imageType={imageSource.GetType().Name}");
                return false;
            }

            return true;
        }

        private static void RunAfterRenderFrames(int frames, Action action)
        {
            if (frames <= 0)
            {
                action();
                return;
            }

            int remaining = frames;
            EventHandler? handler = null;
            handler = (_, _) =>
            {
                remaining--;
                if (remaining > 0)
                {
                    return;
                }

                CompositionTarget.Rendering -= handler;
                action();
            };

            CompositionTarget.Rendering += handler;
        }

        private static void RunWhenHdrPresentationStable(HdrSwapChainImageContentControl nextControl, Action action)
        {
            if (nextControl.PostFirstFramePresentedCount >= HdrCommitMinPostFirstFrames)
            {
                action();
                return;
            }

            int remaining = HdrCommitMaxWaitRenderFrames;
            EventHandler? handler = null;
            handler = (_, _) =>
            {
                if (nextControl.PostFirstFramePresentedCount >= HdrCommitMinPostFirstFrames || remaining <= 0)
                {
                    CompositionTarget.Rendering -= handler;
                    Trace.WriteLine($"HDRDBG: HDR transition stability gate released. postFirst={nextControl.PostFirstFramePresentedCount}, remaining={remaining}");
                    action();
                    return;
                }

                remaining--;
            };

            CompositionTarget.Rendering += handler;
        }

        private static bool IsHdrFrontOverlayGreenRequested()
        {
            var env = System.Environment.GetEnvironmentVariable("NEEVIEW_HDR_DEBUG_FRONT_GREEN");
            if (string.Equals(env, "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (AppContext.TryGetSwitch("NeeView.HdrDebugFrontGreen", out var enabled) && enabled)
            {
                return true;
            }

            return false;
        }

    }
}
