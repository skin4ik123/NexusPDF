using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Printing.Windows;

/// <summary>
/// Рисует векторный лист в WPF: пути — геометрией, текст — контурами глифов,
/// картинки — в своём разрешении. Задание уходит в очередь как XPS с
/// векторами, и принтер растрирует его сам в полном своём разрешении: текст и
/// линии бланков на бумаге чёткие при любом выбранном качестве.
///
/// Координаты записи — пункты листа; на входе ожидается DrawingContext в
/// единицах WPF (1/96 дюйма), перевод делается здесь.
/// </summary>
public static class VectorSheetPainter
{
    /// <summary>Толщина меток реза и сгиба, пунктов.</summary>
    private const double MarkLinePt = 0.5;

    /// <param name="hairlinePt">
    /// Самая тонкая линия на бумаге, пунктов: обводка нулевой толщины в PDF —
    /// «самая тонкая, какую может устройство», и в WPF её надо задать явно,
    /// иначе она не напечатается вовсе. Обычно одна точка принтера: 72 / dpi.
    /// </param>
    public static void Paint(DrawingContext dc, VectorSheet sheet, double hairlinePt)
    {
        var gray = sheet.Sheet.Color == ColorMode.Grayscale;
        var painter = new Painter(dc, gray, Math.Max(0.01, hairlinePt));
        dc.PushTransform(new ScaleTransform(96.0 / 72.0, 96.0 / 72.0));
        foreach (var page in sheet.Pages)
        {
            var c = page.ClipPt;
            dc.PushClip(new RectangleGeometry(new Rect(c.XPt, c.YPt, c.WidthPt, c.HeightPt)));
            painter.Draw(page.Drawing);
            dc.Pop();
        }
        DrawMarks(dc, sheet.Sheet.Marks);
        dc.Pop();
    }

