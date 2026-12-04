using NexusPdf.Imaging.Scans;

namespace NexusPdf.UnitTests.Scans;

/// <summary>
/// Что можно хранить 1-битом, а что нет: решение обязано отказывать на всём,
/// что 1-бит испортил бы (цвет, оттенки, тонированная бумага, карандаш).
/// </summary>
public sealed class ScanClassifierTests
{
    /// <summary>Белая бумага с «строками» чёрного текста и шумом сканера.</summary>
    private static ScanRaster Page(int channels, Action<ScanRaster, int, int>? extra = null, int paper = 246)
    {
        const int w = 1200, h = 1600;
        var r = new ScanRaster(w, h, channels);
        uint seed = 5;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            seed = seed * 1664525 + 1013904223;
            var text = y % 40 < 12 && x % 9 < 3 && x > 100 && x < 1100 && y > 100 && y < 1500;
            var v = text ? 30 : paper + (int)(seed >> 29) - 4;
            for (var c = 0; c < channels; c++)
                r.Pixels[(y * w + x) * channels + c] = (byte)Math.Clamp(v, 0, 255);
        }
        extra?.Invoke(r, w, h);
        return r;
    }

    private static void Fill(ScanRaster r, int w, int x0, int y0, int x1, int y1, params byte[] colour)
    {
        for (var y = y0; y < y1; y++)
        for (var x = x0; x < x1; x++)
        for (var c = 0; c < r.Channels; c++)
            r.Pixels[(y * w + x) * r.Channels + c] = colour[Math.Min(c, colour.Length - 1)];
    }

    [Fact]
    public void Black_Text_On_White_Paper_Gets_A_Threshold_Between_Ink_And_Paper()
    {
        var threshold = BilevelClassifier.Threshold(Page(1));
        Assert.NotNull(threshold);
        Assert.InRange(threshold!.Value, 31, 225);
    }

    [Fact]
    public void A_Blue_Signature_Keeps_The_Page_In_Colour()
    {
        var page = Page(3, (r, w, _) => Fill(r, w, 600, 1450, 900, 1470, 30, 40, 160));
        Assert.Null(BilevelClassifier.Threshold(page));
    }

    [Fact]
    public void A_Grey_Shaded_Box_Keeps_The_Greys()
    {
        var page = Page(1, (r, w, _) => Fill(r, w, 200, 200, 700, 500, 150));
        Assert.Null(BilevelClassifier.Threshold(page));
    }

    [Fact]
    public void Tinted_Paper_Is_Not_Office_Paper()
    {
        Assert.Null(BilevelClassifier.Threshold(Page(1, paper: 200)));
    }

    [Fact]
    public void Pale_Pencil_Away_From_The_Ink_Is_Not_Thrown_Away()
    {
        var page = Page(1, (r, w, _) => Fill(r, w, 150, 1520, 1050, 1526, 170));
        Assert.Null(BilevelClassifier.Threshold(page));
    }

    [Fact]
    public void Cut_Marks_Ink_At_And_Below_The_Threshold()
    {
        var gray = new ScanRaster(3, 1, 1, new byte[] { 10, 100, 101 });
        Assert.Equal(new byte[] { 255, 255, 0 }, BilevelClassifier.Cut(gray, 100).Pixels);
    }
}
