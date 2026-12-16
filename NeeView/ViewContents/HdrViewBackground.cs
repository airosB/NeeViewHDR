using System;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;
using Vector = System.Windows.Vector;

namespace NeeView
{
    /// <summary>
    /// 子ウィンドウで描く背景の種類。シェーダーに渡す値と同じ。
    /// </summary>
    internal enum HdrViewBackgroundKind
    {
        None = 0,
        Solid = 1,
        Checker = 2,
        Image = 3,
        ImageTile = 4,
    }

    /// <summary>
    /// 表示エリアの背景（PageFrameBackground）を、子ウィンドウで描くための値。
    /// </summary>
    /// <remarks>
    /// 表示エリアの背景は、下の単色（Back）と、その上に重ねる模様か画像（Front）の 2 層になっている。
    /// 座標は子ウィンドウの左上を原点とするデバイスピクセル。
    /// 市松模様では Origin がマスの始まる位置、CellSize が 1 マスの大きさになる。
    /// 画像では Origin と CellSize が、画像 1 枚が収まる四角（タイルなら 1 枚分）になる。
    /// </remarks>
    internal readonly record struct HdrViewAreaBackground(
        Color Back,
        HdrViewBackgroundKind FrontKind,
        Color Front0,
        Color Front1,
        Point Origin,
        Size CellSize,
        BitmapSource? Image,
        bool IsPointSampled)
    {
        public static HdrViewAreaBackground FromColor(Color back)
        {
            return new HdrViewAreaBackground(back, HdrViewBackgroundKind.None, default, default, default, default, null, false);
        }

        /// <summary>
        /// 画像を描かずに、下の単色だけにした値。背景の画像のテクスチャを作れなかったときに使う。
        /// </summary>
        public HdrViewAreaBackground WithoutImage()
        {
            return FromColor(Back);
        }

        public void AppendDescription(StringBuilder builder)
        {
            builder.Append("bg:").Append(Back.ToString()).Append(':').Append((int)FrontKind);
            if (FrontKind == HdrViewBackgroundKind.None)
            {
                return;
            }

            builder.Append(':').Append(Front0.ToString()).Append(':').Append(Front1.ToString())
                .Append(':').Append(Origin.X.ToString("0.00", CultureInfo.InvariantCulture)).Append(',').Append(Origin.Y.ToString("0.00", CultureInfo.InvariantCulture))
                .Append(':').Append(CellSize.Width.ToString("0.00", CultureInfo.InvariantCulture)).Append(',').Append(CellSize.Height.ToString("0.00", CultureInfo.InvariantCulture));
            if (Image is not null)
            {
                builder.Append(':').Append(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Image)).Append(IsPointSampled ? 'p' : 'l');
            }
        }
    }

    /// <summary>
    /// 透過画像の下に敷くページの背景（PageBackgroundSource）を、子ウィンドウで描くための値。
    /// </summary>
    /// <remarks>
    /// 位置は、WPF がページの背景を敷いている四角の 3 隅（子ウィンドウの左上を原点とするデバイスピクセル）で持つ。
    /// 市松模様の 1 マスの大きさは、その四角の幅と高さに対する割合（CellSize）で持つ。ページの背景はズームと一緒に拡大されるため。
    /// </remarks>
    internal readonly record struct HdrViewPageBackground(
        HdrViewBackgroundKind Kind,
        Color Color0,
        Color Color1,
        Point TopLeft,
        Point TopRight,
        Point BottomLeft,
        Vector CellSize)
    {
        public static HdrViewPageBackground None => default;

        public void AppendDescription(StringBuilder builder)
        {
            builder.Append(":pb").Append((int)Kind);
            if (Kind == HdrViewBackgroundKind.None)
            {
                return;
            }

            builder.Append(':').Append(Color0.ToString()).Append(':').Append(Color1.ToString())
                .Append(':').Append(TopLeft.X.ToString("0.00", CultureInfo.InvariantCulture)).Append(',').Append(TopLeft.Y.ToString("0.00", CultureInfo.InvariantCulture))
                .Append(':').Append(TopRight.X.ToString("0.00", CultureInfo.InvariantCulture)).Append(',').Append(TopRight.Y.ToString("0.00", CultureInfo.InvariantCulture))
                .Append(':').Append(BottomLeft.X.ToString("0.00", CultureInfo.InvariantCulture)).Append(',').Append(BottomLeft.Y.ToString("0.00", CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// WPF の背景のブラシを読み取り、子ウィンドウで描くための値にする。
    /// </summary>
    /// <remarks>
    /// 設定の種類（BackgroundType）ではなく、実際に付いているブラシを見て決める。
    /// 読み取れるのは、単色、市松模様（CheckBrushes.xaml と CanvasBackgroundSource.CreateCheckerBrush の作り）、画像（BrushSource.CreateFrontBrush の作り）。
    /// それ以外のブラシは描かない（下の単色だけになる）。
    /// </remarks>
    internal static class HdrViewBackground
    {
        /// <summary>
        /// 表示エリアの背景を読み取る。
        /// </summary>
        /// <param name="background">背景を描いている要素。ブラシの座標はこの要素の左上が原点になる</param>
        /// <param name="back">下の単色のブラシ。null なら黒</param>
        /// <param name="front">上に重ねるブラシ。null なら無し</param>
        /// <param name="presenter">子ウィンドウを持つ要素</param>
        /// <param name="dpiScale">論理単位からデバイスピクセルへの倍率</param>
        public static HdrViewAreaBackground CreateArea(FrameworkElement background, Brush? back, Brush? front, Visual presenter, Vector dpiScale)
        {
            var backColor = back is SolidColorBrush solid ? solid.Color : Colors.Black;
            if (front is null)
            {
                return HdrViewAreaBackground.FromColor(backColor);
            }

            GeneralTransform toPresenter;
            try
            {
                toPresenter = background.TransformToVisual(presenter);
            }
            catch (InvalidOperationException)
            {
                return HdrViewAreaBackground.FromColor(backColor);
            }

            Point ToDevice(Point local)
            {
                var p = toPresenter.Transform(local);
                return new Point(p.X * dpiScale.X, p.Y * dpiScale.Y);
            }

            switch (front)
            {
                case SolidColorBrush frontSolid:
                    return new HdrViewAreaBackground(backColor, HdrViewBackgroundKind.Solid, frontSolid.Color, default, default, default, null, false);

                case DrawingBrush drawingBrush when TryReadChecker(drawingBrush, out var color0, out var color1, out var cellRect):
                    {
                        var (origin, size) = ToDeviceRect(ToDevice, Transform(drawingBrush, cellRect));
                        if (size.Width < 0.5 || size.Height < 0.5)
                        {
                            break;
                        }

                        return new HdrViewAreaBackground(backColor, HdrViewBackgroundKind.Checker, color0, color1, origin, size, null, false);
                    }

                case ImageBrush imageBrush when imageBrush.ImageSource is BitmapSource bitmap && bitmap.IsFrozen && bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0:
                    {
                        if (imageBrush.TileMode == TileMode.Tile)
                        {
                            if (imageBrush.ViewportUnits != BrushMappingMode.Absolute)
                            {
                                break;
                            }

                            var (origin, size) = ToDeviceRect(ToDevice, Transform(imageBrush, imageBrush.Viewport));
                            if (size.Width < 0.5 || size.Height < 0.5)
                            {
                                break;
                            }

                            // 画像の 1 画素が画面の 1 画素になるとき（DPI に合わせた倍率が付いているとき）は、補間しないで読む。
                            var isPointSampled = Math.Abs(size.Width - bitmap.PixelWidth) < 0.01 && Math.Abs(size.Height - bitmap.PixelHeight) < 0.01;
                            return new HdrViewAreaBackground(backColor, HdrViewBackgroundKind.ImageTile, default, default, origin, size, bitmap, isPointSampled);
                        }
                        else
                        {
                            var bounds = new Rect(background.RenderSize);
                            if (imageBrush.ViewportUnits == BrushMappingMode.Absolute)
                            {
                                bounds = imageBrush.Viewport;
                            }
                            else if (imageBrush.Viewport != new Rect(0, 0, 1, 1))
                            {
                                var v = imageBrush.Viewport;
                                bounds = new Rect(bounds.X + v.X * bounds.Width, bounds.Y + v.Y * bounds.Height, v.Width * bounds.Width, v.Height * bounds.Height);
                            }

                            var imageRect = Arrange(bounds, new Size(bitmap.Width, bitmap.Height), imageBrush.Stretch, imageBrush.AlignmentX, imageBrush.AlignmentY);
                            var (origin, size) = ToDeviceRect(ToDevice, Transform(imageBrush, imageRect));
                            if (size.Width < 0.5 || size.Height < 0.5)
                            {
                                break;
                            }

                            return new HdrViewAreaBackground(backColor, HdrViewBackgroundKind.Image, default, default, origin, size, bitmap, false);
                        }
                    }
            }

            return HdrViewAreaBackground.FromColor(backColor);
        }

        /// <summary>
        /// ページの背景を読み取る。
        /// </summary>
        /// <param name="element">ページの背景を敷いている要素</param>
        /// <param name="presenter">子ウィンドウを持つ要素</param>
        /// <param name="dpiScale">論理単位からデバイスピクセルへの倍率</param>
        public static HdrViewPageBackground CreatePage(System.Windows.Shapes.Shape element, Visual presenter, Vector dpiScale)
        {
            var brush = element.Fill;
            var width = element.ActualWidth;
            var height = element.ActualHeight;
            if (brush is null || !element.IsVisible || width <= 0.0 || height <= 0.0)
            {
                return HdrViewPageBackground.None;
            }

            var kind = HdrViewBackgroundKind.None;
            Color color0 = default;
            Color color1 = default;
            var cellSize = default(Vector);
            switch (brush)
            {
                case SolidColorBrush solid:
                    kind = HdrViewBackgroundKind.Solid;
                    color0 = solid.Color;
                    break;

                case DrawingBrush drawingBrush when TryReadChecker(drawingBrush, out color0, out color1, out var cellRect):
                    {
                        var cell = Transform(drawingBrush, cellRect);
                        if (cell.Width <= 0.0 || cell.Height <= 0.0)
                        {
                            return HdrViewPageBackground.None;
                        }

                        kind = HdrViewBackgroundKind.Checker;
                        cellSize = new Vector(cell.Width / width, cell.Height / height);
                        break;
                    }

                default:
                    return HdrViewPageBackground.None;
            }

            if (color0.A == 0 && color1.A == 0)
            {
                return HdrViewPageBackground.None;
            }

            GeneralTransform toPresenter;
            try
            {
                toPresenter = element.TransformToVisual(presenter);
            }
            catch (InvalidOperationException)
            {
                return HdrViewPageBackground.None;
            }

            Point ToDevice(Point local)
            {
                var p = toPresenter.Transform(local);
                return new Point(p.X * dpiScale.X, p.Y * dpiScale.Y);
            }

            return new HdrViewPageBackground(kind, color0, color1, ToDevice(new Point(0, 0)), ToDevice(new Point(width, 0)), ToDevice(new Point(0, height)), cellSize);
        }

        public static Vector4 ToSrgbVector(Color color)
        {
            return new Vector4(color.R / 255.0f, color.G / 255.0f, color.B / 255.0f, color.A / 255.0f);
        }

        /// <summary>
        /// 市松模様のブラシから、2 色と、模様の始まりの 1 マスの四角を読み取る。
        /// </summary>
        /// <remarks>
        /// 読み取れるのは、下の色で塗った正方形の上に、その左上と右下の 4 分の 1 を別の色で塗った絵を、Viewport の大きさで敷き詰めるブラシ。
        /// 1 マスは Viewport の半分になる。左上のマスが Color1（上に重ねた色）になる。
        /// </remarks>
        private static bool TryReadChecker(DrawingBrush brush, out Color color0, out Color color1, out Rect cellRect)
        {
            color0 = default;
            color1 = default;
            cellRect = default;
            if (brush.TileMode != TileMode.Tile || brush.ViewportUnits != BrushMappingMode.Absolute)
            {
                return false;
            }

            if (brush.Drawing is not DrawingGroup group || group.Children.Count != 2)
            {
                return false;
            }

            if (group.Children[0] is not GeometryDrawing { Brush: SolidColorBrush baseBrush } || group.Children[1] is not GeometryDrawing { Brush: SolidColorBrush checkBrush, Geometry: GeometryGroup checks } || checks.Children.Count != 2)
            {
                return false;
            }

            var viewport = brush.Viewport;
            if (viewport.Width <= 0.0 || viewport.Height <= 0.0)
            {
                return false;
            }

            color0 = baseBrush.Color;
            color1 = checkBrush.Color;
            cellRect = new Rect(viewport.X, viewport.Y, viewport.Width * 0.5, viewport.Height * 0.5);
            return true;
        }

        /// <summary>
        /// ブラシの Transform（DPI に合わせた倍率など）を四角にかける。拡大縮小と平行移動だけを見る。
        /// </summary>
        private static Rect Transform(Brush brush, Rect rect)
        {
            if (brush.Transform is null || brush.Transform.Value.IsIdentity)
            {
                return rect;
            }

            var m = brush.Transform.Value;
            var topLeft = m.Transform(rect.TopLeft);
            return new Rect(topLeft.X, topLeft.Y, rect.Width * Math.Abs(m.M11), rect.Height * Math.Abs(m.M22));
        }

        private static (Point Origin, Size Size) ToDeviceRect(Func<Point, Point> toDevice, Rect rect)
        {
            var topLeft = toDevice(rect.TopLeft);
            var bottomRight = toDevice(rect.BottomRight);
            return (topLeft, new Size(Math.Abs(bottomRight.X - topLeft.X), Math.Abs(bottomRight.Y - topLeft.Y)));
        }

        /// <summary>
        /// Stretch と配置に従って、画像を置く四角を求める（TileBrush の Viewport の中の配置と同じ）。
        /// </summary>
        private static Rect Arrange(Rect bounds, Size content, Stretch stretch, AlignmentX alignmentX, AlignmentY alignmentY)
        {
            if (content.Width <= 0.0 || content.Height <= 0.0)
            {
                return bounds;
            }

            var scaleX = bounds.Width / content.Width;
            var scaleY = bounds.Height / content.Height;
            switch (stretch)
            {
                case Stretch.Fill:
                    return bounds;
                case Stretch.Uniform:
                    scaleX = scaleY = Math.Min(scaleX, scaleY);
                    break;
                case Stretch.UniformToFill:
                    scaleX = scaleY = Math.Max(scaleX, scaleY);
                    break;
                default:
                    scaleX = scaleY = 1.0;
                    break;
            }

            var width = content.Width * scaleX;
            var height = content.Height * scaleY;
            var x = alignmentX switch
            {
                AlignmentX.Left => bounds.X,
                AlignmentX.Right => bounds.Right - width,
                _ => bounds.X + (bounds.Width - width) * 0.5,
            };
            var y = alignmentY switch
            {
                AlignmentY.Top => bounds.Y,
                AlignmentY.Bottom => bounds.Bottom - height,
                _ => bounds.Y + (bounds.Height - height) * 0.5,
            };
            return new Rect(x, y, width, height);
        }
    }
}
