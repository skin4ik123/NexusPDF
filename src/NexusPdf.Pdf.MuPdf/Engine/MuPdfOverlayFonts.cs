using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Шрифт, встроенный в документ: словарь Type0 (Identity-H, CID = номер
/// глифа) и сам шрифт MuPDF — по нему текст переводится в глифы и меряется.
/// </summary>
internal sealed class MuPdfEmbeddedFont(FzFont font, PdfObj dict)
{
    public FzFont Font { get; } = font;

    /// <summary>Словарь шрифта в документе (косвенный объект).</summary>
    public PdfObj Dict { get; } = dict;

    /// <summary>/BaseFont словаря — так шрифт называет читатель файла.</summary>
    public string BaseFont { get; } = MuPdfInterop.NameOf(dict, "BaseFont");

    /// <summary>Глиф буквы; 0 — в шрифте её нет.</summary>
    public int Glyph(int codePoint) => mupdf.mupdf.fz_encode_character(Font, codePoint);

    /// <summary>Ширина глифа в долях кегля (как в /W шрифта).</summary>
    public double Advance(int glyph) => mupdf.mupdf.fz_advance_glyph(Font, glyph, 0);

    /// <summary>Глифы строки по буквам (суррогатная пара — одна буква).</summary>
    public List<(int Glyph, int CodePoint, int Utf16Index)> Glyphs(string text)
    {
        var glyphs = new List<(int, int, int)>(text.Length);
        for (var i = 0; i < text.Length;)
        {
            var rune = Rune.GetRuneAt(text, i);
            var glyph = Glyph(rune.Value);
            if (glyph > 0 && _written.TryAdd(glyph, rune.Value))
                _toUnicodeStale = true;
            glyphs.Add((glyph, rune.Value, i));
            i += rune.Utf16SequenceLength;
        }
        return glyphs;
    }

    /// <summary>Буква, которой глиф впервые встал в текст этого документа.</summary>
    private readonly Dictionary<int, int> _written = [];
    private bool _toUnicodeStale;

    /// <summary>
    /// Обратная таблица «глиф → буква» для /ToUnicode. MuPDF строит её сам, но
    /// при общем глифе побеждает последняя буква: в Times New Roman, Georgia,
    /// Courier New пробел и неразрывный пробел — один глиф, дефис и мягкий
    /// перенос — тоже, и вставленный текст копировался и искался с U+00A0 и
    /// U+00AD вместо обычных знаков. Здесь глиф получает букву, которой он
    /// реально стоит в тексте, а остальные глифы — наименьшую из своих букв.
    /// </summary>
    public void WriteToUnicode(PdfDocument document)
    {
        if (!_toUnicodeStale)
            return;
        _toUnicodeStale = false;
        var map = new SortedDictionary<int, int>(BaseToUnicode());
        foreach (var (glyph, codePoint) in _written)
            map[glyph] = codePoint;
        var stream = mupdf.mupdf.pdf_dict_gets(Dict, "ToUnicode");
        using var buffer = MuPdfInterop.Buffer(Encoding.ASCII.GetBytes(ToUnicodeCMap(map)));
        if (stream.m_internal != null && mupdf.mupdf.pdf_is_stream(stream) != 0)
            mupdf.mupdf.pdf_update_stream(document, stream, buffer, 0);
        else
            mupdf.mupdf.pdf_dict_puts(Dict, "ToUnicode", mupdf.mupdf.pdf_add_stream(document, buffer, new PdfObj(), 0));
    }

    private Dictionary<int, int>? _baseToUnicode;

    /// <summary>Глифы основной плоскости Юникода → наименьшая буква каждого глифа.</summary>
    private Dictionary<int, int> BaseToUnicode()
    {
        if (_baseToUnicode != null)
            return _baseToUnicode;
        var map = new Dictionary<int, int>();
        for (var c = 0x20; c <= 0xFFFF; c++)
        {
            if (c is >= 0xD800 and <= 0xDFFF)
                continue;
            var glyph = Glyph(c);
            if (glyph > 0)
                map.TryAdd(glyph, c);
        }
        return _baseToUnicode = map;
    }

    /// <summary>
    /// CMap Adobe-Identity-UCS: подряд идущие глифы с подряд идущими буквами —
    /// одним диапазоном (в пределах младшего байта, как требует формат),
    /// остальные — по одному. Буквы вне основной плоскости — суррогатной парой.
    /// </summary>
    internal static string ToUnicodeCMap(IReadOnlyDictionary<int, int> map)
    {
        var ranges = new List<(int From, int To, int CodePoint)>();
        var singles = new List<(int Glyph, int CodePoint)>();
        foreach (var (glyph, codePoint) in map.OrderBy(p => p.Key))
        {
            if (codePoint > 0xFFFF)
            {
                singles.Add((glyph, codePoint));
                continue;
            }
            if (ranges.Count > 0 && ranges[^1] is var last &&
                glyph == last.To + 1 && codePoint == last.CodePoint + (glyph - last.From) &&
                glyph >> 8 == last.From >> 8 && codePoint >> 8 == last.CodePoint >> 8)
            {
                ranges[^1] = (last.From, glyph, last.CodePoint);
                continue;
            }
            ranges.Add((glyph, glyph, codePoint));
        }
        foreach (var r in ranges.Where(r => r.From == r.To).ToList())
        {
            ranges.Remove(r);
            singles.Add((r.From, r.CodePoint));
        }

        var cmap = new StringBuilder()
            .Append("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n")
            .Append("/CIDSystemInfo <</Registry(Adobe)/Ordering(UCS)/Supplement 0>> def\n")
            .Append("/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n")
            .Append("1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
        foreach (var chunk in ranges.Chunk(100))
        {
            cmap.Append(chunk.Length).Append(" beginbfrange\n");
            foreach (var (from, to, codePoint) in chunk)
                cmap.Append('<').Append(Hex4(from)).Append("> <").Append(Hex4(to)).Append("> <").Append(Utf16(codePoint)).Append(">\n");
            cmap.Append("endbfrange\n");
        }
        foreach (var chunk in singles.OrderBy(s => s.Glyph).Chunk(100))
        {
            cmap.Append(chunk.Length).Append(" beginbfchar\n");
            foreach (var (glyph, codePoint) in chunk)
                cmap.Append('<').Append(Hex4(glyph)).Append("> <").Append(Utf16(codePoint)).Append(">\n");
            cmap.Append("endbfchar\n");
        }
        return cmap.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n").ToString();

        static string Hex4(int value) => value.ToString("X4", System.Globalization.CultureInfo.InvariantCulture);
        static string Utf16(int codePoint) =>
            string.Concat(char.ConvertFromUtf32(codePoint).Select(ch => Hex4(ch)));
    }

    /// <summary>Строка глифов для Tj: Identity-H, по два байта на глиф.</summary>
    public static string Hex(IEnumerable<int> glyphs)
    {
        var hex = new StringBuilder("<");
        foreach (var glyph in glyphs)
            hex.Append(((ushort)glyph).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
        return hex.Append('>').ToString();
    }

    /// <summary>
    /// Рамка чернил строки в пространстве текста при кегле 1 (y вверх,
    /// начало — точка базовой линии первой буквы). null — рисовать нечего.
    /// </summary>
    public (double X0, double Y0, double X1, double Y1)? InkBox(IReadOnlyList<int> glyphs)
    {
        double x = 0, x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var glyph in glyphs)
        {
            if (Ink(glyph) is { } box)
            {
                x0 = Math.Min(x0, x + box.X0);
                y0 = Math.Min(y0, box.Y0);
                x1 = Math.Max(x1, x + box.X1);
                y1 = Math.Max(y1, box.Y1);
            }
            x += Advance(glyph);
        }
        return x1 > x0 && y1 > y0 ? (x0, y0, x1, y1) : null;
    }

    private readonly Dictionary<int, (double X0, double Y0, double X1, double Y1)?> _ink = [];

    /// <summary>Рамка чернил глифа при кегле 1 (по контуру); null — пустой глиф.</summary>
    public (double X0, double Y0, double X1, double Y1)? Ink(int glyph)
    {
        if (!_ink.TryGetValue(glyph, out var box))
            _ink[glyph] = box = MuPdfGlyphBounds.Of(Font, glyph);
        return box;
    }
}

/// <summary>
/// Шрифты, встроенные в один документ при записи правок.
///
/// Каждое начертание встраивается один раз на документ: страница из десяти
/// надписей одной гарнитурой ссылается на один и тот же шрифт, а не на десять
/// копий. Встраивается шрифт целиком (как и раньше); лишние глифы снимает
/// сжатие документа.
/// </summary>
internal sealed class MuPdfOverlayFonts(PdfDocument document, Lazy<IFontProvider> fonts)
{
    private readonly Dictionary<string, MuPdfEmbeddedFont?> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<FontFaceRef, MuPdfEmbeddedFont?> _byFace = new();

    /// <summary>Каталог, по которому верстаются текстовые блоки (строится при первом обращении).</summary>
    public IFontProvider Provider => fonts.Value;

    /// <summary>
    /// Дописать встроенным шрифтам /ToUnicode по буквам, которые в них
    /// написаны. Вызывается после всех правок, перед сохранением.
    /// </summary>
    public void Finish()
    {
        foreach (var font in _byFace.Values.Concat(_byPath.Values).OfType<MuPdfEmbeddedFont>().Distinct())
            font.WriteToUnicode(document);
    }

    /// <summary>Шрифт по умолчанию. null — если в системе нет ни одной гарнитуры каталога.</summary>
    public MuPdfEmbeddedFont? Default =>
        FromProvider(FontCatalog.DefaultFamily, false, false) ?? Load(PdfFontCatalog.ResolveDefaultPath());

    /// <summary>
    /// Шрифт гарнитуры и начертания из того же каталога, что и список выбора.
    /// Неизвестная гарнитура откатывается на шрифт по умолчанию: текст должен
    /// появиться и тогда, когда выбранного шрифта в системе не оказалось.
    /// </summary>
    public MuPdfEmbeddedFont? For(string family, bool bold, bool italic) =>
        FromProvider(family, bold, italic)
        ?? (string.IsNullOrWhiteSpace(family) ? null : Load(PdfFontCatalog.ResolvePath(family, bold, italic)))
        ?? FromProvider(FontCatalog.DefaultFamily, bold, italic)
        ?? Load(PdfFontCatalog.ResolveDefaultPath(bold, italic))
        ?? Default;

    /// <summary>
    /// Шрифт гарнитуры, если в нём есть все буквы текста; иначе — шрифт по
    /// умолчанию или запасной, где они есть. Если букв нет ни в одном — как <see cref="For"/>.
    /// </summary>
    public MuPdfEmbeddedFont? ForText(string family, bool bold, bool italic, string text)
    {
        foreach (var candidate in new[] { family, FontCatalog.DefaultFamily }.Concat(Provider.FallbackFamilies))
        {
            if (string.IsNullOrWhiteSpace(candidate) ||
                Provider.Resolve(candidate, bold, italic) is not { Embeddable: true, Supported: true } face ||
                !Covers(face, text))
                continue;
            if (ForFace(face.Ref) is { } font)
                return font;
        }
        return For(family, bold, italic);
    }

    private bool Covers(FontFaceInfo face, string text)
    {
        TrueTypeFont? font = null;
        foreach (var rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune)) continue;
            if (!face.MayHave(rune.Value)) return false;
            try
            {
                font ??= Provider.Load(face.Ref);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                return false;
            }
            if (!font.HasGlyph(rune.Value)) return false;
        }
        return true;
    }

    private MuPdfEmbeddedFont? FromProvider(string family, bool bold, bool italic) =>
        !string.IsNullOrWhiteSpace(family) &&
        Provider.Resolve(family, bold, italic) is { Embeddable: true, Supported: true } face
            ? ForFace(face.Ref)
            : null;

    /// <summary>
    /// Одно начертание из каталога (из коллекции .ttc вырезается своё), один
    /// раз на документ. null — файл стал недоступен или MuPDF его не принял.
    /// </summary>
    public MuPdfEmbeddedFont? ForFace(FontFaceRef face)
    {
        if (_byFace.TryGetValue(face, out var cached))
            return cached;
        MuPdfEmbeddedFont? font = null;
        try
        {
            font = Embed(Provider.Load(face).ExtractFace());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            // Шрифт пропал или испорчен после сканирования — вызывающий сообщит.
        }
        _byFace[face] = font;
        return font;
    }

    private MuPdfEmbeddedFont? Load(string? path)
    {
        if (path == null)
            return null;
        if (_byPath.TryGetValue(path, out var cached))
            return cached;
        MuPdfEmbeddedFont? font = null;
        try
        {
            font = Embed(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл занят или недоступен — откат на шрифт по умолчанию.
        }
        _byPath[path] = font;
        return font;
    }

    private MuPdfEmbeddedFont? Embed(byte[] bytes)
    {
        try
        {
            using var buffer = MuPdfInterop.Buffer(bytes);
            var font = mupdf.mupdf.fz_new_font_from_buffer(null!, buffer, 0, 0);
            return new MuPdfEmbeddedFont(font, mupdf.mupdf.pdf_add_cid_font(document, font));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // MuPDF не разобрал шрифт: тот же исход, что и у пропавшего файла.
            return null;
        }
    }
}
