using System.Windows.Media;

namespace NexusPdf.App.Desktop.Views;

/// <summary>
/// Шрифт значков для элементов, которые собираются в коде, — тот же, что
/// ресурс <c>IconFont</c> в разметке: вшитый «NexusPDF Icons»
/// (Fluent UI System Icons), коды — <see cref="NexusPdf.Ux.Icons"/>.
/// </summary>
internal static class IconFont
{
    public static FontFamily Family { get; } =
        new(new Uri("pack://application:,,,/NexusPdf;component/"), "./Assets/Fonts/#" + NexusPdf.Ux.Icons.FontFamilyName);
}
