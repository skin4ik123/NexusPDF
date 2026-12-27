using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Несохранённые правки на экране: страница переносится во временный
/// документ в памяти, туда записываются правки — тем же путём, что при
/// сохранении, — и рисуется или читается уже он. Картинка и текст совпадают
/// с будущим файлом, на диск ничего не пишется.
/// </summary>
public sealed partial class MuPdfRenderEngine
{
    public Task<IPdfDocumentHandle> CreateBakedPageAsync(
        IPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns,
        IReadOnlyList<PageOverlay> overlays, CancellationToken ct) =>
        CreateBakedHandleAsync(source, sourcePageIndex, extraQuarterTurns, overlays, false, ct);

    public Task<IPdfDocumentHandle> CreateTextOnlyPageAsync(
        IPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns,
        IReadOnlyList<PageOverlay> overlays, CancellationToken ct) =>
        CreateBakedHandleAsync(source, sourcePageIndex, extraQuarterTurns, overlays, true, ct);

    private Task<IPdfDocumentHandle> CreateBakedHandleAsync(
        IPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns,
        IReadOnlyList<PageOverlay> overlays, bool blank, CancellationToken ct) =>
        _thread.InvokeAsync<IPdfDocumentHandle>(() =>
        {
            var owner = Own(source);
            var baked = Bake(owner, sourcePageIndex, extraQuarterTurns, overlays, blank);
            try
            {
                return new MuPdfDocumentHandle(this, _thread, source.FilePath, baked, null);
            }
            catch
            {
                baked.Dispose();
                throw;
            }
        }, ct);

    public Task<RenderedPageImage> RenderPageWithOverlaysAsync(
        IPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns,
        IReadOnlyList<PageOverlay> overlays, int pixelWidth, int pixelHeight, CancellationToken ct) =>
        // Вымарка и стирание видны так, какими станут в файле, — как и в слое правок.
        _thread.InvokeAsync(() =>
            RenderBaked(Own(source), sourcePageIndex, extraQuarterTurns,
                overlays.Select(OverlayLayers.ForDisplay).ToList(), pixelWidth, pixelHeight, blank: false), ct);

    /// <summary>
    /// Правки на ПУСТОЙ странице той же геометрии (рамки и поворот) на
    /// прозрачном фоне. Содержимое страницы не переносится и не рисуется —
    /// слой готов за миллисекунды и на тяжёлом чертеже.
    /// </summary>
    public Task<RenderedPageImage> RenderOverlayLayerAsync(
        IPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns,
        IReadOnlyList<PageOverlay> overlays, int pixelWidth, int pixelHeight, CancellationToken ct) =>
        _thread.InvokeAsync(() =>
            RenderBaked(Own(source), sourcePageIndex, extraQuarterTurns,
                overlays.Select(OverlayLayers.ForDisplay).ToList(), pixelWidth, pixelHeight, blank: true), ct);

    /// <summary>
    /// Содержимое живой страницы и правки — в одном растре: сначала её
    /// содержимое, затем правки с пустой страницы той же геометрии, затем
    /// аннотации. Порядок и сглаживание те же, что у испечённой страницы, а
    /// сама страница никуда не копируется.
    /// </summary>
    public Task<RenderedPageImage> RenderPageUnderOverlaysAsync(
        IPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns,
        IReadOnlyList<PageOverlay> overlays, int pixelWidth, int pixelHeight, CancellationToken ct) =>
        _thread.InvokeAsync(() =>
        {
            if (pixelWidth < 1 || pixelHeight < 1)
                throw new ArgumentOutOfRangeException(nameof(pixelWidth));
            var owner = Own(source);
            var marks = Bake(owner, sourcePageIndex, extraQuarterTurns,
                overlays.Select(OverlayLayers.ForDisplay).ToList(), blank: true);
            MuPdfDocumentHandle? layer = null;
            try
            {
                layer = new MuPdfDocumentHandle(this, _thread, owner.FilePath, marks, null);
                return owner.RenderOnThread(sourcePageIndex, pixelWidth, pixelHeight, extraQuarterTurns,
                    transparent: false, over: layer);
            }
            finally
            {
                if (layer != null)
                    layer.CloseOnThread();
                else
                    marks.Dispose();
            }
        }, ct);

    private RenderedPageImage RenderBaked(
        MuPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns,
        IReadOnlyList<PageOverlay> overlays, int pixelWidth, int pixelHeight, bool blank)
    {
        if (pixelWidth < 1 || pixelHeight < 1)
            throw new ArgumentOutOfRangeException(nameof(pixelWidth));
        var baked = Bake(source, sourcePageIndex, extraQuarterTurns, overlays, blank);
        MuPdfDocumentHandle? handle = null;
        try
        {
            handle = new MuPdfDocumentHandle(this, _thread, source.FilePath, baked, null);
            return handle.RenderOnThread(0, pixelWidth, pixelHeight, extraQuarterTurns, transparent: blank);
        }
        finally
        {
            if (handle != null)
                handle.CloseOnThread();
            else
                baked.Dispose();
        }
    }

