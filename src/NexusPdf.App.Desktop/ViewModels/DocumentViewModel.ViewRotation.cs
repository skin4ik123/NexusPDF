namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class DocumentViewModel
{
    // Kept on the tab, outside the PDF model, history, session and print plan.
    public int ViewQuarterTurns { get; private set; }

    // Both temporary turns and committed PDF rotations (including undo/redo)
    // need a page-relative reading anchor instead of an absolute scroll offset.
    internal event EventHandler? RotationChanged;

    public void RotateView(int deltaQuarterTurns)
    {
        int turns = (ViewQuarterTurns + deltaQuarterTurns % 4 + 4) % 4;
        if (turns == ViewQuarterTurns || Pages.Count == 0) return;
        if (IsOrganizeMode) IsOrganizeMode = false;
        SetViewRotation(turns);
    }

    private void SetViewRotation(int turns)
    {
        ViewQuarterTurns = turns;
        _bottoms = null;
        ApplyFit();
        foreach (var page in _attachedPages.ToArray())
            page.NotifyViewRotationChanged();
        OnPropertyChanged(nameof(ViewQuarterTurns));
        RotationChanged?.Invoke(this, EventArgs.Empty);
    }
}
