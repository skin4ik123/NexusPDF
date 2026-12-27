using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Infrastructure;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    [RelayCommand]
    private void CheckCopy()
    {
        var picker = new OpenFileDialog
        {
            Title = Loc.Get("CheckCopyTitle"),
            Filter = Loc.Get("PdfFilter"),
            FileName = ActiveDocument?.FilePath ?? "",
            CheckFileExists = true,
        };
        if (picker.ShowDialog(OwnerWindow) != true) return;
        if (OutputReservation.IsWriting(picker.FileName))
        {
            InfoDialog.Show(OwnerWindow, Loc.Get("CheckCopyTitle"), Loc.Get("WsBusy"));
            return;
        }
        bool pending = WindowManager.AllViewModels().SelectMany(vm => vm.Documents)
            .Any(doc => SafeFileReplace.SamePath(doc.FilePath, picker.FileName) &&
                (HasChanges(doc) || doc.ActiveTextEdit != null || PendingInlineEdits.HasPending(doc)));
        var dialog = new CheckCopyDialog(_services.Engine, picker.FileName, pending) { Owner = OwnerWindow };
        dialog.ShowDialog();
    }
}
