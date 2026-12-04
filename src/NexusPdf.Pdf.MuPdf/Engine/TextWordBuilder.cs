using System.Text;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Знаки → слова для экспорта в Word и Excel.
///
/// Слово рвётся на пробеле, на переводе строки и там, где между соседними
/// знаками зазор больше доли кегля: в PDF пробел часто не печатают вовсе, а
/// просто сдвигают перо. Повёрнутый текст собирается вдоль СВОЕЙ оси: в шапках
/// форм подпись сплошь и рядом стоит вертикально, и по горизонтальному правилу
/// она рассыпалась бы на отдельные буквы. Правила — те же, что у прежнего
/// экспорта на PDFium; здесь они работают на рамках в координатах PDF.
/// </summary>
internal static class TextWordBuilder
{
    /// <summary>Доля кегля, которую занимает заглавная буква у обычного шрифта.</summary>
    private const double CapHeightShare = 0.72;

    private readonly record struct UserChar(
        char Value, double Left, double Bottom, double Right, double Top,
        float Size, int Font, uint Argb, double Angle, bool Separator);

    public static IReadOnlyList<PdfTextWord> Build(PageTextModel model, Affine pageToUser, CancellationToken ct)
    {
        if (model.Chars.Length == 0)
            return Array.Empty<PdfTextWord>();

        var chars = new UserChar[model.Chars.Length];
        for (var i = 0; i < chars.Length; i++)
        {
            var c = model.Chars[i];
            var (l, b, r, t) = pageToUser.ApplyRect(c.X0, c.Y0, c.X1, c.Y1);
            // Направление строки — в координатах PDF (ось Y вверх).
            var dx = c.DirX * pageToUser.A + c.DirY * pageToUser.C;
            var dy = c.DirX * pageToUser.B + c.DirY * pageToUser.D;
            var angle = Math.Atan2(dy, dx);
            if (angle < 0) angle += 2 * Math.PI;
            chars[i] = new UserChar(c.Value, l, b, r, t, c.Size, c.Font, c.Argb, angle,
                c.Generated || c.Value is '\0' or '\r' or '\n' or '\t' || char.IsWhiteSpace(c.Value));
        }

        var corrections = MeasureSizeCorrections(chars, model);
        var words = new List<PdfTextWord>();
        var pending = new StringBuilder();
        double left = 0, top = 0, right = 0, bottom = 0;
        double sizeSum = 0;
        int weightSum = 0, styled = 0;
        uint color = 0xFF000000;
        var font = string.Empty;
        double previousLeft = 0, previousRight = 0, previousTop = 0, previousBottom = 0;
        double previousSize = 0;
        var previousVertical = false;
        var quarters = 0;
        var open = false;

        void Flush()
        {
            if (!open) return;
            var text = pending.ToString();
            if (text.Length > 0 && right > left && top > bottom)
            {
                var nominal = styled > 0 ? sizeSum / styled : 0;
                if (nominal > 0 && corrections.TryGetValue(font, out var factor)) nominal *= factor;
                words.Add(new PdfTextWord(
                    text,
                    new PdfTextRect(left, top, right, bottom),
                    nominal,
                    styled > 0 ? (int)Math.Round((double)weightSum / styled) : 400,
                    color,
                    quarters,
                    font));
            }
            pending.Clear();
            open = false;
            sizeSum = 0;
            weightSum = 0;
            styled = 0;
        }

        for (var i = 0; i < chars.Length; i++)
        {
            if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
            var c = chars[i];
            if (c.Separator)
            {
                Flush();
                continue;
            }
            var size = c.Size;
            var vertical = Math.Abs(Math.Cos(c.Angle)) < 0.5;
            if (open)
            {
                var reference = Math.Max(size, previousSize);
                bool sameRun;
                double gap;
                if (vertical)
                {
                    sameRun = Math.Abs((c.Left + c.Right) / 2.0 - (previousLeft + previousRight) / 2.0)
                              <= Math.Max(1.0, reference * 0.5);
                    gap = Math.Max(c.Bottom - previousTop, previousBottom - c.Top);
                }
                else
                {
                    sameRun = Math.Abs((c.Top + c.Bottom) / 2.0 - (previousTop + previousBottom) / 2.0)
                              <= Math.Max(1.0, reference * 0.5);
                    // Зазор в обе стороны: письмо справа налево тоже слово.
                    gap = Math.Max(c.Left - previousRight, previousLeft - c.Right);
                }
                if (vertical != previousVertical || !sameRun || gap > Math.Max(0.8, reference * 0.45))
                    Flush();
            }
            if (!open)
            {
                (left, right, top, bottom) = (c.Left, c.Right, c.Top, c.Bottom);
                quarters = QuarterTurns(c.Angle);
                open = true;
            }
            else
            {
                left = Math.Min(left, c.Left);
                right = Math.Max(right, c.Right);
                top = Math.Max(top, c.Top);
                bottom = Math.Min(bottom, c.Bottom);
            }
            pending.Append(c.Value);
            if (size > 0)
            {
                sizeSum += size;
                weightSum += IsBold(model, c.Font) ? 700 : 400;
                styled++;
            }
            if (pending.Length == 1)
            {
                color = c.Argb == 0 || (c.Argb >> 24) == 0 ? 0xFF000000 : c.Argb | 0xFF000000;
                font = FontName(model, c.Font);
            }
            (previousLeft, previousRight, previousTop, previousBottom) = (c.Left, c.Right, c.Top, c.Bottom);
            previousVertical = vertical;
            previousSize = size > 0 ? size : previousSize;
        }
        Flush();
        return words;
    }