    /// <summary>
    /// Временный документ из одной страницы с записанными правками.
    /// blank — вместо страницы пустой лист с её рамками и поворотом.
    /// </summary>
    private MuPdfSource Bake(MuPdfDocumentHandle source, int sourcePageIndex, int extraQuarterTurns,
        IReadOnlyList<PageOverlay> overlays, bool blank)
    {
        if (sourcePageIndex < 0 || sourcePageIndex >= source.Info.PageCount)
            throw new PdfEngineException($"Страницы {sourcePageIndex + 1} в документе нет.");
        using var doc = mupdf.mupdf.pdf_create_document();
        if (blank)
            AddBlankLike(doc, source.Pdf, sourcePageIndex);
        else
        {
            var importer = new MuPdfPageImporter(doc);
            importer.ImportPage(source.Pdf, sourcePageIndex, source.TypedPasswords);
            // Слои — с той видимостью, с какой документ сейчас на экране.
            source.CopyLayersTo(doc, group => importer.Graft(source.Pdf, group), live: true);
        }
        if (overlays.Count > 0)
            ApplyInDisplayedFrame(doc, 0, overlays, extraQuarterTurns);
        return MuPdfSource.FromBytes(ToBytes(doc), null);
    }

    /// <summary>Пустая страница с рамками (MediaBox, CropBox) и поворотом исходной.</summary>
    private static void AddBlankLike(PdfDocument doc, PdfDocument source, int pageIndex)
    {
        var original = mupdf.mupdf.pdf_lookup_page_obj(source, pageIndex);
        var page = mupdf.mupdf.pdf_new_dict(doc, 6);
        mupdf.mupdf.pdf_dict_puts(page, "Type", mupdf.mupdf.pdf_new_name("Page"));
        foreach (var key in new[] { "MediaBox", "CropBox", "Rotate", "UserUnit" })
        {
            var value = mupdf.mupdf.pdf_dict_get_inheritable(original, mupdf.mupdf.pdf_new_name(key));
            if (!MuPdfInterop.IsNull(value))
                mupdf.mupdf.pdf_dict_puts(page, key, mupdf.mupdf.pdf_graft_object(doc, value));
        }
        if (MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(page, "MediaBox")))
        {
            var box = mupdf.mupdf.pdf_new_array(doc, 4);
            foreach (var v in new[] { 0, 0, 612, 792 })
                mupdf.mupdf.pdf_array_push(box, mupdf.mupdf.pdf_new_int(v));
            mupdf.mupdf.pdf_dict_puts(page, "MediaBox", box);
        }
        mupdf.mupdf.pdf_dict_puts(page, "Resources", mupdf.mupdf.pdf_new_dict(doc, 2));
        mupdf.mupdf.pdf_dict_puts(page, "Contents", MuPdfContent.AddFlateStream(doc, null, []));
        mupdf.mupdf.pdf_insert_page(doc, -1, mupdf.mupdf.pdf_add_object(doc, page));
    }

    /// <summary>
    /// Правки на страницу, которую ПОКАЖУТ с добавочным поворотом: их
    /// координаты заданы в повёрнутой рамке, а запись читает поворот из самой
    /// страницы. На время записи страница поворачивается так же, потом
    /// поворот возвращается — показ и чтение текста доворачивают её сами.
    /// </summary>
    private void ApplyInDisplayedFrame(PdfDocument doc, int pageIndex, IReadOnlyList<PageOverlay> overlays, int extraQuarterTurns)
    {
        var extra = ((extraQuarterTurns % 4) + 4) % 4;
        var page = mupdf.mupdf.pdf_lookup_page_obj(doc, pageIndex);
        var own = MuPdfContent.Rotation(page);
        if (extra != 0)
            mupdf.mupdf.pdf_dict_puts(page, "Rotate", mupdf.mupdf.pdf_new_int((own + extra) % 4 * 90));
        try
        {
            var fonts = new MuPdfOverlayFonts(doc, Fonts);
            MuPdfOverlayWriter.Apply(doc, pageIndex, overlays, extra, fonts);
            fonts.Finish();
        }
        finally
        {
            if (extra != 0)
                mupdf.mupdf.pdf_dict_puts(page, "Rotate", mupdf.mupdf.pdf_new_int(own * 90));
        }
    }

    /// <summary>Документ целиком в байты (без чистки: он одноразовый и маленький).</summary>
    private static byte[] ToBytes(PdfDocument doc)
    {
        using var buffer = mupdf.mupdf.fz_new_buffer(64 * 1024);
        using (var output = new FzOutput(buffer))
        {
            using var options = new PdfWriteOptions();
            mupdf.mupdf.pdf_write_document(doc, output, options);
            mupdf.mupdf.fz_close_output(output);
        }
        return MuPdfInterop.Bytes(buffer);
    }
}
