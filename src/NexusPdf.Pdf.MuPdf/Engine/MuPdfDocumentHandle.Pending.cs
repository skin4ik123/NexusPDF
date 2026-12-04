using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

// ВРЕМЕННО: члены, которые ещё переносятся с PDFium. Файл исчезает, когда
// движок закрывает весь интерфейс.
internal sealed partial class MuPdfDocumentHandle
{
    private static NotSupportedException Pending(string what) =>
        new($"MuPDF: «{what}» ещё не перенесено.");

    public Task<bool> HasTextBesidesBlocksAsync(int pageIndex, CancellationToken ct) => throw Pending(nameof(HasTextBesidesBlocksAsync));
    public Task<PdfImageSummary> GetImageSummaryAsync(int maxPages, CancellationToken ct) => throw Pending(nameof(GetImageSummaryAsync));
    public Task<IReadOnlyList<PdfRulingLine>> GetRulingLinesAsync(int pageIndex, CancellationToken ct) => throw Pending(nameof(GetRulingLinesAsync));
    public Task<IReadOnlyList<PdfFormFieldValue>> GetFormFieldValuesAsync(int pageIndex, CancellationToken ct) => throw Pending(nameof(GetFormFieldValuesAsync));
    public Task<IReadOnlyList<PdfSegment>> GetPageSegmentsAsync(int pageIndex, int extraQuarterTurns, CancellationToken ct) => throw Pending(nameof(GetPageSegmentsAsync));
    public Task<IReadOnlyList<PdfPageImage>> GetPageImagesAsync(int pageIndex, long maxPixels, CancellationToken ct) => throw Pending(nameof(GetPageImagesAsync));
    public Task<IReadOnlyList<PdfTextRect>> GetPageImageBoundsAsync(int pageIndex, CancellationToken ct) => throw Pending(nameof(GetPageImageBoundsAsync));
    public Task<PdfImageObject?> GetImageObjectAtAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) => throw Pending(nameof(GetImageObjectAtAsync));
    public Task<PdfTextObject?> GetTextObjectAtAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) => throw Pending(nameof(GetTextObjectAtAsync));
    public Task<IReadOnlyList<NexusPdf.Pdf.Abstractions.TextBlocks.StoredTextBlock>> GetTextBlocksAsync(int pageIndex, int extraQuarterTurns, CancellationToken ct) => throw Pending(nameof(GetTextBlocksAsync));
    public Task<NexusPdf.Pdf.Abstractions.TextBlocks.PageTextLayout> GetPageTextLayoutAsync(int pageIndex, int extraQuarterTurns, CancellationToken ct) => throw Pending(nameof(GetPageTextLayoutAsync));
    public Task<bool> CanFontRenderTextAsync(int pageIndex, IReadOnlyList<int> objectPath, string text, CancellationToken ct) => throw Pending(nameof(CanFontRenderTextAsync));

    private void RunContentsWithoutTextBlocks(MuPdfPage page, FzDevice device, FzMatrix ctm, string usage) =>
        mupdf.mupdf.pdf_run_page_contents_with_usage(page.Pdf, device, ctm, usage, new FzCookie());
}
