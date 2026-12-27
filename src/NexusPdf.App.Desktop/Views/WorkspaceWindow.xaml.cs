using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Application;
using NexusPdf.Infrastructure;

namespace NexusPdf.App.Desktop.Views;

public partial class WorkspaceWindow : Window
{
    private sealed record Row(string Path, string Title, string Detail, string Badge = "", int Page = 0, VersionEntry? Version = null);
    private sealed record Preset(string Name, bool Inspect, bool Enhance, bool Ocr, bool Merge, int Mode, string Limit);
    private readonly MainViewModel _main;
    private readonly ObservableCollection<Row> _files = new();
    private readonly ObservableCollection<Row> _batchEvents = new();
    private readonly ObservableCollection<Row> _archiveEvents = new();
    private ObservableCollection<Row> Events => Tabs.SelectedIndex == 1 ? _archiveEvents : _batchEvents;
    private int _currentTab;
    private readonly List<Preset> _plans = new();
    private readonly string _planFile = Path.Combine(AppPaths.Root, "workflows.json");
    private Process? _process;
    private bool _stopping;
    private int _errors;
    private int _historyRequest;
    public bool IsWorking { get; private set; }
    private static string T(string key) => Loc.Get("Ws" + key);
    private static string SizeText(long size) => $"{size / 1_000_000d:0.###} {T("MB")}";

    public WorkspaceWindow(MainViewModel main)
    {
        _main = main;
        InitializeComponent();
        Inputs.ItemsSource = _files;
        _files.CollectionChanged += (_, _) =>
        {
            CountLabel.Text = $"{T("Inputs")} · {_files.Count}";
            DropHint.Visibility = _files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        _files.Clear();
        Auto.IsChecked = _main.Shared.Settings.AutoVersions;
        _plans.Add(new(T("Email"), false, false, false, false, 2, "5"));
        _plans.Add(new(T("Scan"), true, true, true, false, 1, "5"));
        _plans.Add(new(T("Check"), true, false, false, false, 0, "5"));
        try
        {
            if (File.Exists(_planFile))
                foreach (var item in JsonSerializer.Deserialize<List<Preset>>(File.ReadAllText(_planFile)) ?? [])
                    if (item is { Mode: >= 0 and <= 2 } && !string.IsNullOrWhiteSpace(item.Name))
                        _plans.Add(item);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        RefreshPlans(0);
        if (main.ActiveDocument?.FilePath is { } pdf && File.Exists(pdf)) Add([pdf]);
        SelectTab(0);
    }

    public void SelectTab(int tab)
    {
        if (IsWorking) return;
        bool refresh = !IsLoaded || Tabs.SelectedIndex == tab;
        Tabs.SelectedIndex = tab;
        if (refresh) RefreshTab();
    }

    private void TabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == Tabs && IsLoaded) RefreshTab();
    }

    private void RefreshTab()
    {
        if (_currentTab != Tabs.SelectedIndex) Status.Text = "";
        _currentTab = Tabs.SelectedIndex;
        Results.ItemsSource = _currentTab == 2 ? null : Events;
        LayoutResults();
        ActionButton.Content = T(Tabs.SelectedIndex switch { 1 => "Search", 2 => "Recover", _ => "Run" });
        if (Tabs.SelectedIndex == 2) _ = LoadHistory();
    }

    private void LayoutResults()
    {
        // Give the whole window to configuration or history until there is a report.
        bool visible = Tabs.SelectedIndex != 2 && Events.Count > 0;
        ResultsTitle.Visibility = Results.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ResultsRow.MinHeight = visible ? 82 : 0;
        ResultsRow.Height = visible ? new GridLength(Tabs.SelectedIndex == 1 ? 2.4 : 1.55, GridUnitType.Star)
                                    : new GridLength(0);
    }

    private void RefreshPlans(int index)
    {
        Profiles.ItemsSource = _plans.Select(p => p.Name).ToArray();
        Profiles.SelectedIndex = index;
    }

    private void SelectPlan(object sender, SelectionChangedEventArgs e)
    {
        if (Profiles.SelectedIndex < 0 || Profiles.SelectedIndex >= _plans.Count) return;
        var p = _plans[Profiles.SelectedIndex];
        Inspect.IsChecked = p.Inspect;
        Enhance.IsChecked = p.Enhance;
        Ocr.IsChecked = p.Ocr;
        Merge.IsChecked = p.Merge;
        Limit.Text = p.Limit;
        Compression.SelectedIndex = p.Mode;
        UpdateLimit();
    }

