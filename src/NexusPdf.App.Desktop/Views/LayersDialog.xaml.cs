using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.App.Desktop.Views;

/// <summary>
/// Слои документа. Флажок сразу переключает слой в открытой вкладке; по
/// кнопке «Сохранить копию» видимость записывается в конфигурацию
/// /OCProperties по умолчанию — получается ОБЫЧНЫЙ PDF, который открывается
/// везде уже с нужными слоями. Содержимое выключенных слоёв остаётся в
/// файле — это не вымарывание, и в подсказке про это сказано прямо.
/// </summary>
public partial class LayersDialog : Window
{
    public sealed partial class Row : ObservableObject
    {
        public Row(PdfLayer layer)
        {
            Reference = layer.Reference;
            Name = layer.Name;
            IsVisible = layer.IsVisible;
        }

        public string Reference { get; }
        public string Name { get; }

        [ObservableProperty]
        private bool _isVisible;
    }

    private LayersDialog() => InitializeComponent();

    /// <summary>
    /// Показывает слои; каждый щелчок по флажку сразу уходит в
    /// <paramref name="apply"/> (только изменённый слой — переключения
    /// выполняются по очереди). Возвращает видимость для копии файла, если
    /// выбрано «Сохранить копию», иначе null.
    /// </summary>
    public static IReadOnlyDictionary<string, bool>? Choose(Window? owner, IReadOnlyList<PdfLayer> layers,
        bool canSaveCopy, Func<IReadOnlyDictionary<string, bool>, Task> apply)
    {
        var dialog = new LayersDialog();
        if (owner is { IsLoaded: true })
            dialog.Owner = owner;
        var rows = layers.Select(l => new Row(l)).ToList();
        foreach (var row in rows)
        {
            row.PropertyChanged += async (_, e) =>
            {
                if (e.PropertyName != nameof(Row.IsVisible))
                    return;
                try
                {
                    await apply(new Dictionary<string, bool>(StringComparer.Ordinal) { [row.Reference] = row.IsVisible });
                }
                catch (Exception ex)
                {
                    Serilog.Log.Error(ex, "Слой {Name} не переключён", row.Name);
                    ErrorDialog.Show(dialog.IsLoaded ? dialog : owner, Localization.Loc.Get("LayersTitle"), ex.Message, ex.ToString());
                }
            };
        }
        dialog.List.ItemsSource = rows;
        dialog.SaveButton.IsEnabled = canSaveCopy;
        dialog.SaveNote.Visibility = canSaveCopy ? Visibility.Collapsed : Visibility.Visible;
        if (dialog.ShowDialog() != true)
            return null;
        return rows.ToDictionary(r => r.Reference, r => r.IsVisible);
    }

    private void OnSave(object sender, RoutedEventArgs e) => DialogResult = true;
}
