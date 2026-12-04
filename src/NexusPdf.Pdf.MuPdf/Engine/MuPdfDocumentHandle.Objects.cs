using System.Runtime.InteropServices;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Что нарисовано на странице: изображения, линии таблиц, отрезки для
/// привязки измерений, значения полей — для экспорта, сжатия и измерений.
/// Координаты — пространство пользователя PDF (как у текста), отрезки
/// привязки — отображаемые пункты.
/// </summary>
internal sealed partial class MuPdfDocumentHandle
{
    /// <summary>Толще этого «линия» — уже заливка, а не граница ячейки.</summary>
    private const double MaxRulingThicknessPt = 3.0;
    /// <summary>Короче этого — штрих или засечка, а не граница.</summary>
    private const double MinRulingLengthPt = 8.0;
    /// <summary>Короче этого отрезок — шум сглаживания, а не линия чертежа.</summary>
    private const double MinSegmentPt = 0.05;
    /// <summary>Залитый без обводки путь с рамкой меньше этого — контур буквы.</summary>
    private const double GlyphOutlineMaxDiagonalPt = 12;
    /// <summary>На сколько отрезков раскладывается кривая Безье.</summary>
    private const int BezierSteps = 8;

    private static PdfTextRect UserRect(MuPdfPage page, (double X0, double Y0, double X1, double Y1) pageRect)
    {
        var (l, b, r, t) = page.PageToUser.ApplyRect(pageRect.X0, pageRect.Y0, pageRect.X1, pageRect.Y1);
        return new PdfTextRect(l, t, r, b);
    }

    // ----- Сводка для сжатия -----

    /// <summary>
    /// Разбор без декодирования картинок: размеры — из самих изображений,
    /// реальное разрешение — из матрицы размещения.
    /// </summary>
    public Task<PdfImageSummary> GetImageSummaryAsync(int maxPages, CancellationToken ct) =>
        Run(() =>
        {
            var sampled = Math.Clamp(maxPages, 1, Math.Max(1, Info.PageCount));
            int images = 0, textLength = 0, dpiSamples = 0, scanPages = 0;
            double dpiSum = 0;
            for (var p = 0; p < Math.Min(sampled, Info.PageCount); p++)
            {
                ct.ThrowIfCancellationRequested();
                using var page = LoadPage(p);
                using var scan = MuPdfPageScanner.Scan(page, paths: false, images: true, ct: ct);
                textLength += scan.TextChars;
                var pageArea = Math.Max(1.0, page.Width * page.Height);
                var covered = false;
                foreach (var image in scan.Images)
                {
                    images++;
                    if (image.WidthPt * image.HeightPt >= 0.8 * pageArea)
                        covered = true;
                    if (dpiSamples >= 20 || image.WidthPt < 1 || image.PixelWidth < 1)
                        continue;
                    dpiSum += image.PixelWidth / (image.WidthPt / 72.0);
                    dpiSamples++;
                }
                if (covered)
                    scanPages++;
            }
            return new PdfImageSummary(sampled, images, textLength, dpiSamples > 0 ? dpiSum / dpiSamples : 0, scanPages);
        }, ct);

    // ----- Изображения -----

    /// <summary>
    /// Только рамки картинок, без пикселей: по ним отличают скан от пустой
    /// страницы, а декодировать ради этого растр — впустую тратить память.
    /// </summary>
    public Task<IReadOnlyList<PdfTextRect>> GetPageImageBoundsAsync(int pageIndex, CancellationToken ct) =>
        Run<IReadOnlyList<PdfTextRect>>(() =>
        {
            using var page = LoadPage(pageIndex);
            using var scan = MuPdfPageScanner.Scan(page, paths: false, images: true, ct: ct);
            return scan.Images.Select(i => UserRect(page, i.Bounds)).ToList();
        }, ct);

    /// <summary>
    /// Картинки страницы с их местом. Крошечные (линейки, маркеры, распорки)
    /// отбрасываются. Картинка с мягкой маской отдаётся такой, какой её видно:
    /// с прозрачностью, — картинка, целиком скрытая маской, на странице не
    /// видна и не отдаётся (иначе в экспорт уехала бы чёрная плашка).
    /// </summary>
    /// <param name="maxPixels">Предел суммарной площади: десяток сканов в 300 dpi иначе кладёт процесс.</param>
    public Task<IReadOnlyList<PdfPageImage>> GetPageImagesAsync(int pageIndex, long maxPixels, CancellationToken ct) =>
        Run<IReadOnlyList<PdfPageImage>>(() =>
        {
            const double minSidePt = 6.0;
            const int minPixelSide = 8;
            using var page = LoadPage(pageIndex);
            using var scan = MuPdfPageScanner.Scan(page, paths: false, images: true, ct: ct);
            var result = new List<PdfPageImage>();
            long pixels = 0;
            foreach (var image in scan.Images)
            {
                ct.ThrowIfCancellationRequested();
                if (image.IsStencil || image.WidthPt < minSidePt || image.HeightPt < minSidePt)
                    continue;
                if (image.PixelWidth < minPixelSide || image.PixelHeight < minPixelSide)
                    continue;
                // Мягкая маска декодируется тоже — её точки входят в тот же предел:
                // крошечная картинка с огромной маской иначе обходила бы его.
                var cost = (long)image.PixelWidth * image.PixelHeight + MaskPixels(image.Image);
                if (pixels + cost > maxPixels)
                    break;
                var decoded = Decode(image.Image);
                pixels += cost;
                if (decoded == null)
                    continue;
                var (bgra, width, height) = decoded.Value;
                result.Add(new PdfPageImage(bgra, width, height, UserRect(page, image.Bounds)));
            }
            return result;
        }, ct);

