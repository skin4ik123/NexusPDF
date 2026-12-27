namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class DocumentViewModel
{
    // Kept on the tab, outside the PDF model, history, session and print plan.
    public int ViewQuarterTurns { get; private set; }

    public void RotateView(int deltaQuarterTurns)
    {
        int turns = (ViewQuarterTurns + deltaQuarterTurns % 4 + 4) % 4;
        if (turns == ViewQuarterTurns || Pages.Count == 0) return;
        if (IsOrganizeMode) IsOrganizeMode = false;

        ViewQuarterTurns = turns;
        _bottoms = null;
        ApplyFit();
        foreach (var page in _attachedPages.ToArray())
            page.NotifyViewRotationChanged();
        OnPropertyChanged(nameof(ViewQuarterTurns));
    }
}
