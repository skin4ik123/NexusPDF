using System.Globalization;
using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Объекты содержимого страницы для правки: текст с буквами и шрифтом,
/// тонкие линии и границы таблиц, изображения, текстовые блоки программы.
/// Всё — по модели потока (<see cref="MuPdfContentModel"/>): адреса и
/// отпечатки объектов те же, по которым потом пишется правка.
/// </summary>
internal sealed partial class MuPdfDocumentHandle
{
    /// <summary>Тоньше — линия (подчёркивание, строка бланка), толще — уже полоса.</summary>
    private const double MaxThinLinePt = 1.5;
    private const double MinThinLineLengthPt = 2;
    private const int TextRenderInvisible = 3;
    private const int TextRenderClip = 7;

    /// <summary>Больше блоков на странице не бывает; лишние группы меток — подделка, остаются текстом.</summary>
    private const int MaxTextBlocksPerPage = 1000;

    // ----- Геометрия и отпечатки объектов (общие с записью) -----

    /// <summary>
    /// Матрица текста до страницы (горизонтальный масштаб × Tm × CTM), точка
    /// начала строки (с подъёмом Ts) и кегль, каким строка видна на странице.
    /// </summary>
    internal static (Affine Full, double X, double Y, double FontSize) TextGeometry(ContentObject obj)
    {
        var text = obj.Text!;
        var full = Affine.Scale(text.Th, 1).Then(text.TmStart).Then(obj.Ctm);
        var (x, y) = full.Apply(0, text.Ts);
        return (full, x, y, Math.Abs(text.Size) * EmScale(full));
    }

    /// <summary>
    /// Во сколько раз матрица строки увеличивает кегль: высота единицы текста
    /// поперёк базовой линии. Сжатие по ширине (Tz) и наклон матрицей кегль не
    /// меняют — меняют только ширину и начертание; у равномерного масштаба это
    /// он сам.
    /// </summary>
    internal static double EmScale(Affine full)
    {
        var along = Math.Sqrt(full.A * full.A + full.B * full.B);
        return along > 1e-12
            ? Math.Abs(full.A * full.D - full.B * full.C) / along
            : Math.Sqrt(full.C * full.C + full.D * full.D);
    }

    internal static string TextFingerprint(ContentObject obj)
    {
        var (_, x, y, size) = TextGeometry(obj);
        return PageTextFingerprint.Of(obj.Text!.Value, x, y, size);
    }

    internal static string? PathFingerprint(ContentObject obj) =>
        obj.Bounds is { } b ? PageTextFingerprint.OfPath(b.X0, b.Y0, b.X1, b.Y1) : null;

    /// <summary>
    /// Отпечаток объекта блока — по тем же значениям, что считал PDFium: у
    /// текста имя /BaseFont, кегль Tf, цвет заливки с прозрачностью, наклон
    /// матрицы текста и начало строки; у линии — её матрица (CTM).
    /// </summary>
    internal static TextBlockHash.Piece BlockFingerprint(ContentObject obj, string reference)
    {
        if (obj.Kind == ContentObjectKind.Text && obj.Text is { } text)
        {
            var (full, x, y, _) = TextGeometry(obj);
            return new TextBlockHash.Piece(reference, text.Font?.BaseFont ?? "", text.Size, obj.FillArgb,
                full.A, full.B, full.C, full.D, x, y);
        }
        var m = obj.Ctm;
        return new TextBlockHash.Piece(reference, "", 0, obj.FillArgb, m.A, m.B, m.C, m.D, m.E, m.F);
    }

    private static OverlayBox Displayed(Affine userToDisplayed, ContentBox box)
    {
        var (x0, y0, x1, y1) = userToDisplayed.ApplyRect(box.X0, box.Y0, box.X1, box.Y1);
        return new OverlayBox(x0, y0, x1 - x0, y1 - y0);
    }

    internal static PdfObj PageResources(MuPdfPage page) =>
        mupdf.mupdf.pdf_dict_get_inheritable(page.Object, mupdf.mupdf.pdf_new_name("Resources"));

    // ----- Описание страницы для правки текста -----

