using System.Globalization;
using System.Text;

namespace NexusPdf.Pdf.MuPdf;

/// <summary>
/// Разбор текста PDF-объекта (так его печатает MuPDF: <c>XrefObject</c>) —
/// чтобы сравнивать объекты ПО СМЫСЛУ и править словари, не теряя ни байта
/// значений.
///
/// По смыслу — значит: порядок ключей словаря не важен; ключ со значением
/// null равен отсутствующему; вещественные числа сравниваются с точностью
/// float, как их хранят PDFium, MuPDF и Acrobat (PDFium, переписывая
/// объект, печатает 0.279999 как 0.27999899 — это не изменение); строки —
/// по байтам, а не по записи (литералом или hex).
/// </summary>
internal abstract class PdfValue
{
    /// <summary>Каноническая запись для сравнения по смыслу.</summary>
    public abstract string Canonical { get; }

    /// <summary>Запись для обратного разбора: значения — ровно как были в исходном тексте.</summary>
    public abstract void WriteTo(StringBuilder text);

    public override string ToString()
    {
        var text = new StringBuilder();
        WriteTo(text);
        return text.ToString();
    }
}

internal sealed class PdfScalar(string raw, string canonical) : PdfValue
{
    public string Raw { get; } = raw;
    public override string Canonical { get; } = canonical;
    public bool IsNull => Canonical == "null";
    public override void WriteTo(StringBuilder text) => text.Append(Raw);
}

internal sealed class PdfArray(List<PdfValue> items) : PdfValue
{
    public List<PdfValue> Items { get; } = items;

    public override string Canonical => "[" + string.Join(" ", Items.Select(i => i.Canonical)) + "]";

    public override void WriteTo(StringBuilder text)
    {
        text.Append('[');
        for (var i = 0; i < Items.Count; i++)
        {
            if (i > 0) text.Append(' ');
            Items[i].WriteTo(text);
        }
        text.Append(']');
    }
}

internal sealed class PdfDictionary(List<KeyValuePair<string, PdfValue>> entries) : PdfValue
{
    /// <summary>Ключи — имена в каноническом виде (без «/», #xx раскрыты), в порядке файла.</summary>
    public List<KeyValuePair<string, PdfValue>> Entries { get; } = entries;

    public PdfValue? this[string key] =>
        Entries.FirstOrDefault(e => e.Key == key).Value is { } v && !(v is PdfScalar { IsNull: true }) ? v : null;

    public bool Remove(string key) => Entries.RemoveAll(e => e.Key == key) > 0;

    /// <summary>Канон без перечисленных ключей (для потоков — без /Length, /Filter…).</summary>
    public string CanonicalWithout(IReadOnlySet<string> ignored) =>
        "<<" + string.Join(" ", Entries
            .Where(e => !ignored.Contains(e.Key) && !(e.Value is PdfScalar { IsNull: true }))
            .OrderBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => "/" + e.Key + " " + e.Value.Canonical)) + ">>";

    public override string Canonical => CanonicalWithout(new HashSet<string>());

    public override void WriteTo(StringBuilder text)
    {
        text.Append("<<");
        foreach (var (key, value) in Entries)
        {
            text.Append('/').Append(PdfObjectText.EncodeName(key)).Append(' ');
            value.WriteTo(text);
            text.Append(' ');
        }
        text.Append(">>");
    }
}

internal static class PdfObjectText
{
    /// <summary>Глубже массивы и словари в настоящих файлах не вкладываются; дальше — отказ, а не переполнение стека.</summary>
    private const int MaxNesting = 256;

    public static PdfValue Parse(string text)
    {
        var position = 0;
        var value = ParseValue(text, ref position, 0);
        SkipSpace(text, ref position);
        if (position != text.Length)
            throw new FormatException("Лишний текст после объекта PDF.");
        return value;
    }

    private static PdfValue ParseValue(string s, ref int i, int depth)
    {
        if (depth > MaxNesting)
            throw new FormatException("Слишком глубокая вложенность объекта PDF.");
        SkipSpace(s, ref i);
        if (i >= s.Length)
            throw new FormatException("Объект PDF оборван.");
        var c = s[i];
        if (c == '<' && i + 1 < s.Length && s[i + 1] == '<')
            return ParseDictionary(s, ref i, depth);
        if (c == '<')
            return ParseHexString(s, ref i);
        if (c == '[')
            return ParseArray(s, ref i, depth);
        if (c == '(')
            return ParseLiteralString(s, ref i);
        if (c == '/')
        {
            var raw = ReadName(s, ref i);
            return new PdfScalar("/" + raw, "/" + DecodeName(raw));
        }
        if (c is '+' or '-' or '.' || char.IsAsciiDigit(c))
            return ParseNumberOrReference(s, ref i);
        var word = ReadRegular(s, ref i);
        return word switch
        {
            "true" or "false" or "null" => new PdfScalar(word, word),
            _ => throw new FormatException("Неизвестное слово в объекте PDF: " + word),
        };
    }

