using System.Windows;
using CommunityToolkit.Mvvm.Input;
using NexusPdf.App.Desktop.Views;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private WorkspaceSearchWindow? _workspaceSearch;

    [RelayCommand]
    private void SearchWorkspace()
    {
        if (ClosingWindow) return;
        if (_workspaceSearch == null)
        {
            _workspaceSearch = new WorkspaceSearchWindow(this, _services) { Owner = OwnerWindow };
            _workspaceSearch.Closed += (_, _) => _workspaceSearch = null;
        }
        if (_workspaceSearch.WindowState == WindowState.Minimized) _workspaceSearch.WindowState = WindowState.Normal;
        _workspaceSearch.ShowSearch(ActiveDocument is { IsFindVisible: true } doc ? doc.FindQuery : null);
    }
}
