namespace NexusPdf.Imaging.Scans;

/// <summary>
/// Decides whether a page scan can become a plain 1-bit image without losing
/// anything a reader would miss, and at which grey level to cut it.
///
/// Refused: colour (a blue signature, a stamp), grey areas (shading,
/// photographs), tinted or aged paper, and pale marks (pencil, a faint
/// stamp) lighter than the ink. Those pages keep their grey levels.
/// </summary>
public static class BilevelClassifier
{
    /// <summary>Paper brighter than this is white office paper.</summary>
    public const int MinPaperLevel = 215;

    /// <summary>The grey level to cut the scan at, or null to keep it in grey/colour.</summary>
    public static int? Threshold(ScanRaster scan)
    {
        var small = Fit(scan, 1000);
        var count = small.PixelCount;
        if (small.Channels == 3)
        {
            // Colour anywhere (even a thin signature) would turn black.
            var spread = small.Chroma().Histogram();
            long coloured = 0;
            for (var v = 48; v < 256; v++) coloured += spread[v];
            if (coloured > count * 0.0001) return null;
            small = small.ToGray();
        }

        var hist = small.Histogram();
        var paper = 128;
        for (var v = 129; v < 256; v++)
            if (hist[v] > hist[paper]) paper = v;
        if (paper < MinPaperLevel) return null;

        var threshold = ScanRaster.OtsuThreshold(hist);
        if (threshold < 60 || threshold >= paper - 20) return null;

        // Flat mid-grey regions (shading, photographs); glyph edges are never flat.
        var coarse = Fit(small, 600);
        var max = coarse.MaxFilter(3).MaxFilter(3);
        var min = coarse.MinFilter(3).MinFilter(3);
        long flat = 0;
        for (var i = 0; i < coarse.PixelCount; i++)
        {
            int v = coarse.Pixels[i];
            if (max.Pixels[i] - min.Pixels[i] < 24 && v > 40 && v < paper - 40) flat++;
        }
        if (flat > coarse.PixelCount * 0.002) return null;

        // Pale strokes that do not touch ink would vanish.
        var gray = scan.ToGray();
        var step = Math.Max(1, (int)Math.Round(Math.Max(gray.Width, gray.Height) / 1000.0));
        var dark = step > 1 ? gray.MinReduce(step) : gray;
        var inkMask = new ScanRaster(dark.Width, dark.Height, 1);
        for (var i = 0; i < dark.PixelCount; i++)
            inkMask.Pixels[i] = dark.Pixels[i] <= threshold ? (byte)255 : (byte)0;
        // One reduced pixel around the ink covers anti-aliased glyph edges.
        inkMask = inkMask.MaxFilter(3);
        long pale = 0;
        for (var i = 0; i < dark.PixelCount; i++)
        {
            int v = dark.Pixels[i];
            if (v > threshold && v < paper - 25 && inkMask.Pixels[i] == 0) pale++;
        }
        if (pale > dark.PixelCount * 0.0003) return null;
        return threshold;
    }

    /// <summary>1-bit ink mask (255 = ink) of a grey raster cut at a threshold.</summary>
    public static ScanRaster Cut(ScanRaster gray, int threshold)
    {
        var g = gray.ToGray();
        var mask = new ScanRaster(g.Width, g.Height, 1);
        for (var i = 0; i < g.PixelCount; i++)
            mask.Pixels[i] = g.Pixels[i] <= threshold ? (byte)255 : (byte)0;
        return mask;
    }

    internal static ScanRaster Fit(ScanRaster raster, int box)
    {
        var longest = Math.Max(raster.Width, raster.Height);
        if (longest <= box) return raster;
        var scale = (double)box / longest;
        return raster.ResizeBox(
            Math.Max(1, (int)Math.Round(raster.Width * scale)),
            Math.Max(1, (int)Math.Round(raster.Height * scale)));
    }
}