    private void CompressionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LimitHelp != null) UpdateLimit();
    }
    private void UpdateLimit() => LimitPanel.Visibility = LimitHelp.Visibility =
        Compression.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;

    private void SavePlan(object sender, RoutedEventArgs e)
    {
        var input = TextPromptDialog.Ask(this, T("SavePlan"), Loc.Get("PrintProfileName"),
            Profiles.SelectedIndex >= 3 ? _plans[Profiles.SelectedIndex].Name : "");
        if (string.IsNullOrWhiteSpace(input)) return;
        var name = input.Trim();
        int i = _plans.FindIndex(p => string.Equals(p.Name, name, StringComparison.CurrentCultureIgnoreCase));
        if (name.Length is 0 or > 80 || i is >= 0 and < 3)
        {
            Status.Text = T("PlanHint");
            Profiles.Focus();
            return;
        }
        var item = new Preset(name, Inspect.IsChecked == true, Enhance.IsChecked == true, Ocr.IsChecked == true,
            Merge.IsChecked == true, Compression.SelectedIndex, Limit.Text);
        var plans = _plans.ToList();
        if (i < 0) { i = plans.Count; plans.Add(item); }
        else plans[i] = item;
        Persist(plans, i);
    }

    private void DeletePlan(object sender, RoutedEventArgs e)
    {
        if (Profiles.SelectedIndex < 3 || !Confirm()) return;
        var plans = _plans.ToList();
        plans.RemoveAt(Profiles.SelectedIndex);
        Persist(plans, 0);
    }

    private void Persist(List<Preset> plans, int index)
    {
        string temp = _planFile + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(temp, JsonSerializer.Serialize(plans.Skip(3)));
            File.Move(temp, _planFile, true);
            _plans.Clear();
            _plans.AddRange(plans);
            RefreshPlans(index);
            Status.Text = T("Saved");
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }

    private void Add(IEnumerable<string> paths)
    {
        var seen = _files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (string file in paths)
        {
            if (!file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || !File.Exists(file) || !seen.Add(file)) continue;
            _files.Add(new(file, Path.GetFileName(file), Path.GetDirectoryName(file) ?? ""));
            if (Output.Text.Length == 0) Output.Text = Path.Combine(Path.GetDirectoryName(file)!, "NexusPDF");
        }
    }
    private void AddFiles(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = Loc.Get("PdfFilter"), Multiselect = true };
        if (picker.ShowDialog(this) == true) Add(picker.FileNames);
    }
    private void DropFiles(object sender, DragEventArgs e)
    {
        if (!IsWorking && e.Data.GetData(DataFormats.FileDrop) is string[] files) Add(files);
        e.Handled = true;
    }
    private void MoveUp(object sender, RoutedEventArgs e) => Move(-1);
    private void MoveDown(object sender, RoutedEventArgs e) => Move(1);
    private void Move(int delta)
    {
        int i = Inputs.SelectedIndex;
        if (i < 0 || i + delta < 0 || i + delta >= _files.Count) return;
        _files.Move(i, i + delta);
        Inputs.SelectedIndex = i + delta;
        Inputs.ScrollIntoView(Inputs.SelectedItem);
    }
    private void RemoveSelected(object sender, RoutedEventArgs e)
    {
        foreach (var item in Inputs.SelectedItems.Cast<Row>().ToArray()) _files.Remove(item);
    }
    private void ClearFiles(object sender, RoutedEventArgs e) => _files.Clear();
    private void ChooseOutput(object sender, RoutedEventArgs e) => PickFolder(Output);
    private void ChooseArchive(object sender, RoutedEventArgs e) => PickFolder(Folder);
    private void PickFolder(TextBox box)
    {
        var dialog = new OpenFolderDialog();
        if (dialog.ShowDialog(this) == true) box.Text = dialog.FolderName;
    }
    private bool Confirm() => MessageBox.Show(this, T("Confirm"), Title, MessageBoxButton.YesNo,
        MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes;
    private void Submit(object sender, RoutedEventArgs e)
    {
        if (Tabs.SelectedIndex == 2) RestoreVersion(sender, e);
        else _ = Launch(Tabs.SelectedIndex == 1 ? "search" : "process");
    }
    private void UpdateIndex(object sender, RoutedEventArgs e) => _ = Launch("index");
    private void ForgetIndex(object sender, RoutedEventArgs e)
    {
        if (Confirm()) _ = Launch("forget");
    }
    private void QueryKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; _ = Launch("search"); }
    }

    private WorkspaceJob Request(string action, string scratch)
    {
        var settings = _main.Shared.Settings;
        if (action != "process")
        {
            if (!Directory.Exists(Folder.Text.Trim())) throw new ArgumentException(T("ChooseFolder"));
            if (action == "search" && string.IsNullOrWhiteSpace(Query.Text)) throw new ArgumentException(T("Query"));
            return new([Path.GetFullPath(Folder.Text.Trim())], "", scratch, Ocr: IndexOcr.IsChecked == true,
                Engine: settings.OcrEngine, Language: settings.OcrLanguagePack, Action: action, Query: Query.Text);
        }
        bool transform = Enhance.IsChecked == true || Ocr.IsChecked == true || Merge.IsChecked == true || Compression.SelectedIndex > 0;
        if (_files.Count == 0 || !transform && Inspect.IsChecked != true ||
            transform && !Path.IsPathFullyQualified(Output.Text.Trim())) throw new ArgumentException(T("Need"));
        long bytes = 0;
        if (Compression.SelectedIndex == 2)
        {
            if (!decimal.TryParse(Limit.Text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var mb) || mb is < 0.01m or > 102400m)
                throw new ArgumentException(T("BadLimit"));
            bytes = (long)(mb * 1_000_000);
        }
        return new(_files.Select(r => r.Path).ToArray(), Output.Text.Trim(), scratch, Enhance.IsChecked == true,
            Ocr.IsChecked == true, Inspect.IsChecked == true, Compression.SelectedIndex == 1,
            Merge.IsChecked == true, bytes, settings.OcrEngine, settings.OcrLanguagePack);
    }

    private void Busy(bool working)
    {
        IsWorking = working;
        ResumeButton.IsEnabled = Tabs.IsEnabled = ActionButton.IsEnabled = !working;
        Progress.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        StopButton.Visibility = working && _process != null ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = working;
    }

    private string? _stage;

    private async void ResumeJob(object sender, RoutedEventArgs e)
    {
        if (IsWorking) return;
        try
        {
            var dir = Path.Combine(AppPaths.Root, "Unfinished");
            var jobs = await Task.Run(() =>
            {
                var list = new List<(WorkspaceJob Job, string Path, string Label)>();
                if (!Directory.Exists(dir)) return list;
                foreach (var p in Directory.EnumerateFiles(dir, "*.json").OrderByDescending(File.GetLastWriteTimeUtc))
                {
                    try
                    {
                        var state = WorkspaceRecovery.Read(p);
                        var job = state.Job;
                        if (job.Action != "process" || job.Merge || job.Files is not { Length: > 0 }
                            || !Guid.TryParseExact(job.ResumeId, "N", out _) || Path.GetFileNameWithoutExtension(p) != job.ResumeId) continue;
                        list.Add((job, p, $"{File.GetLastWriteTime(p):g}   ·   {state.Completed.Count}/{job.Files.Length}   ·   {Path.GetFileName(job.Files[0])}   →   {job.Output}"));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException) { }
                }
                return list;
            });
            if (!IsLoaded || IsWorking) return;
            if (jobs.Count == 0) { Status.Text = Loc.Get("V4ResumeNo"); return; }
            var dialog = new Window { Owner = this, Width = Math.Min(690, ActualWidth), Height = Math.Min(390, ActualHeight),
                Title = Loc.Get("V4ResumeTitle"), WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
            var host = new DockPanel { Margin = new Thickness(16) };
            dialog.Content = host;
            var note = new TextBlock { Text = Loc.Get("V4ResumeNote"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,10) };
            var buttons = new WrapPanel { Margin = new Thickness(0,10,0,0) };
            DockPanel.SetDock(note, Dock.Top); DockPanel.SetDock(buttons, Dock.Bottom);
            var rows = new ListBox { ItemsSource = jobs.Select(j => j.Label).ToArray(), SelectedIndex = 0 };
            host.Children.Add(note); host.Children.Add(buttons); host.Children.Add(rows);
            var resume = new Button { Content = Loc.Get("V4Resume"), IsDefault = true, Padding = new Thickness(10,6,10,6) };
            var forget = new Button { Content = Loc.Get("V4Forget"), Margin = new Thickness(8,0,0,0), Padding = resume.Padding };
            var cancel = new Button { Content = Loc.Get("Cancel"), IsCancel = true, Margin = forget.Margin, Padding = resume.Padding };
            bool discard = false;
            resume.Click += (_, _) => dialog.DialogResult = true;
            forget.Click += (_, _) => { discard = true; dialog.DialogResult = true; };
            buttons.Children.Add(resume); buttons.Children.Add(forget); buttons.Children.Add(cancel);
            if (dialog.ShowDialog() != true || rows.SelectedIndex < 0 || IsWorking) return;
            var chosen = jobs[rows.SelectedIndex];
            if (discard)
            {
                if (Confirm())
                {
                    using var guard = new FileStream(chosen.Path + ".lock", FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None, 256, FileOptions.DeleteOnClose);
                    File.Delete(chosen.Path);
                }
                return;
            }
            var original = chosen.Job;
            Tabs.SelectedIndex = 0;
            _files.Clear();
            foreach (var path in original.Files)
                _files.Add(new(path, Path.GetFileName(path), Path.GetDirectoryName(path) ?? ""));
            Output.Text = original.Output;
            Enhance.IsChecked = original.Enhance; Ocr.IsChecked = original.Ocr;
            Inspect.IsChecked = original.Inspect; Merge.IsChecked = false;
            Compression.SelectedIndex = original.TargetBytes > 0 ? 2 : original.Compress ? 1 : 0;
            if (original.TargetBytes > 0) Limit.Text = (original.TargetBytes / 1_000_000m).ToString(CultureInfo.CurrentCulture);
            await Launch("process", original);
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async Task Launch(string action, WorkspaceJob? resume = null)
    {
        if (IsWorking) return;
        var scratch = Path.Combine(AppPaths.Root, "Work", $"{Environment.ProcessId}-{Guid.NewGuid():N}");
        _stopping = false;
        _errors = 0;
        try
        {
            var job = resume != null ? resume with { TaskFolder = scratch } : Request(action, scratch);
            if (resume == null && action == "process" && !job.Merge && (job.Ocr || job.Enhance || job.Compress || job.TargetBytes > 0))
                job = job with { ResumeId = Guid.NewGuid().ToString("N") };
            _stage = null;
            Events.Clear();
            LayoutResults();
            Status.Text = T("Progress");
            Directory.CreateDirectory(scratch);
            var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "NexusPdfCli.exe"), "--workspace")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            info.Environment["TEMP"] = info.Environment["TMP"] = scratch;
            using var process = Process.Start(info) ?? throw new InvalidOperationException(T("WorkerError"));
            _process = process;
            Busy(true);
            var errors = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(job));
            await process.StandardInput.FlushAsync();
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (!line.StartsWith('{')) continue;
                var entry = JsonSerializer.Deserialize<WorkspaceEvent>(line);
                if (entry is { Kind: "Staging" } && Path.GetDirectoryName(entry.File) is string parent &&
                    string.Equals(Path.TrimEndingDirectorySeparator(parent), Path.TrimEndingDirectorySeparator(job.Output), StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileName(entry.File) is string leaf && leaf.Length == 43 && leaf.StartsWith(".nexus-", StringComparison.Ordinal)
                    && leaf.EndsWith(".tmp", StringComparison.Ordinal) && Guid.TryParseExact(leaf[7..^4], "N", out _))
                { _stage = entry.File; continue; }
                if (entry is { Kind: "Unstaged" }) { _stage = null; continue; }
                if (entry != null) Display(entry);
            }
            await process.WaitForExitAsync();
            if (_stage is string abandoned && _stopping)
                await Task.Run(() => File.Delete(abandoned));
            var message = (await errors).Trim();
            Status.Text = _stopping ? T("Cancelled") : process.ExitCode != 0 ? T("WorkerError") + " " + message :
                _errors > 0 ? $"{T("Errors")} · {_errors}" : T("Done");
        }
        catch (Exception ex) { Status.Text = _stopping ? T("Cancelled") : ex.Message; }
        finally
        {
            _process = null;
            Busy(false);
            try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Cannot remove local workspace scratch"); }
        }
    }

    private void Display(WorkspaceEvent entry)
    {
        var filename = Path.GetFileName(entry.File);
        if (entry.Kind is "Progress" or "Cleaning" or "Reading" or "Compressing" or "Joining" or "Trial")
        {
            Status.Text = $"{T(entry.Kind)} {(entry.Page == 0 ? "" : entry.Page)}  {filename}";
            return;
        }
        if (entry.Kind is "Protected" or "Error") _errors++;
        var title = entry.Kind == "Hit" ? filename : T(entry.Kind);
        bool page = entry.Kind is "Hit" or "Blank" or "Duplicate";
        if (entry.Kind is "Recognized" or "Checked" or "Indexed" or "Hits" or "Stale")
            title += " · " + entry.Page;
        if (entry.Kind == "Indexed") title += " / " + entry.Size;
        var detail = entry.Kind == "Hit" ? entry.Detail :
            entry.File + (entry.Detail.Length == 0 ? "" : "  ·  " + entry.Detail);
        var badge = page ? $"{T("Page")} {entry.Page}" :
            entry.Kind is "Created" or "Oversize" ? SizeText(entry.Size) : "";
        Events.Add(new(entry.File, title, detail, badge, page ? entry.Page : 0));
        if (Events.Count == 1) { LayoutResults(); Results.ScrollIntoView(Events[0]); }
    }

    private async void StopJob(object sender, RoutedEventArgs e)
    {
        if (_process is not { } process || _stopping) return;
        _stopping = true;
        StopButton.IsEnabled = false;
        try
        {
            await process.StandardInput.WriteLineAsync("stop");
            await process.StandardInput.FlushAsync();
            await Task.Delay(3500);
            if (_process == process && !process.HasExited) process.Kill(true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
        { Serilog.Log.Debug(ex, "Worker is stopping"); }
    }

    private void ClosingWindow(object? sender, CancelEventArgs e)
    {
        if (!IsWorking) return;
        e.Cancel = true;
        if (_process != null && !_stopping && MessageBox.Show(this, T("Stop"), Title,
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            StopJob(this, new RoutedEventArgs());
    }

    private async void OpenResult(object sender, MouseButtonEventArgs e)
    {
        if (Results.SelectedItem is not Row r || !File.Exists(r.Path)) return;
        try
        {
            await _main.OpenFilesAsync([r.Path]);
            if (r.Page > 0 && _main.ActiveDocument is { } doc &&
                string.Equals(doc.FilePath, r.Path, StringComparison.OrdinalIgnoreCase)) doc.GoToPage(r.Page);
            WindowState = WindowState.Minimized;
            _main.OwnerWindow?.Activate();
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }

    private async Task LoadHistory()
    {
        int id = ++_historyRequest;
        try
        {
            var entries = await Task.Run(LocalVersions.List);
            if (id != _historyRequest) return;
            History.ItemsSource = entries.Select(v => new Row(v.Name, v.Name, v.CreatedUtc.ToLocalTime().ToString("g") +
                "  ·  " + T(v.Automatic ? "Automatic" : "Manual"), SizeText(v.Bytes), Version: v)).ToList();
            NoHistory.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (entries.Count > 0) History.SelectedIndex = 0;
        }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
    private void ChangeAuto(object sender, RoutedEventArgs e)
    {
        _main.Shared.Settings.AutoVersions = Auto.IsChecked == true;
        _main.Shared.SaveSettings();
    }
    private async void Snapshot(object sender, RoutedEventArgs e)
    {
        if (_main.ActiveDocument is not { } doc) { Status.Text = T("NoDoc"); return; }
        Busy(true);
        try { await _main.CaptureVersionAsync(doc, false); await LoadHistory(); Status.Text = T("Done"); }
        catch (Exception ex) { Status.Text = T("SnapshotError") + " " + ex.Message; }
        finally { Busy(false); }
    }
    private async void RestoreVersion(object sender, RoutedEventArgs e)
    {
        if (IsWorking || History.SelectedItem is not Row { Version: { } entry }) return;
        var picker = new SaveFileDialog { Filter = Loc.Get("PdfFilter"), FileName = Path.GetFileNameWithoutExtension(entry.Name)
            + "-" + entry.CreatedUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss") + ".pdf", OverwritePrompt = false };
        if (picker.ShowDialog(this) != true) return;
        if (File.Exists(picker.FileName)) { Status.Text = T("NewName"); return; }
        Busy(true);
        try
        {
            var output = picker.FileName;
            using (var reservation = Services.OutputReservation.TryAcquire(this, output))
            {
                if (reservation == null) return;
                await Task.Run(() => LocalVersions.Restore(entry, output));
            }
            await _main.OpenFilesAsync([output]);
            Status.Text = T("Done");
            WindowState = WindowState.Minimized;
        }
        catch (Exception ex) { Status.Text = ex.Message; }
        finally { Busy(false); }
    }
    private async void DeleteVersion(object sender, RoutedEventArgs e)
    {
        if (History.SelectedItem is not Row { Version: { } entry } || !Confirm()) return;
        try { File.Delete(entry.Path); await LoadHistory(); }
        catch (Exception ex) { Status.Text = ex.Message; }
    }
}
