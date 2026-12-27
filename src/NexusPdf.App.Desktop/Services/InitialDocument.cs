using NexusPdf.Application;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Ux;

namespace NexusPdf.App.Desktop.Services;

internal sealed record InitialDocument(OpenedDocument Document, Task<RenderedPageImage?> Preview)
{
    public static async Task<InitialDocument> OpenAsync(IPdfRenderEngine engine, string path, string? password)
    {
        var doc = await OpenedDocument.OpenAsync(engine, path, password, CancellationToken.None).ConfigureAwait(false);
        // Return as soon as the model exists. A preview failure must never
        // prevent opening, requesting a password or displaying the full image.
        return new InitialDocument(doc, RenderPreviewAsync(doc));
    }

    private static async Task<RenderedPageImage?> RenderPreviewAsync(OpenedDocument doc)
    {
        try
        {
            if (doc.Session.Model.Pages.Count == 0) return null;
            var size = doc.GetLogicalPageSize(0);
            int width = ThumbnailSizing.PixelWidth(ThumbnailSizing.DefaultWidth, 1);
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
