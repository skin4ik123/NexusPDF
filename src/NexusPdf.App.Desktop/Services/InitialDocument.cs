using NexusPdf.Application;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Ux;

namespace NexusPdf.App.Desktop.Services;

internal sealed record InitialDocument(OpenedDocument Document, Task<RenderedPageImage?> Preview)
{
    public static async Task<InitialDocument> OpenAsync(IPdfRenderEngine engine, string path, string? password, bool firstWindow = false)
    {
        // Keep the early render local to this open attempt. The reader reuses it
        // in the first page card at the fitted size, underneath the final raster.
        var width = firstWindow ? 432 : ThumbnailSizing.PixelWidth(ThumbnailSizing.DefaultWidth, 1);
        RenderedPageImage? preview = null;
        var request = new InitialPageRequest(width, image => preview = image);
        var doc = await OpenedDocument.OpenAsync(engine, path, password, CancellationToken.None, request).ConfigureAwait(false);
        return new InitialDocument(doc, preview == null ? RenderPreviewAsync(doc, width) : Task.FromResult<RenderedPageImage?>(preview));
    }

    private static async Task<RenderedPageImage?> RenderPreviewAsync(OpenedDocument doc, int width)
    {
        try
        {
            if (doc.Session.Model.Pages.Count == 0) return null;
            var size = doc.GetLogicalPageSize(0);
            int height = PageHeight(size, width);
            return await doc.RenderLogicalPageAsync(0, width, height, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Serilog.Log.Debug(ex, "Не удалось подготовить миниатюру при запуске");
            return null;
        }
    }

    public static int PageHeight(PdfPageDescriptor size, int width) =>
        (int)Math.Clamp(size.HeightPoints * (width / Math.Max(1.0, size.WidthPoints)), 16, 4096);
}
