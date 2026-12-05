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
        PrepareFormsForRender(page);
        var model = BuildTextModel(page, accurate: false, withFields: true);
        _textCachePage = pageIndex;
        _textCache = model;
        return model;
    }

    /// <summary>
    /// Текстовый слой из структурированного текста MuPDF. Строки разделяются
    /// «\r\n», как это делает PDFium (и как ждут поиск и копирование).
    /// </summary>
    /// <param name="accurate">
    /// Высота рамки знака — по его чернилам, а не по строке (нужна экспорту
    /// для замера кегля). Флаг MuPDF FZ_STEXT_ACCURATE_BBOXES для этого не
    /// годится: в 1.28 с ним из текстового слоя пропадает большая часть знаков
    /// (на бланке — 13 из 2647), и экспорт получал пустую страницу. Высота
    /// считается здесь по контуру глифа.
    /// </param>
    /// <param name="withFields">
    /// За текстом страницы — текст её полей формы, каким он виден: MuPDF
    /// читает только содержимое страницы, а вписанное в поле — часть
    /// документа для человека (поиск, копирование, сравнение, текст файла),
    /// как в Acrobat. Разбору страницы для Word и Excel — без полей: их
    /// значения он ставит сам, по данным формы.
    /// </param>
    internal static PageTextModel BuildTextModel(MuPdfPage page, bool accurate, bool withFields)
    {
        // Флаг MuPDF FZ_STEXT_PRESERVE_LIGATURES: лигатура «ﬁ» приходит одним
        // знаком, и ниже она разворачивается в буквы с долями её рамки. Без
        // флага MuPDF отдаёт две буквы с одной общей рамкой — выделение
        // половины лигатуры закрашивало бы её целиком.
        const int preserveLigatures = 1;
        using var options = new FzStextOptions(preserveLigatures);
        using var stext = new FzStextPage(page.Fz, options);
        var builder = new TextModelBuilder(accurate);
        AddBlocks(builder, stext);
        for (var widget = mupdf.mupdf.pdf_first_widget(page.Pdf);
             withFields && widget.m_internal != null;
             widget = mupdf.mupdf.pdf_next_widget(widget))
        {
            if (!HasReadableText(widget))
                continue;
            using var fieldText = new FzStextPage(widget, options);
            AddBlocks(builder, fieldText);
        }
        return builder.Build();
    }

    // Флаги аннотации: невидима, скрыта, не показывать на экране.
    private const int TextHiddenFlags = 1 | 1 << 1 | 1 << 5;

    /// <summary>
    /// Поле, текст которого читается вместе со страницей: видимое текстовое
    /// поле или список. Пароль — нет; у флажка и кнопки вместо текста значок.
    /// </summary>
    private static bool HasReadableText(PdfAnnot widget)
    {
        var obj = mupdf.mupdf.pdf_annot_obj(widget);
        return (mupdf.mupdf.pdf_annot_flags(widget) & TextHiddenFlags) == 0 &&
               MuPdfFormFields.Kind(obj) is PdfFormFieldKind.Text or PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox &&
               !MuPdfFormFields.IsPassword(obj) &&
               !MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_get_inheritable(obj, MuPdfInterop.Name("T")));
    }

    private static void AddBlocks(TextModelBuilder builder, FzStextPage stext)
    {
        for (var block = stext.m_internal.first_block; block != null; block = block.next)
        {
            if (block.type != 0) // FZ_STEXT_BLOCK_TEXT
                continue;
            using var wrapper = new FzStextBlock(block);
            for (var ln = wrapper.begin().__deref__().m_internal; ln != null; ln = ln.next)
            {
                builder.BeginLine();
                using var dir = ln.dir;
                var (dirX, dirY) = (dir.x, dir.y);
                var raw = MuPdfStextChars.First(ln);
                if (raw != IntPtr.Zero)
                {
                    for (; raw != IntPtr.Zero; raw = MuPdfStextChars.Next(raw))
                    {
                        MuPdfStextChars.Read(raw, out var ch);
                        builder.Add(ch, null, dirX, dirY);
                    }
                }
                else
                {
                    for (var c = ln.first_char; c != null; c = c.next)
                    {
                        MuPdfStextChars.Read(c, out var ch);
                        builder.Add(ch, c.font, dirX, dirY);
                    }
                }
                builder.EndLine();
            }
        }
    }

    /// <summary>Сборка текстового слоя из знаков MuPDF.</summary>
    private sealed class TextModelBuilder(bool accurate)
    {
        private readonly StringBuilder _text = new();
        private readonly List<TextChar> _chars = new();
        private readonly List<string> _fonts = new();
        private readonly List<bool> _bold = new();
        private readonly Dictionary<(string, bool), int> _fontIndex = new();
        // Шрифты слоя по указателю: имя и жирность спрашиваются у MuPDF один
        // раз на шрифт, а не на каждый знак.
        private readonly Dictionary<IntPtr, (int Index, fz_font Font)> _byPointer = new();
        // Чернила глифа (низ и верх при кегле 1) по шрифту и символу.
        private readonly Dictionary<(IntPtr Font, int Code), (double Y0, double Y1)?>? _ink = accurate ? new() : null;
        private int _line;

        public void BeginLine()
        {
            if (_chars.Count == 0 || _chars[^1].Value == '\n')
                return;
            var last = _chars[^1];
            foreach (var c in "\r\n")
            {
                _text.Append(c);
                _chars.Add(new TextChar(c, last.X1, last.Y0, last.X1, last.Y1, true, last.Line, last.Size, last.Font, last.Argb, last.DirX, last.DirY));
            }
        }

        public void EndLine() => _line++;

        /// <param name="swigFont">Шрифт из обёртки знака (запасной путь), иначе null.</param>
        public void Add(in StextChar ch, fz_font? swigFont, double dirX, double dirY)
        {
            var x0 = Math.Min(Math.Min(ch.UlX, ch.LlX), Math.Min(ch.UrX, ch.LrX));
            var x1 = Math.Max(Math.Max(ch.UlX, ch.LlX), Math.Max(ch.UrX, ch.LrX));
            var y0 = Math.Min(Math.Min(ch.UlY, ch.LlY), Math.Min(ch.UrY, ch.LrY));
            var y1 = Math.Max(Math.Max(ch.UlY, ch.LlY), Math.Max(ch.UrY, ch.LrY));
            var (font, fzFont) = ResolveFont(ch.Font, swigFont);
            var value = ch.C;
            if (_ink != null && fzFont != null && value > ' ')
                (y0, y1) = InkExtent(ch, fzFont, value, dirX, dirY, y0, y1);

            if (Ligature(value) is { } letters)
            {
                // Поиск «find» обязан находить «ﬁnd», а копирование — давать
                // обычные буквы; рамка делится поровну вдоль строки.
                for (var k = 0; k < letters.Length; k++)
                {
                    var (lx0, ly0, lx1, ly1) = Share(x0, y0, x1, y1, dirX, dirY, k, letters.Length);
                    Append(letters[k], lx0, ly0, lx1, ly1, ch, font, dirX, dirY);
                }
                return;
            }
            // Знак без соответствия в Юникоде MuPDF отдаёт как U+FFFD или
            // U+FFFF; второй — не символ вовсе, в поиске и копировании он
            // превращался в мусор. Оба — «неизвестный знак».
            if (value is < 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF) or 0xFFFF or 0xFFFE)
                value = 0xFFFD;
            if (value <= 0xFFFF)
            {
                Append((char)value, x0, y0, x1, y1, ch, font, dirX, dirY);
                return;
            }
            foreach (var unit in char.ConvertFromUtf32(value))
                Append(unit, x0, y0, x1, y1, ch, font, dirX, dirY);
        }

        private void Append(char unit, float x0, float y0, float x1, float y1, in StextChar ch, int font, double dirX, double dirY)
        {
            _text.Append(unit);
            _chars.Add(new TextChar(unit, x0, y0, x1, y1, false, _line, ch.Size, font, ch.Argb, dirX, dirY));
        }

        private (int Index, fz_font? Font) ResolveFont(IntPtr pointer, fz_font? swigFont)
        {
            if (pointer != IntPtr.Zero && _byPointer.TryGetValue(pointer, out var known))
                return known;
            // Шрифт принадлежит текстовому слою: только низкоуровневые вызовы
            // и обёртка, которая им не владеет. Обёртка FzFont забрала бы
            // ссылку себе и при сборке мусора освободила чужой шрифт.
            var font = swigFont ?? MuPdfStextChars.Font(pointer);
            if (font == null)
                return (0, null);
            var name = mupdf.mupdf.ll_fz_font_name(font) ?? "";
            var isBold = mupdf.mupdf.ll_fz_font_is_bold(font) != 0;
            if (!_fontIndex.TryGetValue((name, isBold), out var index))
            {
                index = _fonts.Count;
                _fontIndex[(name, isBold)] = index;
                _fonts.Add(name);
                _bold.Add(isBold);
            }
            if (pointer != IntPtr.Zero)
                _byPointer[pointer] = (index, font);
            return (index, font);
        }

        /// <summary>
        /// Вертикальные границы рамки знака по чернилам глифа. Строка
        /// текстового слоя знает только символ, поэтому глиф ищется по таблице
        /// символов шрифта; не нашёлся (подмножество без таблицы) — рамка
        /// остаётся строчной. Только для горизонтального текста: поворот
        /// замерам кегля не нужен.
        /// </summary>
        private (float Y0, float Y1) InkExtent(in StextChar ch, fz_font font, int value,
            double dirX, double dirY, float y0, float y1)
        {
            if (Math.Abs(dirY) > 0.01 || dirX <= 0 || ch.Size <= 0)
                return (y0, y1);
            var key = (ch.Font, value);
            if (!_ink!.TryGetValue(key, out var ink))
            {
                var gid = mupdf.mupdf.ll_fz_encode_character(font, value);
                ink = gid > 0 && MuPdfGlyphBounds.Of(font, gid) is { } box ? (box.Y0, box.Y1) : null;
                // Без указателя (запасной путь) кэшировать не по чему.
                if (ch.Font != IntPtr.Zero)
                    _ink[key] = ink;
            }
            if (ink is not { } extent)
                return (y0, y1);
            // Глиф: ось y вверх, кегль 1; страница: ось y вниз от точки привязки.
            var top = (float)(ch.OriginY - extent.Y1 * ch.Size);
            var bottom = (float)(ch.OriginY - extent.Y0 * ch.Size);
            return bottom > top ? (top, bottom) : (y0, y1);
        }

        public PageTextModel Build()
        {
            // Хвостовой перевод строки PDFium не отдаёт.
            while (_chars.Count > 0 && _chars[^1].Generated && _chars[^1].Value is '\r' or '\n')
            {
                _chars.RemoveAt(_chars.Count - 1);
                _text.Length--;
            }
            return new PageTextModel { Text = _text.ToString(), Chars = [.. _chars], Fonts = _fonts, BoldFonts = _bold };
        }
    }

    /// <summary>Буквы типографской лигатуры (U+FB00…U+FB06) или null.</summary>
    internal static string? Ligature(int value) => value switch
    {
        0xFB00 => "ff",
        0xFB01 => "fi",
        0xFB02 => "fl",
        0xFB03 => "ffi",
        0xFB04 => "ffl",
        0xFB05 or 0xFB06 => "st",
        _ => null,
    };

    /// <summary>
    /// Доля k из n рамки знака вдоль направления строки (по горизонтали или
    /// вертикали — смотря куда идёт строка, с учётом письма справа налево).
    /// </summary>
    internal static (float X0, float Y0, float X1, float Y1) Share(
        float x0, float y0, float x1, float y1, double dirX, double dirY, int k, int n)
    {
        if (Math.Abs(dirX) >= Math.Abs(dirY))
        {
            var step = (x1 - x0) / n;
            var i = dirX >= 0 ? k : n - 1 - k;
            return (x0 + step * i, y0, x0 + step * (i + 1), y1);
        }
        else
        {
            var step = (y1 - y0) / n;
            var i = dirY >= 0 ? k : n - 1 - k;
            return (x0, y0 + step * i, x1, y0 + step * (i + 1));
        }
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
            var model = BuildTextModel(page, accurate: true, withFields: false);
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
