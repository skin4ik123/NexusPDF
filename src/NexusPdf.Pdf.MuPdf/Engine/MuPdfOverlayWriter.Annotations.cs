using System.Globalization;
using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Пометки — настоящие аннотации: их видно в любой программе, и удаляются они,
/// не трогая содержимое страницы. Внешний вид строит MuPDF по свойствам
/// аннотации (у прежнего движка его не было — читатель рисовал сам).
/// </summary>
internal sealed partial class MuPdfOverlayWriter
{
    /// <summary>Засечка на концах размерной линии — по столько пунктов в каждую сторону.</summary>
    private const double MeasureTickPt = 4;
    private const double MeasureStrokePt = 1.2;
    private const double MeasureLabelPadPt = 2;
    private const double VertexMarkHalfPt = 1.6;
    private const int AnnotFlagPrint = 4;
    private const uint NoteColor = 0xFFF5C518;

    private void AddNote(NoteAnnotationDraft note)
    {
        const double icon = OverlayDisplayMapper.NoteIconSizePt;
        var annot = CreateAnnot(pdf_annot_type.PDF_ANNOT_TEXT);
        var obj = mupdf.mupdf.pdf_annot_obj(annot);
        PutRect(obj, ToUserRect(note.XPt, note.YPt, icon, icon));
        PutColor(obj, "C", NoteColor);
        mupdf.mupdf.pdf_set_annot_contents(annot, note.Contents);
        SetAuthor(annot, note.Author);
        Finish(annot);
    }

    private void AddShape(ShapeAnnotationDraft shape)
    {
        var annot = CreateAnnot(shape.IsEllipse ? pdf_annot_type.PDF_ANNOT_CIRCLE : pdf_annot_type.PDF_ANNOT_SQUARE);
        var obj = mupdf.mupdf.pdf_annot_obj(annot);
        PutRect(obj, ToUserRect(shape.XPt, shape.YPt, shape.WidthPt, shape.HeightPt));
        var strokeAlpha = (int)(shape.StrokeArgb >> 24);
        var fillAlpha = (int)(shape.FillArgb >> 24);
        // Невидимая обводка не записывается вовсе: иначе читатель провёл бы
        // волосяную линию цветом с нулевой непрозрачностью.
        var stroked = strokeAlpha > 0 && shape.BorderWidthPt > 0;
        if (stroked)
            PutColor(obj, "C", shape.StrokeArgb);
        else
            mupdf.mupdf.pdf_dict_dels(obj, "C");
        if (fillAlpha > 0)
            PutColor(obj, "IC", shape.FillArgb);
        // Непрозрачность у аннотации одна: заливки, если она есть (так было и
        // раньше), иначе обводки.
        PutOpacity(obj, fillAlpha > 0 ? fillAlpha : strokeAlpha);
        mupdf.mupdf.pdf_set_annot_border_width(annot, (float)Math.Max(0, shape.BorderWidthPt));
        if (shape.Contents.Length > 0)
            mupdf.mupdf.pdf_set_annot_contents(annot, shape.Contents);
        SetAuthor(annot, shape.Author);
        Finish(annot);
    }

