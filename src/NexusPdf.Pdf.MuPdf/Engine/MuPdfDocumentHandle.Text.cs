using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Один знак текстового слоя страницы: рамка в пространстве страницы и свойства шрифта.</summary>
internal readonly record struct TextChar(
    char Value,
    double X0, double Y0, double X1, double Y1,
    bool Generated,
    int Line,
    float Size,
    int Font,
    uint Argb,
    double DirX, double DirY);

/// <summary>
/// Текстовый слой страницы: строка текста и РАВНОЕ ей по длине множество
/// знаков. Индексы строки — это те самые индексы, которыми программа
/// выделяет найденное и текст под курсором, поэтому вставленные движком
/// пробелы и переводы строк — тоже знаки (с пустой рамкой).
/// </summary>
internal sealed class PageTextModel
{
    public required string Text { get; init; }
    public required TextChar[] Chars { get; init; }
    public required IReadOnlyList<string> Fonts { get; init; }
    public required IReadOnlyList<bool> BoldFonts { get; init; }

    public static PageTextModel Empty { get; } = new() { Text = "", Chars = [], Fonts = [], BoldFonts = [] };
}

internal sealed partial class MuPdfDocumentHandle
{
    // Кэш последнего текстового слоя: выделение мышью спрашивает одну и ту же
    // страницу десятки раз подряд. Сбрасывается при любом изменении документа.
    private int _textCachePage = -1;
    private PageTextModel? _textCache;

    internal void InvalidateTextCache()
    {
        _textCachePage = -1;
        _textCache = null;
    }

    internal PageTextModel TextModel(int pageIndex)
    {
        if (_textCachePage == pageIndex && _textCache != null)
            return _textCache;
        using var page = LoadPage(pageIndex);
        var model = BuildTextModel(page, accurate: false);
        _textCachePage = pageIndex;
        _textCache = model;
        return model;
    }

    /// <summary>
    /// Текстовый слой из структурированного текста MuPDF. Строки разделяются
    /// «\r\n», как это делает PDFium (и как ждут поиск и копирование).
    /// </summary>
    /// <param name="accurate">Точные рамки глифов вместо строчных (нужны экспорту для замера кегля).</param>
    internal static PageTextModel BuildTextModel(MuPdfPage page, bool accurate)
    {
        // Флаг MuPDF FZ_STEXT_ACCURATE_BBOXES.
        const int accurateBoxes = 256;
        // Флаг MuPDF FZ_STEXT_PRESERVE_LIGATURES: лигатура «ﬁ» остаётся одним
        // знаком с одной рамкой, а не двумя знаками в одной рамке.
        const int preserveLigatures = 1;
        using var options = new FzStextOptions(preserveLigatures | (accurate ? accurateBoxes : 0));
        using var stext = new FzStextPage(page.Fz, options);

        var text = new StringBuilder();
        var chars = new List<TextChar>();
        var fonts = new List<string>();
        var bold = new List<bool>();
        var fontIndex = new Dictionary<(string, bool), int>();
        var line = 0;

        void Break()
        {
            if (chars.Count == 0 || chars[^1].Value == '\n')
                return;
            var last = chars[^1];
            foreach (var c in "\r\n")
            {
                text.Append(c);
                chars.Add(new TextChar(c, last.X1, last.Y0, last.X1, last.Y1, true, last.Line, last.Size, last.Font, last.Argb, last.DirX, last.DirY));
            }
        }

        for (var block = stext.m_internal.first_block; block != null; block = block.next)
        {
            if (block.type != 0) // FZ_STEXT_BLOCK_TEXT
                continue;
            using var wrapper = new FzStextBlock(block);
            for (var ln = wrapper.begin().__deref__().m_internal; ln != null; ln = ln.next)
            {
                Break();
                for (var ch = ln.first_char; ch != null; ch = ch.next)
                {
                    var q = ch.quad;
                    var x0 = Math.Min(Math.Min(q.ul.x, q.ll.x), Math.Min(q.ur.x, q.lr.x));
                    var x1 = Math.Max(Math.Max(q.ul.x, q.ll.x), Math.Max(q.ur.x, q.lr.x));
                    var y0 = Math.Min(Math.Min(q.ul.y, q.ll.y), Math.Min(q.ur.y, q.lr.y));
                    var y1 = Math.Max(Math.Max(q.ul.y, q.ll.y), Math.Max(q.ur.y, q.lr.y));
                    var font = 0;
                    if (ch.font != null)
                    {
                        // Шрифт принадлежит текстовому слою: только низкоуровневые
                        // вызовы по указателю. Обёртка FzFont над ним забрала бы
                        // ссылку себе и при сборке мусора освободила чужой шрифт.
                        var name = mupdf.mupdf.ll_fz_font_name(ch.font) ?? "";
                        var isBold = mupdf.mupdf.ll_fz_font_is_bold(ch.font) != 0;
                        var key = (name, isBold);
                        if (!fontIndex.TryGetValue(key, out font))
                        {
                            font = fonts.Count;
                            fontIndex[key] = font;
                            fonts.Add(name);
                            bold.Add(isBold);
                        }
                    }
                    var value = ch.c;
                    var units = value is >= 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF)
                        ? char.ConvertFromUtf32(value)
                        : "�";
                    foreach (var unit in units)
                    {
                        text.Append(unit);
                        chars.Add(new TextChar(unit, x0, y0, x1, y1, false, line, ch.size, font, ch.argb,
                            ln.dir.x, ln.dir.y));
                    }
                }
                line++;
            }
        }

