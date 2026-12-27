using NexusPdf.Ux;

namespace NexusPdf.UnitTests;

public sealed class ZoomStepsTests
{
    [Theory]
    [InlineData(1.10)]
    [InlineData(1.15)]
    public void StepAlwaysVisitsActualSizeOnceInEitherDirection(double factor)
    {
        foreach (var increase in new[] { true, false })
        {
            var start = increase ? .25 : 8;
            var end = increase ? 8 : .25;
            var zoom = start;
            var stops = 0;
            for (int i = 0; i < 64 && zoom != end; i++)
            {
                var next = ZoomSteps.Next(zoom, increase, factor);
                Assert.True(increase ? next > zoom : next < zoom);
                if (next == 1) stops++;
                zoom = next;
            }
            Assert.Equal(end, zoom);
            Assert.Equal(1, stops);
            Assert.Equal(end, ZoomSteps.Next(end, increase, factor));
        }
    }

    [Theory]
    [InlineData(.906, true, 1.10)]
    [InlineData(.97, true, 1.15)]
    [InlineData(1.104, false, 1.10)]
    [InlineData(1.04, false, 1.15)]
    [InlineData(.9999999999, true, 1.10)]
    [InlineData(1.0000000001, false, 1.15)]
    public void StopsAtExactScaleEvenForNearMisses(double value, bool increase, double factor)
    {
        Assert.Equal(1, ZoomSteps.Next(value, increase, factor));
        Assert.NotEqual(1, ZoomSteps.Next(1, increase, factor));
    }

    [Theory]
    [InlineData("25", .25)]
    [InlineData(" 100 % ", 1)]
    [InlineData(" 132,5%", 1.325)]
    [InlineData("105.5", 1.055)]
    [InlineData("799.99%", 7.9999)]
    [InlineData("800%", 8)]
    public void BothKeyboardLayoutsAndOptionalPercentAreAccepted(string input, double expected)
    {
        Assert.True(ZoomSteps.TryParsePercent(input, out var zoom));
        Assert.Equal(expected, zoom, 10);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nan")]
    [InlineData("Infinity")]
    [InlineData("24.999")]
    [InlineData("800.1%")]
    [InlineData("-50")]
    [InlineData("1e2")]
    [InlineData("100%%")]
    [InlineData("1 00%")]
    [InlineData("12,3.4%")]
    public void RejectsInvalidInputs(string? input) =>
        Assert.False(ZoomSteps.TryParsePercent(input, out _));

    [Fact]
    public void LargeManualZoomKeepsFitLimitsAndPreviewAllocationBounded()
    {
        Assert.Equal(4, ZoomFitting.ByWidth(8_000, 200, 0));
        Assert.Equal(8, ZoomSteps.Clamp(8));
        Assert.Equal(25, ZoomSteps.Presets[0]);
        Assert.Equal(800, ZoomSteps.Presets[^1]);
        Assert.Contains(100, ZoomSteps.Presets);
        foreach (int percent in ZoomSteps.Presets)
            Assert.Equal(percent / 100d, ZoomSteps.Clamp(percent / 100d));

        // A4 at 800% with a 200% display scale. Only the visible tiles render in full detail.
        var (width, height) = ViewportLayout.PreviewSize(12_700, 17_961);
        Assert.True((long)width * height <= 1_500_000);
    }
}
