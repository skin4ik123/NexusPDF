using NexusPdf.Application;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Ux;

namespace NexusPdf.App.Desktop.Services;

internal sealed record InitialDocument(OpenedDocument Document, Task<RenderedPageImage?> Preview)
{
    // Match an early frame to the exact open attempt, including retries and parallel windows.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Task<InitialDocument>, Task<RenderedPageImage?>> Early = new();

    public static Task<InitialDocument> OpenAsync(IPdfRenderEngine engine, string path, string? password, bool firstWindow = false)
    {
        var frame = new TaskCompletionSource<RenderedPageImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The first image doubles as the opening view. Reuse this render for
        // the thumbnail so a second PDF render never blocks the reader.
        var width = firstWindow ? 432 : ThumbnailSizing.PixelWidth(ThumbnailSizing.DefaultWidth, 1);
        var attempt = OpenCoreAsync(engine, path, password, frame, width);
        Early.Add(attempt, frame.Task);
        return attempt;
    }

    internal static Task<RenderedPageImage?>? PreviewFor(Task<InitialDocument> attempt) =>
        Early.TryGetValue(attempt, out var frame) ? frame : null;

    private static async Task<InitialDocument> OpenCoreAsync(IPdfRenderEngine engine, string path, string? password,
        TaskCompletionSource<RenderedPageImage?> frame, int width)
    {
        try
        {
            var request = new InitialPageRequest(width,
                image => frame.TrySetResult(image));
            var doc = await OpenedDocument.OpenAsync(engine, path, password, CancellationToken.None, request).ConfigureAwait(false);
            return new InitialDocument(doc, frame.Task.IsCompletedSuccessfully ? frame.Task : RenderPreviewAsync(doc, width));
        }
        finally { frame.TrySetResult(null); }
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
