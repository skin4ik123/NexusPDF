using NexusPdf.Imaging;
using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.UnitTests;

public sealed class InkAndPaperTests
{
    [Fact]
    public void Uneven_paper_becomes_transparent_without_mutating_input()
    {
        var pixels = new byte[128 * 40 * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            var x = i / 4 % 128;
            var paper = (byte)(225 + x / 5);
            pixels[i] = pixels[i+1] = pixels[i+2] = paper;
            pixels[i+3] = 255;
        }
        var k = (128 * 20 + 62) * 4;
        pixels[k] = 186;
        pixels[k+1] = 57;
        pixels[k+2] = 21;
        pixels[k+3] = 157;
        var copy = pixels.ToArray();
        var image = InkOnPaper.Prepare(pixels, 128, 40, true, 24, false, null);
        Assert.Equal(copy, pixels);
        Assert.InRange((int)image.Pixels[k+3], 110, 157);
        Assert.True(image.Pixels[k] > image.Pixels[k+1]);
        for (int i = 0; i < pixels.Length; i+=4)
            if (i != k) Assert.Equal(0, image.Pixels[i+3]);
        var crop = InkOnPaper.Prepare(pixels, 128, 40, true, 24, true, 0x102030);
        Assert.Equal((5, 5), (crop.Width, crop.Height));
        Assert.Equal(new byte[] { 48, 32, 16 }, crop.Pixels[48..51]);
    }

    [Fact]
    public void Empty_ink_cannot_be_inserted_and_regular_photos_are_untouched()
    {
        var white = Enumerable.Repeat((byte)255, 64 * 64 * 4).ToArray();
        Assert.Empty(InkOnPaper.Prepare(white, 64, 64, true, 10, true, null).Pixels);
        Assert.Same(white, InkOnPaper.Prepare(white, 64, 64, false, 10, false, null).Pixels);
        Assert.Throws<ArgumentException>(() => InkOnPaper.Prepare(white, 63, 64, false, 0, false, null));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(-1)]
    [InlineData(2)]
    public void Repeated_rotated_mark_keeps_its_visual_position(int angle)
    {
        var mark = new ImageOverlay(new byte[] { 10, 44, 100, 128 }, 1, 1, 10, 10, 60, 30)
            { Layer = ImageLayer.Multiply, Opacity = 194 };
        var copy = RepeatImageOperation.ForTarget(mark, new PdfPageDescriptor(600, 800), .25, .70, angle)
            with { PlacedRotation = (3 + angle + 4) % 4 };
        var (mapped, _) = OverlayDisplayMapper.ToFrame(copy, 3, 600, 800);
        var drawn = Assert.IsType<ImageOverlay>(mapped);
        Assert.Same(mark.Bgra, drawn.Bgra);
        Assert.Equal(ImageLayer.Multiply, drawn.Layer);
        Assert.Equal(194, drawn.Opacity);
        Assert.Equal(150, drawn.XPt + drawn.WidthPt / 2, 4);
        Assert.Equal(560, drawn.YPt + drawn.HeightPt / 2, 4);
    }

    [Fact]
    public void Clarity_is_opt_in_and_preserves_alpha()
    {
        var pixels = Enumerable.Range(0, 9).SelectMany(i =>
        {
            byte colour = i == 4 ? (byte)96 : (byte)218;
            return new[] { colour, colour, colour, (byte)240 };
        }).ToArray();
        var copy = pixels.ToArray();
        Assert.False(ScanDetail.Apply(pixels, 3, 3, 0, 0));
        Assert.Equal(copy, pixels);
        Assert.True(ScanDetail.Apply(pixels, 3, 3, 28, 46));
        Assert.True(pixels[16] < copy[16]);
        Assert.True(pixels[4] > copy[4]);
        Assert.Equal(240, pixels[19]);
    }
}
