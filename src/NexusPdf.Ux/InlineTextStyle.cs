using System.Globalization;

namespace NexusPdf.Ux;

/// <summary>
/// Что человек поменял в оформлении строки при правке на месте. Незаданное
/// значит «оставить как было»: пустая гарнитура, null у начертания, 0 у кегля
/// и цвета. Строка, у которой ничего не меняли, остаётся при шрифте документа.
/// </summary>
public sealed record InlineStyleChoice(string FontFamily, bool? Bold, bool? Italic, double FontSizePt, uint ColorArgb)
{
    public static readonly InlineStyleChoice Keep = new("", null, null, 0, 0);

    public bool Changed => FontFamily.Length > 0 || Bold != null || Italic != null || FontSizePt > 0 || ColorArgb != 0;
}

/// <summary>
/// Решение редактора строки: что из показанного на панели оформления
/// действительно изменили. Сравнение с исходной строкой — здесь, а не в
/// окне: от него зависит, останется ли строка при своём шрифте.
/// </summary>
public static class InlineTextStyle
{
    /// <summary>Кегль, который можно ввести.</summary>
    public const double MinSizePt = 1;
    public const double MaxSizePt = 1000;

    /// <summary>Меньшую разницу кегля поле показывает тем же числом — это не правка.</summary>
    private const double SizeTolerancePt = 0.05;

    /// <param name="originalFont">Имя шрифта строки в документе («ABCDEF+Arial-BoldMT»).</param>
    /// <param name="pickedFamily">Выбранная гарнитура; пустая — «оставить».</param>
    /// <param name="sizeText">Что стоит в поле кегля.</param>
    public static InlineStyleChoice Resolve(
        string originalFont, bool originalBold, bool originalItalic, double originalSizePt, uint originalColor,
        string pickedFamily, bool bold, bool italic, string sizeText, uint color, CultureInfo culture)
    {
        var family = pickedFamily.Trim();
        var newFamily = family.Length > 0 && !SameFamily(originalFont, family);
        var newFace = bold != originalBold || italic != originalItalic;

        var size = 0.0;
        if (ParseSize(sizeText, culture) is { } typed && Math.Abs(typed - originalSizePt) > SizeTolerancePt)
            size = typed;

        return new InlineStyleChoice(
            newFamily ? family : "",
            newFamily || newFace ? bold : null,
            newFamily || newFace ? italic : null,
            size,
            color != originalColor ? color : 0);
    }

    /// <summary>Кегль из поля ввода; null — не число или вне допустимого.</summary>
    public static double? ParseSize(string text, CultureInfo culture)
    {
        var trimmed = text.Trim();
        if (!double.TryParse(trimmed, NumberStyles.Float, culture, out var value) &&
            !double.TryParse(trimmed.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            return null;
        return value is >= MinSizePt and <= MaxSizePt ? value : null;
    }

    /// <summary>
    /// Та же ли это гарнитура, что у шрифта документа: «Times New Roman» и
    /// «ABCDEF+TimesNewRomanPS-BoldMT» — одна. Тогда строка остаётся при шрифте
    /// документа, а не переписывается установленным.
    /// </summary>
    public static bool SameFamily(string documentFont, string family)
    {
        var name = Letters(BaseName(documentFont));
        var wanted = Letters(family);
        if (wanted.Length == 0 || name.Length == 0)
            return false;
        if (!name.StartsWith(wanted, StringComparison.OrdinalIgnoreCase))
            return false;
        // «Arial» — не «Arial Narrow»: после гарнитуры в имени допустимы только
        // слова начертания и приставки PostScript.
        var rest = name[wanted.Length..];
        foreach (var word in FaceWords)
            rest = rest.Replace(word, "", StringComparison.OrdinalIgnoreCase);
        return rest.Length == 0;
    }

    private static readonly string[] FaceWords =
    [
        "Regular", "Roman", "Normal", "Book", "Bold", "Italic", "Oblique", "Semibold", "Demi", "Medium",
        "PSMT", "PS", "MT",
    ];

    /// <summary>Имя без метки подмножества («ABCDEF+»).</summary>
    private static string BaseName(string font) =>
        font.Length > 7 && font[6] == '+' ? font[7..] : font;

    private static string Letters(string text) =>
        string.Concat(text.Where(char.IsLetterOrDigit));
}
