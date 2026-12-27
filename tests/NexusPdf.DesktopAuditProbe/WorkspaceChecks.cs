using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Domain;
using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;

internal static partial class Program
{
    private static async Task AwaitCheck(Func<bool> check, string message, int seconds = 60)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < seconds && !check()) await Task.Delay(100);
        Require(check(), message);
    }

    private static async Task ExerciseWorkspaceAsync()
    {
        _services.Settings.AutoVersions = false;
        _document.SetZoom(4);
        await AwaitCheck(() => Descendants(_main).OfType<VisiblePageLayer>().Any(l =>
            l.IsVisible && VisualTreeHelper.GetDrawing(l)?.Children.Count > 0), "Reader draws visible tiles at 400%");
        Require(_document.Pages[0].Image == null || (long)_document.Pages[0].Image!.PixelWidth *
            _document.Pages[0].Image!.PixelHeight <= 1_500_000, "Bounded preview at 400%");
        Capture(_main, "workspace-zoom");
        _document.SetZoom(1);

        int count = 10000;
        var refs = _document.Document.Session.Model.Pages.ToArray();
        var watch = Stopwatch.StartNew();
        _document.Document.Session.Apply(new InsertPagesOperation(3,
            Enumerable.Range(0, count - 3).Select(i => refs[i % refs.Length]).ToArray()));
        _document.IsOrganizeMode = true;
        await AwaitCheck(() => Descendants(_main).OfType<PageGridPanel>().Any(p=>p.IsVisible && p.Children.Count > 0),
            "Organizer displays a 10,000-page composition");
        var panel = Descendants(_main).OfType<PageGridPanel>().First(p=>p.IsVisible);
        var list = (ListBox)ItemsControl.GetItemsOwner(panel);
        Require(panel.Children.Count < 120, "Only visible rows have containers");
        list.ScrollIntoView(list.Items[count-1]);
        await AwaitCheck(() => list.ItemContainerGenerator.ContainerFromIndex(count-1) != null,
            "Last page reachable in virtualized organizer");
        Require(list.ItemContainerGenerator.ContainerFromIndex(0) == null, "Old containers released");
        Require(panel.Children.Count < 120, "Jump to end stays virtualized");
        Results.Add(new {Kind="performance", Pages=count, Cards=panel.Children.Count, Ms=watch.Elapsed.TotalMilliseconds,
            WorkingSet=Process.GetCurrentProcess().WorkingSet64, Tier=RenderCapability.Tier >> 16});
        await AwaitCheck(() => _document.Pages.Skip(count - 10).All(p => p.ThumbImage != null),
            "Final ten thumbnails finish painting after a jump");
        await Task.Delay(200);
        Capture(_main, "workspace-grid");
        _document.IsOrganizeMode = false;
        _document.Document.Session.Undo();
        Require(_document.PageCount == 3 && !_document.IsDirty, "Large composition undoes");

        var win = new WorkspaceWindow(_main.ViewModel) { Owner = _main };
        win.Show();
        await Task.Delay(500);
        Capture(win, "workspace-queue");
        T Find<T>(string name) where T : FrameworkElement => (T)win.FindName(name);
        void Invoke(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        async Task Finish(string what)
        {
            await AwaitCheck(() => !win.IsWorking, what + " returns", 150);
            string status = Find<TextBlock>("Status").Text;
            Require(status == NexusPdf.App.Desktop.Localization.Loc.Get("WsDone"), what + " · " + status);
        }

        var output = Path.Combine(_output, "batch-" + Guid.NewGuid().ToString("N"));
        Find<TextBox>("Output").Text = output;
        Find<CheckBox>("Inspect").IsChecked = true;
        Invoke("ActionButton");
        await Finish("Remote worker");
        Require(File.Exists(Path.Combine(output,"fixture.pdf")), "Batch made a copy");
        win.SelectTab(1);
        Require(Find<ListBox>("Results").Items.Count == 0, "Archive opens without processing events");
        Find<TextBox>("Folder").Text = output;
        Invoke("IndexButton");
        await Finish("Local index");
        Find<TextBox>("Query").Text = "NexusPDF";
        Invoke("ActionButton");
        await Finish("Search");
        Require(Find<ListBox>("Results").Items.Count == 4, "Three page hits and summary");
        Capture(win, "workspace-search");

        win.SelectTab(2);
        Require(!Find<ListBox>("Results").IsVisible, "No unrelated results in history");
        await Task.Delay(350);
        _document.Document.Session.Apply(new AddOverlayOperation(0, new NoteAnnotationDraft(40,90,"Snapshot","NexusPDF")));
        var before = LocalVersions.List().Select(v=>v.Path).ToHashSet();
        _services.Settings.AutoVersions = true;
        await AwaitCheck(() => !_document.IsBusy && LocalVersions.List().Any(v => v.Automatic && !before.Contains(v.Path)),
            "Idle timer captured an edited PDF");
        _services.Settings.AutoVersions = false;
        var automatic = LocalVersions.List().First(v => v.Automatic && !before.Contains(v.Path));
        Require(_document.IsDirty, "Idle capture preserves unsaved state");
        File.Delete(automatic.Path);
        Invoke("SnapshotButton");
        await Finish("Version snapshot");
        Require(_document.IsDirty, "Snapshot preserves unsaved state");
        var version = LocalVersions.List().First(v=>!before.Contains(v.Path));
        Capture(win, "workspace-versions");
        var restored = Path.Combine(_output, "restored-" + Guid.NewGuid().ToString("N") + ".pdf");
        LocalVersions.Restore(version, restored);
        await using (var doc = await _services.Engine.OpenAsync(restored, null, default))
        {
            Require(doc.Info.PageCount == 3, "Snapshot restores a new readable file");
            Require((await doc.GetAnnotationsAsync(0, default)).Any(a => a.Contents == "Snapshot"),
                "Recovered note matches the unsaved edit");
        }
        try
        {
            LocalVersions.Restore(version, restored);
            Require(false, "Restore must refuse to overwrite a file");
        }
        catch (IOException) { Require(File.Exists(restored), "Restore leaves existing files intact"); }
        File.Delete(version.Path);
        _document.Document.Session.Undo();
        Require(!_document.IsDirty, "Snapshot did not consume undo");
        ThemeManager.Apply("dark");
        win.SelectTab(0);
        Require(Find<ListBox>("Results").Items.Count == 1, "Processing report survives tab changes");
        await Task.Delay(300);
        Capture(win, "workspace-dark");
        win.Close();
        ThemeManager.Apply("light");
    }
}
