using System.Windows.Media;

namespace NexusPdf.App.Desktop.Views;

/// <summary>
/// Шрифт значков для элементов, которые собираются в коде, — тот же, что
/// ресурс <c>IconFont</c> в разметке: Segoe Fluent Icons на Windows 11,
/// Segoe MDL2 Assets на Windows 10.
/// </summary>
internal static class IconFont
{
    public static FontFamily Family { get; } = new("Segoe Fluent Icons, Segoe MDL2 Assets");
}
