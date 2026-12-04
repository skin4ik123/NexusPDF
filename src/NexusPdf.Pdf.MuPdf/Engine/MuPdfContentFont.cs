using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Один показанный глиф: код в строке, CID, глиф шрифта, буквы и ширина (1/1000 кегля).</summary>
internal readonly record struct ContentGlyph(int CodeLength, int Cid, int Gid, string Unicode, double Width, double VerticalAdvance, bool WordSpace);

/// <summary>
/// Шрифт страницы, загруженный MuPDF: коды строки → CID → буквы (ToUnicode,
/// кодировка) и ширины (/Widths, /W) — ровно так, как их видит отрисовка.
/// </summary>
internal sealed class MuPdfContentFont : IDisposable
{
    private const int FontFlagItalic = 1 << 6;
    private const int FontFlagForceBold = 1 << 18;
    private const int MaxUnicodePerGlyph = 32;

    private static readonly ConstructorInfo IntPointer =
        typeof(SWIGTYPE_p_int).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, null, [typeof(IntPtr), typeof(bool)], null)
        ?? throw new PdfEngineException("Биндинг MuPDF изменился: нет конструктора указателя на int.");

    private static readonly MethodInfo UShortPointerOf =
        typeof(SWIGTYPE_p_unsigned_short).GetMethod("getCPtr", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new PdfEngineException("Биндинг MuPDF изменился: нет адреса массива букв шрифта.");

    private readonly pdf_font_desc _desc;
    private readonly IntPtr _cidToUcs;
    private readonly int _cidToUcsLength;
    private readonly IntPtr _unicodeBuffer = Marshal.AllocHGlobal(4 * MaxUnicodePerGlyph);
    private readonly Dictionary<int, ContentGlyph> _byCode = [];
    private readonly Dictionary<string, byte[]> _used = new(StringComparer.Ordinal);
    private Dictionary<string, byte[]>? _encoder;
    private bool _buildingEncoder;
    private bool _disposed;

    private MuPdfContentFont(PdfObj dict, pdf_font_desc desc)
    {
        Dict = dict;
        _desc = desc;
        Type0 = MuPdfInterop.NameOf(dict, "Subtype") == "Type0";
        Type3 = MuPdfInterop.NameOf(dict, "Subtype") == "Type3";
        WMode = desc.wmode;
        Embedded = desc.is_embedded != 0;
        BaseFont = MuPdfInterop.NameOf(dict, "BaseFont");
        if (BaseFont.Length == 0)
            BaseFont = Type3 ? "" : mupdf.mupdf.ll_fz_font_name(desc.font) ?? "";
        Ascent = desc.ascent;
        Descent = desc.descent;
        if (desc.cid_to_ucs != null && desc.cid_to_ucs_len > 0)
        {
            _cidToUcs = ((HandleRef)UShortPointerOf.Invoke(null, [desc.cid_to_ucs])!).Handle;
            _cidToUcsLength = (int)desc.cid_to_ucs_len;
        }
        if (!Type3 && desc.font != null)
            Font = new FzFont(mupdf.mupdf.ll_fz_keep_font(desc.font));

        // Начертание: флаги описателя, вес, наклон и имя.
        var descriptor = Descriptor(dict);
        var weight = MuPdfInterop.IsNull(descriptor) ? 0 : mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_dict_gets(descriptor, "FontWeight"));
        Bold = weight >= 600 || (desc.flags & FontFlagForceBold) != 0 ||
               NameSays(BaseFont, "Bold", "Black", "Heavy", "Semibold", "Demi");
        Italic = (desc.flags & FontFlagItalic) != 0 || Math.Abs(desc.italic_angle) > 0.01 ||
                 NameSays(BaseFont, "Italic", "Oblique");
    }

    public PdfObj Dict { get; }
    public string BaseFont { get; }
    public bool Type0 { get; }
    public bool Type3 { get; }
    public bool Embedded { get; }
    public bool Bold { get; }
    public bool Italic { get; }
    public int WMode { get; }

    /// <summary>Подъём и спуск шрифта (1/1000 кегля; спуск отрицательный).</summary>
    public double Ascent { get; }
    public double Descent { get; }

    /// <summary>Шрифт для рамок глифов; у Type3 его нет (глифы — процедуры рисования).</summary>
    public FzFont? Font { get; }

    /// <summary>Загрузка шрифта по словарю; null — MuPDF его не разобрал.</summary>
    public static MuPdfContentFont? Load(PdfDocument doc, PdfObj resources, PdfObj dict)
    {
        if (mupdf.mupdf.pdf_is_dict(dict) == 0)
            return null;
        try
        {
            using var stack = new pdf_resource_stack();
            stack.resources = resources.m_internal;
            var desc = mupdf.mupdf.ll_pdf_load_font(doc.m_internal, stack, dict.m_internal);
            return desc == null ? null : new MuPdfContentFont(dict, desc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
    }

    private static PdfObj Descriptor(PdfObj dict)
    {
        var descriptor = mupdf.mupdf.pdf_dict_gets(dict, "FontDescriptor");
        if (mupdf.mupdf.pdf_is_dict(descriptor) != 0)
            return descriptor;
        var descendants = mupdf.mupdf.pdf_dict_gets(dict, "DescendantFonts");
        return mupdf.mupdf.pdf_is_array(descendants) != 0
            ? mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_array_get(descendants, 0), "FontDescriptor")
            : descriptor;
    }

    private static bool NameSays(string name, params string[] words) =>
        words.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    /// <summary>Глифы строки в порядке показа.</summary>
    public List<ContentGlyph> Decode(byte[] bytes)
    {
        var glyphs = new List<ContentGlyph>(bytes.Length);
        if (bytes.Length == 0)
            return glyphs;
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        try
        {
            var start = handle.AddrOfPinnedObject();
            var end = MuPdfInterop.Pointer(start + bytes.Length);
            var pos = 0;
            while (pos < bytes.Length)
            {
                using var outparams = new ll_pdf_decode_cmap_outparams();
                var length = mupdf.mupdf.ll_pdf_decode_cmap_outparams_fn(_desc.encoding, MuPdfInterop.Pointer(start + pos), end, outparams);
                if (length < 1)
                    length = 1;
                length = Math.Min(length, bytes.Length - pos);
                var code = (int)outparams.cpt;
                var key = (code << 3) | length;
                if (!_byCode.TryGetValue(key, out var glyph))
                {
                    _byCode[key] = glyph = Glyph(code, length);
                    // Код, которым буква записана в самом документе: у него глиф
                    // точно есть, и новый текст пишется им же (см. Encode).
                    if (!_buildingEncoder && glyph.Cid >= 0 && glyph.Unicode is not ("" or "�"))
                        _used.TryAdd(glyph.Unicode, bytes[pos..(pos + length)]);
                }
                glyphs.Add(glyph);
                pos += length;
            }
        }
        finally
        {
            handle.Free();
        }
        return glyphs;
    }

    private ContentGlyph Glyph(int code, int length)
    {
        var cid = mupdf.mupdf.ll_pdf_lookup_cmap(_desc.encoding, (uint)code);
        if (cid < 0)
            return new ContentGlyph(length, -1, 0, "", 0, 0, false);
        var unicode = Unicode(cid);
        using var h = mupdf.mupdf.ll_pdf_lookup_hmtx(_desc, cid);
        var vertical = 0.0;
        if (WMode == 1)
        {
            using var v = mupdf.mupdf.ll_pdf_lookup_vmtx(_desc, cid);
            vertical = v.w;
        }
        var gid = mupdf.mupdf.ll_pdf_font_cid_to_gid(_desc, cid);
        // Интервал между словами — только у однобайтового кода 32 (PDF 9.3.3).
        return new ContentGlyph(length, cid, gid, unicode, h.w, vertical, code == 32 && length == 1);
    }

    /// <summary>Буквы CID: ToUnicode, затем таблица кодировки шрифта; неизвестный — U+FFFD.</summary>
    private string Unicode(int cid)
    {
        var count = 0;
        if (_desc.to_unicode != null)
        {
            count = mupdf.mupdf.ll_pdf_lookup_cmap_full(_desc.to_unicode, (uint)cid,
                (SWIGTYPE_p_int)IntPointer.Invoke([_unicodeBuffer, false]));
        }
        var text = new StringBuilder();
        for (var i = 0; i < Math.Min(count, MaxUnicodePerGlyph); i++)
            AppendCodePoint(text, Marshal.ReadInt32(_unicodeBuffer, i * 4));
        if (text.Length == 0 && _cidToUcs != IntPtr.Zero && cid >= 0 && cid < _cidToUcsLength)
            AppendCodePoint(text, (ushort)Marshal.ReadInt16(_cidToUcs, cid * 2));
        return text.Length == 0 ? "�" : text.ToString();
    }

    private static void AppendCodePoint(StringBuilder text, int value)
    {
        if (value is > 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF))
            text.Append(char.ConvertFromUtf32(value));
    }

    /// <summary>
    /// Коды строки для текста этим же шрифтом: по буквам, которые шрифт
    /// показывает (кодировка и ToUnicode). null — какой-то буквы в шрифте нет
    /// или у неё нет глифа (в урезанном шрифте документа его может не быть).
    /// </summary>
    public byte[]? Encode(string text)
    {
        var bytes = new List<byte>(text.Length * 2);
        foreach (var rune in text.EnumerateRunes())
        {
            if (EncodeRune(rune.ToString()) is not { } code)
                return null;
            bytes.AddRange(code);
        }
        return bytes.ToArray();
    }

    /// <summary>
    /// Код одной буквы. Сначала — код, которым она уже записана в документе
    /// этим шрифтом: он заведомо рабочий, и у составного шрифта с собственной
    /// кодировкой (CMap) другого источника нет. Затем — таблица кодировки.
    /// </summary>
    public byte[]? EncodeRune(string rune)
    {
        if (_used.TryGetValue(rune, out var used))
            return used;
        if (_encoder == null)
        {
            _buildingEncoder = true;
            try
            {
                _encoder = BuildEncoder();
            }
            finally
            {
                _buildingEncoder = false;
            }
        }
        return _encoder.TryGetValue(rune, out var code) ? code : null;
    }

    /// <summary>
    /// Обратная таблица «буква → код». Однобайтовые шрифты — все 256 кодов;
    /// Identity-H/V — CID до 65535. Берутся только коды, у которых в шрифте
    /// есть глиф с чернилами (или это пробел).
    /// </summary>
    private Dictionary<string, byte[]> BuildEncoder()
    {
        var encoder = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var identity = Type0 && MuPdfInterop.NameOf(Dict, "Encoding") is "Identity-H" or "Identity-V";
        if (Type0 && !identity)
            return encoder; // кодировку CMap обратно не разворачиваем: правка — новым шрифтом
        var limit = identity ? 65536 : 256;
        for (var code = 0; code < limit; code++)
        {
            byte[] bytes = identity ? [(byte)(code >> 8), (byte)code] : [(byte)code];
            var glyph = Decode(bytes) is [var single] ? single : default;
            if (glyph.Cid < 0 || glyph.Unicode is "" or "�" || encoder.ContainsKey(glyph.Unicode))
                continue;
            if (!HasInk(glyph) && !string.IsNullOrWhiteSpace(glyph.Unicode))
                continue;
            encoder[glyph.Unicode] = bytes;
        }
        return encoder;
    }

    /// <summary>Есть ли у глифа чернила (у урезанного шрифта на месте выброшенных глифов пусто).</summary>
    public bool HasInk(ContentGlyph glyph)
    {
        if (Font == null)
            return glyph.Width > 0; // Type3: глиф — процедура, считаем, что рисует
        if (glyph.Gid <= 0)
            return false;
        return Ink(glyph.Gid) != null;
    }

    private readonly Dictionary<int, (double X0, double Y0, double X1, double Y1)?> _ink = [];

    /// <summary>Рамка чернил глифа при кегле 1 (по контуру); null — пустой глиф или нет шрифта.</summary>
    public (double X0, double Y0, double X1, double Y1)? Ink(int gid)
    {
        if (Font == null || gid <= 0)
            return null;
        if (!_ink.TryGetValue(gid, out var box))
            _ink[gid] = box = MuPdfGlyphBounds.Of(Font, gid);
        return box;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Font?.Dispose();
        mupdf.mupdf.ll_pdf_drop_font(_desc);
        Marshal.FreeHGlobal(_unicodeBuffer);
    }
}
