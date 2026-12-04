using System.Globalization;
using System.Text;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Значения операндов потока содержимого: числа, имена, строки, словари меток.</summary>
internal static class PdfContentValues
{
    /// <summary>Число; испорченное («--5», «1.2.3») — 0, как у читателей PDF.</summary>
    public static double Number(byte[] data, ContentToken token)
    {
        if (token.Kind != ContentTokenKind.Number)
            return 0;
        var span = data.AsSpan(token.Start, token.Length);
        // Лишние знаки впереди («--5») встречаются; берётся последний.
        var sign = 1;
        while (span.Length > 1 && (span[0] == (byte)'-' || span[0] == (byte)'+'))
        {
            if (span[0] == (byte)'-') sign = -sign;
            span = span[1..];
        }
        return double.TryParse(Encoding.Latin1.GetString(span), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
               double.IsFinite(value)
            ? sign * value
            : 0;
    }

    /// <summary>Имя без косой черты, #xx раскрыты.</summary>
    public static string Name(byte[] data, ContentToken token)
    {
        if (token.Kind != ContentTokenKind.Name || token.Length < 1)
            return "";
        var bytes = new List<byte>(token.Length);
        for (var i = token.Start + 1; i < token.End; i++)
        {
            if (data[i] == (byte)'#' && i + 2 < token.End &&
                Uri.IsHexDigit((char)data[i + 1]) && Uri.IsHexDigit((char)data[i + 2]))
            {
                bytes.Add((byte)Convert.ToInt32(Encoding.Latin1.GetString(data, i + 1, 2), 16));
                i += 2;
                continue;
            }
            bytes.Add(data[i]);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    /// <summary>Имя для записи в поток: с косой чертой, особые байты — через #xx.</summary>
    public static string NameToken(string name)
    {
        var token = new StringBuilder("/", name.Length + 1);
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            if (b is > 0x20 and < 0x7F && "()<>[]{}/%#".IndexOf((char)b) < 0)
                token.Append((char)b);
            else
                token.Append('#').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return token.ToString();
    }

    /// <summary>Байты строки — литеральной (с экранированием) или шестнадцатеричной.</summary>
    public static byte[] StringBytes(byte[] data, ContentToken token) => token.Kind switch
    {
        ContentTokenKind.String => Literal(data, token.Start, token.End),
        ContentTokenKind.HexString => Hex(data, token.Start, token.End),
        _ => [],
    };

    private static byte[] Literal(byte[] data, int start, int end)
    {
        var bytes = new List<byte>(end - start);
        // Внешние скобки не входят в значение.
        var last = data[end - 1] == (byte)')' ? end - 1 : end;
        for (var i = start + 1; i < last; i++)
        {
            var b = data[i];
            if (b == (byte)'\r')
            {
                // Конец строки внутри литерала — всегда \n.
                if (i + 1 < last && data[i + 1] == (byte)'\n') i++;
                bytes.Add((byte)'\n');
                continue;
            }
            if (b != (byte)'\\' || i + 1 >= last)
            {
                bytes.Add(b);
                continue;
            }
            var c = data[++i];
            switch (c)
            {
                case (byte)'n': bytes.Add((byte)'\n'); break;
                case (byte)'r': bytes.Add((byte)'\r'); break;
                case (byte)'t': bytes.Add((byte)'\t'); break;
                case (byte)'b': bytes.Add((byte)'\b'); break;
                case (byte)'f': bytes.Add((byte)'\f'); break;
                case (byte)'\r':
                    if (i + 1 < last && data[i + 1] == (byte)'\n') i++;
                    break; // перенос строки, экранированный обратной чертой, — не часть значения
                case (byte)'\n':
                    break;
                case >= (byte)'0' and <= (byte)'7':
                {
                    var value = c - '0';
                    for (var k = 0; k < 2 && i + 1 < last && data[i + 1] is >= (byte)'0' and <= (byte)'7'; k++)
                        value = value * 8 + (data[++i] - '0');
                    bytes.Add((byte)value);
                    break;
                }
                default:
                    bytes.Add(c); // \( \) \\ и неизвестные — сам знак
                    break;
            }
        }
        return bytes.ToArray();
    }

    private static byte[] Hex(byte[] data, int start, int end)
    {
        var bytes = new List<byte>((end - start) / 2);
        var high = -1;
        for (var i = start + 1; i < end; i++)
        {
            var b = data[i];
            if (b == (byte)'>') break;
            int digit = b switch
            {
                >= (byte)'0' and <= (byte)'9' => b - '0',
                >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
                _ => -1,
            };
            if (digit < 0) continue; // пробелы между цифрами
            if (high < 0)
            {
                high = digit;
                continue;
            }
            bytes.Add((byte)(high * 16 + digit));
            high = -1;
        }
        if (high >= 0)
            bytes.Add((byte)(high * 16)); // нечётная последняя цифра дополняется нулём
        return bytes.ToArray();
    }

    /// <summary>Текстовая строка PDF: UTF-16BE или UTF-8 с меткой порядка байтов, иначе PDFDocEncoding.</summary>
    public static string TextString(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, (bytes.Length - 2) & ~1);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, (bytes.Length - 2) & ~1);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        // PDFDocEncoding совпадает с Latin-1 везде, где пишут обычный текст.
        return Encoding.Latin1.GetString(bytes);
    }

    /// <summary>
    /// Строковые значения верхнего уровня словаря, записанного прямо в потоке
    /// (&lt;&lt; /Key (value) … &gt;&gt;). Вложенные словари и массивы пропускаются;
    /// значения длиннее <paramref name="maxBytes"/> не читаются.
    /// </summary>
    public static Dictionary<string, byte[]> InlineDictStrings(byte[] data, IReadOnlyList<ContentToken> tokens, int maxBytes,
        Dictionary<string, int>? lengths = null)
    {
        var result = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (tokens.Count < 2 || tokens[0].Kind != ContentTokenKind.DictStart)
            return result;
        var i = 1;
        while (i < tokens.Count)
        {
            var key = tokens[i];
            if (key.Kind == ContentTokenKind.DictEnd)
                break;
            if (key.Kind != ContentTokenKind.Name || i + 1 >= tokens.Count)
            {
                i++;
                continue;
            }
            var value = tokens[i + 1];
            if (value.Kind is ContentTokenKind.String or ContentTokenKind.HexString)
            {
                if (lengths != null)
                    lengths[Name(data, key)] = value.Kind == ContentTokenKind.HexString ? (value.Length - 2) / 2 : value.Length - 2;
                if (value.Length <= maxBytes * 2 + 2)
                {
                    var bytes = StringBytes(data, value);
                    if (bytes.Length <= maxBytes)
                        result[Name(data, key)] = bytes;
                }
                i += 2;
                continue;
            }
            if (value.Kind is ContentTokenKind.DictStart or ContentTokenKind.ArrayStart)
            {
                // Вложенное значение пропускается целиком.
                var depth = 0;
                var j = i + 1;
                for (; j < tokens.Count; j++)
                {
                    if (tokens[j].Kind is ContentTokenKind.DictStart or ContentTokenKind.ArrayStart) depth++;
                    else if (tokens[j].Kind is ContentTokenKind.DictEnd or ContentTokenKind.ArrayEnd && --depth == 0) break;
                }
                i = j + 1;
                continue;
            }
            i += 2;
        }
        return result;
    }
}