    private static bool IsBold(PageTextModel model, int font) =>
        font >= 0 && font < model.BoldFonts.Count && model.BoldFonts[font];

    private static string FontName(PageTextModel model, int font) =>
        font >= 0 && font < model.Fonts.Count ? CleanFontName(model.Fonts[font]) : "";

    /// <summary>
    /// Во сколько раз объявленный кегль расходится с настоящим размером букв —
    /// отдельно для каждого шрифта страницы. Бывают документы, где шрифт
    /// объявляет крупный кегль, а рисует внутри него мелкие буквы, и экспорт
    /// в Word ставил бы шрифт вдвое крупнее оригинала. Меряется по буквам с
    /// предсказуемой высотой (заглавные латинские и строчные с верхним выносом),
    /// медианой. Поправка только уменьшает.
    /// </summary>
    private static Dictionary<string, double> MeasureSizeCorrections(UserChar[] chars, PageTextModel model)
    {
        const string ascenders = "bdfhklt";
        var samples = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        foreach (var c in chars)
        {
            if (c.Separator || c.Value > 0x7F) continue;
            var tall = c.Value is >= 'A' and <= 'Z' || ascenders.IndexOf(c.Value) >= 0;
            if (!tall || c.Size <= 0) continue;
            var vertical = Math.Abs(Math.Cos(c.Angle)) < 0.5;
            var height = vertical ? c.Right - c.Left : c.Top - c.Bottom;
            if (height <= 0) continue;
            var name = FontName(model, c.Font);
            if (!samples.TryGetValue(name, out var list)) samples[name] = list = [];
            list.Add(height / c.Size);
        }
        var corrections = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (name, list) in samples)
        {
            if (list.Count < 5) continue; // меньше пяти замеров — случайность
            list.Sort();
            var median = list[list.Count / 2];
            if (median <= 0) continue;
            var factor = median / CapHeightShare;
            if (factor >= 0.85) continue; // обычный разброс шрифтов
            corrections[name] = Math.Max(factor, 0.25);
        }
        return corrections;
    }

    /// <summary>
    /// Угол направления строки (в координатах PDF, против часовой) → четверть
    /// поворота: 1 — текст читается снизу вверх, 3 — сверху вниз. Наклонный
    /// текст, не попавший в четверть с запасом 15°, считается обычным.
    /// </summary>
    internal static int QuarterTurns(double angle)
    {
        if (double.IsNaN(angle)) return 0;
        var quarter = (int)Math.Round(angle / (Math.PI / 2.0));
        var exact = Math.Abs(angle - quarter * Math.PI / 2.0);
        if (exact > Math.PI / 12.0) return 0;
        return quarter & 3;
    }

    /// <summary>
    /// Имя шрифта в человеческом виде: без метки подмножества («ABCDEF+»), без
    /// хвоста начертания («,Bold», «-BoldMT») и с пробелами между словами —
    /// так шрифт зовут в Word.
    /// </summary>
    internal static string CleanFontName(string name)
    {
        var plus = name.IndexOf('+');
        if (plus == 6) name = name[(plus + 1)..];
        var comma = name.IndexOf(',');
        if (comma > 0) name = name[..comma];
        var dash = name.IndexOf('-');
        if (dash > 0) name = name[..dash];
        name = name.Trim();
        if (name.Length == 0 || name.Contains(' ')) return name;
        var result = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1]))
                result.Append(' ');
            result.Append(name[i]);
        }
        return result.ToString();
    }
}
