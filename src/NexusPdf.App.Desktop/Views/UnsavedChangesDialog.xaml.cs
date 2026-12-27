using System.Windows;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.ViewModels;

namespace NexusPdf.App.Desktop.Views;

public enum UnsavedChangesResult
{
    Save,
    DontSave,
    Cancel,
}

public partial class UnsavedChangesDialog : Window
{
    private sealed class Row
    {
        public required DocumentViewModel Document { get; init; }
        public string Title => Document.Title;
        public string Location => Document.FilePath ?? "";
        public required Action Changed { get; init; }
        private bool _checked = true;
        public bool IsChecked
        {
            get => _checked;
            set { _checked = value; Changed(); }
        }
    }

    private UnsavedChangesResult _result = UnsavedChangesResult.Cancel;
    private readonly List<Row> _rows;

    private UnsavedChangesDialog(IReadOnlyList<DocumentViewModel> documents)
    {
        InitializeComponent();
        _rows = documents.Select(d => new Row { Document = d, Changed = UpdateExcluded }).ToList();
        if (_rows.Count == 1)
        {
            var row = _rows[0];
            SingleTitle.Text = row.Location.Length > 0 ? row.Location : row.Title;
            SingleTitle.Visibility = Visibility.Visible;
            DocScroll.Visibility = Visibility.Collapsed;
            SaveButton.Content = Loc.Get("Save");
        }
        else DocList.ItemsSource = _rows;
    }

    private void UpdateExcluded()
    {
        int count = _rows.Count(r => !r.IsChecked);
        Excluded.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Excluded.Text = Loc.F("UnsavedExcluded", count);
        SaveButton.IsEnabled = count < _rows.Count;
    }

    private bool ConfirmDiscard(IEnumerable<Row> rows) =>
        ConfirmDialog.Ask(this, Loc.Get("UnsavedTitle"), Loc.Get("SaveDiscardPrompt"),
            string.Join(Environment.NewLine, rows.Select(r => r.Title)), Loc.Get("DontSave"));

    private bool AcceptSelection()
    {
        if (_rows.All(r => !r.IsChecked)) return false;
        return _rows.All(r => r.IsChecked) || ConfirmDiscard(_rows.Where(r => !r.IsChecked));
    }

    public static (UnsavedChangesResult Result, IReadOnlyList<DocumentViewModel> ToSave) ShowForMany(
        Window? owner, IReadOnlyList<DocumentViewModel> documents)
    {
        var dialog = new UnsavedChangesDialog(documents) { Owner = owner };
        dialog.ShowDialog();
        var toSave = dialog._rows.Where(r => r.IsChecked).Select(r => r.Document).ToList();
        return (dialog._result, toSave);
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (!AcceptSelection()) return;
        _result = UnsavedChangesResult.Save;
        DialogResult = true;
    }

    private void OnDontSave(object sender, RoutedEventArgs e)
    {
        if (_rows.Count > 1 && !ConfirmDiscard(_rows)) return;
        _result = UnsavedChangesResult.DontSave;
        DialogResult = true;
    }
}
