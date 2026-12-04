using NexusPdf.Imaging.Scans;

namespace NexusPdf.UnitTests.Scans;

/// <summary>Растровые операции сканов: уменьшение, фильтры, порог Оцу.</summary>
public sealed class ScanRasterTests
{
    private static ScanRaster Flat(int w, int h, byte v) =>
        new(w, h, 1, Enumerable.Repeat(v, w * h).ToArray());

    [Fact]
    public void Resizing_A_Flat_Area_Keeps_Its_Value_Exactly()
    {
        var flat = Flat(301, 199, 173);
        Assert.All(flat.ResizeBox(97, 64).Pixels, v => Assert.Equal(173, v));
        Assert.All(flat.ResizeLanczos(150, 99).Pixels, v => Assert.Equal(173, v));
        Assert.All(flat.ResizeBilinear(40, 30).Pixels, v => Assert.Equal(173, v));
    }

    [Fact]
    public void Box_Resize_Averages_Whole_Windows()
    {
        // 4 → 2: каждый выходной пиксель — среднее двух входных.
        var row = new ScanRaster(4, 1, 1, new byte[] { 0, 100, 200, 250 });
        Assert.Equal(new byte[] { 50, 225 }, row.ResizeBox(2, 1).Pixels);
    }

    [Fact]
    public void Max_And_Min_Filters_Grow_And_Shrink_Ink()
    {
        var dot = Flat(5, 5, 0);
        dot.Pixels[12] = 255;
        Assert.Equal(9, dot.MaxFilter(3).Pixels.Count(v => v == 255));
        Assert.Equal(0, dot.MinFilter(3).Pixels.Count(v => v == 255));
    }

    [Fact]
    public void Otsu_Splits_Two_Clusters_Between_Them()
    {
        var hist = new int[256];
        hist[30] = 1000;
        hist[240] = 9000;
        Assert.InRange(ScanRaster.OtsuThreshold(hist), 30, 239);
    }

    [Fact]
    public void Gray_Uses_The_Usual_Luma_Weights()
    {
        var rgb = new ScanRaster(1, 1, 3, new byte[] { 255, 0, 0 });
        Assert.InRange(rgb.ToGray().Pixels[0], 75, 77); // 0.299 × 255
    }
}
