using NexusPdf.Application;

namespace NexusPdf.UnitTests;

public sealed class ValueComparisonTests
{
    [Fact]
    public void Rows_can_move_without_hiding_changed_amounts_or_dates()
    {
        var result = ValueComparison.Compare(
            "Subtotal 1 000,50 €\nDate 2026-12-05\nTotal 2,345.01 USD\nTax 15%",
            "Tax 15%\nDate 2026-12-06\nTotal 2,345.11 USD\nSubtotal 1 000,50 €", 100, default);
        Assert.Equal(ValueScanStatus.Complete, result.Status);
        Assert.Equal(2, result.Changes.Count);
        Assert.Contains(result.Changes, x => x.Kind == ComparedValueKind.Date && x.After == "2026-12-06");
        Assert.Contains(result.Changes, x => x.Before == "2,345.01 USD" && x.After == "2,345.11 USD");
    }

    [Theory]
    [InlineData("Платіж 1\u00a0234,56 грн", "Платіж 1\u00a0235,56 грн", "1\u00a0235,56 грн")]
    [InlineData("Amount $1,234.20", "Amount $1,234.40", "$1,234.40")]
    [InlineData("Номер 000123", "Номер 000124", "000124")]
    [InlineData("Date 03/04/2026", "Date 04/03/2026", "04/03/2026")]
    [InlineData("Ставка 10,5%", "Ставка 10,9%", "10,9%")]
    public void Values_preserve_document_notation(string before, string after, string changed)
    {
        var result = ValueComparison.Compare(before, after, 100, default);
        Assert.Equal(changed, Assert.Single(result.Changes).After);
    }

    [Fact]
    public void Duplicates_and_missing_pages_do_not_shift_the_rest()
    {
        var result = ValueComparison.Compare("Fee 10\nFee 11", "Fee 10\nFee 10\nFee 11", 100, default);
        var added = Assert.Single(result.Changes);
        Assert.Null(added.Before);
        Assert.Equal("10", added.After);
        Assert.Null(Assert.Single(ValueComparison.Compare("Fee 12", null, 1, default).Changes).After);
        var withoutText = ValueComparison.Compare("Fee 12", "", 1, default);
        Assert.Equal(ValueScanStatus.MissingText, withoutText.Status);
        Assert.Empty(withoutText.Changes);
    }

    [Fact]
    public void Column_exchange_is_visible_and_limits_are_explicit()
    {
        const string a = "Units 10 20";
        const string b = "Units 20 10";
        Assert.Equal(2, ValueComparison.Compare(a, b, 100, default).Changes.Count);
        var limited = ValueComparison.Compare(a, b, 1, default);
        Assert.Equal(ValueScanStatus.LimitExceeded, limited.Status);
        Assert.Single(limited.Changes);
        Assert.Throws<OperationCanceledException>(() => ValueComparison.Compare(a, b, 1, new CancellationToken(true)));
    }
}