    /// <summary>
    /// Разметка выделенного текста аннотацией Highlight/Underline/StrikeOut.
    /// Строки идут четвёрками точек, поэтому многострочное выделение
    /// размечается по строкам, а не одним блоком через весь абзац.
    /// </summary>
    private void AddTextMarkup(TextMarkupDraft markup)
    {
        var rects = markup.Rects.Where(r => r.WidthPt > 0 && r.HeightPt > 0 &&
                                            double.IsFinite(r.XPt) && double.IsFinite(r.YPt)).ToList();
        if (rects.Count == 0)
            return;
        var type = markup.Kind switch
        {
            TextMarkupKind.Highlight => pdf_annot_type.PDF_ANNOT_HIGHLIGHT,
            TextMarkupKind.Underline => pdf_annot_type.PDF_ANNOT_UNDERLINE,
            TextMarkupKind.StrikeOut => pdf_annot_type.PDF_ANNOT_STRIKE_OUT,
            _ => throw new PdfEngineException($"Неизвестный вид разметки текста: {markup.Kind}."),
        };
        var annot = CreateAnnot(type);
        var obj = mupdf.mupdf.pdf_annot_obj(annot);
        var alpha = (int)(markup.ColorArgb >> 24);
        PutColor(obj, "C", markup.ColorArgb);
        PutOpacity(obj, alpha == 0 ? 255 : alpha);

        // Четвёрка точек — по строке на экране: верх-лево, верх-право,
        // низ-лево, низ-право. На повёрнутой странице «верх» — экранный,
        // поэтому разметка ложится вдоль строки, а не поперёк.
        var quads = mupdf.mupdf.pdf_new_array(_doc, rects.Count * 8);
        var extent = new Extent();
        foreach (var r in rects)
        {
            foreach (var (x, y) in new[]
                     {
                         (r.XPt, r.YPt), (r.XPt + r.WidthPt, r.YPt),
                         (r.XPt, r.YPt + r.HeightPt), (r.XPt + r.WidthPt, r.YPt + r.HeightPt),
                     })
            {
                var (ux, uy) = ToUser(x, y);
                mupdf.mupdf.pdf_array_push_real(quads, ux);
                mupdf.mupdf.pdf_array_push_real(quads, uy);
                extent.Add(ux, uy);
            }
        }
        mupdf.mupdf.pdf_dict_puts(obj, "QuadPoints", quads);
        PutRect(obj, (extent.MinX, extent.MinY, extent.MaxX, extent.MaxY));
        if (markup.Contents.Length > 0)
            mupdf.mupdf.pdf_set_annot_contents(annot, markup.Contents);
        SetAuthor(annot, markup.Author);
        Finish(annot);
    }

    /// <summary>
    /// Рисунок от руки. Ink-аннотация хранит сами штрихи, поэтому линия чёткая
    /// при любом масштабе и удаляется, не трогая содержимое страницы.
    /// </summary>
    private void AddInk(InkAnnotationDraft ink)
    {
        var strokes = ink.Strokes.Where(s => s.Count >= 2).ToList();
        if (strokes.Count == 0)
            return;
        if (!(ink.WidthPt > 0) || !double.IsFinite(ink.WidthPt))
            throw new PdfEngineException("Некорректная толщина линии рисунка.");
        foreach (var point in strokes.SelectMany(s => s))
        {
            if (!double.IsFinite(point.XPt) || !double.IsFinite(point.YPt))
                throw new PdfEngineException("Некорректная точка рисунка.");
        }
        var annot = CreateAnnot(pdf_annot_type.PDF_ANNOT_INK);
        var obj = mupdf.mupdf.pdf_annot_obj(annot);
        var alpha = (int)(ink.StrokeArgb >> 24);
        PutColor(obj, "C", ink.StrokeArgb);
        PutOpacity(obj, alpha == 0 ? 255 : alpha);
        // Толщина в пунктах страницы → единицы PDF (иные только при /UserUnit).
        mupdf.mupdf.pdf_set_annot_border_width(annot, (float)(ink.WidthPt * UserUnitScale));

        var list = mupdf.mupdf.pdf_new_array(_doc, strokes.Count);
        var extent = new Extent();
        foreach (var stroke in strokes)
        {
            var points = mupdf.mupdf.pdf_new_array(_doc, stroke.Count * 2);
            foreach (var point in stroke)
            {
                var (x, y) = ToUser(point.XPt, point.YPt);
                mupdf.mupdf.pdf_array_push_real(points, x);
                mupdf.mupdf.pdf_array_push_real(points, y);
                extent.Add(x, y);
            }
            mupdf.mupdf.pdf_array_push(list, points);
        }
        mupdf.mupdf.pdf_dict_puts(obj, "InkList", list);
        // Рамка шире на пол-толщины: иначе просмотрщик обрежет край линии.
        var pad = ink.WidthPt * UserUnitScale / 2 + 1;
        PutRect(obj, (extent.MinX - pad, extent.MinY - pad, extent.MaxX + pad, extent.MaxY + pad));
        if (ink.Contents.Length > 0)
            mupdf.mupdf.pdf_set_annot_contents(annot, ink.Contents);
        SetAuthor(annot, ink.Author);
        Finish(annot);
    }

