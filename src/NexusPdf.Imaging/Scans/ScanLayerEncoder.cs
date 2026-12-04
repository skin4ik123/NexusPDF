namespace NexusPdf.Imaging.Scans;

/// <summary>JPEG coding for the scan encoders, supplied by the PDF engine.</summary>
public interface IScanImageCodec
{
    /// <summary>Baseline JPEG of a grey or RGB raster.</summary>
    byte[] EncodeJpeg(ScanRaster image, int quality);

    /// <summary>A JPEG decoded to grey.</summary>
    ScanRaster DecodeGray(byte[] jpeg);
}

/// <summary>A 1-bit image coded as CCITT G4 (ink is black, /BlackIs1 false).</summary>
public sealed record G4Image(byte[] Data, int Width, int Height);

/// <summary>
/// A page scan as layers: paper (JPEG), coloured ink (a small JPEG shown
/// through its own 1-bit mask) and black text (a 1-bit mask painted in one grey).
/// </summary>
/// <param name="Text">Black text mask.</param>
/// <param name="InkLevel">Grey of the black text, 0..255.</param>
/// <param name="Tint">Mask of coloured ink, or null when there is none.</param>
/// <param name="Foreground">JPEG with the colour of the coloured ink (empty without Tint).</param>
/// <param name="Background">JPEG of the paper with the ink painted out.</param>
/// <param name="MaskDpi">Resolution of the masks.</param>
/// <param name="BackgroundDpi">Resolution of the paper layer.</param>
public sealed record ScanLayers(
    G4Image Text, int InkLevel, G4Image? Tint,
    byte[] Foreground, int ForegroundWidth, int ForegroundHeight,
    byte[] Background, int BackgroundWidth, int BackgroundHeight, int BackgroundChannels,
    double MaskDpi, double BackgroundDpi)
{
    public int TotalBytes => Text.Data.Length + (Tint?.Data.Length ?? 0) + Foreground.Length + Background.Length;
}

/// <summary>
/// Layered ("MRC") encoding of a scanned document page on white paper, as
/// office scanners' "high compression PDF" does:
///  - the text: a 1-bit CCITT G4 mask at up to 300 dpi, so letters stay crisp;
///  - the paper: the scan with the ink painted out, at about 100 dpi (JPEG);
///  - black text in one grey through its mask, and coloured ink (stamps,
///    signatures, pen) through a mask of its own with one colour per ~1 mm
///    block at 25 dpi, so black stays black and a blue stamp stays blue.
///
/// Only pages that are mostly white paper are taken. Tinted or aged paper,
/// photographs and anything the layers would not reproduce stay with the
/// ordinary JPEG: the result is compared with the scan at reading size and
/// must be at least as faithful as the JPEG it replaces.
/// </summary>
public static class ScanLayerEncoder
{
    public const double ForegroundDpi = 25;
    public const double ViewDpi = 75;
    public static readonly double[] MaskDpis = { 300, 240, 200 };
    public const int MinPaperLevel = 200;
    public const int MaxPaperChroma = 18;
    public const double MinPaperShare = 0.50;
    public const double MaxPhotoShare = 0.02;
    public const int ColourChroma = 40;

    /// <summary>Lowest scan density the 1-bit layers accept (200 dpi less rounding).</summary>
    public static bool DenseEnough(double dpi) => dpi >= MaskDpis[^1] * 0.98;

