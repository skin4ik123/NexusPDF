using NexusPdf.Printing;
using NexusPdf.Ux;

namespace NexusPdf.UnitTests;

public sealed class PrintCopyTests
{
    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("1 2")]
    [InlineData("3a")]
    [InlineData("1000")]
    [InlineData("99999999999999")]
    public void Invalid_input_has_no_printable_quantity(string text)
    {
        Assert.Null(PrintCopyCount.Parse(text));
        Assert.Equal(1, PrintCopyCount.Step(text, increase: true));
    }

    [Theory]
    [InlineData("1", 1, 2)]
    [InlineData(" 20 ", 19, 21)]
    [InlineData("008", 7, 9)]
    [InlineData("999", 998, 999)]
    public void Steps_use_the_entered_number_and_stop_at_limits(string text, int down, int up)
    {
        Assert.Equal(down, PrintCopyCount.Step(text, increase: false));
        Assert.Equal(up, PrintCopyCount.Step(text, increase: true));
    }

    [Theory]
    [InlineData(true, 3, CollationExecutor.Printer)]
    [InlineData(true, 2, CollationExecutor.Application)]
    [InlineData(false, 99, CollationExecutor.Application)]
    public void Three_duplex_copies_preserve_the_last_half_sheet_of_each_set(
        bool collate, int maximum, CollationExecutor executor)
    {
        var caps = new PrinterCapabilities { PrinterName = "Test", SupportsCollation = collate, MaxCopies = maximum };
        var paper = new PaperSizeOption("A4", new SizePt(595, 842));
        var pages = Enumerable.Range(0, 3).Select(i => new SourcePage("doc", i, paper.SizePt)).ToList();
        var sheets = new PrintLayoutEngine().BuildSheets(pages, new LayoutSettings(), paper, caps);
        var plan = new PrintJobPlan
        {
            JobName = "Test", PrinterName = caps.PrinterName, Capabilities = caps, Sheets = sheets,
            Copies = 3, Duplex = DuplexMode.LongEdge, CollationBy = caps.CollateCopies(3),
        };
        Assert.Equal(executor, plan.CollationBy);
        Assert.Equal(6, plan.SheetCount);
        Assert.Equal(9, plan.SideCount);
        var preview = PrintPreviewDetails.From(plan);
        Assert.Equal(2, preview.SheetsPerSet);
        Assert.Equal(6, preview.TotalSheets);
        Assert.Equal(9, preview.PrintedSides);
        Assert.True(preview.ExtraBack);
        Assert.True(preview.LastBackBlank);
        Assert.Equal(PreviewFlip.Long, preview.Flip);
        Assert.Equal(3, plan.Sheets.Count);
        Assert.Equal(executor == CollationExecutor.Application,
            Preflight.Analyze(plan).Any(issue => issue.Code == Preflight.CodeCollateInApp));
    }

    [Theory]
    [InlineData(DuplexMode.Simplex, 3, false, 3, PreviewFlip.None, false, false)]
    [InlineData(DuplexMode.ShortEdge, 4, false, 2, PreviewFlip.Short, true, false)]
    [InlineData(DuplexMode.ShortEdge, 3, true, 2, PreviewFlip.Short, false, true)]
    [InlineData(DuplexMode.LongEdge, 2, true, 1, PreviewFlip.Long, true, false)]
    [InlineData(DuplexMode.Manual, 1, false, 1, PreviewFlip.None, false, true)]
    [InlineData(DuplexMode.Manual, 3, false, 2, PreviewFlip.Long, false, true)]
    [InlineData(DuplexMode.Manual, 4, true, 2, PreviewFlip.Short, false, false)]
    public void PreviewReflectsOrientationAndManualFlipWithoutChangingPrintedSides(
        DuplexMode duplex, int count, bool landscape, int expected, PreviewFlip flip, bool horizontal, bool extra)
    {
        var size = landscape ? new SizePt(842, 595) : new SizePt(595, 842);
        var paper = new PaperSizeOption("A4", size);
        var caps = new PrinterCapabilities { PrinterName = "test" };
        var pages = Enumerable.Range(0, count).Select(i => new SourcePage("doc", i, size)).ToList();
        var engine = new PrintLayoutEngine();
        var settings = new LayoutSettings { Duplex = duplex };
        var plan = new PrintJobPlan
        {
            JobName = "test", PrinterName = caps.PrinterName, Capabilities = caps,
            Sheets = engine.ApplyDuplexPairing(engine.BuildSheets(pages, settings, paper, caps), duplex, settings.Imposition),
            Duplex = duplex, Copies = 3,
        };
        var result = PrintPreviewDetails.From(plan);
        Assert.Equal(count, plan.Sheets.Count);
        Assert.Equal(expected, result.SheetsPerSet);
        Assert.Equal(expected * 3, result.TotalSheets);
        Assert.Equal(count * 3, result.PrintedSides);
        Assert.Equal(flip, result.Flip);
        Assert.Equal(horizontal, result.FlipAtTopOrBottom(size));
        Assert.Equal(extra, result.ExtraBack);
        Assert.Equal(extra, result.LastBackBlank);
        var original = plan.Sheets[0] with { HardMarginsPt = new MarginsPt(2, 4, 6, 8) };
        var portrait = new PaperSizeOption("A4", new SizePt(595, 842));
        var previewMargins = PrintPreviewDetails.DisplayMargins(original, portrait);
        Assert.Equal(landscape ? new MarginsPt(4, 6, 8, 2) : original.HardMarginsPt, previewMargins);
        Assert.Equal(new MarginsPt(2, 4, 6, 8), original.HardMarginsPt);
    }
}