    public Task<PageTextLayout> GetPageTextLayoutAsync(int pageIndex, int extraQuarterTurns, CancellationToken ct) =>
        Run(() =>
        {
            using var page = LoadPage(pageIndex);
            using var model = MuPdfContentModel.Read(Pdf, page.Object, descendForms: true, ct);
            var toDisplayed = page.UserToDisplayed(extraQuarterTurns);
            var objects = new List<PageTextObject>();
            var lines = new List<PageLineObject>();
            var rulings = new List<PageRuling>();
            foreach (var obj in model.Objects)
            {
                if (obj.Kind == ContentObjectKind.Text)
                {
                    if (DescribeText(obj, toDisplayed) is { } text)
                        objects.Add(text);
                    continue;
                }
                if (obj.Kind != ContentObjectKind.Path || obj.Bounds is not { } bounds || !IsVisible(obj))
                    continue;
                var box = Displayed(toDisplayed, bounds);
                if (Math.Min(box.WidthPt, box.HeightPt) < MaxThinLinePt &&
                    Math.Max(box.WidthPt, box.HeightPt) >= MinThinLineLengthPt)
                {
                    lines.Add(new PageLineObject(obj.Path, box, obj.Filled ? obj.FillArgb : obj.StrokeArgb,
                        PageTextFingerprint.OfPath(bounds.X0, bounds.Y0, bounds.X1, bounds.Y1)));
                }
                AddRulings(obj, bounds, toDisplayed, rulings);
            }
            // Градиенты правке больше не мешают: поток правится по байтам, а
            // не перезаписывается генератором, и чужие объекты остаются как были.
            return new PageTextLayout(objects, lines, rulings, HasGradients: false);
        }, ct);

    /// <summary>Видимый путь: есть заливка или не слишком толстая обводка (как у экспорта).</summary>
    private static bool IsVisible(ContentObject obj) =>
        (obj.Filled && obj.FillArgb >> 24 > 0) ||
        (obj.Stroked && obj.StrokeArgb >> 24 > 0 && obj.RawLineWidth <= MaxRulingThicknessPt);

    private static PageTextObject? DescribeText(ContentObject obj, Affine toDisplayed)
    {
        var text = obj.Text!;
        if (text.Value.Length == 0 || obj.Bounds is not { } bounds)
            return null;
        var (full, ox, oy, fontSize) = TextGeometry(obj);
        var length = Math.Sqrt(full.A * full.A + full.B * full.B);
        if (!(length > 1e-9))
            return null;
        var (ux, uy) = (full.A / length, full.B / length);
        var (dx, dy) = toDisplayed.Apply(ox, oy);
        var (ex, ey) = toDisplayed.Apply(ox + ux, oy + uy);
        var angle = Math.Atan2(ey - dy, ex - dx) * 180 / Math.PI;
        var font = text.Font;
        return new PageTextObject(
            obj.Path, text.Value, Displayed(toDisplayed, bounds), dx, dy, angle, fontSize, font?.BaseFont ?? "",
            font?.Bold ?? false, font?.Italic ?? false, obj.FillArgb,
            text.RenderMode is TextRenderInvisible or TextRenderClip, font?.Type3 ?? false, !obj.TopLevel,
            text.Advances, PageTextFingerprint.Of(text.Value, ox, oy, fontSize),
            Clipped(obj, bounds), text.SpaceAfter.Count > 0 ? text.SpaceAfter : null);
    }

    /// <summary>
    /// Срезан ли объект обтравкой: его рамка выходит за рамку обтравки больше
    /// чем на 1 пт (текст, вылезающий из клетки Excel, обрезан — блок из него
    /// показал бы скрытое).
    /// </summary>
    private static bool Clipped(ContentObject obj, ContentBox bounds)
    {
        const double slack = 1;
        return obj.Clip is { } c &&
               (bounds.X0 < c.X0 - slack || bounds.Y0 < c.Y0 - slack || bounds.X1 > c.X1 + slack || bounds.Y1 > c.Y1 + slack);
    }

    /// <summary>Границы таблиц — по правилам экспорта, в отображаемых пунктах.</summary>
    private static void AddRulings(ContentObject obj, ContentBox bounds, Affine toDisplayed, List<PageRuling> rulings)
    {
        var (left, bottom, right, top) = (bounds.X0, bounds.Y0, bounds.X1, bounds.Y1);
        var (width, height) = (right - left, top - bottom);
        if (double.IsNaN(width) || double.IsNaN(height))
            return;
        if (height <= MaxRulingThicknessPt && width >= MinRulingLengthPt)
        {
            Add(left, (top + bottom) / 2, right, (top + bottom) / 2);
            return;
        }
        if (width <= MaxRulingThicknessPt && height >= MinRulingLengthPt)
        {
            Add((left + right) / 2, bottom, (left + right) / 2, top);
            return;
        }
        if (!IsStrokedRectangle(obj, bounds))
            return;
        if (width >= MinRulingLengthPt)
        {
            Add(left, top, right, top);
            Add(left, bottom, right, bottom);
        }
        if (height >= MinRulingLengthPt)
        {
            Add(left, bottom, left, top);
            Add(right, bottom, right, top);
        }

        void Add(double x1, double y1, double x2, double y2)
        {
            var (ax, ay) = toDisplayed.Apply(x1, y1);
            var (bx, by) = toDisplayed.Apply(x2, y2);
            rulings.Add(Math.Abs(by - ay) <= Math.Abs(bx - ax)
                ? new PageRuling(true, (ay + by) / 2, Math.Min(ax, bx), Math.Max(ax, bx))
                : new PageRuling(false, (ax + bx) / 2, Math.Min(ay, by), Math.Max(ay, by)));
        }
    }