    /// <summary>Метки листа — те же, что рисует растровый лист, но линиями и настоящим шрифтом.</summary>
    private static void DrawMarks(DrawingContext dc, IReadOnlyList<SheetMark> marks)
    {
        if (marks.Count == 0) return;
        var pen = new Pen(Brushes.Black, MarkLinePt);
        pen.Freeze();
        var typeface = new Typeface(new FontFamily("Segoe UI, Arial"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
        foreach (var mark in marks)
        {
            var a = mark.AreaPt;
            switch (mark.Kind)
            {
                case "crop":
                case "trim":
                case "bleed":
                case "fold":
                case "cut":
                    dc.DrawLine(pen, new Point(a.XPt, a.YPt),
                        new Point(a.XPt + Math.Max(a.WidthPt, 0), a.YPt + Math.Max(a.HeightPt, 0)));
                    break;
                case "registration":
                    dc.DrawLine(pen, new Point(a.XPt, a.YPt + a.HeightPt / 2), new Point(a.XPt + a.WidthPt, a.YPt + a.HeightPt / 2));
                    dc.DrawLine(pen, new Point(a.XPt + a.WidthPt / 2, a.YPt), new Point(a.XPt + a.WidthPt / 2, a.YPt + a.HeightPt));
                    break;
                case "page-info":
                case "overlay":
                case "tile-label":
                    if (!string.IsNullOrEmpty(mark.Text) && a.HeightPt > 0)
                    {
                        var text = new FormattedText(mark.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                            typeface, a.HeightPt * 0.8, Brushes.Black, 1.0);
                        dc.DrawText(text, new Point(a.XPt, a.YPt));
                    }
                    break;
            }
        }
    }

    private sealed class Painter(DrawingContext dc, bool gray, double hairlinePt)
    {
        private readonly Dictionary<uint, SolidColorBrush> _brushes = new();

        public void Draw(VectorDrawing drawing)
        {
            // Pop снимает последний push — стек тот же, что у записи.
            foreach (var op in drawing.Ops)
            {
                switch (op)
                {
                    case VectorFill fill:
                        dc.DrawGeometry(Brush(fill.Argb), null, Geometry(fill.Path, fill.EvenOdd, fill.Matrix));
                        break;
                    case VectorStroke stroke:
                        Stroke(stroke);
                        break;
                    case VectorClip clip:
                        dc.PushClip(Geometry(clip.Path, clip.EvenOdd, clip.Matrix));
                        break;
                    case VectorImage image:
                        Image(image);
                        break;
                    case VectorMask mask:
                        dc.PushOpacityMask(MaskBrush(mask));
                        break;
                    case VectorOpacity opacity:
                        dc.PushOpacity(opacity.Alpha);
                        break;
                    case VectorPop:
                        dc.Pop();
                        break;
                }
            }
        }

        private void Stroke(VectorStroke stroke)
        {
            var style = stroke.Style;
            // Толщина пера — в пространстве пути: матрица растянет её так же,
            // как PDF. Тоньше точки принтера линия не бывает.
            var expansion = Math.Max(1e-9, stroke.Matrix.Expansion);
            var width = Math.Max(style.Width, hairlinePt / expansion);
            var pen = new Pen(Brush(stroke.Argb), width)
            {
                StartLineCap = Cap(style.StartCap),
                EndLineCap = Cap(style.EndCap),
                DashCap = Cap(style.DashCap),
                LineJoin = style.Join switch
                {
                    VectorLineJoin.Round => PenLineJoin.Round,
                    VectorLineJoin.Bevel => PenLineJoin.Bevel,
                    _ => PenLineJoin.Miter,
                },
                MiterLimit = Math.Max(1, style.MiterLimit),
            };
            if (style.Dashes is { Length: > 0 } dashes && dashes.Any(d => d > 0))
            {
                // Штрихи в WPF — в толщинах пера, в PDF — в единицах пути.
                pen.DashStyle = new DashStyle(dashes.Select(d => (double)d / width), style.DashPhase / width);
            }
            pen.Freeze();
            dc.PushTransform(Transform(stroke.Matrix));
            dc.DrawGeometry(null, pen, Geometry(stroke.Path, false, VectorMatrix.Identity));
            dc.Pop();

            static PenLineCap Cap(VectorLineCap cap) => cap switch
            {
                VectorLineCap.Round => PenLineCap.Round,
                VectorLineCap.Square => PenLineCap.Square,
                _ => PenLineCap.Flat,
            };
        }

        private SolidColorBrush Brush(uint argb)
        {
            if (gray)
                argb = Gray(argb);
            if (!_brushes.TryGetValue(argb, out var brush))
            {
                brush = new SolidColorBrush(Color.FromArgb(
                    (byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
                brush.Freeze();
                _brushes[argb] = brush;
            }
            return brush;
        }

        /// <summary>Та же яркость, что у растра листа в режиме «оттенки серого».</summary>
        private static uint Gray(uint argb)
        {
            var luma = (uint)((((argb >> 16) & 0xFF) * 299 + ((argb >> 8) & 0xFF) * 587 + (argb & 0xFF) * 114) / 1000);
            return (argb & 0xFF000000) | luma << 16 | luma << 8 | luma;
        }

        private void Image(VectorImage image)
        {
            var picture = new ImageDrawing(Bitmap(image), new Rect(0, 0, 1, 1));
            var group = new DrawingGroup { Transform = Transform(image.Matrix) };
            group.Children.Add(picture);
            // Без сглаживания — ступенями, как MuPDF на экране: QR и штрихкоды
            // остаются чёткими. Точки такой картинки уже размножены до
            // разрешения листа, так что и принтеру сглаживать почти нечего.
            RenderOptions.SetBitmapScalingMode(group,
                image.Interpolate ? BitmapScalingMode.HighQuality : BitmapScalingMode.NearestNeighbor);
            group.Freeze();
            dc.DrawDrawing(group);
        }

        private BitmapSource Bitmap(VectorImage image)
        {
            var pixels = image.Pbgra;
            if (gray)
            {
                pixels = (byte[])pixels.Clone();
                ColorConversion.ToGrayscale(pixels);
            }
            var bitmap = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Pbgra32, null,
                pixels, image.Width * 4);
            bitmap.Freeze();
            return bitmap;
        }

        private static ImageBrush MaskBrush(VectorMask mask)
        {
            var pixels = new byte[mask.Width * mask.Height * 4];
            for (var i = 0; i < mask.Alpha.Length; i++)
                pixels[i * 4 + 3] = mask.Alpha[i];
            var bitmap = BitmapSource.Create(mask.Width, mask.Height, 96, 96, PixelFormats.Pbgra32, null,
                pixels, mask.Width * 4);
            bitmap.Freeze();
            var brush = new ImageBrush(bitmap)
            {
                ViewportUnits = BrushMappingMode.Absolute,
                Viewport = new Rect(0, 0, 1, 1),
                Stretch = Stretch.Fill,
                TileMode = TileMode.None,
                Transform = Transform(mask.Matrix),
            };
            brush.Freeze();
            return brush;
        }

        private static MatrixTransform Transform(VectorMatrix m)
        {
            var transform = new MatrixTransform(m.A, m.B, m.C, m.D, m.E, m.F);
            transform.Freeze();
            return transform;
        }

        /// <summary>
        /// Путь записи → геометрия WPF. Фигура в WPF замыкается при создании, а
        /// в PDF — командой в конце, поэтому сначала путь режется на фигуры.
        /// После «замкнуть» без нового «начать» PDF продолжает с начала той же
        /// фигуры — здесь так же.
        /// </summary>
        private static StreamGeometry Geometry(VectorPath path, bool evenOdd, VectorMatrix matrix)
        {
            var geometry = new StreamGeometry { FillRule = evenOdd ? FillRule.EvenOdd : FillRule.Nonzero };
            using (var ctx = geometry.Open())
            {
                var verbs = path.Verbs;
                var c = path.Coords;
                var i = 0; // команда
                var k = 0; // координата
                var start = new Point();
                while (i < verbs.Length)
                {
                    // Начало фигуры.
                    if (verbs[i] == VectorVerb.Move)
                    {
                        start = new Point(c[k], c[k + 1]);
                        i++;
                        k += 2;
                    }
                    else if (verbs[i] == VectorVerb.Close)
                    {
                        i++;
                        continue;
                    }

                    // Есть ли у фигуры отрезки и замкнута ли она.
                    var end = i;
                    while (end < verbs.Length && verbs[end] is VectorVerb.Line or VectorVerb.Cubic)
                        end++;
                    var closed = end < verbs.Length && verbs[end] == VectorVerb.Close;
                    ctx.BeginFigure(start, isFilled: true, isClosed: closed);
                    for (; i < end; i++)
                    {
                        if (verbs[i] == VectorVerb.Line)
                        {
                            ctx.LineTo(new Point(c[k], c[k + 1]), isStroked: true, isSmoothJoin: false);
                            k += 2;
                        }
                        else
                        {
                            ctx.BezierTo(new Point(c[k], c[k + 1]), new Point(c[k + 2], c[k + 3]),
                                new Point(c[k + 4], c[k + 5]), isStroked: true, isSmoothJoin: false);
                            k += 6;
                        }
                    }
                    if (closed)
                        i++; // команда «замкнуть»; следующая фигура без Move начнётся с той же точки
                }
            }
            if (!matrix.IsIdentity)
                geometry.Transform = Transform(matrix);
            geometry.Freeze();
            return geometry;
        }
    }
}
