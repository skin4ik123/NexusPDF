using System.Globalization;
using System.Text;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Показ строки с новым текстом — тем же шрифтом и с прежней разрядкой.
///
/// Строка в PDF — это не только буквы: между ними стоят сдвиги (массив TJ).
/// Ими записаны кернинг, выключка по ширине, а у TeX — и сами промежутки между
/// словами: пробелов-букв в таких шрифтах нет вовсе. Поэтому строка не
/// пишется заново целиком: начало и конец, которые человек не трогал, берутся
/// из исходного показа как есть, со всеми сдвигами, и заново кодируется только
/// изменённая середина. Правка одного слова не сдвигает остальные.
/// </summary>
internal static class MuPdfTextReshow
{
    /// <summary>Промежуток между словами, если в строке не с чего взять образец (1/1000 кегля).</summary>
    private const double DefaultGap = 300;

    /// <summary>Пробел-буква уже этого (1/1000 кегля) пробелом не считается: в урезанном шрифте от него осталась пустышка.</summary>
    private const double MinSpaceGlyphWidth = 100;

    /// <summary>
    /// Кусок показа: буква (её код и что она значит) или сдвиг. У сдвига,
    /// который на странице выглядит промежутком между словами, Unicode — пробел:
    /// так он виден в поле правки и так же находится в новом тексте.
    /// </summary>
    internal readonly record struct Item(byte[]? Code, string Unicode, double Advance, string Number);

    /// <summary>Готовый показ: операнд TJ и продвижение точки текста вдоль письма (в пространстве текста).</summary>
    internal sealed class Plan
    {
        private readonly List<Item> _items;

        internal Plan(List<Item> items, double advance)
        {
            _items = items;
            Advance = advance;
        }

        public double Advance { get; }

        /// <summary>Оператор показа; <paramref name="tail"/> — добавочный сдвиг после строки (1/1000 кегля).</summary>
        public string Show(double tail = 0)
        {
            var ops = new StringBuilder("[");
            var open = false;
            foreach (var item in _items)
            {
                if (item.Code is { } code)
                {
                    if (!open)
                        ops.Append('<');
                    open = true;
                    ops.Append(Convert.ToHexString(code));
                    continue;
                }
                if (open)
                    ops.Append('>');
                open = false;
                ops.Append(' ').Append(item.Number).Append(' ');
            }
            if (open)
                ops.Append('>');
            if (Math.Abs(tail) > 1e-6)
                ops.Append(' ').Append(MuPdfContent.Num(tail));
            return ops.Append("] TJ").ToString();
        }
    }

    /// <summary>
    /// Показ нового текста шрифтом объекта. Новый текст понимается относительно
    /// текста для правки (<see cref="NexusPdf.Pdf.Abstractions.TextBlocks.PageTextObject.EditText"/>):
    /// буквы показа и пробелы на месте промежутков, записанных сдвигом. null —
    /// в шрифте нет каких-то из добавленных букв (или шрифт не разобран):
    /// тогда строку пишет другой шрифт.
    /// </summary>
    public static Plan? Build(ContentObject obj, string newText)
    {
        var text = obj.Text!;
        if (text.Font is not { } font)
            return null;
        var items = Items(obj);

        // Начало строки, оставшееся как было.
        var (prefix, from) = (0, 0);
        for (int i = 0, at = 0; i < items.Count; i++)
        {
            var unicode = items[i].Unicode;
            if (unicode.Length == 0)
                continue; // сдвиг без буквы — остаётся со следующей буквой
            if (at + unicode.Length > newText.Length || string.CompareOrdinal(newText, at, unicode, 0, unicode.Length) != 0)
                break;
            at += unicode.Length;
            (prefix, from) = (i + 1, at);
        }
        // Сдвиг перед первой буквой ставит начало строки — он остаётся при любой правке.
        while (prefix < items.Count && items[prefix].Unicode.Length == 0 && items.Take(prefix).All(i => i.Unicode.Length == 0))
            prefix++;

        // Конец строки, оставшийся как был (не заходя на начало).
        var (suffix, to) = (items.Count, newText.Length);
        for (int i = items.Count - 1, at = newText.Length; i >= prefix; i--)
        {
            var unicode = items[i].Unicode;
            if (unicode.Length == 0)
                continue;
            if (at - unicode.Length < from || string.CompareOrdinal(newText, at - unicode.Length, unicode, 0, unicode.Length) != 0)
                break;
            at -= unicode.Length;
            (suffix, to) = (i, at);
        }

        var result = new List<Item>(items.Count + (to - from));
        result.AddRange(items.Take(prefix));
        var middle = newText[from..to];
        var untouched = middle.Length == 0 && items.Skip(prefix).Take(suffix - prefix).All(i => i.Unicode.Length == 0);
        if (untouched)
        {
            // Между началом и концом только сдвиги — кернинг соседних букв; он остаётся.
            result.AddRange(items.Skip(prefix).Take(suffix - prefix));
        }
        else if (Encode(font, text, items, middle) is { } encoded)
        {
            result.AddRange(encoded);
        }
        else
        {
            return null;
        }
        result.AddRange(items.Skip(suffix));
        return new Plan(result, result.Sum(i => i.Advance));
    }