    /// <summary>Пункты страницы → единицы PDF (отличаются только при /UserUnit).</summary>
    private double UserUnitScale => Math.Sqrt(Math.Abs(_pageToUser.A * _pageToUser.D - _pageToUser.B * _pageToUser.C));

    private PdfAnnot CreateAnnot(pdf_annot_type type)
    {
        var annot = mupdf.mupdf.pdf_create_annot(PdfPage, type);
        var obj = mupdf.mupdf.pdf_annot_obj(annot);
        // MuPDF сразу заводит к заметке всплывающее окно; у пометок программы
        // его не было, и номера аннотаций страницы должны остаться прежними.
        var popup = mupdf.mupdf.pdf_dict_gets(obj, "Popup");
        if (mupdf.mupdf.pdf_is_dict(popup) != 0)
        {
            var annots = mupdf.mupdf.pdf_dict_gets(_page, "Annots");
            if (mupdf.mupdf.pdf_is_array(annots) != 0 && MuPdfPage.IndexInArray(annots, popup) is var index and >= 0)
                mupdf.mupdf.pdf_array_delete(annots, index);
            mupdf.mupdf.pdf_dict_dels(obj, "Popup");
        }
        mupdf.mupdf.pdf_dict_puts(obj, "F", mupdf.mupdf.pdf_new_int(type == pdf_annot_type.PDF_ANNOT_TEXT
            ? mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_dict_gets(obj, "F")) | AnnotFlagPrint
            : AnnotFlagPrint));
        return annot;
    }

    private static void SetAuthor(PdfAnnot annot, string author)
    {
        if (author.Length > 0)
            mupdf.mupdf.pdf_set_annot_author(annot, author);
    }

    /// <summary>Внешний вид по свойствам аннотации.</summary>
    private static void Finish(PdfAnnot annot)
    {
        mupdf.mupdf.pdf_dirty_annot(annot);
        mupdf.mupdf.pdf_update_annot(annot);
    }

    private void PutRect(PdfObj obj, (double X0, double Y0, double X1, double Y1) rect) =>
        mupdf.mupdf.pdf_dict_puts(obj, "Rect", RectArray(_doc, rect));

    private static PdfObj RectArray(PdfDocument doc, (double X0, double Y0, double X1, double Y1) rect)
    {
        var array = mupdf.mupdf.pdf_new_array(doc, 4);
        mupdf.mupdf.pdf_array_push_real(array, Math.Min(rect.X0, rect.X1));
        mupdf.mupdf.pdf_array_push_real(array, Math.Min(rect.Y0, rect.Y1));
        mupdf.mupdf.pdf_array_push_real(array, Math.Max(rect.X0, rect.X1));
        mupdf.mupdf.pdf_array_push_real(array, Math.Max(rect.Y0, rect.Y1));
        return array;
    }

    private void PutColor(PdfObj obj, string key, uint argb)
    {
        var color = mupdf.mupdf.pdf_new_array(_doc, 3);
        mupdf.mupdf.pdf_array_push_real(color, ((argb >> 16) & 0xFF) / 255.0);
        mupdf.mupdf.pdf_array_push_real(color, ((argb >> 8) & 0xFF) / 255.0);
        mupdf.mupdf.pdf_array_push_real(color, (argb & 0xFF) / 255.0);
        mupdf.mupdf.pdf_dict_puts(obj, key, color);
    }

    private static void PutOpacity(PdfObj obj, int alpha)
    {
        if (alpha >= 255)
            mupdf.mupdf.pdf_dict_dels(obj, "CA");
        else
            mupdf.mupdf.pdf_dict_puts(obj, "CA", mupdf.mupdf.pdf_new_real(Math.Clamp(alpha, 0, 255) / 255f));
    }

    // ----- Измерение -----

    /// <summary>
    /// Измерение сохраняется штампом с собственным внешним видом: линия с
    /// засечками или контур и подпись с величиной. Штамп, а не Line/Polygon:
    /// его одинаково показывает любая программа, а удаляется он как любая
    /// аннотация. Параметры измерения лежат в строке NexusMeasure — программа
    /// узнаёт свои измерения при повторном открытии.
    /// </summary>
    private void AddMeasurement(MeasurementDraft measurement)
    {
        var minimum = measurement.Kind == MeasurementKind.Area ? 3 : 2;
        if (measurement.Points.Count < minimum)
            return;
        if (!(measurement.FontSizePt > 0) || !double.IsFinite(measurement.FontSizePt))
            throw new PdfEngineException("Некорректный кегль подписи измерения.");
        foreach (var p in measurement.Points)
        {
            if (!double.IsFinite(p.XPt) || !double.IsFinite(p.YPt))
                throw new PdfEngineException("Некорректная точка измерения.");
        }
        var color = measurement.ColorArgb;
        var alpha = (int)(color >> 24);
        if (alpha == 0) alpha = 255;

        var ap = new AppearanceBuilder(_doc);
        var extent = new Extent();
        var points = measurement.Points.Select(p => ToUser(p.XPt, p.YPt)).ToArray();
        var lineScale = UserUnitScale;

        // 1. Геометрия: линия с засечками, ломаная или заливка контура.
        switch (measurement.Kind)
        {
            case MeasurementKind.Distance:
            {
                var (ax, ay) = points[0];
                var (bx, by) = points[^1];
                ap.StrokedPath([points[0], points[^1]], false, color, alpha, MeasureStrokePt * lineScale, extent);
                var length = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
                if (length > 1e-6)
                {
                    var nx = -(by - ay) / length * MeasureTickPt * lineScale;
                    var ny = (bx - ax) / length * MeasureTickPt * lineScale;
                    ap.StrokedPath([(ax - nx, ay - ny), (ax + nx, ay + ny)], false, color, alpha, MeasureStrokePt * lineScale, extent);
                    ap.StrokedPath([(bx - nx, by - ny), (bx + nx, by + ny)], false, color, alpha, MeasureStrokePt * lineScale, extent);
                }
                break;
            }
            case MeasurementKind.Perimeter:
                ap.StrokedPath(points, false, color, alpha, MeasureStrokePt * lineScale, extent);
                foreach (var point in points)
                    ap.Square(point, VertexMarkHalfPt * lineScale, color, alpha, extent);
                break;
            case MeasurementKind.Area:
                // Полупрозрачная заливка: площадь видно, а чертёж под ней читается.
                ap.FilledPath(points, color, Math.Max(24, alpha / 5), extent);
                ap.StrokedPath(points, true, color, alpha, MeasureStrokePt * lineScale, extent);
                foreach (var point in points)
                    ap.Square(point, VertexMarkHalfPt * lineScale, color, alpha, extent);
                break;
        }

        // 2. Подпись: над серединой отрезка (вдоль него), над серединой самой
        //    длинной стороны периметра, в центре тяжести площади.
        if (measurement.Label.Length > 0)
        {
            var font = Fonts.Default ?? throw new PdfEngineException(
                "Для подписи измерения нужен системный шрифт TTF (Segoe UI/Arial), но он не найден.");
            var (anchorX, anchorY, ux, uy) = LabelAnchor(measurement);
            var frame = new Affine(ux, uy, uy, -ux, anchorX, anchorY).Then(_pageToUser);
            ap.Label(font, measurement.Label, measurement.FontSizePt, frame, color, alpha, extent);
        }
        if (extent.IsEmpty)
            return;

        // 3. Аннотация-штамп со своим внешним видом.
        var pad = (MeasureStrokePt + MeasureTickPt) * lineScale;
        var rect = (extent.MinX - pad, extent.MinY - pad, extent.MaxX + pad, extent.MaxY + pad);
        var annot = mupdf.mupdf.pdf_add_new_dict(_doc, 12);
        mupdf.mupdf.pdf_dict_puts(annot, "Type", mupdf.mupdf.pdf_new_name("Annot"));
        mupdf.mupdf.pdf_dict_puts(annot, "Subtype", mupdf.mupdf.pdf_new_name("Stamp"));
        mupdf.mupdf.pdf_dict_puts(annot, "Rect", RectArray(_doc, rect));
        mupdf.mupdf.pdf_dict_puts(annot, "F", mupdf.mupdf.pdf_new_int(AnnotFlagPrint));
        PutColor(annot, "C", color);
        PutOpacity(annot, alpha);
        var appearance = mupdf.mupdf.pdf_new_dict(_doc, 1);
        mupdf.mupdf.pdf_dict_puts(appearance, "N", ap.Build(rect));
        mupdf.mupdf.pdf_dict_puts(annot, "AP", appearance);
        mupdf.mupdf.pdf_dict_puts(annot, "Contents", mupdf.mupdf.pdf_new_text_string(measurement.Label));
        mupdf.mupdf.pdf_dict_puts(annot, "Subj", mupdf.mupdf.pdf_new_text_string("Measurement"));
        if (measurement.Author.Length > 0)
            mupdf.mupdf.pdf_dict_puts(annot, "T", mupdf.mupdf.pdf_new_text_string(measurement.Author));
        mupdf.mupdf.pdf_dict_puts(annot, "NexusMeasure", mupdf.mupdf.pdf_new_text_string(string.Join(";",
            measurement.Kind.ToString(),
            measurement.ScaleRatio.ToString("R", CultureInfo.InvariantCulture),
            measurement.Unit.ToString(),
            measurement.Decimals.ToString(CultureInfo.InvariantCulture))));
        mupdf.mupdf.pdf_dict_puts(annot, "P", _page);
        mupdf.mupdf.pdf_array_push(OwnAnnots(), annot);
    }

    /// <summary>Массив /Annots страницы, который можно дополнять (свой, не общий с другими).</summary>
    private PdfObj OwnAnnots()
    {
        var annots = mupdf.mupdf.pdf_dict_gets(_page, "Annots");
        if (mupdf.mupdf.pdf_is_array(annots) == 0)
            mupdf.mupdf.pdf_dict_puts(_page, "Annots", mupdf.mupdf.pdf_new_array(_doc, 1));
        else if (mupdf.mupdf.pdf_is_indirect(annots) != 0)
            mupdf.mupdf.pdf_dict_puts(_page, "Annots", mupdf.mupdf.pdf_copy_array(annots));
        return mupdf.mupdf.pdf_dict_gets(_page, "Annots");
    }

    /// <summary>
    /// Якорь подписи и направление её строки — в пунктах страницы (ось y
    /// вниз). Строка всегда читается слева направо.
    /// </summary>
    private static (double X, double Y, double Ux, double Uy) LabelAnchor(MeasurementDraft measurement)
    {
        var points = measurement.Points;
        switch (measurement.Kind)
        {
            case MeasurementKind.Distance:
                return AlongSegment(points[0], points[^1], measurement);
            case MeasurementKind.Perimeter:
            {
                // Самая длинная сторона — на ней подпись заметнее всего.
                var best = 1;
                var bestLength = -1.0;
                for (var i = 1; i < points.Count; i++)
                {
                    var length = MeasurementMath.Distance(points[i - 1], points[i]);
                    if (length > bestLength)
                    {
                        bestLength = length;
                        best = i;
                    }
                }
                return AlongSegment(points[best - 1], points[best], measurement);
            }
            default:
            {
                var centroid = MeasurementMath.Centroid(points);
                return (centroid.XPt, centroid.YPt, 1, 0);
            }
        }
    }

    /// <summary>Подпись над серединой отрезка (со стороны, которая на экране «вверх»).</summary>
    private static (double X, double Y, double Ux, double Uy) AlongSegment(InkPoint a, InkPoint b, MeasurementDraft measurement)
    {
        var dx = b.XPt - a.XPt;
        var dy = b.YPt - a.YPt;
        var length = Math.Sqrt(dx * dx + dy * dy);
        if (length < 1e-6)
            return (a.XPt, a.YPt, 1, 0);
        // Нормаль, направленная вверх по экрану (y вниз, «вверх» — минус); у
        // вертикальной линии — вправо.
        var nx = -dy / length;
        var ny = dx / length;
        if (ny > 1e-9 || (Math.Abs(ny) <= 1e-9 && nx < 0))
        {
            nx = -nx;
            ny = -ny;
        }
        var offset = measurement.FontSizePt * 0.75 + MeasureLabelPadPt + MeasureStrokePt;
        var ux = dx / length;
        var uy = dy / length;
        if (ux < -1e-9 || (Math.Abs(ux) <= 1e-9 && uy > 0))
        {
            ux = -ux;
            uy = -uy;
        }
        return ((a.XPt + b.XPt) / 2 + nx * offset, (a.YPt + b.YPt) / 2 + ny * offset, ux, uy);
    }

    /// <summary>Описывающий прямоугольник всего, что нарисовано (в координатах PDF).</summary>
    private sealed class Extent
    {
        public double MinX = double.MaxValue, MinY = double.MaxValue;
        public double MaxX = double.MinValue, MaxY = double.MinValue;

        public bool IsEmpty => MaxX < MinX;

        public void Add(double x, double y)
        {
            MinX = Math.Min(MinX, x); MaxX = Math.Max(MaxX, x);
            MinY = Math.Min(MinY, y); MaxY = Math.Max(MaxY, y);
        }
    }

    /// <summary>Внешний вид штампа: поток формы в координатах PDF со своими ресурсами.</summary>
    private sealed class AppearanceBuilder(PdfDocument doc)
    {
        private readonly StringBuilder _ops = new();
        private readonly PdfObj _fonts = mupdf.mupdf.pdf_new_dict(doc, 1);
        private readonly PdfObj _states = mupdf.mupdf.pdf_new_dict(doc, 2);
        private readonly Dictionary<int, string> _fontNames = [];
        private readonly Dictionary<(int, int), string> _stateNames = [];

        private string Alpha(int fill, int stroke)
        {
            if (fill >= 255 && stroke >= 255)
                return "";
            if (!_stateNames.TryGetValue((fill, stroke), out var name))
            {
                name = "GS" + Int(_stateNames.Count + 1);
                mupdf.mupdf.pdf_dict_puts(_states, name, AlphaState(doc, fill, stroke));
                _stateNames[(fill, stroke)] = name;
            }
            return "/" + name + " gs ";
        }

        private string Font(MuPdfEmbeddedFont font)
        {
            var num = mupdf.mupdf.pdf_to_num(font.Dict);
            if (!_fontNames.TryGetValue(num, out var name))
            {
                name = "F" + Int(_fontNames.Count + 1);
                mupdf.mupdf.pdf_dict_puts(_fonts, name, font.Dict);
                _fontNames[num] = name;
            }
            return name;
        }

        private void Path(IReadOnlyList<(double X, double Y)> points, bool close, Extent extent)
        {
            for (var i = 0; i < points.Count; i++)
            {
                _ops.Append(Num(points[i].X)).Append(' ').Append(Num(points[i].Y)).Append(i == 0 ? " m " : " l ");
                extent.Add(points[i].X, points[i].Y);
            }
            if (close)
                _ops.Append("h ");
        }

        public void StrokedPath(IReadOnlyList<(double X, double Y)> points, bool close, uint argb, int alpha, double width, Extent extent)
        {
            _ops.Append("q ").Append(Alpha(255, alpha)).Append(Rgb(argb)).Append(" RG ")
                .Append(Num(width)).Append(" w 1 J 1 j ");
            Path(points, close, extent);
            _ops.Append("S Q\n");
        }

        public void FilledPath(IReadOnlyList<(double X, double Y)> points, uint argb, int alpha, Extent extent)
        {
            _ops.Append("q ").Append(Alpha(alpha, 255)).Append(Rgb(argb)).Append(" rg ");
            Path(points, true, extent);
            _ops.Append("f Q\n");
        }

        /// <summary>Маленький квадрат в вершине ломаной: видно, где именно щёлкнули.</summary>
        public void Square((double X, double Y) center, double half, uint argb, int alpha, Extent extent)
        {
            _ops.Append("q ").Append(Alpha(alpha, 255)).Append(Rgb(argb)).Append(" rg ")
                .Append(Num(center.X - half)).Append(' ').Append(Num(center.Y - half)).Append(' ')
                .Append(Num(half * 2)).Append(' ').Append(Num(half * 2)).Append(" re f Q\n");
            extent.Add(center.X - half, center.Y - half);
            extent.Add(center.X + half, center.Y + half);
        }

        /// <summary>
        /// Подпись на белой подложке, центрированная в начале рамки
        /// <paramref name="frame"/> (пространство глифов → PDF) и повёрнутая с ней.
        /// </summary>
        public void Label(MuPdfEmbeddedFont font, string text, double size, Affine frame, uint argb, int alpha, Extent extent)
        {
            var glyphs = font.Glyphs(text).Select(g => g.Glyph).ToList();
            if (font.InkBox(glyphs) is not { } ink)
                return; // одни пробелы — рисовать нечего
            var (bl, bb, br, bt) = (ink.X0 * size, ink.Y0 * size, ink.X1 * size, ink.Y1 * size);
            var halfW = (br - bl) / 2 + MeasureLabelPadPt;
            var halfH = (bt - bb) / 2 + MeasureLabelPadPt;
            _ops.Append("q ").Append(Matrix(frame)).Append(" cm ").Append(Alpha(0xE6, alpha))
                .Append("1 1 1 rg ").Append(Rgb(argb)).Append(" RG 0.6 w ")
                .Append(Num(-halfW)).Append(' ').Append(Num(-halfH)).Append(' ')
                .Append(Num(halfW * 2)).Append(' ').Append(Num(halfH * 2)).Append(" re B Q\n");
            var tm = Affine.Translate(-(bl + br) / 2, -(bb + bt) / 2).Then(frame);
            _ops.Append("q ").Append(Alpha(alpha, 255)).Append(Rgb(argb)).Append(" rg BT /").Append(Font(font))
                .Append(' ').Append(Num(size)).Append(" Tf ").Append(Matrix(tm)).Append(" Tm ")
                .Append(MuPdfEmbeddedFont.Hex(glyphs)).Append(" Tj ET Q\n");
            foreach (var (lx, ly) in new[] { (-halfW, -halfH), (halfW, -halfH), (halfW, halfH), (-halfW, halfH) })
            {
                var (x, y) = frame.Apply(lx, ly);
                extent.Add(x, y);
            }
        }

        /// <summary>Поток формы с рамкой <paramref name="bbox"/>.</summary>
        public PdfObj Build((double X0, double Y0, double X1, double Y1) bbox)
        {
            var resources = mupdf.mupdf.pdf_new_dict(doc, 2);
            if (_fontNames.Count > 0)
                mupdf.mupdf.pdf_dict_puts(resources, "Font", _fonts);
            if (_stateNames.Count > 0)
                mupdf.mupdf.pdf_dict_puts(resources, "ExtGState", _states);
            var dict = mupdf.mupdf.pdf_new_dict(doc, 5);
            mupdf.mupdf.pdf_dict_puts(dict, "Type", mupdf.mupdf.pdf_new_name("XObject"));
            mupdf.mupdf.pdf_dict_puts(dict, "Subtype", mupdf.mupdf.pdf_new_name("Form"));
            mupdf.mupdf.pdf_dict_puts(dict, "BBox", RectArray(doc, bbox));
            mupdf.mupdf.pdf_dict_puts(dict, "Resources", resources);
            return MuPdfContent.AddFlateStream(doc, dict, Encoding.Latin1.GetBytes(_ops.ToString()));
        }
    }
}
