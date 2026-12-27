using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Application;

public sealed record RegionCapture(RenderedPageImage Image, double Dpi)
{
    // Coordinates are points in the displayed (rotated) page. For large drawings
    // use a clipped device so even a small stamp can be read at full resolution.
    public static async Task<RegionCapture> ReadAsync(OpenedDocument document, int index,
        double x, double y, double width, double height, CancellationToken ct)
    {
        var page = document.Session.Model.Pages[index];
        var primary = document.PrimaryHandle;
        var source = document.Handles[page.SourceId];
        if (((await primary.GetPermissionsAsync(ct).ConfigureAwait(false)) & 16) == 0 ||
            (source != primary && ((await source.GetPermissionsAsync(ct).ConfigureAwait(false)) & 16) == 0))
            throw new UnauthorizedAccessException();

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
        return new RegionCapture(image, scale * 72);
    }
}
