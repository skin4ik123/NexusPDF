using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.Export;

namespace NexusPdf.App.Desktop.Views;

public partial class ExcelReviewDialog : Window
{
    private sealed class Entry(ExcelColumnReview review)
    {
        public ExcelColumn Key => review.Key;
        public int Choice { get; set; }
        public string Label => Loc.F("ExcelColumnLabel", Key.Sheet + 1, Key.Table + 1,
            XlsxExporter.ColumnName(Key.Column), review.Count) +
            (review.Heading.Length is > 0 and <= 70 && review.Heading != review.Example
                ? " · " + review.Heading : "");
        public string Example => review.Example;
        public string Values => Loc.F("ExcelValues", review.WithComma, review.WithDot);
    }

    private readonly List<Entry> _rows;
    private ExcelReviewDialog(IReadOnlyList<ExcelColumnReview> columns)
    {
        InitializeComponent();
        Summary.Text = Loc.F("ExcelReviewCount", columns.Sum(c => c.Count), columns.Count);
        Rows.ItemsSource = _rows = columns.Select(c => new Entry(c)).ToList();
    }

    public static IReadOnlyDictionary<ExcelColumn, bool?>? Choose(Window? owner, IReadOnlyList<ExcelColumnReview> columns)
    {
        var dialog = new ExcelReviewDialog(columns);
        if (owner is { IsLoaded: true }) dialog.Owner = owner;
        if (dialog.ShowDialog() != true) return null;
        return dialog._rows.ToDictionary(r => r.Key, r => r.Choice switch
        {
            1 => (bool?)true, 2 => false, _ => null,
        });
    }

    // Шаблон хранит только позиции и настройки, без заголовков, имён PDF и значений.
    // Не применять его молча к документу с другим расположением спорных столбцов.
    private sealed record Rule(ExcelColumn Key, int Choice);

    private void OnLoadTemplate(object sender, RoutedEventArgs e)
    {
        var file = new OpenFileDialog { Filter = "NexusPDF (*.json)|*.json" };
        if (file.ShowDialog(this) != true) return;
        try
        {
            using var input = File.OpenRead(file.FileName);
            if (input.Length > 4 * 1024 * 1024) throw new InvalidDataException();
            var rules = JsonSerializer.Deserialize<Rule[]>(input);
            if (rules == null || rules.Length != _rows.Count ||
                rules.Where((r, i) => r == null || r.Key != _rows[i].Key || r.Choice is < 0 or > 2).Any())
                throw new InvalidDataException();
            for (var i = 0; i < rules.Length; i++) _rows[i].Choice = rules[i].Choice;
            Rows.Items.Refresh();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            MessageBox.Show(this, Loc.Get("ExcelLoadError"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnSaveTemplate(object sender, RoutedEventArgs e)
    {
        var file = new SaveFileDialog { Filter = "NexusPDF (*.json)|*.json", DefaultExt = ".json" };
        if (file.ShowDialog(this) != true || !file.FileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return;
        using var destination = Services.OutputReservation.TryAcquire(this, file.FileName);
        if (destination == null) return;
        try
        {
            var data = JsonSerializer.Serialize(_rows.Select(row => new Rule(row.Key, row.Choice)));
            await NexusPdf.Infrastructure.SafeFileReplace.WriteAndReplaceAsync(file.FileName,
                tmp => File.WriteAllTextAsync(tmp, data), _ => Task.CompletedTask, keepBackup: false, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (!IsLoaded) return;
            MessageBox.Show(this, Loc.Get("ExcelSaveError"), Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnAccept(object sender, RoutedEventArgs e) => DialogResult = true;
}
