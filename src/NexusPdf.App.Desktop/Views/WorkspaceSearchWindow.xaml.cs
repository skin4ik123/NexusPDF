using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Application;

namespace NexusPdf.App.Desktop.Views;

public partial class WorkspaceSearchWindow : Window
{
    private readonly MainViewModel _home;
    private readonly AppServices _services;
    private readonly ObservableCollection<Row> _rows = [];
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _run;
    private bool _navigating;
    private int _documents, _pages, _errors;
    private string _query = "";

    // Results refer to a tab ID or a particular version of a file. They never keep
    // the tab, its document handles, or its render cache alive.
    private sealed record Source(Guid? Tab, string Name, string? Path, long Revision, long Stamp)
    {
        public static Source FromTab(DocumentViewModel doc) =>
            new(doc.RecoveryId, doc.Title, doc.FilePath, doc.SnapshotRevision, doc.FormRenderVersion);

        public static Source FromFile(string path)
        {
            var info = new FileInfo(path);
            return new(null, info.Name, info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
        }
    }

    private sealed record Row(Source Source, WorkspaceMatch Hit, string Query)
    {
        public string FileName => Source.Name;
        public string PageLabel => Loc.F("GlobalFindPage", Hit.Page + 1) + (Hit.ScanWords == null ? "" : " · OCR");
        public string Location => Source.Path ?? Loc.Get("GlobalFindTabs");
        public string Prefix => Hit.Snippet[..Hit.SnippetOffset];
        public string Match => Hit.Snippet.Substring(Hit.SnippetOffset, Query.Length);
        public string Suffix => Hit.Snippet[(Hit.SnippetOffset + Query.Length)..];
        public string AccessibleName => $"{FileName}, {PageLabel}, {Hit.Snippet}";
    }

    public WorkspaceSearchWindow(MainViewModel home, AppServices services)
    {
        _home = home;
        _services = services;
        InitializeComponent();
        Results.ItemsSource = _rows;
        Tabs.IsChecked = AllWindows().Any(w => w.HasDocuments);
        IncludeFolder.IsChecked = Tabs.IsChecked != true;
    }

    private IEnumerable<MainViewModel> AllWindows() =>
        WindowManager.AllViewModels().Prepend(_home).Distinct().Where(w => !w.ClosingWindow);

    private IEnumerable<DocumentViewModel> OpenTabs() =>
        AllWindows().SelectMany(w => w.Documents);

    // A hidden result window can outlive its source tab. Use weak subscriptions
    // and discard snippets immediately when a tab closes or its text changes.
    private void WatchTabs()
    {
        foreach (var window in AllWindows())
        {
            CollectionChangedEventManager.RemoveHandler(window.Documents, OnTabsChanged);
            CollectionChangedEventManager.AddHandler(window.Documents, OnTabsChanged);
            foreach (var doc in window.Documents)
            {
                PropertyChangedEventManager.RemoveHandler(doc, OnTabChanged, string.Empty);
                PropertyChangedEventManager.AddHandler(doc, OnTabChanged, string.Empty);
            }
        }
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Move) PruneResults();
    }