    /// <summary>Новые буквы: кодами шрифта; пробел, которого в шрифте нет, — сдвигом, как в самой строке.</summary>
    private static List<Item>? Encode(MuPdfContentFont font, ContentText text, List<Item> items, string middle)
    {
        var encoded = new List<Item>(middle.Length);
        var vertical = font.WMode == 1;
        foreach (var rune in middle.EnumerateRunes())
        {
            var letter = rune.ToString();
            var glyph = font.EncodeRune(letter) is { } code && font.Decode(code) is [var single] ? (code, single) : ((byte[], ContentGlyph)?)null;
            if (Rune.IsWhiteSpace(rune) && !vertical && (glyph == null || glyph.Value.Item2.Width < MinSpaceGlyphWidth))
            {
                var gap = Gap(items);
                encoded.Add(new Item(null, " ", gap / 1000.0 * text.Size * text.Th, MuPdfContent.Num(-gap)));
                continue;
            }
            if (glyph is not var (bytes, shown))
                return null;
            encoded.Add(new Item(bytes, letter, Advance(text, shown, vertical), ""));
        }
        return encoded;
    }

    /// <summary>Ширина промежутка между словами этой строки (1/1000 кегля): медиана уже стоящих в ней.</summary>
    private static double Gap(List<Item> items)
    {
        var gaps = items.Where(i => i.Code == null && i.Unicode == " ")
            .Select(i => -double.Parse(i.Number, NumberStyles.Float, CultureInfo.InvariantCulture)).Order().ToList();
        return gaps.Count > 0 ? gaps[gaps.Count / 2] : DefaultGap;
    }

    private static double Advance(ContentText text, ContentGlyph glyph, bool vertical)
    {
        var space = glyph.WordSpace ? text.Tw : 0;
        return vertical
            ? glyph.VerticalAdvance / 1000.0 * text.Size + text.Tc + space
            : (glyph.Width / 1000.0 * text.Size + text.Tc + space) * text.Th;
    }

    /// <summary>Исходный показ по кускам, в порядке записи.</summary>
    private static List<Item> Items(ContentObject obj)
    {
        var text = obj.Text!;
        var items = new List<Item>();
        if (text.Font is not { } font || obj.End > text.Source.Length || obj.Start < 0 || obj.End <= obj.Start)
            return items;
        var slice = text.Source[obj.Start..obj.End];
        var operation = PdfContentLexer.Operations(slice).FirstOrDefault();
        if (operation.Operands is not { } operands)
            return items;
        var vertical = font.WMode == 1;

        void Letters(ContentToken token)
        {
            var bytes = PdfContentValues.StringBytes(slice, token);
            var at = 0;
            foreach (var glyph in font.Decode(bytes))
            {
                items.Add(new Item(bytes[at..(at + glyph.CodeLength)], glyph.Unicode, Advance(text, glyph, vertical), ""));
                at += glyph.CodeLength;
            }
        }

        if (operation.Operator == "TJ")
        {
            // Какой сдвиг считать промежутком между словами — правило то же, что у модели (SpaceAfter).
            var (letters, lastGap) = (0, -1);
            foreach (var token in operands)
            {
                if (token.Kind is ContentTokenKind.String or ContentTokenKind.HexString)
                {
                    var before = items.Count;
                    Letters(token);
                    for (var i = before; i < items.Count; i++)
                        letters += items[i].Unicode.Length;
                }
                else if (token.Kind == ContentTokenKind.Number)
                {
                    var number = PdfContentValues.Number(slice, token);
                    var adjust = -number / 1000.0 * text.Size;
                    var gap = !vertical && adjust >= MuPdfContentModel.GapAsSpaceEm * Math.Abs(text.Size) && letters > 0 && lastGap != letters;
                    if (gap)
                        lastGap = letters;
                    items.Add(new Item(null, gap ? " " : "", vertical ? adjust : adjust * text.Th, MuPdfContent.Num(number)));
                }
            }
        }
        else
        {
            var last = operands.LastOrDefault(t => t.Kind is ContentTokenKind.String or ContentTokenKind.HexString);
            if (last.Kind is ContentTokenKind.String or ContentTokenKind.HexString)
                Letters(last);
        }

        // Промежуток показывается пробелом, только когда он разделяет буквы:
        // рядом с настоящим пробелом и на краю строки это просто сдвиг.
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].Code != null || items[i].Unicode != " ")
                continue;
            var before = Neighbour(items, i, -1);
            var after = Neighbour(items, i, 1);
            if (before.Length == 0 || after.Length == 0 || char.IsWhiteSpace(before[^1]) || char.IsWhiteSpace(after[0]))
                items[i] = items[i] with { Unicode = "" };
        }
        return items;
    }

    /// <summary>Ближайшая буква слева (-1) или справа (1); пусто — её нет.</summary>
    private static string Neighbour(List<Item> items, int index, int step)
    {
        for (var i = index + step; i >= 0 && i < items.Count; i += step)
        {
            if (items[i].Code != null && items[i].Unicode.Length > 0)
                return items[i].Unicode;
        }
        return "";
    }
}
