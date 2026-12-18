using NeeView.PageFrames;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace NeeView
{
    /// <summary>
    /// 表示エリア全体を覆う子ウィンドウ（HdrViewPresenter）で描く画像のページ。
    /// 画像そのものは子ウィンドウが描く。このコントロールは、何をどこに描くかを子ウィンドウに渡す。
    /// 子ウィンドウを隠すとき（画像以外のページが混ざったとき、画像エフェクトが有効なときなど）は、WPFに同じ画像を描く。
    /// 子ウィンドウが画像を描いているあいだ（HdrViewPresenter.IsCoveringImages）は、WPFには画像を描かない。
    /// 下に描いても隠れて見えないうえ、広色域の画像ではWPF用にsRGBへ変換する手間がかかるため。
    /// </summary>
    public class HdrViewImageContentControl : ImageContentControl
    {
        private readonly BitmapSource _bitmap;
        private readonly Page _page;
        private readonly List<Transform> _watchedTransforms = new();
        private Rectangle? _rectangle;
        private Brush? _imageBrush;
        private bool _isCoveringSubscribed;
        private Task? _prepareTask;
        private Rect _viewbox;
        private bool _disposed;

        public HdrViewImageContentControl(PageFrameElement source, BitmapSource image, ViewContentSize contentSize, PageBackgroundSource backgroundSource, string? payloadKey, string pageName)
            : base(source, image, contentSize, backgroundSource)
        {
            _bitmap = image;
            PayloadKey = payloadKey;
            PageName = pageName;
            _page = source.Page;
            SourceRect = NormalizeSourceRect(CreateSourceRect(image, _viewbox), image.PixelWidth, image.PixelHeight);
            HasAlpha = image.HasAlpha() == true;

            // 先読みで作り始めていなければ、ここで作り始める。
            HdrViewPresenter.Current?.RequestTexture(image, payloadKey, pageName, _page.Content);

            Loaded += (s, e) =>
            {
                WatchAncestorTransforms();
                SubscribeCovering();
                RequestRender("item-loaded");
            };
            Unloaded += (s, e) =>
            {
                UnwatchAncestorTransforms();
                UnsubscribeCovering();
                RequestRender("item-unloaded");
            };
            IsVisibleChanged += (s, e) => RequestRender("item-visible");
        }

        public BitmapSource Bitmap => _bitmap;

        public string? PayloadKey { get; }

        public string PageName { get; }

        /// <summary>
        /// このページ。テクスチャをどれから捨てるかを、表示中のページからの距離で決めるのに使う。
        /// </summary>
        public PageContent PageContent => _page.Content;

        /// <summary>
        /// 画像の中で表示する範囲。分割ページのときだけ値が入り、画像全体なら null。
        /// </summary>
        public Int32Rect? SourceRect { get; }

        public bool HasAlpha { get; }

        /// <summary>
        /// 画素をそのまま拡大する設定（ドットのまま表示）か。
        /// </summary>
        public bool IsNearestNeighbor => _rectangle is not null && RenderOptions.GetBitmapScalingMode(_rectangle) == BitmapScalingMode.NearestNeighbor;

        protected override TargetElement CreateTarget(ImageSource imageSource, Rect viewbox)
        {
            // 基底クラスのコンストラクタから呼ばれるので、この時点ではこのクラスのフィールドはまだ初期化されていない。
            _viewbox = viewbox;
            _imageBrush = BrushImageContentTools.CreateImageBrush(CreateWpfImageSource((BitmapSource)imageSource), viewbox, Stretch.Uniform);
            _rectangle = new Rectangle()
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            UpdateFill();
            return new TargetElement(_rectangle, _rectangle);
        }

        /// <summary>
        /// 子ウィンドウが画像を描いているあいだは、WPFには画像を描かない。
        /// 透明で塗るのは、画像を描かないときもマウスの操作を同じように受け取るため。
        /// </summary>
        private void UpdateFill()
        {
            if (_rectangle is null)
            {
                return;
            }

            _rectangle.Fill = HdrViewPresenter.IsCoveringImages ? Brushes.Transparent : _imageBrush;
        }

        /// <summary>
        /// WPFに描く絵を、描く前に用意しておく。子ウィンドウを隠す前に呼ばれる。
        /// </summary>
        /// <remarks>
        /// 広色域の画像のWPF用の絵（ColorConvertedBitmap）は、WPFが描くときにsRGBへ変換するので、そのままだと出るまでに時間がかかる。
        /// 作業用のスレッドで変換を済ませた絵（CachedBitmap）に差し替える。ふつうの画像では何もしない。
        /// </remarks>
        internal Task PrepareWpfImageAsync()
        {
            if (_prepareTask is not null)
            {
                return _prepareTask;
            }

            if (_bitmap is not ColorConvertedBitmap source)
            {
                _prepareTask = Task.CompletedTask;
                return _prepareTask;
            }

            _prepareTask = PrepareCoreAsync(source);
            return _prepareTask;

            async Task PrepareCoreAsync(BitmapSource source)
            {
                var cached = await Task.Run(() =>
                {
                    var bitmap = new CachedBitmap(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    bitmap.Freeze();
                    return bitmap;
                });

                if (_disposed)
                {
                    return;
                }

                _imageBrush = BrushImageContentTools.CreateImageBrush(cached, _viewbox, Stretch.Uniform);
                UpdateFill();
            }
        }

        private void SubscribeCovering()
        {
            if (!_isCoveringSubscribed)
            {
                _isCoveringSubscribed = true;
                HdrViewPresenter.CoveringChanged += HdrViewPresenter_CoveringChanged;
            }

            UpdateFill();
        }

        private void UnsubscribeCovering()
        {
            if (_isCoveringSubscribed)
            {
                _isCoveringSubscribed = false;
                HdrViewPresenter.CoveringChanged -= HdrViewPresenter_CoveringChanged;
            }
        }

        private void HdrViewPresenter_CoveringChanged(object? sender, EventArgs e)
        {
            UpdateFill();
        }

        /// <summary>
        /// 子ウィンドウから見た画像の位置を求める。
        /// 角の座標と切り抜きの範囲は、子ウィンドウの左上を原点とするデバイスピクセルで返す。
        /// </summary>
        /// <param name="presenter">子ウィンドウを持つ要素</param>
        /// <param name="stopAt">切り抜きを調べるのをやめる祖先（子ウィンドウの親）</param>
        /// <param name="dpiScale">論理単位からデバイスピクセルへの倍率</param>
        internal bool TryGetGeometry(Visual presenter, DependencyObject stopAt, Vector dpiScale, out HdrViewItemGeometry geometry)
        {
            geometry = default;
            var rectangle = _rectangle;
            if (_disposed || rectangle is null || !rectangle.IsVisible || rectangle.ActualWidth <= 0.0 || rectangle.ActualHeight <= 0.0)
            {
                return false;
            }

            GeneralTransform toPresenter;
            try
            {
                toPresenter = rectangle.TransformToVisual(presenter);
            }
            catch (InvalidOperationException)
            {
                return false;
            }

            // 画像の縦横比を保ったまま、要素の中央に収めた矩形（Stretch.Uniform と同じ）
            var hostWidth = rectangle.ActualWidth;
            var hostHeight = rectangle.ActualHeight;
            var sampledWidth = (double)(SourceRect?.Width ?? _bitmap.PixelWidth);
            var sampledHeight = (double)(SourceRect?.Height ?? _bitmap.PixelHeight);
            var imageX = 0.0;
            var imageY = 0.0;
            var imageWidth = hostWidth;
            var imageHeight = hostHeight;
            if (sampledWidth > 0 && sampledHeight > 0)
            {
                var sampledAspect = sampledWidth / sampledHeight;
                var hostAspect = hostWidth / hostHeight;
                if (Math.Abs(sampledAspect - hostAspect) > 0.0001)
                {
                    if (sampledAspect > hostAspect)
                    {
                        imageHeight = hostWidth / sampledAspect;
                        imageY = (hostHeight - imageHeight) * 0.5;
                    }
                    else
                    {
                        imageWidth = hostHeight * sampledAspect;
                        imageX = (hostWidth - imageWidth) * 0.5;
                    }
                }
            }

            Point ToDevice(Point point)
            {
                var p = toPresenter.Transform(point);
                return new Point(p.X * dpiScale.X, p.Y * dpiScale.Y);
            }

            var topLeft = ToDevice(new Point(imageX, imageY));
            var topRight = ToDevice(new Point(imageX + imageWidth, imageY));
            var bottomLeft = ToDevice(new Point(imageX, imageY + imageHeight));
            var bottomRight = ToDevice(new Point(imageX + imageWidth, imageY + imageHeight));

            var bounds = new Rect(topLeft, topRight);
            bounds.Union(bottomLeft);
            bounds.Union(bottomRight);

            // 祖先の切り抜き（表示エリアの範囲、静止表示のときのコンテナの範囲など）を重ねる。
            var clip = bounds;
            for (DependencyObject? current = rectangle; current is not null && !ReferenceEquals(current, stopAt) && !clip.IsEmpty; current = VisualTreeHelper.GetParent(current))
            {
                if (current is not Visual visual)
                {
                    break;
                }

                var clipBounds = VisualTreeHelper.GetClip(visual)?.Bounds;
                if (clipBounds is null && visual is UIElement element && element.ClipToBounds)
                {
                    clipBounds = new Rect(element.RenderSize);
                }

                if (clipBounds is Rect local)
                {
                    if (local.IsEmpty)
                    {
                        clip = Rect.Empty;
                        break;
                    }

                    Rect inPresenter;
                    try
                    {
                        inPresenter = visual.TransformToVisual(presenter).TransformBounds(local);
                    }
                    catch (InvalidOperationException)
                    {
                        return false;
                    }

                    clip.Intersect(new Rect(inPresenter.X * dpiScale.X, inPresenter.Y * dpiScale.Y, inPresenter.Width * dpiScale.X, inPresenter.Height * dpiScale.Y));
                }
            }

            geometry = new HdrViewItemGeometry(topLeft, topRight, bottomLeft, clip);
            return true;
        }

        /// <summary>
        /// 透過画像の下に敷くページの背景を、子ウィンドウから見た位置とともに返す。透過の無い画像では無し。
        /// </summary>
        internal HdrViewPageBackground GetPageBackground(Visual presenter, Vector dpiScale)
        {
            if (_disposed || !HasAlpha || PageBackgroundElement is not { } element)
            {
                return HdrViewPageBackground.None;
            }

            return HdrViewBackground.CreatePage(element, presenter, dpiScale);
        }

        public void NotifyRenderTransformChanged()
        {
            RequestRender("item-transform");
        }

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing)
                {
                    UnwatchAncestorTransforms();
                    UnsubscribeCovering();
                    RequestRender("item-disposed");
                }
            }

            base.Dispose(disposing);
        }

        private static void RequestRender(string reason)
        {
            HdrViewPresenter.Current?.RequestRender(reason);
        }

        /// <summary>
        /// 祖先の RenderTransform の変化（ページ送りのスクロールなど）を受けて、子ウィンドウに描き直してもらう。
        /// RenderTransform の変化ではレイアウトが動かないので、ここで拾う。
        /// </summary>
        private void WatchAncestorTransforms()
        {
            UnwatchAncestorTransforms();
            for (DependencyObject? current = VisualTreeHelper.GetParent(this); current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is UIElement element && element.RenderTransform is Transform transform && !transform.IsFrozen && !ReferenceEquals(transform, Transform.Identity))
                {
                    transform.Changed += WatchedTransform_Changed;
                    _watchedTransforms.Add(transform);
                }
            }
        }

        private void UnwatchAncestorTransforms()
        {
            foreach (var transform in _watchedTransforms)
            {
                transform.Changed -= WatchedTransform_Changed;
            }

            _watchedTransforms.Clear();
        }

        private void WatchedTransform_Changed(object? sender, EventArgs e)
        {
            RequestRender("ancestor-transform");
        }

        /// <summary>
        /// WPF に描く画像。浮動小数点の画像はそのままだと重いので、8 ビットに直して描く。
        /// </summary>
        private static ImageSource CreateWpfImageSource(BitmapSource bitmap)
        {
            if (bitmap.Format != PixelFormats.Rgba128Float)
            {
                return bitmap;
            }

            var sdrBitmap = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            sdrBitmap.Freeze();
            return sdrBitmap;
        }

        private static Int32Rect? CreateSourceRect(BitmapSource bitmap, Rect viewbox)
        {
            if (viewbox.IsEmpty)
            {
                return null;
            }

            var x = Math.Clamp(viewbox.X, 0.0, 1.0);
            var y = Math.Clamp(viewbox.Y, 0.0, 1.0);
            var width = Math.Clamp(viewbox.Width, 0.0, 1.0 - x);
            var height = Math.Clamp(viewbox.Height, 0.0, 1.0 - y);
            if (width <= 0.0 || height <= 0.0 || (x <= 0.0 && y <= 0.0 && width >= 0.9999 && height >= 0.9999))
            {
                return null;
            }

            var pixelX = (int)Math.Floor(x * bitmap.PixelWidth);
            var pixelY = (int)Math.Floor(y * bitmap.PixelHeight);
            var pixelWidth = Math.Min(Math.Max(1, (int)Math.Ceiling(width * bitmap.PixelWidth)), bitmap.PixelWidth - pixelX);
            var pixelHeight = Math.Min(Math.Max(1, (int)Math.Ceiling(height * bitmap.PixelHeight)), bitmap.PixelHeight - pixelY);
            if (pixelWidth <= 0 || pixelHeight <= 0)
            {
                return null;
            }

            return new Int32Rect(pixelX, pixelY, pixelWidth, pixelHeight);
        }

        /// <summary>
        /// 範囲を画像の中に収める。画像全体と同じになったときは null を返す。
        /// </summary>
        private static Int32Rect? NormalizeSourceRect(Int32Rect? rect, int bitmapWidth, int bitmapHeight)
        {
            if (!rect.HasValue)
            {
                return null;
            }

            var value = rect.Value;
            if (value.Width <= 0 || value.Height <= 0)
            {
                return null;
            }

            var x = Math.Clamp(value.X, 0, bitmapWidth - 1);
            var y = Math.Clamp(value.Y, 0, bitmapHeight - 1);
            var width = Math.Clamp(value.Width, 1, bitmapWidth - x);
            var height = Math.Clamp(value.Height, 1, bitmapHeight - y);

            if (x == 0 && y == 0 && width == bitmapWidth && height == bitmapHeight)
            {
                return null;
            }

            return new Int32Rect(x, y, width, height);
        }
    }

    /// <summary>
    /// 子ウィンドウから見た画像の位置。座標は子ウィンドウの左上を原点とするデバイスピクセル。
    /// </summary>
    internal readonly record struct HdrViewItemGeometry(Point TopLeft, Point TopRight, Point BottomLeft, Rect Clip);
}
