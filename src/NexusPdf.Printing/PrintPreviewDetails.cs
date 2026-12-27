namespace NexusPdf.Printing;

public enum PreviewFlip { None, Long, Short }

/// <summary>Physical paper for one set and for the job. Preview-only sides never enter the print plan.</summary>
public readonly record struct PrintPreviewDetails(
    int SheetsPerSet, int TotalSheets, int PrintedSides, bool ExtraBack, bool LastBackBlank, PreviewFlip Flip)
{
    public static PrintPreviewDetails From(PrintJobPlan plan)
    {
        var sides = plan.Sheets.Count;
        var duplex = plan.Duplex != DuplexMode.Simplex;
        var extraBack = duplex && sides % 2 != 0;
        var emptyLast = duplex && sides > 0 && (extraBack ||
            plan.Sheets[^1] is { IsInsertedBlank: true, Marks.Count: 0 });
        var flip = !duplex || sides < 2 ? PreviewFlip.None : plan.Duplex switch
        {
            DuplexMode.ShortEdge => PreviewFlip.Short,
            DuplexMode.Manual when ManualDuplex.FlipsOnShortEdge(plan) => PreviewFlip.Short,
            _ => PreviewFlip.Long
        };
        return new(duplex ? (sides + 1) / 2 : sides, plan.SheetCount, plan.SideCount,
            extraBack, emptyLast, flip);
    }

    // Match PrintLayoutEngine.ContentArea when the driver reports portrait margins
    // and the selected side is rotated. This method does not alter the print job.
    public static MarginsPt DisplayMargins(SheetPlan side, PaperSizeOption? driverPaper)
    {
        var m = side.HardMarginsPt;
        return driverPaper != null && side.PaperSizePt.IsLandscape != driverPaper.SizePt.IsLandscape
            ? new MarginsPt(m.TopPt, m.RightPt, m.BottomPt, m.LeftPt) : m;
    }

    public bool FlipAtTopOrBottom(SizePt paper) =>
        Flip != PreviewFlip.None && (Flip == PreviewFlip.Short) != paper.IsLandscape;
}
