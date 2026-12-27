using System.IO;
using System.Windows;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Application;
using NexusPdf.Infrastructure;

namespace NexusPdf.App.Desktop.Services;

/// <summary>UI-thread destinations shared by all windows, including copies still being generated.</summary>
internal sealed class OutputReservation : IDisposable
{
    private static readonly HashSet<string> Writing = new(StringComparer.OrdinalIgnoreCase);
    private readonly string[] _paths;
    private OutputReservation(string[] paths)
    {
        _paths = paths;
        foreach (var path in paths) Writing.Add(path);
    }

    public static bool IsWriting(string path) => Writing.Contains(Path.GetFullPath(path));

    private static bool InUse(string path, DocumentViewModel? saving = null) =>
        IsWriting(path) || WindowManager.AllViewModels()
            .SelectMany(vm => vm.Documents)
            .Any(doc => !(ReferenceEquals(doc, saving) && SafeFileReplace.SamePath(doc.FilePath, path)) &&
                        SaveService.IsSourcePath(doc.Document, path));

    public static bool Reject(Window? owner, string path, DocumentViewModel? saving = null)
    {
        if (!InUse(path, saving)) return false;
        ErrorDialog.Show(owner, Loc.Get("ErrorTitle"), Loc.Get(IsWriting(path) ? "WsBusy" :
            saving == null ? "ConvertTargetIsOpen" : "FileOpenElsewhere"), path);
        return true;
    }

    public static OutputReservation? TryAcquire(Window? owner, string target,
        DocumentViewModel? saving = null, bool backup = false)
    {
        if (Reject(owner, target, saving)) return null;
        var path = Path.GetFullPath(target);
        if (backup && Reject(owner, path + ".bak")) return null;
        return new OutputReservation(backup ? [path, path + ".bak"] : [path]);
    }

    public void Dispose()
    {
        foreach (var path in _paths) Writing.Remove(path);
    }
}
