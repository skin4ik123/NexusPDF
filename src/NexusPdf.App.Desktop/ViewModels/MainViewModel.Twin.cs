using NexusPdf.App.Desktop.Views;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private TwinWindow? _twin;
    public void ToggleTwin()
    {
        if (_twin is { } previous)
        {
            bool same = ReferenceEquals(previous.Document, ActiveDocument);
            previous.Close();
            if (same) return;
        }
        if (ActiveDocument is not { PageCount: > 0 } document || OwnerWindow is not { IsLoaded: true } owner) return;
        var window = new TwinWindow(this, document) { Owner = owner };
        _twin = window;
        window.Closed += (_, _) => _twin = null;
        window.Show();
    }
}
