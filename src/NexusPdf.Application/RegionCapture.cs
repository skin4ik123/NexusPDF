using NexusPdf.Pdf.Abstractions;
using NexusPdf.Printing;

namespace NexusPdf.Application;

public sealed record RegionCapture(RenderedPageImage Image, double Dpi)
{
    // The two physical dimensions are kept separately from the rounded crop
    // pixels. Actual-size printing must be accurate even at fractional DPI.
    public double WidthPoints { get; private init; }
    public double HeightPoints { get; private init; }
    public PrintPermissions PrintRights { get; private init; } = new(false, false);

    // Coordinates are points in the displayed (rotated) page. For large drawings
    // use a clipped device so even a small stamp can be read at full resolution.
    public static async Task<RegionCapture> ReadAsync(OpenedDocument document, int index,
        double x, double y, double width, double height, CancellationToken ct, int viewQuarterTurns = 0)
    {
        var page = document.Session.Model.Pages[index];
        var primary = document.PrimaryHandle;
        var source = document.Handles[page.SourceId];
        var permissions = await primary.GetPermissionsAsync(ct).ConfigureAwait(false);
        if (source != primary)
            permissions &= await source.GetPermissionsAsync(ct).ConfigureAwait(false);
        if ((permissions & 16) == 0) throw new UnauthorizedAccessException();

        var size = document.GetLogicalPageSize(index);
        var pw = size.WidthPoints;
        var ph = size.HeightPoints;
        var left = Math.Max(0, x);
        var top = Math.Max(0, y);
        var right = Math.Min(pw, x + width);
        var bottom = Math.Min(ph, y + height);
        if (!(right > left && bottom > top) || !double.IsFinite(pw + ph))
            throw new ArgumentOutOfRangeException(nameof(width));

        await using var pageLease = await document.AcquireExportPageAsync(index, ct).ConfigureAwait(false);
        var (handle, number, rotation) = pageLease;
        var renderer = handle as IScreenRegionRenderer;
        var rw = renderer == null ? pw : right - left;
        var rh = renderer == null ? ph : bottom - top;
        var scale = Math.Min(300d / 72, Math.Min(Math.Sqrt(12_000_000d / (rw * rh)),
            Math.Min(16000 / Math.Max(rw, rh), 500000 / Math.Max(pw, ph))));
        var w = Math.Max(1, (int)Math.Round(pw * scale));
        var h = Math.Max(1, (int)Math.Round(ph * scale));
        // Round dimensions independently of the origin. A half-pixel offset
        // must not add an extra row and column to a fixed physical size.
        int cw = Math.Clamp((int)Math.Round((right - left) * scale), 1, w);
        int ch = Math.Clamp((int)Math.Round((bottom - top) * scale), 1, h);
        int x0 = Math.Clamp((int)Math.Round(left / pw * w), 0, w - cw);
        int y0 = Math.Clamp((int)Math.Round(top / ph * h), 0, h - ch);
        var image = new RenderedPageImage(cw, ch, cw * 4, new byte[checked(cw * ch * 4)]);
        if (renderer != null)
        {
            var region = new PrintRasterRegion(x0, y0, cw, ch, image, 0, 0);
            await renderer.RenderScreenRegionAsync(number, w, h, rotation, region, ct).ConfigureAwait(false);
        }
        else
        {
            var full = await handle.RenderPageAsync(number, w, h, rotation, ct).ConfigureAwait(false);
            for (int i = 0; i < ch; i++)
                Buffer.BlockCopy(full.Bgra, (y0 + i) * full.Stride + x0 * 4, image.Bgra, i * image.Stride, image.Stride);
        }
        // Hit testing is in the untransformed WPF element. The renderer has
        // already applied PDF rotation, so only the temporary view angle remains.
        ct.ThrowIfCancellationRequested();
        var pixels = Export.PageRotation.RotatePixels(image.Bgra, cw, ch, viewQuarterTurns);
        var swap = (viewQuarterTurns & 1) != 0;
        return new RegionCapture(new RenderedPageImage(pixels.Width, pixels.Height, pixels.Width * 4, pixels.Bgra), scale * 72)
        {
            WidthPoints = swap ? bottom - top : right - left,
            HeightPoints = swap ? right - left : bottom - top,
            PrintRights = PrintPermissions.FromFlags(permissions),
        };
    }

    /// <summary>Only the cropped pixels enter the temporary print PDF; no source page or hidden text.</summary>
    public ImagePageSpec CreatePrintPage(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!PrintRights.AllowPrint) throw new UnauthorizedAccessException();
        var w = Image.PixelWidth;
        var h = Image.PixelHeight;
        if (PrintRights.AllowHighQuality)
            return new ImagePageSpec(Image.Bgra, w, h, WidthPoints, HeightPoints);

        // A temporary PDF would lose the original print restriction. Limit its
        // actual pixels before opening the print center, leaving PNG and OCR alone.
        int tw = Math.Clamp((int)Math.Floor(WidthPoints * PrintPermissions.LowQualityDpi / 72), 1, w);
        int th = Math.Clamp((int)Math.Floor(HeightPoints * PrintPermissions.LowQualityDpi / 72), 1, h);
        if (tw == w && th == h)
            return new ImagePageSpec(Image.Bgra, w, h, WidthPoints, HeightPoints);
        var reduced = new byte[checked(tw * th * 4)];
        for (int y = 0; y < th; ++y)
        {
            ct.ThrowIfCancellationRequested();
            var y0 = y * h / th;
            var y1 = (y + 1) * h / th;
            for (int x = 0; x < tw; ++x)
            {
                var x0 = x * w / tw;
                var x1 = (x + 1) * w / tw;
                var count = (x1 - x0) * (y1 - y0);
                for (int c = 0; c < 4; ++c)
                {
                    int sum = 0;
                    for (int sy = y0; sy < y1; ++sy)
                    for (int sx = x0; sx < x1; ++sx)
                        sum += Image.Bgra[sy * Image.Stride + 4 * sx + c];
                    reduced[(y * tw + x) * 4 + c] = (byte)((sum + count / 2) / count);
                }
            }
        }
        return new ImagePageSpec(reduced, tw, th, WidthPoints, HeightPoints);
    }
}