    /// <summary>
    /// Пиксели изображения в исходном разрешении (BGRA). Мягкая маска — в
    /// альфу; изображение, целиком скрытое маской, — null, если оно само
    /// однотонное (это и есть «маска в обёртке картинки»).
    /// </summary>
    /// <summary>Больше этого изображение не декодируется вовсе (64 Мп — 256 МБ в BGRA).</summary>
    private const long MaxDecodePixels = 64L * 1024 * 1024;

    private static long MaskPixels(fz_image image) => image.mask is { } mask ? (long)mask.w * mask.h : 0;

    internal static (byte[] Bgra, int Width, int Height)? Decode(fz_image image)
    {
        var colour = DecodeToBgra(image);
        if (colour == null)
            return null;
        var (bgra, width, height) = colour.Value;
        if (image.mask is { } mask && DecodeToBgra(mask) is { } alpha)
        {
            var transparent = 0;
            for (var y = 0; y < height; y++)
            {
                // Маска бывает другого размера — берётся ближайшая её точка.
                var my = (int)((long)y * alpha.Height / height);
                for (var x = 0; x < width; x++)
                {
                    var mx = (int)((long)x * alpha.Width / width);
                    // Маска — оттенок серого: канал B равен яркости.
                    var a = alpha.Bgra[(my * alpha.Width + mx) * 4];
                    bgra[(y * width + x) * 4 + 3] = a;
                    if (a == 0) transparent++;
                }
            }
            if (transparent == width * height)
            {
                if (IsUniform(bgra)) return null;
                for (var i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
            }
        }
        return (bgra, width, height);
    }

    /// <summary>
    /// Пиксели изображения, только если оно непрозрачно целиком: без маски
    /// трафарета и цветового ключа, а мягкая маска, если есть, — сплошь
    /// непрозрачная. Перезапись такой картинки без маски ничего не теряет.
    /// </summary>
    internal static (byte[] Bgra, int Width, int Height)? DecodeOpaque(fz_image image)
    {
        if (image.imagemask != 0 || image.use_colorkey != 0)
            return null;
        if (image.mask is { } mask)
        {
            if (DecodeToBgra(mask) is not { } alpha)
                return null;
            for (var i = 0; i < alpha.Bgra.Length; i += 4)
            {
                if (alpha.Bgra[i] != 255)
                    return null;
            }
        }
        return DecodeToBgra(image);
    }

    /// <summary>Изображение → BGRA в исходном разрешении.</summary>
    private static (byte[] Bgra, int Width, int Height)? DecodeToBgra(fz_image image)
    {
        if (image.w < 1 || image.h < 1 || (long)image.w * image.h > MaxDecodePixels)
            return null;
        // Матрица «единичный квадрат → полный размер»: MuPDF декодирует без прореживания.
        var ctm = new fz_matrix { a = image.w, b = 0, c = 0, d = image.h, e = 0, f = 0 };
        try
        {
            using var pixmap = new FzPixmap(mupdf.mupdf.ll_fz_get_pixmap_from_image(image, null, ctm, null, null));
            using var converted = mupdf.mupdf.fz_convert_pixmap(pixmap, mupdf.mupdf.fz_device_bgr(), new FzColorspace(),
                new FzDefaultColorspaces(), new FzColorParams(), 0);
            return (ToBgra(converted), converted.w(), converted.h());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Изображение не декодируется: " + ex.Message);
            return null;
        }
    }

    /// <summary>Растр BGR (3 канала, без альфы) → BGRA.</summary>
    private static byte[] ToBgra(FzPixmap pixmap)
    {
        var width = pixmap.w();
        var height = pixmap.h();
        var n = pixmap.n();
        var stride = pixmap.fz_pixmap_stride();
        var row = new byte[stride];
        var result = new byte[width * height * 4];
        var samples = (IntPtr)pixmap.fz_pixmap_samples_int();
        for (var y = 0; y < height; y++)
        {
            Marshal.Copy(samples + y * stride, row, 0, stride);
            for (var x = 0; x < width; x++)
            {
                var s = x * n;
                var d = (y * width + x) * 4;
                result[d] = row[s];
                result[d + 1] = n > 1 ? row[s + 1] : row[s];
                result[d + 2] = n > 2 ? row[s + 2] : row[s];
                result[d + 3] = 255;
            }
        }
        return result;
    }

    private static bool IsUniform(byte[] bgra)
    {
        for (var i = 4; i + 3 < bgra.Length; i += 4)
        {
            if (bgra[i] != bgra[0] || bgra[i + 1] != bgra[1] || bgra[i + 2] != bgra[2])
                return false;
        }
        return true;
    }

    // ----- Линии таблиц -----

    public Task<IReadOnlyList<PdfRulingLine>> GetRulingLinesAsync(int pageIndex, CancellationToken ct) =>
        Run<IReadOnlyList<PdfRulingLine>>(() =>
        {
            using var page = LoadPage(pageIndex);
            using var scan = MuPdfPageScanner.Scan(page, paths: true, images: false, ct: ct);
            var lines = new List<PdfRulingLine>();
            foreach (var path in scan.Paths)
            {
                if (!(path.Filled && path.FillAlpha > 0) && !(path.Stroked && path.StrokeAlpha > 0))
                    continue;
                // Рамка с толщиной линии — как у объекта пути PDF: жирная
                // обводка — не граница ячейки.
                var half = path.Stroked ? path.StrokeWidth / 2 : 0;
                var (x0, y0, x1, y1) = path.Bounds;
                var (l, b, r, t) = page.PageToUser.ApplyRect(x0 - half, y0 - half, x1 + half, y1 + half);
                var width = r - l;
                var height = t - b;
                if (!double.IsFinite(width) || !double.IsFinite(height))
                    continue;
                if (height <= MaxRulingThicknessPt && width >= MinRulingLengthPt)
                    lines.Add(new PdfRulingLine(true, (t + b) / 2.0, l, r, Math.Max(height, 0.1)));
                else if (width <= MaxRulingThicknessPt && height >= MinRulingLengthPt)
                    lines.Add(new PdfRulingLine(false, (l + r) / 2.0, b, t, Math.Max(width, 0.1)));
                else
                    AddRectangleOutline(page, path, lines);
            }
            return lines;
        }, ct);

    /// <summary>
    /// Обведённый прямоугольник — четыре границы, а не один толстый мазок:
    /// генераторы часто рисуют ячейки прямоугольниками. Только обведённые:
    /// края заливки (полоса заголовка, подложка колонки) — фон, а не границы.
    /// </summary>
    private static void AddRectangleOutline(MuPdfPage page, ScannedPath path, List<PdfRulingLine> lines)
    {
        if (!path.Stroked || path.HasCurves)
            return;
        var (l, b, r, t) = page.PageToUser.ApplyRect(path.Bounds.X0, path.Bounds.Y0, path.Bounds.X1, path.Bounds.Y1);
        var width = r - l;
        var height = t - b;
        if (width < MinRulingLengthPt && height < MinRulingLengthPt)
            return;
        var nodes = path.Subpaths.Sum(s => s.Points.Count + (s.Closed ? 1 : 0));
        if (nodes is < 4 or > 6)
            return;
        // Все узлы — в углах: у наклонной линии рамка такая же, но границей она не является.
        const double corner = 1.0;
        foreach (var (points, _) in path.Subpaths)
        {
            foreach (var point in points)
            {
                var (x, y) = page.PageToUser.Apply(point.X, point.Y);
                var atX = Math.Abs(x - l) <= corner || Math.Abs(x - r) <= corner;
                var atY = Math.Abs(y - b) <= corner || Math.Abs(y - t) <= corner;
                if (!atX || !atY)
                    return;
            }
        }
        var thickness = path.StrokeWidth > 0 ? path.StrokeWidth : 0.5;
        if (width >= MinRulingLengthPt)
        {
            lines.Add(new PdfRulingLine(true, t, l, r, thickness));
            lines.Add(new PdfRulingLine(true, b, l, r, thickness));
        }
        if (height >= MinRulingLengthPt)
        {
            lines.Add(new PdfRulingLine(false, l, b, t, thickness));
            lines.Add(new PdfRulingLine(false, r, b, t, thickness));
        }
    }

    // ----- Отрезки для привязки измерений -----

    public Task<IReadOnlyList<PdfSegment>> GetPageSegmentsAsync(int pageIndex, int extraQuarterTurns, CancellationToken ct) =>
        Run<IReadOnlyList<PdfSegment>>(() =>
        {
            using var page = LoadPage(pageIndex);
            using var scan = MuPdfPageScanner.Scan(page, paths: true, images: false, ct: ct);
            var toDisplayed = page.PageToDisplayed(extraQuarterTurns);
            var result = new List<PdfSegment>(4096);
            foreach (var path in scan.Paths)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsSnappable(page, path))
                    continue;
                foreach (var (points, closed) in path.Subpaths)
                    AddSegments(points, closed, toDisplayed, result);
            }
            return result;
        }, ct);

    /// <summary>
    /// Путь годится для привязки, если он виден и не похож на контур буквы
    /// (чертёж из САПР пишет текст кривыми, и привязка к нему только мешает).
    /// </summary>
    private static bool IsSnappable(MuPdfPage page, ScannedPath path)
    {
        if (path.Stroked)
            return path.StrokeAlpha > 0 || (path.Filled && path.FillAlpha > 0);
        if (!path.Filled || path.FillAlpha <= 0)
            return false;
        var (l, b, r, t) = page.PageToUser.ApplyRect(path.Bounds.X0, path.Bounds.Y0, path.Bounds.X1, path.Bounds.Y1);
        return Math.Sqrt((r - l) * (r - l) + (t - b) * (t - b)) >= GlyphOutlineMaxDiagonalPt;
    }

    private static void AddSegments(List<PathPoint> points, bool closed, Affine toDisplayed, List<PdfSegment> result)
    {
        if (points.Count == 0) return;
        var start = points[0];
        var (cx, cy) = (start.X, start.Y);
        for (var i = 1; i < points.Count; i++)
        {
            var p = points[i];
            if (p.Kind == PathPointKind.Curve && i + 2 < points.Count)
            {
                var c1 = p;
                var c2 = points[i + 1];
                var end = points[i + 2];
                var (px, py) = (cx, cy);
                for (var s = 1; s <= BezierSteps; s++)
                {
                    var t = (double)s / BezierSteps;
                    var u = 1 - t;
                    var x = u * u * u * cx + 3 * u * u * t * c1.X + 3 * u * t * t * c2.X + t * t * t * end.X;
                    var y = u * u * u * cy + 3 * u * u * t * c1.Y + 3 * u * t * t * c2.Y + t * t * t * end.Y;
                    AddSegment(result, toDisplayed, px, py, x, y);
                    (px, py) = (x, y);
                }
                (cx, cy) = (end.X, end.Y);
                i += 2;
                continue;
            }
            AddSegment(result, toDisplayed, cx, cy, p.X, p.Y);
            (cx, cy) = (p.X, p.Y);
        }
        if (closed)
            AddSegment(result, toDisplayed, cx, cy, start.X, start.Y);
    }

    private static void AddSegment(List<PdfSegment> result, Affine toDisplayed, double x1, double y1, double x2, double y2)
    {
        if (!double.IsFinite(x1) || !double.IsFinite(y1) || !double.IsFinite(x2) || !double.IsFinite(y2)) return;
        var (dx1, dy1) = toDisplayed.Apply(x1, y1);
        var (dx2, dy2) = toDisplayed.Apply(x2, y2);
        var segment = new PdfSegment(dx1, dy1, dx2, dy2);
        if (segment.Length < MinSegmentPt) return;
        result.Add(segment);
    }

    // ----- Значения полей для экспорта -----

    /// <summary>
    /// Заполненные поля формы с их рамками: значение поля не входит в текст
    /// страницы, и без них заполненная анкета выгрузилась бы пустым бланком.
    /// </summary>
    public Task<IReadOnlyList<PdfFormFieldValue>> GetFormFieldValuesAsync(int pageIndex, CancellationToken ct) =>
        Run<IReadOnlyList<PdfFormFieldValue>>(() =>
        {
            CheckedPage(pageIndex);
            var result = new List<PdfFormFieldValue>();
            foreach (var widget in MuPdfFormFields.PageWidgets(Pdf, pageIndex))
            {
                ct.ThrowIfCancellationRequested();
                var kind = widget.Kind;
                // Пароль на странице виден звёздочками — и в выгрузку не идёт.
                if (kind == PdfFormFieldKind.Text && (widget.FieldFlags & MuPdfFormFields.FieldPassword) != 0)
                    continue;
                // У флажков и переключателей значение — состояние этого виджета.
                var value = kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton
                    ? MuPdfInterop.NameOf(widget.Obj, "AS")
                    : MuPdfFormFields.Value(widget.Obj);
                if (value.Length == 0 || value == "Off")
                    continue;
                if (MuPdfInterop.RectOf(widget.Obj, "Rect") is not { } rect)
                    continue;
                result.Add(new PdfFormFieldValue(widget.Name, value,
                    new PdfTextRect(rect.X0, rect.Y1, rect.X1, rect.Y0)));
            }
            return result;
        }, ct);
}
