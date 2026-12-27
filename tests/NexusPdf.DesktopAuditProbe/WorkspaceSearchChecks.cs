using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NexusPdf.App.Desktop.Views;

internal static partial class Program
{
    private static async Task VerifyWorkspaceSearchAsync()
    {
        int page = _document.CurrentPageNumber;
        int count = _main.ViewModel.Documents.Count;
        var root = Directory.CreateDirectory(Path.Combine(_output, "live-search")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(root, "sub")).FullName;
        var copy = Path.Combine(sub, "another.pdf");
        File.Copy(_document.FilePath!, copy, true);
        File.WriteAllText(Path.Combine(root, "broken.pdf"), "Invalid file for the search test");

        _main.ViewModel.SearchWorkspaceCommand.Execute(null);
        var search = _main.OwnedWindows.OfType<WorkspaceSearchWindow>().Single(w => w.IsVisible);
        T View<T>(string name) where T : FrameworkElement => (T)search.FindName(name);
        var run = View<Button>("RunSearch");
        var list = View<ListBox>("Results");
        void Click(Button target) => target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        try
        {
            View<TextBox>("Query").Text = "NexusPDF";
            View<TextBox>("Folder").Text = root;
            Require(View<CheckBox>("Tabs").IsChecked == true && View<CheckBox>("IncludeFolder").IsChecked == true &&
                View<CheckBox>("UseOcr").IsChecked != true, "Live search accepts both open tabs and a folder, OCR off by default");
            Click(run);
            await AwaitCheck(() => run.IsVisible, "Live search finishes after skipping a damaged PDF");
            Require(list.Items.Count == 6 && _main.ViewModel.Documents.Count == count,
                "Live search finds three pages in the open document and three on disk without opening extra tabs");
            search.UpdateLayout();
            Capture(search, "search-all");
            list.SelectedIndex = 1;
            Click(View<Button>("OpenResult"));
            await AwaitCheck(() => !search.IsVisible && _document.CurrentPageNumber == 2 &&
                _document.Pages[1].Highlights.Count > 0, "Jump to a matching line in the existing tab");
            _main.ViewModel.SearchWorkspaceCommand.Execute(null);
            Require(search.IsVisible && list.Items.Count == 6, "Reopening live search retains the results");
            list.SelectedIndex = 5;
            Click(View<Button>("OpenResult"));
            await AwaitCheck(() => !search.IsVisible && _main.ViewModel.ActiveDocument is { } active &&
                    active.FilePath == copy && active.CurrentPageNumber == 3 && active.Pages[2].Highlights.Count > 0,
                "A disk result opens the selected PDF and highlights its line");
            await _main.ViewModel.CloseTabCommand.ExecuteAsync(_main.ViewModel.ActiveDocument!);
            _main.ViewModel.SearchWorkspaceCommand.Execute(null);
            Require(search.IsVisible && list.Items.Count == 3,
                "Closing a matched tab drops its snippets while keeping live results");
        }
        finally
        {
            search.Close();
            var extra = _main.ViewModel.Documents.FirstOrDefault(d => d.FilePath == copy);
            if (extra != null) await _main.ViewModel.CloseTabCommand.ExecuteAsync(extra);
            _main.ViewModel.ActiveDocument = _document;
            _main.Activate();
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            if (!_document.IsFindVisible) _document.ToggleFindCommand.Execute(null);
            _document.ToggleFindCommand.Execute(null);
            _document.GoToPage(page);
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            File.Delete(copy);
            File.Delete(Path.Combine(root, "broken.pdf"));
            Directory.Delete(sub);
            Directory.Delete(root);
        }
        Require(!_document.IsDirty && !_document.CanUndo && _main.ViewModel.Documents.Count == count,
            "Live search does not modify the original document or its undo history");
    }
}