        // Хвостовой перевод строки PDFium не отдаёт.
        while (chars.Count > 0 && chars[^1].Generated && chars[^1].Value is '\r' or '\n')
        {
            chars.RemoveAt(chars.Count - 1);
            text.Length--;
        }
        return new PageTextModel { Text = text.ToString(), Chars = [.. chars], Fonts = fonts, BoldFonts = bold };
    }

    public Task<string> GetPageTextAsync(int pageIndex, CancellationToken ct) =>
        Run(() => TextModel(pageIndex).Text, ct);

    public Task<IReadOnlyList<PdfTextRect>> GetTextRectsAsync(int pageIndex, int startCharIndex, int charCount, CancellationToken ct) =>
        Run<IReadOnlyList<PdfTextRect>>(() =>
        {
            var model = TextModel(pageIndex);
            if (model.Chars.Length == 0 || charCount == 0)
                return Array.Empty<PdfTextRect>();
            var start = Math.Clamp(startCharIndex, 0, model.Chars.Length);
            var end = charCount < 0 ? model.Chars.Length : Math.Min(model.Chars.Length, start + charCount);
            using var page = LoadPage(pageIndex);
            return MergeRects(model.Chars, start, end, page.PageToUser);
        }, ct);

    /// <summary>
    /// Рамки диапазона знаков: соседние знаки одной строки сливаются в одну
    /// рамку (подсветка найденного — сплошной полосой, а не по буквам).
    /// Рамки — в координатах страницы PDF (Top — большая ордината).
    /// </summary>
    internal static List<PdfTextRect> MergeRects(TextChar[] chars, int start, int end, Affine pageToUser)
    {
        var rects = new List<PdfTextRect>();
        var open = false;
        double x0 = 0, y0 = 0, x1 = 0, y1 = 0;
        var line = -1;
        for (var i = start; i < end; i++)
        {
            var c = chars[i];
            if (c.Generated && c.Value is '\r' or '\n')
                continue;
            if (open && c.Line != line)
            {
                rects.Add(ToUser(x0, y0, x1, y1));
                open = false;
            }
            if (c.Generated && !open)
                continue; // вставленный пробел в начале строки ничего не выделяет
            if (!open)
            {
                (x0, y0, x1, y1, line, open) = (c.X0, c.Y0, c.X1, c.Y1, c.Line, true);
                continue;
            }
            x0 = Math.Min(x0, c.X0);
            y0 = Math.Min(y0, c.Y0);
            x1 = Math.Max(x1, c.X1);
            y1 = Math.Max(y1, c.Y1);
        }
        if (open)
            rects.Add(ToUser(x0, y0, x1, y1));
        return rects;

        PdfTextRect ToUser(double ax, double ay, double bx, double by)
        {
            var (l, b, r, t) = pageToUser.ApplyRect(ax, ay, bx, by);
            return new PdfTextRect(l, t, r, b);
        }
    }

    public Task<int> GetCharIndexAtAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) =>
        Run(() =>
        {
            var model = TextModel(pageIndex);
            if (model.Chars.Length == 0)
                return -1;
            using var page = LoadPage(pageIndex);
            var (px, py) = page.DisplayedToPage(extraQuarterTurns).Apply(xPt, yPt);
            return CharIndexAt(model.Chars, px, py);
        }, ct);

    /// <summary>
    /// Знак под точкой; если точно не попали — ближайший в пределах ~половины
    /// строки (клик редко попадает точно в глиф), иначе -1.
    /// </summary>
    internal static int CharIndexAt(TextChar[] chars, double x, double y, double tolerance = 6.0)
    {
        var best = -1;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (c.Generated && c.Value is '\r' or '\n')
                continue;
            var dx = x < c.X0 ? c.X0 - x : x > c.X1 ? x - c.X1 : 0;
            var dy = y < c.Y0 ? c.Y0 - y : y > c.Y1 ? y - c.Y1 : 0;
            if (dx > tolerance || dy > tolerance)
                continue;
            var distance = dx * dx + dy * dy;
            if (distance < bestDistance || (distance == bestDistance && best >= 0 && chars[best].Generated && !c.Generated))
            {
                best = i;
                bestDistance = distance;
                if (distance == 0 && !c.Generated)
                    break;
            }
        }
        return best;
    }

    public Task<IReadOnlyList<PdfTextWord>> GetTextWordsAsync(int pageIndex, CancellationToken ct) =>
        Run<IReadOnlyList<PdfTextWord>>(() =>
        {
            using var page = LoadPage(pageIndex);
            var model = BuildTextModel(page, accurate: true);
            return TextWordBuilder.Build(model, page.PageToUser, ct);
        }, ct);

    public Task<IReadOnlyList<string>> GetDocumentFontNamesAsync(int maxPages, CancellationToken ct) =>
        Run<IReadOnlyList<string>>(() =>
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var pages = Math.Clamp(maxPages, 1, Info.PageCount);
            for (var p = 0; p < pages; p++)
            {
                ct.ThrowIfCancellationRequested();
                var model = TextModel(p);
                var used = new HashSet<int>();
                foreach (var c in model.Chars)
                {
                    if (c.Generated || !used.Add(c.Font) || c.Font >= model.Fonts.Count)
                        continue;
                    // Имя как в документе (базовое имя шрифта): по нему ищется
                    // похожая гарнитура для правки текста.
                    var name = model.Fonts[c.Font];
                    if (name.Length > 0 && seen.Add(name))
                        names.Add(name);
                    if (names.Count >= 512)
                        return names;
                }
            }
            return names;
        }, ct);
}