    private static PdfDictionary ParseDictionary(string s, ref int i, int depth)
    {
        i += 2;
        var entries = new List<KeyValuePair<string, PdfValue>>();
        while (true)
        {
            SkipSpace(s, ref i);
            if (i + 1 < s.Length && s[i] == '>' && s[i + 1] == '>')
            {
                i += 2;
                return new PdfDictionary(entries);
            }
            if (i >= s.Length || s[i] != '/')
                throw new FormatException("Ключ словаря PDF — не имя.");
            var key = DecodeName(ReadName(s, ref i));
            var value = ParseValue(s, ref i, depth + 1);
            entries.Add(new(key, value));
        }
    }

    private static PdfArray ParseArray(string s, ref int i, int depth)
    {
        i++;
        var items = new List<PdfValue>();
        while (true)
        {
            SkipSpace(s, ref i);
            if (i >= s.Length)
                throw new FormatException("Массив PDF не закрыт.");
            if (s[i] == ']')
            {
                i++;
                return new PdfArray(items);
            }
            items.Add(ParseValue(s, ref i, depth + 1));
        }
    }

    private static PdfScalar ParseNumberOrReference(string s, ref int i)
    {
        var start = i;
        var first = ReadRegular(s, ref i);
        // «n g R» — ссылка.
        if (IsInteger(first))
        {
            var save = i;
            SkipSpace(s, ref save);
            var second = ReadRegular(s, ref save);
            if (IsInteger(second))
            {
                var after = save;
                SkipSpace(s, ref after);
                if (after < s.Length && s[after] == 'R' && (after + 1 == s.Length || IsDelimiterOrSpace(s[after + 1])))
                {
                    i = after + 1;
                    return new PdfScalar(s[start..i], "R:" + long.Parse(first, CultureInfo.InvariantCulture)
                        + " " + long.Parse(second, CultureInfo.InvariantCulture));
                }
            }
            return new PdfScalar(first, long.TryParse(first, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
                ? n.ToString(CultureInfo.InvariantCulture)
                : first);
        }
        if (!double.TryParse(first, NumberStyles.Float, CultureInfo.InvariantCulture, out var real))
            throw new FormatException("Не число: " + first);
        // Точность float — как хранят числа PDFium, MuPDF и Acrobat.
        var single = (float)real;
        var canonical = single == MathF.Round(single) && Math.Abs(single) < 1e9
            ? ((long)single).ToString(CultureInfo.InvariantCulture)
            : single.ToString("R", CultureInfo.InvariantCulture);
        return new PdfScalar(first, canonical);
    }

    private static PdfScalar ParseLiteralString(string s, ref int i)
    {
        var start = i;
        i++;
        var depth = 1;
        var bytes = new List<byte>();
        while (i < s.Length)
        {
            var c = s[i++];
            if (c == '\\')
            {
                if (i >= s.Length) break;
                var e = s[i++];
                switch (e)
                {
                    case 'n': bytes.Add((byte)'\n'); break;
                    case 'r': bytes.Add((byte)'\r'); break;
                    case 't': bytes.Add((byte)'\t'); break;
                    case 'b': bytes.Add(8); break;
                    case 'f': bytes.Add(12); break;
                    case '\r':
                        if (i < s.Length && s[i] == '\n') i++;
                        break;
                    case '\n':
                        break;
                    default:
                        if (e is >= '0' and <= '7')
                        {
                            var value = e - '0';
                            for (var k = 0; k < 2 && i < s.Length && s[i] is >= '0' and <= '7'; k++)
                                value = value * 8 + (s[i++] - '0');
                            bytes.Add((byte)value);
                        }
                        else
                        {
                            bytes.Add((byte)e);
                        }
                        break;
                }
                continue;
            }
            if (c == '(') depth++;
            if (c == ')' && --depth == 0)
                return new PdfScalar(s[start..i], "S:" + Convert.ToHexString(bytes.ToArray()));
            bytes.Add((byte)c);
        }
        throw new FormatException("Строка PDF не закрыта.");
    }

    private static PdfScalar ParseHexString(string s, ref int i)
    {
        var start = i;
        var end = s.IndexOf('>', i + 1);
        if (end < 0)
            throw new FormatException("Hex-строка PDF не закрыта.");
        var hex = new string(s[(i + 1)..end].Where(char.IsAsciiHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length % 2 != 0) hex += "0";
        i = end + 1;
        return new PdfScalar(s[start..i], "S:" + hex);
    }

    private static string ReadName(string s, ref int i)
    {
        i++; // «/»
        var start = i;
        while (i < s.Length && !IsDelimiterOrSpace(s[i])) i++;
        return s[start..i];
    }

    private static string ReadRegular(string s, ref int i)
    {
        var start = i;
        while (i < s.Length && !IsDelimiterOrSpace(s[i])) i++;
        return s[start..i];
    }

    private static string DecodeName(string raw)
    {
        if (!raw.Contains('#')) return raw;
        var bytes = new List<byte>();
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '#' && i + 2 < raw.Length &&
                byte.TryParse(raw.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                bytes.Add(b);
                i += 2;
            }
            else
            {
                bytes.Add((byte)raw[i]);
            }
        }
        return Encoding.Latin1.GetString(bytes.ToArray());
    }

    /// <summary>Байты строки PDF (литерала или hex); null — значение не строка.</summary>
    internal static byte[]? StringBytes(PdfScalar value) =>
        value.Canonical.StartsWith("S:", StringComparison.Ordinal)
            ? Convert.FromHexString(value.Canonical.AsSpan(2))
            : null;

    /// <summary>
    /// Текстовая строка PDF: UTF-16 с меткой порядка байтов, UTF-8 с меткой или
    /// PDFDocEncoding (Latin-1 с типографскими знаками в 0x18–0x1F и 0x80–0xA0).
    /// </summary>
    internal static string DecodeTextString(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2 & ~1);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2 & ~1);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
            chars[i] = PdfDocChar(bytes[i]);
        return new string(chars);
    }

    private static char PdfDocChar(byte b) => b switch
    {
        0x18 => '\u02D8', 0x19 => '\u02C7', 0x1A => '\u02C6', 0x1B => '\u02D9',
        0x1C => '\u02DD', 0x1D => '\u02DB', 0x1E => '\u02DA', 0x1F => '\u02DC',
        0x80 => '\u2022', 0x81 => '\u2020', 0x82 => '\u2021', 0x83 => '\u2026',
        0x84 => '\u2014', 0x85 => '\u2013', 0x86 => '\u0192', 0x87 => '\u2044',
        0x88 => '\u2039', 0x89 => '\u203A', 0x8A => '\u2212', 0x8B => '\u2030',
        0x8C => '\u201E', 0x8D => '\u201C', 0x8E => '\u201D', 0x8F => '\u2018',
        0x90 => '\u2019', 0x91 => '\u201A', 0x92 => '\u2122', 0x93 => '\uFB01',
        0x94 => '\uFB02', 0x95 => '\u0141', 0x96 => '\u0152', 0x97 => '\u0160',
        0x98 => '\u0178', 0x99 => '\u017D', 0x9A => '\u0131', 0x9B => '\u0142',
        0x9C => '\u0153', 0x9D => '\u0161', 0x9E => '\u017E', 0xA0 => '\u20AC',
        _ => (char)b,
    };

    /// <summary>Строка PDF для записи: ASCII — литералом, иначе UTF-16BE с меткой в hex.</summary>
    internal static string EncodeTextString(string text)
    {
        if (text.All(c => c is >= ' ' and < (char)0x7F))
        {
            var literal = new StringBuilder("(");
            foreach (var c in text)
            {
                if (c is '(' or ')' or '\\') literal.Append('\\');
                literal.Append(c);
            }
            return literal.Append(')').ToString();
        }
        return "<FEFF" + Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text)) + ">";
    }

    internal static string EncodeName(string name)
    {
        var text = new StringBuilder();
        foreach (var b in Encoding.Latin1.GetBytes(name))
        {
            if (b is > 0x20 and < 0x7F && !IsDelimiterOrSpace((char)b) && b != '#')
                text.Append((char)b);
            else
                text.Append('#').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return text.ToString();
    }

    private static bool IsInteger(string token) =>
        token.Length > 0 && token.All(char.IsAsciiDigit);

    private static bool IsDelimiterOrSpace(char c) =>
        c is ' ' or '\t' or '\r' or '\n' or '\f' or '\0' or '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';

    private static void SkipSpace(string s, ref int i)
    {
        while (i < s.Length)
        {
            if (s[i] is ' ' or '\t' or '\r' or '\n' or '\f' or '\0')
            {
                i++;
            }
            else if (s[i] == '%')
            {
                while (i < s.Length && s[i] is not ('\r' or '\n')) i++;
            }
            else
            {
                break;
            }
        }
    }
}