    /// <summary>Обведённый прямоугольник: 4–6 прямых узлов, все — в углах рамки (рамка с половиной толщины линии).</summary>
    private static bool IsStrokedRectangle(ContentObject obj, ContentBox bounds)
    {
        if (!obj.Stroked || obj.Nodes is not { Count: >= 4 and <= 6 } nodes || obj.HasCurves)
            return false;
        var half = obj.LineWidth / 2;
        var (left, bottom, right, top) = (bounds.X0 + half, bounds.Y0 + half, bounds.X1 - half, bounds.Y1 - half);
        const double corner = 1.0;
        foreach (var (x, y, _) in nodes)
        {
            var atX = Math.Abs(x - left) <= corner + half || Math.Abs(x - right) <= corner + half;
            var atY = Math.Abs(y - bottom) <= corner + half || Math.Abs(y - top) <= corner + half;
            if (!atX || !atY)
                return false;
        }
        return true;
    }

    // ----- Объект под курсором -----

    public Task<PdfTextObject?> GetTextObjectAtAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) =>
        Run<PdfTextObject?>(() =>
        {
            using var page = LoadPage(pageIndex);
            using var model = MuPdfContentModel.Read(Pdf, page.Object, descendForms: true, ct);
            var (px, py) = page.DisplayedToUser(extraQuarterTurns).Apply(xPt, yPt);
            var toDisplayed = page.UserToDisplayed(extraQuarterTurns);
            // Список — в порядке рисования: под курсором побеждает нарисованный
            // последним, он и виден сверху. Невидимый текст (слой распознавания
            // поверх скана) уступает видимому под ним: человек щёлкает по буквам,
            // которые видит. Он возвращается, только когда видимого в точке нет.
            ContentObject? hidden = null;
            for (var i = model.Objects.Count - 1; i >= 0; i--)
            {
                var obj = model.Objects[i];
                if (obj.Kind != ContentObjectKind.Text || obj.Bounds is not { } bounds || !bounds.Contains(px, py) ||
                    obj.Text!.Value.Length == 0)
                    continue;
                if (obj.Text.RenderMode is TextRenderInvisible or TextRenderClip)
                {
                    hidden ??= obj;
                    continue;
                }
                return Found(obj, bounds);
            }
            return hidden is { Bounds: { } hiddenBounds } ? Found(hidden, hiddenBounds) : null;

            PdfTextObject Found(ContentObject obj, ContentBox bounds)
            {
                var box = Displayed(toDisplayed, bounds);
                var text = obj.Text!;
                var font = text.Font;
                // Текст — как его правят: с пробелами на месте промежутков, записанных сдвигом.
                var shown = PageTextObject.WithGapSpaces(text.Value, text.SpaceAfter);
                return new PdfTextObject(obj.Path, shown, TextGeometry(obj).FontSize, obj.FillArgb,
                    font?.BaseFont ?? "", font?.Embedded ?? false, box.XPt, box.YPt, box.WidthPt, box.HeightPt,
                    Bold: font?.Bold ?? false, Italic: font?.Italic ?? false,
                    Invisible: text.RenderMode is TextRenderInvisible or TextRenderClip);
            }
        }, ct);

    public Task<PdfImageObject?> GetImageObjectAtAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) =>
        Run<PdfImageObject?>(() =>
        {
            using var page = LoadPage(pageIndex);
            using var model = MuPdfContentModel.Read(Pdf, page.Object, descendForms: false, ct);
            var (px, py) = page.DisplayedToUser(extraQuarterTurns).Apply(xPt, yPt);
            var toDisplayed = page.UserToDisplayed(extraQuarterTurns);
            for (var i = model.Objects.Count - 1; i >= 0; i--)
            {
                var obj = model.Objects[i];
                if (obj.Kind != ContentObjectKind.Image || obj.Bounds is not { } bounds || !bounds.Contains(px, py))
                    continue;
                if (DecodeImageObject(page, model, obj) is not { } decoded)
                    continue;
                var box = Displayed(toDisplayed, bounds);
                return new PdfImageObject(obj.Path[0], decoded.Bgra, decoded.Width, decoded.Height,
                    box.XPt, box.YPt, box.WidthPt, box.HeightPt);
            }
            return null;
        }, ct);

    /// <summary>Пиксели изображения объекта (с его маской прозрачности), без матрицы размещения.</summary>
    private (byte[] Bgra, int Width, int Height)? DecodeImageObject(MuPdfPage page, MuPdfContentModel model, ContentObject obj) =>
        DecodeImageObject(Pdf, PageResources(page), model, obj, Decode);

    /// <summary>
    /// Изображение объекта страницы (XObject или встроенное BI…EI) через
    /// <paramref name="decode"/>; испорченное — null.
    /// </summary>
    internal static (byte[] Bgra, int Width, int Height)? DecodeImageObject(PdfDocument doc, PdfObj resources,
        MuPdfContentModel model, ContentObject obj, Func<fz_image, (byte[] Bgra, int Width, int Height)?> decode)
    {
        try
        {
            if (obj.XObject is { } xobject)
            {
                using var image = mupdf.mupdf.pdf_load_image(doc, xobject);
                return decode(image.m_internal);
            }
            // Встроенное изображение: кусок потока отдельно, через устройство-сборщик.
            var content = Encoding.Latin1.GetBytes("q ")
                .Concat(model.Data[obj.Start..obj.End]).Concat(Encoding.Latin1.GetBytes(" Q")).ToArray();
            using var scan = MuPdfPageScanner.Capture(
                (device, cookie) => MuPdfContent.Run(doc, resources, content, device, Affine.Identity.ToFz(), "View", cookie),
                paths: false, images: true);
            return scan.Images.Count > 0 ? decode(scan.Images[0].Image) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null; // испорченное изображение не декодируется
        }
    }

    public Task<bool> CanFontRenderTextAsync(int pageIndex, IReadOnlyList<int> objectPath, string text, CancellationToken ct) =>
        Run(() =>
        {
            // Пустая и пробельная строка рисуется чем угодно.
            if (text.All(char.IsWhiteSpace))
                return true;
            using var page = LoadPage(pageIndex);
            using var model = MuPdfContentModel.Read(Pdf, page.Object, descendForms: objectPath.Count > 1, ct);
            var obj = model.Objects.FirstOrDefault(o => o.Path.AsSpan().SequenceEqual(objectPath.ToArray()));
            if (obj?.Kind != ContentObjectKind.Text || obj.Text!.Font == null)
                return false;
            // Буквы, которых нет в кодировке шрифта или у которых в урезанном
            // шрифте нет глифа, этим шрифтом не нарисовать. Спрашивается то же,
            // что решает запись: нетронутая часть строки остаётся как есть, а
            // кодируются только новые буквы.
            return MuPdfTextReshow.Build(obj, text) != null;
        }, ct);

    // ----- Текстовые блоки программы -----

    public Task<IReadOnlyList<StoredTextBlock>> GetTextBlocksAsync(int pageIndex, int extraQuarterTurns, CancellationToken ct) =>
        Run<IReadOnlyList<StoredTextBlock>>(() =>
        {
            using var page = LoadPage(pageIndex);
            using var model = MuPdfContentModel.Read(Pdf, page.Object, descendForms: false, ct);
            var reader = new MuPdfTextBlockMarks(model.Data);
            var groups = new Dictionary<string, List<(ContentObject Obj, MuPdfTextBlockMark Mark)>>(StringComparer.Ordinal);
            foreach (var obj in model.Objects)
            {
                if (reader.Exhausted)
                    break;
                if (reader.Read(obj) is not { } mark)
                    continue;
                if (!groups.TryGetValue(mark.Id, out var members))
                {
                    if (groups.Count >= MaxTextBlocksPerPage)
                        continue;
                    groups[mark.Id] = members = [];
                }
                members.Add((obj, mark));
            }

            var toDisplayed = page.UserToDisplayed(extraQuarterTurns);
            var blocks = new List<StoredTextBlock>();
            foreach (var (id, members) in groups)
            {
                ct.ThrowIfCancellationRequested();
                // Метка с чужим Id — не наша запись: обычный текст.
                if (Guid.TryParseExact(id, "N", out var guid))
                    blocks.Add(ReadStoredBlock(reader, toDisplayed, guid, members));
            }
            // Метки страницы дочитаны не до конца: ни один блок нельзя считать
            // целым — у него могли остаться непрочитанные части.
            return reader.Exhausted || model.Truncated
                ? blocks.Select(b => b with { Block = null, Intact = false }).ToList()
                : blocks;
        }, ct);

    /// <summary>Блок из объектов одной группы. Целый — только если сошлось всё: версия, ссылки, описание и отпечаток.</summary>
    private static StoredTextBlock ReadStoredBlock(MuPdfTextBlockMarks reader, Affine toDisplayed, Guid id,
        List<(ContentObject Obj, MuPdfTextBlockMark Mark)> members)
    {
        var intact = true;
        string? data = null, hash = null;
        var pieces = new List<TextPiece>();
        var fingerprints = new List<TextBlockHash.Piece>();
        ContentBox? bounds = null;

        foreach (var (obj, mark) in members)
        {
            if (obj.Bounds is { } b)
                bounds = bounds is { } u ? u.Union(b) : b;
            if (mark.Version != "1")
                intact = false;
            // Описание читается с первого объекта, где оно есть, и только с него.
            if (data == null)
                (data, hash) = reader.ReadPayload(obj);

            if (mark.Ref is { } reference && reference.StartsWith("d:", StringComparison.Ordinal) &&
                obj.Kind == ContentObjectKind.Path)
            {
                fingerprints.Add(BlockFingerprint(obj, reference));
            }
            else if (obj.Kind == ContentObjectKind.Text && TryParsePieceRef(mark.Ref, out var paragraph, out var start))
            {
                pieces.Add(new TextPiece(paragraph, start, obj.Text!.Value));
                fingerprints.Add(BlockFingerprint(obj, mark.Ref!));
            }
            else
            {
                intact = false;
            }
        }

        TextBlockOverlay? block = null;
        if (intact && data != null && hash != null &&
            string.Equals(TextBlockHash.Compute(fingerprints), hash, StringComparison.Ordinal))
            block = TextBlockCodec.Decode(data, pieces, id);
        var box = bounds is { } r ? Displayed(toDisplayed, r) : default;
        return new StoredTextBlock(id, block, box, block != null);
    }

    /// <summary>"абзац:начало" — неотрицательные числа без знаков и пробелов.</summary>
    private static bool TryParsePieceRef(string? reference, out int paragraph, out int start)
    {
        paragraph = start = 0;
        var colon = reference?.IndexOf(':') ?? -1;
        return colon > 0 &&
               int.TryParse(reference.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out paragraph) &&
               int.TryParse(reference.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out start);
    }

    public Task<bool> HasTextBesidesBlocksAsync(int pageIndex, CancellationToken ct) =>
        Run(() =>
        {
            using var page = LoadPage(pageIndex);
            using var model = MuPdfContentModel.Read(Pdf, page.Object, descendForms: true, ct);
            var reader = new MuPdfTextBlockMarks(model.Data);
            foreach (var obj in model.Objects)
            {
                if (obj.Kind != ContentObjectKind.Text || obj.Text!.Value.All(char.IsWhiteSpace))
                    continue;
                if (!obj.TopLevel || reader.Read(obj) == null)
                    return true;
            }
            return false;
        }, ct);

    /// <summary>
    /// Содержимое страницы без объектов текстовых блоков (их рисует редактор
    /// поверх). Остальные объекты остаются на своих местах: у снятого текста
    /// на месте букв — пустой сдвиг той же длины.
    /// </summary>
    private void RunContentsWithoutTextBlocks(MuPdfPage page, FzDevice device, FzMatrix ctm, string usage)
    {
        using var model = MuPdfContentModel.Read(Pdf, page.Object, descendForms: false, CancellationToken.None);
        var reader = new MuPdfTextBlockMarks(model.Data);
        var editor = new MuPdfContentEditor(model);
        foreach (var obj in model.Objects)
        {
            if (reader.Exhausted)
                break;
            if (reader.Read(obj) != null)
                editor.Remove(obj);
        }
        if (!editor.Changed)
        {
            mupdf.mupdf.pdf_run_page_contents_with_usage(page.Pdf, device, ctm, usage, new FzCookie());
            return;
        }
        using var cookie = new FzCookie();
        MuPdfContent.Run(Pdf, PageResources(page), editor.Build(), device,
            page.UserToPage.Then(Affine.From(ctm)).ToFz(), usage, cookie);
    }
}