    /// <param name="scan">The page scan (grey or RGB) at <paramref name="dpi"/>.</param>
    /// <param name="budget">Bytes the page may take; masks step 300 → 240 → 200 dpi to fit.</param>
    /// <param name="compareJpeg">The JPEG this would replace; the layers must look no worse.</param>
    /// <returns>Layers, or null when the page is not a document on white paper.</returns>
    public static ScanLayers? Encode(
        ScanRaster scan, double dpi, int budget, IScanImageCodec codec,
        double backgroundDpi = 100, int backgroundQuality = 50, int foregroundQuality = 50,
        byte[]? compareJpeg = null)
    {
        if (!DenseEnough(dpi)) return null;
        var gray = scan.ToGray();
        int width = scan.Width, height = scan.Height;

        // Local paper colour: the bright envelope of a ~220 px copy.
        var step = Math.Max(1, (int)Math.Round(Math.Max(width, height) / 220.0));
        var small = step > 1 ? scan.Reduce(step) : scan;
        var paper = small.MaxFilter(5).BoxBlur(2);
        var paperGray = paper.ToGray();
        var level = ScanRaster.Percentile(paperGray.Histogram(), 0.5);
        if (level < MinPaperLevel) return null;
        if (paper.Channels == 3 && ScanRaster.Percentile(paper.Chroma().Histogram(), 0.5) > MaxPaperChroma)
            return null;

        var viewStep = Math.Max(1, (int)Math.Round(dpi / ViewDpi));
        var view = gray.Reduce(viewStep);
        var paperView = paperGray.ResizeBilinear(view.Width, view.Height);
        long nearPaper = 0;
        for (var i = 0; i < view.PixelCount; i++)
        {
            int p = paperView.Pixels[i];
            if (p - view.Pixels[i] < 30 && p >= level - 25) nearPaper++;
        }
        if ((double)nearPaper / view.PixelCount < MinPaperShare) return null;

        var spreadMax = view.MaxFilter(3).MaxFilter(3);
        var spreadMin = view.MinFilter(3).MinFilter(3);
        long flatMid = 0;
        for (var i = 0; i < view.PixelCount; i++)
        {
            int v = view.Pixels[i];
            if (spreadMax.Pixels[i] - spreadMin.Pixels[i] < 20 && v > 60 && v < level - 50) flatMid++;
        }
        if ((double)flatMid / view.PixelCount > MaxPhotoShare) return null;

        // Ink: weak contrast against the local paper that touches a strong core.
        // Stains and paper grain have no core; faint strokes of a letter do.
        var strongAt = Map(paperGray, p => Math.Max(0, Math.Min((int)(p * 0.60), p - 60)))
            .ResizeBilinear(width, height);
        var weakAt = Map(paperGray, p => Math.Max(0, Math.Min((int)(p * 0.80), p - 32)))
            .ResizeBilinear(width, height);
        var strong = new ScanRaster(width, height, 1);
        var weak = new ScanRaster(width, height, 1);
        for (var i = 0; i < gray.PixelCount; i++)
        {
            int g = gray.Pixels[i];
            if (g < strongAt.Pixels[i]) strong.Pixels[i] = 255;
            if (g < weakAt.Pixels[i]) weak.Pixels[i] = 255;
        }
        var strongNear = strong.Grow(2);
        var ink = new ScanRaster(width, height, 1);
        for (var i = 0; i < ink.PixelCount; i++)
            if (weak.Pixels[i] != 0 && strongNear.Pixels[i] != 0) ink.Pixels[i] = 255;

        // Paper layer: ink painted over with the paper colour, at ~100 dpi.
        var paperFull = paper.ResizeBilinear(width, height);
        var cover = ink.Grow(2);
        var painted = new ScanRaster(width, height, scan.Channels);
        var n = scan.Channels;
        for (var i = 0; i < cover.PixelCount; i++)
        {
            var src = cover.Pixels[i] != 0 ? paperFull.Pixels : scan.Pixels;
            for (var c = 0; c < n; c++)
                painted.Pixels[i * n + c] = src[i * n + c];
        }
        var bgStep = Math.Max(1, (int)Math.Round(dpi / Math.Max(50.0, backgroundDpi)));
        var background = painted.Reduce(bgStep);
        var bgData = codec.EncodeJpeg(background, backgroundQuality);

        // Black text and coloured ink get separate masks: black stays black,
        // and a stamp's blue never mixes with the text printed under it.
        ScanRaster? coloured = null;
        if (scan.Channels == 3)
        {
            // A 3 × 3 mean removes the colour fringes JPEG leaves on black
            // letters; stamp and pen strokes keep their colour.
            var chroma = scan.Chroma().BoxBlur(1);
            coloured = new ScanRaster(width, height, 1);
            for (var i = 0; i < coloured.PixelCount; i++)
                if (ink.Pixels[i] != 0 && chroma.Pixels[i] > ColourChroma) coloured.Pixels[i] = 255;
            if (coloured.Coverage() < 0.00002) coloured = null;
        }
        var black = ink;
        if (coloured != null)
        {
            black = new ScanRaster(width, height, 1);
            for (var i = 0; i < black.PixelCount; i++)
                if (ink.Pixels[i] != 0 && coloured.Pixels[i] == 0) black.Pixels[i] = 255;
        }

        // Black ink is one grey, taken from the glyph cores (edges would make it pale).
        long coreSum = 0, coreCount = 0;
        for (var i = 0; i < black.PixelCount; i++)
        {
            if (strong.Pixels[i] == 0 || black.Pixels[i] == 0) continue;
            coreSum += gray.Pixels[i];
            coreCount++;
        }
        var inkLevel = 30;
        if (coreCount >= black.PixelCount * 0.0002 && coreCount > 0)
            inkLevel = (int)(coreSum / coreCount);
        inkLevel = Math.Clamp(inkLevel, 0, 120);

        // Coloured ink: the mean colour of its pixels per ~1 mm block; empty
        // blocks take the page's mean ink colour, which keeps the tiny JPEG smooth.
        ScanRaster? foreground = null;
        var fgData = Array.Empty<byte>();
        if (coloured != null)
        {
            var fgStep = Math.Max(1, (int)Math.Round(dpi / ForegroundDpi));
            var inked = new ScanRaster(width, height, 3);
            long r = 0, g = 0, b = 0, count = 0;
            for (var i = 0; i < coloured.PixelCount; i++)
            {
                if (coloured.Pixels[i] == 0) continue;
                inked.Pixels[i * 3] = scan.Pixels[i * 3];
                inked.Pixels[i * 3 + 1] = scan.Pixels[i * 3 + 1];
                inked.Pixels[i * 3 + 2] = scan.Pixels[i * 3 + 2];
                r += scan.Pixels[i * 3];
                g += scan.Pixels[i * 3 + 1];
                b += scan.Pixels[i * 3 + 2];
                count++;
            }
            var mean = new[] { r / (double)count, g / (double)count, b / (double)count };
            var coverSmall = coloured.Reduce(fgStep);
            var inkedSmall = inked.Reduce(fgStep);
            foreground = new ScanRaster(inkedSmall.Width, inkedSmall.Height, 3);
            for (var i = 0; i < coverSmall.PixelCount; i++)
            {
                int c = coverSmall.Pixels[i];
                for (var k = 0; k < 3; k++)
                {
                    var value = c > 6 ? inkedSmall.Pixels[i * 3 + k] * 255.0 / (c + 0.0001) : mean[k];
                    foreground.Pixels[i * 3 + k] = (byte)Math.Clamp((int)value, 0, 255);
                }
            }
            fgData = codec.EncodeJpeg(foreground, foregroundQuality);
        }

        // Masks: the highest resolution within the budget.
        (ScanRaster Bw, G4Image G4) MaskAt(ScanRaster source, double maskDpi)
        {
            ScanRaster bw;
            if (maskDpi >= dpi * 0.98)
            {
                bw = source;
            }
            else
            {
                var scaled = source.ResizeBox(
                    Math.Max(16, (int)Math.Round(width * maskDpi / dpi)),
                    Math.Max(16, (int)Math.Round(height * maskDpi / dpi)));
                bw = new ScanRaster(scaled.Width, scaled.Height, 1);
                for (var i = 0; i < bw.PixelCount; i++)
                    if (scaled.Pixels[i] >= 112) bw.Pixels[i] = 255;
            }
            return (bw, new G4Image(CcittG4Encoder.Encode(bw.Pixels, bw.Width, bw.Height), bw.Width, bw.Height));
        }

        (ScanRaster Bw, G4Image G4)? chosenText = null;
        (ScanRaster Bw, G4Image G4)? tint = null;
        double chosenDpi = 0;
        foreach (var maskDpi in MaskDpis)
        {
            if (maskDpi > dpi * 1.02) continue;
            chosenText = MaskAt(black, maskDpi);
            tint = coloured != null ? MaskAt(coloured, maskDpi) : null;
            chosenDpi = Math.Min(maskDpi, dpi);
            var total = chosenText.Value.G4.Data.Length + (tint?.G4.Data.Length ?? 0) + bgData.Length + fgData.Length;
            if (total <= budget) break;
        }
        if (chosenText is not { } text) return null;

        // What a viewer shows, at reading size, against the scan.
        ScanRaster CoverOf(ScanRaster bw) => bw.ResizeBox(view.Width, view.Height); // 255 = ink
        var shown = background.ToGray().ResizeBilinear(view.Width, view.Height);
        if (tint is { } t && foreground != null)
            shown = Blend(foreground.ToGray().ResizeBilinear(view.Width, view.Height), shown, CoverOf(t.Bw));
        shown = Blend(ScanRaster.Filled(view.Width, view.Height, (byte)inkLevel), shown, CoverOf(text.Bw));
        var (mean0, peak0) = DiffStats(shown, view);
        if (compareJpeg != null)
        {
            var other = codec.DecodeGray(compareJpeg).ResizeBox(view.Width, view.Height);
            var (otherMean, otherPeak) = DiffStats(other, view);
            // 5 %: shrinking both to reading size shifts letter edges by a
            // fraction of a pixel, which is noise rather than a difference anyone sees.
            if (mean0 > otherMean * 1.05 + 0.3 || peak0 > otherPeak + 12) return null;
        }

        return new ScanLayers(
            text.G4, inkLevel, tint?.G4,
            fgData, foreground?.Width ?? 0, foreground?.Height ?? 0,
            bgData, background.Width, background.Height, background.Channels,
            chosenDpi, dpi / bgStep);
    }


