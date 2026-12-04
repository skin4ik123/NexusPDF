using System.Text;

namespace NexusPdf.Pdf.MuPdf.Engine;

internal enum ContentTokenKind
{
    Number,
    Name,
    String,
    HexString,
    ArrayStart,
    ArrayEnd,
    DictStart,
    DictEnd,
    /// <summary>Ключевое слово: оператор или true/false/null.</summary>
    Keyword,
    /// <summary>Встроенное изображение целиком: от BI до EI включительно.</summary>
    InlineImage,
}

internal readonly record struct ContentToken(ContentTokenKind Kind, int Start, int End)
{
    public int Length => End - Start;
}

/// <summary>Одна операция потока содержимого: операнды и оператор, с границами в байтах.</summary>
internal readonly record struct ContentOperation(string Operator, int Start, int End, ContentToken[] Operands);

/// <summary>
/// Лексер потока содержимого страницы (PDF 32000, 7.2 и 8.9.7).
///
/// Свой, а не нативный: правке страницы нужны точные границы каждой операции
/// в байтах (вырезать объекты блока, не трогая соседей) и аккуратный проход
/// по встроенным изображениям, двоичные данные которых могут содержать что
/// угодно — в том числе байты, похожие на операторы.
/// </summary>
internal static class PdfContentLexer
{
    private static bool IsWhite(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

    private static bool IsDelimiter(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'['
        or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';

    private static bool IsRegular(byte b) => !IsWhite(b) && !IsDelimiter(b);

    public static IEnumerable<ContentToken> Tokens(byte[] data)
    {
        var i = 0;
        while (true)
        {
            var token = Next(data, ref i);
            if (token == null)
                yield break;
            yield return token.Value;
        }
    }

    /// <summary>Операции потока; операнды без оператора в конце потока отбрасываются.</summary>
    public static IEnumerable<ContentOperation> Operations(byte[] data)
    {
        var operands = new List<ContentToken>();
        var start = -1;
        var depth = 0; // вложенность массивов и словарей операндов
        var i = 0;
        while (true)
        {
            var next = Next(data, ref i);
            if (next == null)
                yield break;
            var token = next.Value;
            if (start < 0)
                start = token.Start;
            switch (token.Kind)
            {
                case ContentTokenKind.ArrayStart:
                case ContentTokenKind.DictStart:
                    depth++;
                    operands.Add(token);
                    continue;
                case ContentTokenKind.ArrayEnd:
                case ContentTokenKind.DictEnd:
                    depth = Math.Max(0, depth - 1);
                    operands.Add(token);
                    continue;
                case ContentTokenKind.InlineImage:
                    yield return new ContentOperation("BI", start, token.End, [.. operands, token]);
                    operands.Clear();
                    start = -1;
                    continue;
                case ContentTokenKind.Keyword when depth == 0 && !IsValueKeyword(data, token):
                    yield return new ContentOperation(Text(data, token), start, token.End, [.. operands]);
                    operands.Clear();
                    start = -1;
                    continue;
                default:
                    operands.Add(token);
                    continue;
            }
        }
    }

    private static bool IsValueKeyword(byte[] data, ContentToken token)
    {
        var span = data.AsSpan(token.Start, token.Length);
        return span.SequenceEqual("true"u8) || span.SequenceEqual("false"u8) || span.SequenceEqual("null"u8);
    }

    public static string Text(byte[] data, ContentToken token) =>
        Encoding.Latin1.GetString(data, token.Start, token.Length);

    /// <summary>
    /// Сколько q останутся незакрытыми к концу потока. Лишние Q (их хватает в
    /// реальных файлах) не уводят счёт в минус — читатели их пропускают.
    /// </summary>
    public static int UnclosedSaves(byte[] data)
    {
        var depth = 0;
        foreach (var token in Tokens(data))
        {
            if (token.Kind != ContentTokenKind.Keyword || token.Length != 1)
                continue;
            var b = data[token.Start];
            if (b == (byte)'q')
                depth++;
            else if (b == (byte)'Q' && depth > 0)
                depth--;
        }
        return depth;
    }

    private static ContentToken? Next(byte[] data, ref int i, bool inlineImages = true)
    {
        while (i < data.Length)
        {
            var b = data[i];
            if (IsWhite(b))
            {
                i++;
                continue;
            }
            if (b == (byte)'%')
            {
                while (i < data.Length && data[i] != 10 && data[i] != 13)
                    i++;
                continue;
            }
            break;
        }
        if (i >= data.Length)
            return null;

        var start = i;
        var c = data[i];
        switch (c)
        {
            case (byte)'(':
                i = SkipLiteralString(data, i);
                return new ContentToken(ContentTokenKind.String, start, i);
            case (byte)'<' when i + 1 < data.Length && data[i + 1] == (byte)'<':
                i += 2;
                return new ContentToken(ContentTokenKind.DictStart, start, i);
            case (byte)'<':
                i++;
                while (i < data.Length && data[i] != (byte)'>')
                    i++;
                i = Math.Min(data.Length, i + 1);
                return new ContentToken(ContentTokenKind.HexString, start, i);
            case (byte)'>' when i + 1 < data.Length && data[i + 1] == (byte)'>':
                i += 2;
                return new ContentToken(ContentTokenKind.DictEnd, start, i);
            case (byte)'[':
                i++;
                return new ContentToken(ContentTokenKind.ArrayStart, start, i);
            case (byte)']':
                i++;
                return new ContentToken(ContentTokenKind.ArrayEnd, start, i);
            case (byte)'/':
                i++;
                while (i < data.Length && IsRegular(data[i]))
                    i++;
                return new ContentToken(ContentTokenKind.Name, start, i);
            case (byte)'{' or (byte)'}' or (byte)')' or (byte)'>':
                // Мусор вне строк: пропускается как отдельный знак-ключевое слово,
                // которого не существует, — читатели поступают так же.
                i++;
                return new ContentToken(ContentTokenKind.Keyword, start, i);
        }

        while (i < data.Length && IsRegular(data[i]))
            i++;
        var length = i - start;
        if (IsNumber(data, start, length))
            return new ContentToken(ContentTokenKind.Number, start, i);
        // Внутри словаря встроенного изображения BI — просто слово: иначе
        // поток «BI BI BI…» из злонамеренного файла уводил бы разбор в
        // рекурсию без дна и ронял процесс переполнением стека.
        if (inlineImages && length == 2 && data[start] == (byte)'B' && data[start + 1] == (byte)'I')
        {
            i = SkipInlineImage(data, i);
            return new ContentToken(ContentTokenKind.InlineImage, start, i);
        }
        return new ContentToken(ContentTokenKind.Keyword, start, i);
    }

    private static bool IsNumber(byte[] data, int start, int length)
    {
        var digits = false;
        for (var k = 0; k < length; k++)
        {
            var b = data[start + k];
            if (b is >= (byte)'0' and <= (byte)'9')
                digits = true;
            else if (!(b == (byte)'.' || ((b == (byte)'-' || b == (byte)'+') && k == 0)))
                return false;
        }
        return digits;
    }

    private static int SkipLiteralString(byte[] data, int i)
    {
        var depth = 0;
        for (; i < data.Length; i++)
        {
            var b = data[i];
            if (b == (byte)'\\')
            {
                i++;
                continue;
            }
            if (b == (byte)'(')
                depth++;
            else if (b == (byte)')' && --depth == 0)
                return i + 1;
        }
        return data.Length;
    }

    /// <summary>
    /// Конец встроенного изображения. Данные после ID двоичные, длины в
    /// словаре чаще всего нет, поэтому конец — первый EI, окружённый
    /// пробельными знаками, за которым идёт что-то похожее на поток операций.
    /// </summary>
    private static int SkipInlineImage(byte[] data, int i)
    {
        // До ID — словарь изображения обычными лексемами (без вложенных BI).
        while (true)
        {
            var token = Next(data, ref i, inlineImages: false);
            if (token == null)
                return data.Length;
            var t = token.Value;
            if (t.Kind == ContentTokenKind.Keyword && t.Length == 2 &&
                data[t.Start] == (byte)'I' && data[t.Start + 1] == (byte)'D')
                break;
        }
        if (i < data.Length && IsWhite(data[i]))
            i++; // один пробельный знак после ID — часть синтаксиса
        for (var k = i; k + 1 < data.Length; k++)
        {
            if (data[k] != (byte)'E' || data[k + 1] != (byte)'I')
                continue;
            var before = k == 0 || IsWhite(data[k - 1]);
            var after = k + 2 >= data.Length || IsWhite(data[k + 2]) || IsDelimiter(data[k + 2]);
            if (before && after && LooksLikeContentAfter(data, k + 2))
                return k + 2;
        }
        return data.Length;
    }

    /// <summary>После EI в пределах нескольких лексем — только текст потока операций.</summary>
    private static bool LooksLikeContentAfter(byte[] data, int from)
    {
        var end = Math.Min(data.Length, from + 32);
        for (var k = from; k < end; k++)
        {
            var b = data[k];
            if (b > 126 || (b < 32 && !IsWhite(b)))
                return false;
        }
        return true;
    }
}
