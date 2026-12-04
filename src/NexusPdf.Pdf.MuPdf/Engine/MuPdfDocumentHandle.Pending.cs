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

    public Task<int> GetFormTypeAsync(CancellationToken ct) => throw Pending(nameof(GetFormTypeAsync));
    public Task<bool> InitFormsAsync(CancellationToken ct) => throw Pending(nameof(InitFormsAsync));
    public Task<PdfFormFieldKind> FormClickAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) => throw Pending(nameof(FormClickAsync));
    public Task<IReadOnlyList<PdfFormFieldArea>> GetFormFieldAreasAsync(int pageIndex, int extraQuarterTurns, CancellationToken ct) => throw Pending(nameof(GetFormFieldAreasAsync));
    public Task<PdfComboInfo?> GetFormComboAtAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) => throw Pending(nameof(GetFormComboAtAsync));
    public Task SetFormComboSelectionAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, int optionIndex, CancellationToken ct) => throw Pending(nameof(SetFormComboSelectionAsync));
    public Task FormCharAsync(char character, CancellationToken ct) => throw Pending(nameof(FormCharAsync));
    public Task FormKeyDownAsync(int virtualKeyCode, bool shift, CancellationToken ct) => throw Pending(nameof(FormKeyDownAsync));
    public Task FormKillFocusAsync(CancellationToken ct) => throw Pending(nameof(FormKillFocusAsync));
    public Task FormWillSaveAsync(CancellationToken ct) => throw Pending(nameof(FormWillSaveAsync));
    public Task FormEndAsync(CancellationToken ct) => throw Pending(nameof(FormEndAsync));
    public bool HasUnsavedFormChanges => false;
    public long FormChangeStamp => 0;
#pragma warning disable CS0067
    public event EventHandler<string>? FormScriptMessage;
#pragma warning restore CS0067

    public Task SaveCurrentAsync(string targetPath, CancellationToken ct) => SaveCurrentAsync(targetPath, false, ct);
    public Task SaveCurrentAsync(string targetPath, bool incremental, CancellationToken ct) => throw Pending(nameof(SaveCurrentAsync));
    public Task SaveWithOverlaysAsync(IReadOnlyDictionary<int, IReadOnlyList<PageOverlay>> overlaysByPage, string targetPath, CancellationToken ct) => throw Pending(nameof(SaveWithOverlaysAsync));

    private void PrepareFormsForRender(MuPdfPage page) => mupdf.mupdf.pdf_update_page(page.Pdf);
    private bool IsFocusedWidget(PdfAnnot annot) => false;
    private void RunFocusedWidget(PdfAnnot annot, FzDevice device, FzMatrix ctm) => mupdf.mupdf.pdf_run_annot(annot, device, ctm, new FzCookie());
    private void DrawFormDecorations(MuPdfPage page, FzPixmap pixmap, Affine ctm, RenderContent content) { }
    private void DisposeForms() { }
    private void RunContentsWithoutTextBlocks(MuPdfPage page, FzDevice device, FzMatrix ctm, string usage) =>
        mupdf.mupdf.pdf_run_page_contents_with_usage(page.Pdf, device, ctm, usage, new FzCookie());
}
