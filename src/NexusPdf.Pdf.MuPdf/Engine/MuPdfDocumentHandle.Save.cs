using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

internal sealed partial class MuPdfDocumentHandle
{
    public Task SaveCurrentAsync(string targetPath, CancellationToken ct) => SaveCurrentAsync(targetPath, false, ct);

    public Task SaveCurrentAsync(string targetPath, bool incremental, CancellationToken ct) =>
        Run(() =>
        {
            CommitFormsForSave();
            MuPdfWriter.SaveLive(Source, Password, targetPath,
                incremental ? MuPdfSaveMode.Incremental : MuPdfSaveMode.Full, WriteFormStateForSave);
        }, ct);

    /// <summary>
    /// Правки ложатся на страницы ЭТОГО документа (форма, оглавление и вложения
    /// остаются живыми), затем документ записывается. Документ в памяти после
    /// этого изменён — так требует контракт: вызывающий переоткрывает файл.
    /// </summary>
    public Task SaveWithOverlaysAsync(
        IReadOnlyDictionary<int, IReadOnlyList<PageOverlay>> overlaysByPage,
        string targetPath, CancellationToken ct) =>
        Run(() =>
        {
            Source.Settle();
            CommitFormsForSave();
            var fonts = new MuPdfOverlayFonts(Pdf, _engine.Fonts);
            foreach (var (pageIndex, overlays) in overlaysByPage.OrderBy(p => p.Key))
            {
                ct.ThrowIfCancellationRequested();
                if (overlays.Count == 0)
                    continue;
                if (pageIndex < 0 || pageIndex >= Info.PageCount)
                    throw new PdfEngineException($"Страницы {pageIndex + 1} в документе нет.");
                MuPdfOverlayWriter.Apply(Pdf, pageIndex, overlays, 0, fonts);
            }
            fonts.Finish();
            InvalidateTextCache();
            MuPdfWriter.SaveLive(Source, Password, targetPath, MuPdfSaveMode.Full, WriteFormStateForSave);
        }, ct);
}
