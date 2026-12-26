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
        Assert.Equal(executor == CollationExecutor.Application,
            Preflight.Analyze(plan).Any(issue => issue.Code == Preflight.CodeCollateInApp));
    }
}