    private static ScanRaster Map(ScanRaster gray, Func<int, int> f)
    {
        var lut = new byte[256];
        for (var v = 0; v < 256; v++) lut[v] = (byte)Math.Clamp(f(v), 0, 255);
        var result = new ScanRaster(gray.Width, gray.Height, 1);
        for (var i = 0; i < gray.PixelCount; i++) result.Pixels[i] = lut[gray.Pixels[i]];
        return result;
    }

    /// <summary>a where the mask is 255, b where it is 0, blended between.</summary>
    private static ScanRaster Blend(ScanRaster a, ScanRaster b, ScanRaster mask)
    {
        var result = new ScanRaster(a.Width, a.Height, 1);
        for (var i = 0; i < result.PixelCount; i++)
        {
            int m = mask.Pixels[i];
            result.Pixels[i] = (byte)((a.Pixels[i] * m + b.Pixels[i] * (255 - m) + 127) / 255);
        }
        return result;
    }

    /// <summary>Mean and 99.5th percentile of the absolute grey difference.</summary>
    public static (double Mean, int Peak) DiffStats(ScanRaster a, ScanRaster b)
    {
        var hist = new long[256];
        var count = Math.Min(a.PixelCount, b.PixelCount);
        for (var i = 0; i < count; i++) hist[Math.Abs(a.Pixels[i] - b.Pixels[i])]++;
        double sum = 0;
        for (var v = 0; v < 256; v++) sum += v * (double)hist[v];
        var mean = sum / Math.Max(1, count);
        long acc = 0;
        for (var v = 255; v >= 0; v--)
        {
            acc += hist[v];
            if (acc > count * 0.005) return (mean, v);
        }
        return (mean, 0);
    }
}
