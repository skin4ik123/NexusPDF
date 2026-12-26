using System.Globalization;

namespace NexusPdf.Ux;

/// <summary>Ввод в центре печати. Ошибочный текст нельзя молча заменить одной копией.</summary>
public static class PrintCopyCount
{
    public const int Maximum = 999;

    public static int? Parse(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        && value is >= 1 and <= Maximum ? value : null;

    public static int Step(string text, bool increase) =>
        Parse(text) is int count ? Math.Clamp(count + (increase ? 1 : -1), 1, Maximum) : 1;
}
