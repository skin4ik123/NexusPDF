using System.IO;
using System.Runtime.CompilerServices;
using NexusPdf.Infrastructure;
using NexusPdf.App.Desktop.Services;
using NexusPdf.Pdf.MuPdf.Engine;

namespace NexusPdf.App.Desktop;

// This path stays independent of WPF. A second Explorer launch can hand
// foreground rights and the file list to the existing process immediately.
internal static class DesktopEntry
{
    [STAThread]
    public static int Main(string[] args)
    {
        using var instance = new SingleInstanceService();
        var files = args.Where(a => !a.StartsWith("--", StringComparison.Ordinal) && File.Exists(a)).ToList();
        var store = new JsonSettingsStore(AppPaths.SettingsFile);
        var settings = store.Load();
        if (!instance.IsPrimary && settings.SingleInstance && SingleInstanceService.TrySendToPrimary(files))
            return 0;
        AppPaths.EnsureCreated();
        return StartWindow(instance, store, settings, files);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int StartWindow(SingleInstanceService instance, JsonSettingsStore store,
        AppSettings settings, List<string> files)
    {
        var crashed = CrashSentinel.PreviousSessionCrashed();
        CrashSentinel.MarkSessionStarted();
        // Warm up the native reader in parallel with WPF dictionaries, theme
        // and services. Both the preview and the full reader use one handle.
        var engine = new MuPdfRenderEngine
        {
            FormScriptFactory = new NexusPdf.FormScripts.JintFormScriptRuntimeFactory(() => settings.RunFormScripts),
        };
        var first = files.Count == 0 ? null : InitialDocument.OpenAsync(engine, files[0], null, firstWindow: true);
        var app = new App { Launch = new LaunchOptions(instance, store, settings, files, engine, first, crashed) };
        app.InitializeComponent();
        return app.Run();
    }
}

internal sealed record LaunchOptions(SingleInstanceService Instance, JsonSettingsStore Store,
    AppSettings Settings, List<string> Files, MuPdfRenderEngine Engine,
    Task<InitialDocument>? First, bool Crashed);
