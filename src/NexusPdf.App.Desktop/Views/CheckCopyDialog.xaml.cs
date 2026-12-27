using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.Application;
using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.App.Desktop.Views;

public partial class CheckCopyDialog : Window
{
    private sealed record Row(string Caption, string Value);
    private readonly string _path;
    private readonly CopyCheckService _service;
    private readonly CancellationTokenSource _stop = new();
    private bool _running;

    public CheckCopyDialog(IPdfRenderEngine engine, string path, bool hasEdits)
    {
        InitializeComponent();
        _service = new CopyCheckService(engine);
        _path = path;
        FileTitle.Text = Path.GetFileName(path);
        FileLocation.Text = Path.GetDirectoryName(path);
        FileLocation.ToolTip = path;
        if (hasEdits) Unsaved.Visibility = Visibility.Visible;
    }

    private async void Inspect(object? sender, EventArgs e)
    {
        ContentRendered -= Inspect;
        _running = true;
        try
        {
            var progress = new Progress<(int Done, int Total)>(step =>
            {
                if (!_running || _stop.IsCancellationRequested) return;
                Progress.IsIndeterminate = false;
                Progress.Maximum = step.Total;
                Progress.Value = step.Done;
                Status.Text = Loc.F("CheckCopyProgress", step.Done, step.Total);
            });
            string? password = null;
            while (true)
            {
                try
                {
                    var report = await Task.Run(() => _service.InspectAsync(
                        _path, password, progress, _stop.Token), _stop.Token);
                    _stop.Token.ThrowIfCancellationRequested();
                    Status.Text = Loc.F("CheckCopyValid", report.PageCount);
                    Reminder.Visibility = Visibility.Visible;
                    Results.ItemsSource = Rows(report);
                    break;
                }
                catch (PdfPasswordRequiredException)
                {
                    var entered = PasswordDialog.Show(this, Path.GetFileName(_path), password != null);
                    if (entered == null) throw new OperationCanceledException();
                    password = entered;
                }
            }
        }
        catch (OperationCanceledException) { Status.Text = Loc.Get("CheckCopyCancelled"); }
        catch (Exception ex)
        {
            Status.Text = Loc.Get(ex is SaveFailedException { Failure: SaveFailure.FileChanged }
                ? "CheckCopyChanged" : "CheckCopyFailed");
            Serilog.Log.Warning(ex, "Outgoing PDF inspection failed");
        }
        finally
        {
            _running = false;
            Progress.Visibility = Visibility.Collapsed;
            Folder.Visibility = Visibility.Visible;
            Finish.Content = Loc.Get("BatchClose");
            Finish.IsEnabled = true;
            Finish.Focus();
        }
    }

    private static List<Row> Rows(CopyCheckReport report)
    {
        var rows = new List<Row>();
        void Add(string key, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) rows.Add(new(Loc.Get(key), value));
        }
        string Count(int n) => n > 0 ? n.ToString("N0") : Loc.Get("PropsNo");
        var meta = report.Metadata;
        var active = report.ActiveContent;
        Add("PropsPages", Count(report.PageCount));
        Add("PropsFileSize", $"{report.Bytes / 1048576d:0.##} {Loc.Get("UnitMb")} ({report.Bytes:N0} {Loc.Get("UnitB")})");
        Add("PropsEncrypted", Loc.Get(meta.IsEncrypted ? "PropsYes" : "PropsNo"));
        Add("PropsSignatures", Count(report.Signatures.Count));
        foreach (var sign in report.Signatures)
        {
            rows.Add(new(string.IsNullOrWhiteSpace(sign.SignerName) ? Loc.Get("SignUnknownSigner") : sign.SignerName,
                string.Join(Environment.NewLine,
                    Loc.Get(sign.IsCryptoValid ? "SignCryptoOk" : "SignCryptoBad"),
                    Loc.Get(sign.CoversWholeDocument ? "SignNotModified" : "SignModifiedAfter"),
                    Loc.Get(sign.IsTrusted ? "SignTrusted" : "SignUntrusted"))));
        }
        Add("PropsAttachments", Count(active.AttachmentCount));
        Add("PropsForms", Loc.Get(report.FormType switch
        {
            0 => "PropsNo", 2 => "PropsFormsXfaDynamic", 3 => "PropsFormsXfaHybrid", _ => "PropsYes"
        }));
        Add("PropsJavaScript", Count(active.JavaScriptCount));
        Add("PropsLaunch", Count(active.LaunchActionCount));
        Add("PropsPdfVersion", meta.PdfVersion);
        Add("PropsDocTitle", meta.Title);
        Add("PropsAuthor", meta.Author);
        Add("PropsSubject", meta.Subject);
        Add("PropsCreator", meta.Creator);
        return rows;
    }

    private void FinishClick(object sender, RoutedEventArgs e) => Close();

    private void CheckKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        e.Handled = true;
        Close();
    }

    private void OnClosingCheck(object? sender, CancelEventArgs e)
    {
        if (!_running) return;
        e.Cancel = true;
        Finish.IsEnabled = false;
        _stop.Cancel();
    }

    private void OnClosedCheck(object? sender, EventArgs e) => _stop.Dispose();

    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Path.GetDirectoryName(_path) is { } folder && Directory.Exists(folder))
                Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
        }
        catch (Exception ex) { ErrorDialog.Show(this, Loc.Get("ErrorTitle"), ex.Message, ex.ToString()); }
    }
}
