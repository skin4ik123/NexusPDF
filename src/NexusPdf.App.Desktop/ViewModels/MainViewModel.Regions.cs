using CommunityToolkit.Mvvm.Input;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Application;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    [RelayCommand]
    private void CaptureRegion()
    {
        if (ActiveDocument is not { IsBusy: false } doc) return;
        if (doc.IsOrganizeMode) doc.IsOrganizeMode = false;
        doc.CommitTextBlock();
        doc.BeginRectPlacement((page, rect) =>
        {
            _ = ReadRegionAsync(doc, page.LogicalIndex, rect);
            return null;
        });
        doc.StatusText = Loc.Get("IxDrag");
    }

    private async Task ReadRegionAsync(DocumentViewModel doc, int index, System.Windows.Rect rect)
    {
        int turns = doc.ViewQuarterTurns;
        doc.IsBusy = true;
        await Task.Yield();
        try
        {
            var region = await RegionCapture.ReadAsync(doc.Document, index, rect.X, rect.Y,
                rect.Width, rect.Height, CancellationToken.None, turns);
            if (Documents.Contains(doc) && OwnerWindow is { IsLoaded: true })
                new RegionDialog(region, _services) { Owner = OwnerWindow }.ShowDialog();
        }
        catch (UnauthorizedAccessException)
        {
            ErrorDialog.Show(OwnerWindow, Loc.Get("IxCapture"), Loc.Get("IxLocked"), "");
        }
        catch (Exception ex) { ErrorDialog.Show(OwnerWindow, Loc.Get("IxCapture"), ex.Message, ex.ToString()); }
        finally { doc.IsBusy = false; }
    }

    [RelayCommand]
    private void ReadingMarks()
    {
        if (ActiveDocument is not { IsBusy: false } doc) return;
        if (doc.FilePath == null || doc.PageCount < 1)
        {
            doc.StatusText = Loc.Get("IxNeedFile");
            return;
        }
        try { new ReadingMarksDialog(doc, doc.FilePath) { Owner = OwnerWindow }.ShowDialog(); }
        catch (Exception ex) { ErrorDialog.Show(OwnerWindow, Loc.Get("IxMarks"), ex.Message, ex.ToString()); }
    }
}