    private void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentViewModel.IsDirty) or nameof(DocumentViewModel.FormRenderVersion)
            or nameof(DocumentViewModel.FilePath)) PruneResults();
    }

    private void PruneResults()
    {
        if (_rows.Count == 0) return;
        var live = OpenTabs().Select(Source.FromTab).ToHashSet();
        int old = _rows.Count;
        for (int i = old - 1; i >= 0; i--)
            if (_rows[i].Source is { Tab: not null } source && !live.Contains(source)) _rows.RemoveAt(i);
        if (old == _rows.Count) return;
        Progress();
        Status.Text = Loc.Get("GlobalFindChanged") + " · " + Status.Text;
    }

    public void ShowSearch(string? seed)
    {
        PruneResults();
        if (_run == null && _rows.Count == 0 && !string.IsNullOrWhiteSpace(seed))
            Query.Text = seed[..Math.Min(seed.Length, WorkspaceSearch.QueryLimit)];
        UseOcr.IsEnabled = _services.Ocr.IsAvailable;
        if (!UseOcr.IsEnabled) UseOcr.IsChecked = false;
        if (!IsVisible) Show();
        Activate();
        Query.Focus();
        Query.SelectAll();
    }

    private void BrowseFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = Loc.Get("WsFolder") };
        if (picker.ShowDialog(this) == true)
        {
            Folder.Text = picker.FolderName;
            IncludeFolder.IsChecked = true;
        }
    }

    private void OnFolderChanged(object sender, TextChangedEventArgs e)
    {
        IncludeFolder.IsChecked = !string.IsNullOrWhiteSpace(Folder.Text);
    }

    private void OnQueryKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        StartSearch(sender, e);
    }

    private void OnKeyDownPreview(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        if (_run != null) _run.Cancel();
        else Close();
        e.Handled = true;
    }

    private void SetRunning(bool running)
    {
        Query.IsEnabled = Options.IsEnabled = !running;
        RunSearch.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        StopSearch.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Progress(int extraPages = 0, int extraErrors = 0)
    {
        Status.Text = Loc.F("GlobalFindProgress", _rows.Count, _documents, _pages + extraPages, _errors + extraErrors);
    }

    private async void StartSearch(object sender, RoutedEventArgs e)
    {
        if (_run != null || _navigating) return;
        var query = Query.Text.Trim();
        bool useTabs = Tabs.IsChecked == true;
        bool useFolder = IncludeFolder.IsChecked == true;
        var folder = Folder.Text.Trim().Trim('"');
        if (query.Length == 0) { Query.Focus(); Status.Text = Loc.Get("WsQuery"); return; }
        if (!useTabs && !useFolder) { Status.Text = Loc.Get("GlobalFindScope"); return; }
        if (useFolder && folder.Length == 0) { Status.Text = Loc.Get("WsChooseFolder"); Folder.Focus(); return; }

        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _run = run;
        var ct = run.Token;
        _rows.Clear();
        _query = query;
        _documents = _pages = _errors = 0;
        var ocr = UseOcr.IsChecked == true ? _services.Ocr : null;
        SetRunning(true);
        Progress();
        try
        {
            if (useFolder && !await Task.Run(() => Directory.Exists(folder), ct))
            {
                Status.Text = Loc.Get("WsChooseFolder");
                return;
            }

            WatchTabs();
            var tabs = OpenTabs().Select(Source.FromTab).ToArray();
            var byPath = new Dictionary<string, Source>(StringComparer.OrdinalIgnoreCase);
            foreach (var tab in tabs)
            {
                if (tab.Path != null) byPath.TryAdd(tab.Path, tab);
                if (!useTabs) continue;
                await SearchOneAsync(tab, null, ocr, ct);
                if (_rows.Count >= WorkspaceSearch.ResultLimit) break;
            }
            if (useFolder && _rows.Count < WorkspaceSearch.ResultLimit)
            {
                await foreach (var file in WorkspaceSearch.FilesAsync(Path.GetFullPath(folder), ct))
                {
                    ct.ThrowIfCancellationRequested();
                    if (byPath.TryGetValue(file, out var tab))
                    {
                        // Prefer the current tab's text over an older on-disk revision.
                        if (useTabs) continue;
                        await SearchOneAsync(tab, null, ocr, ct);
                    }
                    else await SearchOneAsync(null, file, ocr, ct);
                    if (_rows.Count >= WorkspaceSearch.ResultLimit) break;
                }
            }
            ct.ThrowIfCancellationRequested();
            Progress();
            if (_rows.Count >= WorkspaceSearch.ResultLimit)
                Status.Text = Loc.F("GlobalFindLimit", WorkspaceSearch.ResultLimit);
            else if (_documents == 0) Status.Text = Loc.Get("GlobalFindNoFiles");
            else if (_rows.Count == 0) Status.Text = Loc.Get("NoMatches") + " · " + Status.Text;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Status.Text = Loc.Get("WsCancelled") + " · " + Status.Text;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status.Text = Loc.Get("GlobalFindReadError");
        }
        finally
        {
            _run = null;
            SetRunning(false);
        }
    }

    private async Task SearchOneAsync(Source? tab, string? path, OcrService? ocr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _documents++;
        int checkedPages = 0, errors = 0;
        try
        {
            async Task Read(Source source, OpenedDocument doc, CancellationToken token)
            {
                await foreach (var batch in WorkspaceSearch.ScanAsync(doc, _query, ocr,
                    WorkspaceSearch.ResultLimit - _rows.Count, token))
                {
                    token.ThrowIfCancellationRequested();
                    if (source.Tab != null && !OpenTabs().Any(d => d.RecoveryId == source.Tab && Source.FromTab(d) == source))
                        throw new OperationCanceledException(token);
                    foreach (var hit in batch.Matches)
                        _rows.Add(new Row(source, hit, _query));
                    checkedPages = batch.Pages;
                    errors = batch.Errors;
                    Progress(checkedPages, errors);
                }
            }

            if (tab != null)
            {
                var doc = OpenTabs().FirstOrDefault(d => d.RecoveryId == tab.Tab);
                if (doc == null || doc.IsBusy || Source.FromTab(doc) != tab) { errors++; return; }
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, doc.WorkspaceLifetime);
                await Read(tab, doc.Document, linked.Token);
            }
            else
            {
                var source = await Task.Run(() => Source.FromFile(path!), ct);
                await using var document = await Task.Run(() =>
                    OpenedDocument.OpenAsync(_services.Engine, path!, null, ct), ct);
                await Read(source, document, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A locked file, closed tab or malformed PDF does not stop the remaining documents.
            errors++;
        }
        finally
        {
            _pages += checkedPages;
            _errors += errors;
            Progress();
        }
    }

    private void OnResultSelection(object sender, SelectionChangedEventArgs e) =>
        OpenResult.IsEnabled = Results.SelectedItem is Row;

    private void OnResultKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnOpenResult(sender, e);
    }

    private void OnResultClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject element &&
            ItemsControl.ContainerFromElement(Results, element) is ListBoxItem { IsSelected: true })
            OnOpenResult(sender, e);
    }

    private async void OnOpenResult(object sender, RoutedEventArgs e)
    {
        if (_navigating || Results.SelectedItem is not Row row) return;
        _navigating = true;
        _run?.Cancel();
        try
        {
            if (!await NavigateAsync(row, _lifetime.Token)) Status.Text = Loc.Get("GlobalFindChanged");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Status.Text = Loc.Get("GlobalFindReadError"); }
        finally { _navigating = false; }
    }

    private async Task<bool> NavigateAsync(Row row, CancellationToken ct)
    {
        var source = row.Source;
        DocumentViewModel? doc;
        if (source.Tab != null)
        {
            doc = OpenTabs().FirstOrDefault(d => d.RecoveryId == source.Tab);
            if (doc == null || Source.FromTab(doc) != source) return false;
        }
        else
        {
            if (await Task.Run(() => Source.FromFile(source.Path!), ct) != source) return false;
            ct.ThrowIfCancellationRequested();
            doc = OpenTabs().FirstOrDefault(d => string.Equals(d.FilePath, source.Path, StringComparison.OrdinalIgnoreCase));
            if (doc == null)
            {
                await _home.OpenFilesAsync([source.Path!]);
                doc = _home.Documents.FirstOrDefault(d => string.Equals(d.FilePath, source.Path, StringComparison.OrdinalIgnoreCase));
            }
            if (doc == null || doc.IsDirty) return false;
            // The opened disk result now has a live tab. Revoke its snippets on
            // close or edit exactly like results collected from a tab initially.
            WatchTabs();
            var current = Source.FromTab(doc);
            for (int i = 0; i < _rows.Count; i++)
                if (_rows[i].Source == source) _rows[i] = _rows[i] with { Source = current };
        }
        var main = AllWindows().FirstOrDefault(w => w.Documents.Contains(doc));
        if (doc.IsBusy || main?.OwnerWindow is not { } window) return false;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, doc.WorkspaceLifetime);
        var revision = doc.SnapshotRevision;
        main.ActiveDocument = doc;
        doc.IsOrganizeMode = false;
        WindowManager.BringToFront(window);
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle, linked.Token);
        if (main.ActiveDocument != doc || doc.SnapshotRevision != revision) return false;
        if (!await doc.RevealWorkspaceMatchAsync(row.Hit, row.Query, linked.Token)) return false;
        linked.Token.ThrowIfCancellationRequested();
        Hide();
        WindowManager.BringToFront(window);
        return true;
    }

    private void CancelSearch(object sender, RoutedEventArgs e) => _run?.Cancel();
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _lifetime.Cancel();
        _lifetime.Dispose();
        _rows.Clear();
    }
}
