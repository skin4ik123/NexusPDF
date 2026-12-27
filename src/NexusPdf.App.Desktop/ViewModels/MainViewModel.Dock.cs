using NexusPdf.Ux;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private double _dockWindowWidth = 1080;
    private string _dock = "Properties";
    private double Spare => _dockWindowWidth - (ShowToolRail ? 90 : 0) - 44 - 36 - 320;
    public double SideLimit => Math.Max(100, Spare - 232);
    private double Sidebar => ShowSidePanel ? Math.Min(SideLimit, SidePanelWidth) : 0;
    public double DockLimit => Math.Max(178, Spare - Sidebar);
    public int StartColumns => _dockWindowWidth < 950 ? 1 : 2;
    public bool ShowDockTabs => _dockWindowWidth < 1100 || (Panels.Properties ? PropertiesPanelWidth : 0) +
        (Panels.Tools ? ToolsPanelWidth : 0) + (Panels.Comments ? CommentsPanelWidth : 0) > DockLimit;
    public bool ShowCommentsDock => Panels.Comments && CanShowDock("Comments");

    private bool CanShowDock(string which)
    {
        if (!ShowDockTabs) return true;
        if (Enum.TryParse<UiPanel>(_dock, out var p) && Panels.IsVisible(p)) return which == _dock;
        return which == (Panels.Properties ? "Properties" : Panels.Tools ? "Tools" : "Comments");
    }

    public void SelectDock(string name)
    {
        if (!Enum.TryParse<UiPanel>(name, out var panel)) return;
        _dock = name;
        if (!Panels.IsVisible(panel)) TogglePanel(panel);
        NotifyDock();
    }

    public void SyncComments(DocumentViewModel doc)
    {
        if (!ReferenceEquals(doc, ActiveDocument)) return;
        if (doc.IsCommentsVisible) _dock = "Comments";
        Panels = Panels.With(UiPanel.Comments, doc.IsCommentsVisible);
        NotifyDock();
    }

    public void UpdateDock(double width)
    {
        if (width < 1) return;
        _dockWindowWidth = width;
        OnPropertyChanged(nameof(StartColumns));
        OnPropertyChanged(nameof(SideLimit));
        OnPropertyChanged(nameof(DockLimit));
        NotifyDock();
    }

    partial void OnPanelsChanged(PanelLayout value) => OnPropertyChanged(nameof(ShowDockTabs));

    private void NotifyDock()
    {
        OnPropertyChanged(nameof(ShowDockTabs));
        OnPropertyChanged(nameof(ShowPropertyPanel));
        OnPropertyChanged(nameof(ShowToolsPanel));
        OnPropertyChanged(nameof(ShowCommentsDock));
    }
}
