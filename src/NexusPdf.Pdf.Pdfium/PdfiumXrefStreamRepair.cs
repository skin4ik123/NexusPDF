using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace NexusPdf.Pdf.Pdfium;

/// <summary>
/// Исправление таблицы перекрёстных ссылок, которую PDFium дописывает при
/// сохранении с FPDF_INCREMENTAL.
///
/// Если исходный файл хранит ссылки потоком (/Type /XRef — так пишут Acrobat,
/// формы с правами Reader и большинство современных PDF), PDFium дописывает
/// свой поток ссылок без /Type /XRef, без строки для самого себя и без
/// <c>endobj</c>. Сам PDFium такой файл читает, а qpdf, MuPDF и Acrobat видят
/// повреждённый файл и перестраивают таблицу заново — подпись прав Reader
/// (UR3) и цифровые подписи после такой «починки» Acrobat считает нарушенными,
/// а скрипты формы перестают работать.
///
/// Правится только дописанный хвост: объект таблицы начинается там же, где
/// был (на него указывает startxref), всё до него не трогается — подписанные
/// байты остаются как были.
/// </summary>
internal static partial class PdfiumXrefStreamRepair
{
    /// <summary>Хвост, в котором ищется последний startxref.</summary>
    private const int TailProbe = 2048;

    /// <summary>Больше этого таблица одного дописывания не бывает (≈ 10 млн объектов).</summary>
    private const long MaxSection = 64L * 1024 * 1024;

    /// <returns>true — таблица была неполной и исправлена.</returns>
    public static bool Repair(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var start = FindLastStartXref(file);
        if (start <= 0 || start >= file.Length || file.Length - start > MaxSection)
            return false;

        var section = new byte[file.Length - start];
        file.Position = start;
        file.ReadExactly(section);

        var repaired = Rebuild(section, start);
        if (repaired == null)
            return false;

        file.SetLength(start);
        file.Position = start;
        file.Write(repaired);
        file.Flush(flushToDisk: true);
        return true;
    }

    /// <summary>
    /// Новый текст раздела (объект таблицы + startxref + %%EOF) или null, если
    /// раздел не похож на неполную таблицу PDFium и трогать его нельзя.
    /// </summary>
    internal static byte[]? Rebuild(byte[] section, long objectOffset)
    {
        // Заголовок до начала данных потока — ASCII; бинарные данные дальше.
        // /Index у PDFium перечисляет каждый переписанный объект: сотни пар.
        var headerEnd = IndexOf(section, "stream"u8, 0);
        if (headerEnd < 0)
            return null;
        var header = Encoding.Latin1.GetString(section, 0, headerEnd);
        var match = HeaderPattern().Match(header);
        if (!match.Success)
            return null;

        var dict = match.Groups["dict"].Value;
        // Таблица Acrobat, qpdf или MuPDF уже полная — не наша забота.
        if (TypeKey().IsMatch(dict))
            return null;
        var widthValues = ParseInts(ArrayValue(dict, "W"));
        var index = ParseInts(ArrayValue(dict, "Index"));
        var lengthValue = IntValue(dict, "Length");
        if (widthValues is not { Length: 3 } || index == null || index.Length % 2 != 0 || lengthValue == null)
            return null;
        if (widthValues.Any(w => w < 0 || w > 8) || widthValues[1] == 0 || lengthValue.Value > section.Length)
            return null;
        var widths = widthValues.Select(w => (int)w).ToArray();
        var length = (int?)lengthValue.Value;

        var rowSize = widths.Sum();
        var dataStart = headerEnd + "stream".Length;
        // После «stream» — CRLF или LF.
        if (dataStart < section.Length && section[dataStart] == '\r') dataStart++;
        if (dataStart < section.Length && section[dataStart] == '\n') dataStart++;
        else return null;
        if (dataStart + length.Value > section.Length || length.Value % rowSize != 0)
            return null;
        // За данными — endstream; если за ним уже есть endobj, таблица цела.
        var afterData = Encoding.Latin1.GetString(section, dataStart + length.Value,
            Math.Min(64, section.Length - dataStart - length.Value));
        var tail = EndStreamTail().Match(afterData);
        if (!tail.Success || tail.Groups["endobj"].Success)
            return null;

        // Строки таблицы по номерам объектов.
        var rows = new SortedDictionary<long, byte[]>();
        var position = dataStart;
        for (var i = 0; i < index.Length; i += 2)
        {
            for (long n = 0; n < index[i + 1]; n++)
            {
                if (position + rowSize > dataStart + length.Value)
                    return null;
                rows[index[i] + n] = section.AsSpan(position, rowSize).ToArray();
                position += rowSize;
            }
        }
        if (position != dataStart + length.Value)
            return null;

        // Строка для самого объекта таблицы: тип 1 (обычный объект), смещение, поколение 0.
        var self = long.Parse(match.Groups["num"].Value, CultureInfo.InvariantCulture);
        if (rows.TryGetValue(self, out var existing) && !PointsTo(existing, widths, objectOffset))
        {
            // Словарь шифрования был прямо в трейлере (так пишет MuPDF): PDFium
            // выносит его в объект и даёт ему тот же номер, что и своей таблице.
            // Номер таблицы никто не упоминает — ей достаётся свободный.
            self = Math.Max(rows.Keys.Max() + 1, IntValue(dict, "Size") ?? 0);
        }
        if (!rows.ContainsKey(self))
        {
            if (widths[1] < 8 && objectOffset >= 1L << (8 * widths[1]))
                return null;
            var row = new byte[rowSize];
            if (widths[0] > 0)
                WriteBigEndian(row, 0, widths[0], 1);
            WriteBigEndian(row, widths[0], widths[1], objectOffset);
            rows[self] = row;
        }

        var newIndex = new StringBuilder();
        var data = new MemoryStream();
        long? runStart = null;
        long runEnd = 0;
        foreach (var (number, row) in rows)
        {
            if (runStart == null || number != runEnd + 1)
            {
                if (runStart != null)
                    AppendRun(newIndex, runStart.Value, runEnd);
                runStart = number;
            }
            runEnd = number;
            data.Write(row);
        }
        if (runStart != null)
            AppendRun(newIndex, runStart.Value, runEnd);

        var size = Math.Max(IntValue(dict, "Size") ?? 0, rows.Keys.Max() + 1);
        var fixedDict = "/Type/XRef" + dict;
        fixedDict = ReplaceOrAdd(fixedDict, SizeKey(), "/Size " + size.ToString(CultureInfo.InvariantCulture));
        fixedDict = ReplaceOrAdd(fixedDict, IndexKey(), "/Index[" + newIndex.ToString().TrimEnd() + "]");
        fixedDict = ReplaceOrAdd(fixedDict, LengthKey(), "/Length " + data.Length.ToString(CultureInfo.InvariantCulture));

        var output = new MemoryStream();
        output.Write(Encoding.Latin1.GetBytes(
            $"{self} 0 obj\r\n<<{fixedDict}>>\r\nstream\r\n"));
        data.Position = 0;
        data.CopyTo(output);
        output.Write(Encoding.Latin1.GetBytes(
            $"\r\nendstream\r\nendobj\r\nstartxref\r\n{objectOffset.ToString(CultureInfo.InvariantCulture)}\r\n%%EOF\r\n"));
        return output.ToArray();
    }

