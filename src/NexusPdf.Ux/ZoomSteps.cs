using System.Globalization;

namespace NexusPdf.Ux;

/// <summary>Manual reader zoom. Fitting and continuous pinch gestures do not use the step stop.</summary>
public static class ZoomSteps
{
    public static IReadOnlyList<int> Presets { get; } =
        [25, 50, 75, 100, 125, 150, 175, 200, 300, 400, 600, 800];

    public static double Clamp(double zoom) =>
        Math.Clamp(zoom, TouchGestures.MinZoom, TouchGestures.MaxZoom);

    public static double Next(double current, bool increase, double factor = 1.15)
    {
        var next = increase ? current * factor : current / factor;
        // A step that rounds to 100% must also be exactly 1:1. Starting at 1:1
        // always leaves the stop on the very next wheel click or button press.
        if ((current < 1 && next >= 1) || (current > 1 && next <= 1) || Math.Round(next * 100) == 100)
            return 1;
        return Clamp(next);
    }

    public static bool TryParsePercent(string? text, out double zoom)
    {
        zoom = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var number = text.Trim();
        if (number.EndsWith('%')) number = number[..^1].TrimEnd();
        // Accept the decimal key from either keyboard layout, never thousands separators.
        if (!double.TryParse(number.Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var percent) || !double.IsFinite(percent) ||
            percent < 100 * TouchGestures.MinZoom || percent > 100 * TouchGestures.MaxZoom)
            return false;

        zoom = Math.Round(percent, 2, MidpointRounding.AwayFromZero) / 100;
        return true;
    }
}
