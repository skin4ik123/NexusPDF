using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.Input;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Infrastructure;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    private WorkspaceWindow? _workspace;
    private DispatcherTimer? _versionTimer;
    private long _lastInput;
    private bool _writingVersion;
    public bool WorkspaceBusy => _workspace?.IsWorking == true;

    [RelayCommand]
    private void ShowWorkspace() => OpenWorkspace(0);
    [RelayCommand]
    private void ShowVersions() => OpenWorkspace(2);

    private void OpenWorkspace(int tab)
    {
        if (_workspace == null)
        {
            _workspace = new WorkspaceWindow(this) { Owner = OwnerWindow };
            _workspace.Closed += (_, _) => _workspace = null;
            _workspace.Show();
        }
        if (_workspace.WindowState == WindowState.Minimized) _workspace.WindowState = WindowState.Normal;
        _workspace.SelectTab(tab);
        _workspace.Activate();
    }

    internal void StartVersioning(Window owner)
    {
        if (_versionTimer != null) return;
        _lastInput = Environment.TickCount64;
        owner.PreviewKeyDown += (_, _) => _lastInput = Environment.TickCount64;
        owner.PreviewMouseDown += (_, _) => _lastInput = Environment.TickCount64;
        owner.PreviewMouseWheel += (_, _) => _lastInput = Environment.TickCount64;
        _versionTimer = new DispatcherTimer(DispatcherPriority.ApplicationIdle, owner.Dispatcher)
            { Interval = TimeSpan.FromSeconds(15) };
        _versionTimer.Tick += OnVersionTick;
        _versionTimer.Start();
        owner.Closed += (_, _) => { _versionTimer.Stop(); _versionTimer.Tick -= OnVersionTick; };
    }

    private async void OnVersionTick(object? sender, EventArgs e)
    {
        if (!_services.Settings.AutoVersions || _closingDocuments || _writingVersion || _convertBusy || PendingOpens > 0 ||
            OwnerWindow?.IsEnabled != true || Mouse.LeftButton == MouseButtonState.Pressed ||
            Environment.TickCount64 - _lastInput < 10_000) return;
        var doc = Documents.FirstOrDefault(d => d.IsDirty && !d.IsBusy && !_pendingSaves.Contains(d) &&
            d.ActiveTextEdit == null && !PendingInlineEdits.HasPending(d) &&
            d.SnapshotRevision != d.StoredRevision && Environment.TickCount64 - d.StoredAt > 60_000);
        if (doc == null) return;
        try { await CaptureVersionAsync(doc, true); }
        catch (Exception ex)
        {
            doc.StatusText = Loc.Get("WsSnapshotError") + " " + ex.Message;
            Serilog.Log.Warning(ex, "Local recovery snapshot failed");
        }
    }

    internal async Task CaptureVersionAsync(DocumentViewModel doc, bool automatic)
    {
        if (_writingVersion || doc.IsBusy || !Documents.Contains(doc))
            throw new InvalidOperationException(Loc.Get("WsBusy"));
        if (!automatic && !await CommitEditorsAsync(doc)) return;
        _writingVersion = true;
        doc.IsBusy = true;
        var revision = doc.SnapshotRevision;
        var previousStatus = doc.StatusText;
        doc.StoredAt = Environment.TickCount64;
        var temp = Path.Combine(AppPaths.RecoveryDir, $"capture-{Environment.ProcessId}-{Guid.NewGuid():N}.pdf");
        try
        {
            doc.StatusText = Loc.Get("WsSnapshotSaving");
            foreach (var handle in doc.Document.Handles.Values)
                if ((await handle.GetMetadataAsync(CancellationToken.None)).IsEncrypted)
                {
                    if (!automatic) throw new InvalidOperationException(Loc.Get("WsProtected"));
                    doc.StoredRevision = revision;
                    doc.StatusText = Loc.Get("WsProtected");
                    return;
                }
            if (doc.FilePath is { } src && File.Exists(src) && new FileInfo(src).Length > LocalVersions.MaxBytes)
                throw new InvalidDataException(Loc.Get("WsTooBig"));
            Directory.CreateDirectory(AppPaths.RecoveryDir);
            await _services.SaveService.SaveCopyAsync(doc.Document, temp, CancellationToken.None);
            string name = doc.FilePath ?? doc.Title;
            await Task.Run(() => LocalVersions.Save(temp, name, doc.RecoveryId, automatic));
            doc.StoredRevision = revision;
        }
        finally
        {
            SafeFileReplace.TryDelete(temp);
            _writingVersion = false;
            doc.IsBusy = false;
            if (doc.StatusText == Loc.Get("WsSnapshotSaving")) doc.StatusText = previousStatus;
        }
    }

    internal static void CleanVersions()
    {
        try
        {
            LocalVersions.Prune();
            var work = Path.Combine(AppPaths.Root, "Work");
            if (Directory.Exists(work))
                foreach (var item in new DirectoryInfo(work).EnumerateDirectories())
                {
                    var parts = item.Name.Split('-');
                    if (parts.Length != 2 || !int.TryParse(parts[0], out int pid) ||
                        !Guid.TryParseExact(parts[1], "N", out _) ||
                        item.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                    try { using var process = System.Diagnostics.Process.GetProcessById(pid); }
                    catch (ArgumentException) { item.Delete(true); }
                }
            if (!Directory.Exists(AppPaths.RecoveryDir)) return;
            foreach (var file in Directory.EnumerateFiles(AppPaths.RecoveryDir, "capture-*-*.pdf"))
            {
                var parts = Path.GetFileNameWithoutExtension(file).Split('-');
                if (parts.Length != 3 || !int.TryParse(parts[1], out int pid) ||
                    !Guid.TryParseExact(parts[2], "N", out _)) continue;
                try { using var process = System.Diagnostics.Process.GetProcessById(pid); }
                catch (ArgumentException) { File.Delete(file); }
            }
        }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Cannot clean old recovery snapshots"); }
    }

    private static void DiscardSnapshots(DocumentViewModel doc)
    {
        if (!HasChanges(doc)) return;
        try { LocalVersions.Discard(doc.RecoveryId); }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Cannot remove discarded recovery snapshots"); }
    }
}