    /// <summary>Строка таблицы — обычный объект по этому смещению.</summary>
    private static bool PointsTo(byte[] row, int[] widths, long offset)
    {
        var type = widths[0] == 0 ? 1 : ReadBigEndian(row, 0, widths[0]);
        return type == 1 && ReadBigEndian(row, widths[0], widths[1]) == offset;
    }

    private static long ReadBigEndian(byte[] row, int at, int width)
    {
        long value = 0;
        for (var i = 0; i < width; i++)
            value = (value << 8) | row[at + i];
        return value;
    }

    private static void AppendRun(StringBuilder index, long start, long end) =>
        index.Append(start.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append((end - start + 1).ToString(CultureInfo.InvariantCulture)).Append(' ');

    private static string ReplaceOrAdd(string dict, Regex key, string replacement) =>
        key.IsMatch(dict) ? key.Replace(dict, replacement, 1) : dict + replacement;

    private static void WriteBigEndian(byte[] row, int at, int width, long value)
    {
        for (var i = width - 1; i >= 0; i--)
        {
            row[at + i] = (byte)(value & 0xFF);
            value >>= 8;
        }
    }

    private static long FindLastStartXref(FileStream file)
    {
        var probe = (int)Math.Min(file.Length, TailProbe);
        var tail = new byte[probe];
        file.Position = file.Length - probe;
        file.ReadExactly(tail);
        var text = Encoding.Latin1.GetString(tail);
        var at = text.LastIndexOf("startxref", StringComparison.Ordinal);
        if (at < 0)
            return -1;
        var number = StartXrefValue().Match(text, at + "startxref".Length);
        return number.Success && long.TryParse(number.Groups[1].Value, NumberStyles.None,
            CultureInfo.InvariantCulture, out var offset)
            ? offset
            : -1;
    }

    private static string? ArrayValue(string dict, string key)
    {
        var m = Regex.Match(dict, "/" + key + @"\s*\[(?<v>[^\]]*)\]");
        return m.Success ? m.Groups["v"].Value : null;
    }

    private static long? IntValue(string dict, string key)
    {
        var m = Regex.Match(dict, "/" + key + @"\s+(?<v>\d+)(?![\d.]|\s+\d+\s+R)");
        return m.Success ? long.Parse(m.Groups["v"].Value, CultureInfo.InvariantCulture) : null;
    }

    private static long[]? ParseInts(string? text)
    {
        if (text == null)
            return null;
        var parts = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var values = new long[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!long.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out values[i]))
                return null;
        }
        return values;
    }

    private static int IndexOf(byte[] haystack, ReadOnlySpan<byte> needle, int from)
    {
        var at = haystack.AsSpan(from).IndexOf(needle);
        return at < 0 ? -1 : at + from;
    }

    [GeneratedRegex(@"^(?<num>\d+)\s+0\s+obj\s*<<(?<dict>.*)>>\s*$", RegexOptions.Singleline)]
    private static partial Regex HeaderPattern();

    [GeneratedRegex(@"/Type\s*/")]
    private static partial Regex TypeKey();

    [GeneratedRegex(@"^\r?\n?endstream(?<endobj>\s*endobj)?")]
    private static partial Regex EndStreamTail();

    [GeneratedRegex(@"\G\s*(\d+)")]
    private static partial Regex StartXrefValue();

    [GeneratedRegex(@"/Size\s+\d+")]
    private static partial Regex SizeKey();

    [GeneratedRegex(@"/Index\s*\[[^\]]*\]")]
    private static partial Regex IndexKey();

    [GeneratedRegex(@"/Length\s+\d+")]
    private static partial Regex LengthKey();
}
