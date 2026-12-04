using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

public sealed partial class MuPdfRenderEngine
{
    /// <summary>Дескриптор этого движка, ещё открытый (только на потоке движка).</summary>
    private static MuPdfDocumentHandle Own(IPdfDocumentHandle handle)
    {
        if (handle is not MuPdfDocumentHandle own)
            throw new PdfEngineException("Документ открыт другим движком.");
        ObjectDisposedException.ThrowIf(own.Closed, own);
        return own;
    }

    public Task ComposeAsync(IReadOnlyList<ComposedPage> pages, string targetPath, CancellationToken ct) =>
        _thread.InvokeAsync(() => ComposeCore(pages, targetPath, ct), ct);

    /// <summary>Новый документ из страниц (в заданном порядке, с доворотами и правками).</summary>
    private void ComposeCore(IReadOnlyList<ComposedPage> pages, string targetPath, CancellationToken ct)
    {
        if (pages.Count == 0)
            throw new PdfEngineException("Нечего сохранять: список страниц пуст.");

        using var doc = mupdf.mupdf.pdf_create_document();
        var importer = new MuPdfPageImporter(doc);
        var version = 14;
        var sources = new List<MuPdfDocumentHandle>();
        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();
            var source = Own(page.Source);
            importer.ImportPage(source.Pdf, CheckedIndex(source, page.SourcePageIndex), source.TypedPasswords);
            version = Math.Max(version, mupdf.mupdf.pdf_version(source.Pdf));
            if (!sources.Contains(source))
                sources.Add(source);
        }
        // Слои исходников с их видимостью по умолчанию из файла: иначе
        // выключенный слой проступал бы в новом файле.
        foreach (var source in sources)
            source.CopyLayersTo(doc, group => importer.Graft(source.Pdf, group), live: false);
        // Заголовок файла — не ниже версии исходников: их содержимое может
        // опираться на возможности новых версий.
        doc.m_internal.version = Math.Min(version, 17);
        ApplyPageEdits(doc, pages, ct);
        MuPdfWriter.Save(doc, targetPath, MuPdfSaveMode.Full, null);
    }

    private static int CheckedIndex(MuPdfDocumentHandle source, int index) =>
        index >= 0 && index < source.Info.PageCount
            ? index
            : throw new PdfEngineException($"Страницы {index + 1} в документе нет.");

    public Task SaveCompositionInPlaceAsync(
        IPdfDocumentHandle workingCopy, IPdfDocumentHandle baseSource,
        IReadOnlyList<ComposedPage> composition, string targetPath,
        InPlaceSaveOptions options, CancellationToken ct) =>
        _thread.InvokeAsync(() => SaveInPlaceCore(
            Own(workingCopy), baseSource, composition, targetPath, options, ct), ct);

    /// <summary>
    /// Сохранение правок В КОПИИ исходного документа, а не сборкой нового:
    /// пароль, закладки, форма, вложения и свойства остаются. Страницы основы
    /// переиспользуются, чужие и повторённые импортируются, лишние уходят,
    /// порядок выстраивается одной перестановкой — MuPDF при этом сам чистит
    /// закладки, ссылки и поля, ведущие на удалённые страницы.
    /// </summary>
    private void SaveInPlaceCore(
        MuPdfDocumentHandle working, IPdfDocumentHandle baseSource,
        IReadOnlyList<ComposedPage> pages, string targetPath, InPlaceSaveOptions options, CancellationToken ct)
    {
        if (pages.Count == 0)
            throw new PdfEngineException("Нечего сохранять: список страниц пуст.");

        // Перестройка повреждённого файла — до правок, а не посреди записи.
        working.Source.Settle();
        var doc = working.Pdf;
        var originalCount = mupdf.mupdf.pdf_count_pages(doc);
        var used = new bool[originalCount];
        var order = new int[pages.Count];
        var importer = new MuPdfPageImporter(doc);
        var plan = new List<(int Position, PdfDocument Source, int Index, IReadOnlySet<string>? Withheld)>();
        for (var j = 0; j < pages.Count; j++)
        {
            var index = pages[j].SourcePageIndex;
            if (ReferenceEquals(pages[j].Source, baseSource))
            {
                if (index < 0 || index >= originalCount)
                    throw new PdfEngineException($"Страницы {index + 1} в документе нет.");
                if (!used[index])
                {
                    used[index] = true;
                    order[j] = index;
                    continue;
                }
                // Повтор страницы основы — копия внутри этого же документа:
                // её картинки и шрифты общие с оригиналом, файл не растёт.
                plan.Add((j, doc, index, null));
                continue;
            }
            var source = Own(pages[j].Source);
            plan.Add((j, source.Pdf, CheckedIndex(source, index), source.TypedPasswords));
        }

        // Импорт — в конец, по одной: у копий одной страницы аннотации свои.
        foreach (var (position, source, index, withheld) in plan)
        {
            ct.ThrowIfCancellationRequested();
            order[position] = importer.ImportPage(source, index, withheld);
        }

        var identity = mupdf.mupdf.pdf_count_pages(doc) == pages.Count;
        for (var j = 0; identity && j < order.Length; j++)
            identity = order[j] == j;
        if (!identity)
        {
            using var list = new vectori();
            foreach (var index in order)
                list.Add(index);
            mupdf.mupdf.pdf_rearrange_pages2(doc, list, pdf_clean_options_structure.PDF_CLEAN_STRUCTURE_KEEP);
        }
        if (mupdf.mupdf.pdf_count_pages(doc) != pages.Count)
            throw new PdfEngineException("Число страниц после правки не совпадает с документом.");

        var contentChanged = ApplyPageEdits(doc, pages, ct) | !identity | plan.Count > 0 | pages.Count != originalCount;
        var mode = options.RemoveSecurity ? MuPdfSaveMode.Decrypted
            : options.Incremental ? MuPdfSaveMode.Incremental
            : MuPdfSaveMode.Full;
        // Права Reader разрешают заполнять поля и комментировать, но не менять
        // страницы: с такой правкой подпись прав нарушена по смыслу, и Reader
        // выключил бы форму с предупреждением. Без неё форма открывается как
        // обычная. При полной перезаписи их убирает сама запись.
        if (mode == MuPdfSaveMode.Incremental && contentChanged)
            MuPdfWriter.RemoveUsageRights(doc);
        MuPdfWriter.Save(doc, targetPath, mode, working.Source);
    }

    /// <summary>
    /// Довороты, удалённые аннотации и правки для готового набора страниц
    /// (страница k соответствует pages[k]). Общая часть сборки и сохранения на
    /// месте: оба пути обязаны давать одинаковую страницу.
    /// </summary>
    /// <returns>Менялись ли страницы (поворот, содержимое), а не только аннотации.</returns>
    private bool ApplyPageEdits(PdfDocument doc, IReadOnlyList<ComposedPage> pages, CancellationToken ct)
    {
        var fonts = new MuPdfOverlayFonts(doc, Fonts);
        var changed = false;
        for (var k = 0; k < pages.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            var extra = ((pages[k].ExtraQuarterTurns % 4) + 4) % 4;
            var removed = pages[k].RemovedAnnotations;
            if (extra == 0 && (removed == null || removed.Count == 0))
                continue;
            var page = mupdf.mupdf.pdf_lookup_page_obj(doc, k);
            if (extra != 0)
            {
                changed = true;
                var rotation = (MuPdfContent.Rotation(page) + extra) % 4;
                mupdf.mupdf.pdf_dict_puts(page, "Rotate", mupdf.mupdf.pdf_new_int(rotation * 90));
            }
            if (removed is { Count: > 0 })
                RemoveAnnotations(doc, page, k, removed);
        }

        // Правки — после доворотов: их координаты заданы в итоговой ориентации.
        for (var k = 0; k < pages.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            if (pages[k].Overlays is { Count: > 0 } overlays)
                changed |= MuPdfOverlayWriter.Apply(doc, k, overlays, pages[k].ExtraQuarterTurns, fonts);
        }
        fonts.Finish();
        return changed;
    }

    /// <summary>
    /// Индексы — позиции в массиве /Annots исходной страницы (после импорта
    /// они те же). У заметок Acrobat есть парная всплывающая аннотация — без
    /// неё в придачу осталась бы висячая ссылка /Parent.
    /// </summary>
    private static void RemoveAnnotations(PdfDocument doc, PdfObj page, int pageIndex, IReadOnlyList<int> removed)
    {
        var annots = mupdf.mupdf.pdf_dict_gets(page, "Annots");
        if (mupdf.mupdf.pdf_is_array(annots) == 0)
            throw new PdfEngineException($"На странице {pageIndex + 1} нет аннотаций для удаления.");
        // Свой массив страницы: общий (косвенный) мог принадлежать и другой странице.
        var own = mupdf.mupdf.pdf_copy_array(annots);
        var count = mupdf.mupdf.pdf_array_len(own);
        var doomed = new SortedSet<int>(Comparer<int>.Create((a, b) => b.CompareTo(a)));
        foreach (var index in removed)
        {
            if (index < 0 || index >= count)
                throw new PdfEngineException($"Не удалось удалить аннотацию {index} со страницы {pageIndex + 1}.");
            doomed.Add(index);
            var popup = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_array_get(own, index), "Popup");
            if (mupdf.mupdf.pdf_is_dict(popup) != 0 && MuPdfPage.IndexInArray(own, popup) is var popupIndex and >= 0)
                doomed.Add(popupIndex);
        }
        foreach (var index in doomed) // от большего к меньшему — индексы не сдвигаются
            mupdf.mupdf.pdf_array_delete(own, index);
        mupdf.mupdf.pdf_dict_puts(page, "Annots", own);
    }

    public Task CreateImageDocumentAsync(IReadOnlyList<ImagePageSpec> pages, string targetPath, CancellationToken ct) =>
        _thread.InvokeAsync(() => CreateImageDocumentCore(pages, targetPath, ct), ct);

    /// <summary>Новый PDF: каждая страница — одно изображение на весь лист.</summary>
    private static void CreateImageDocumentCore(IReadOnlyList<ImagePageSpec> pages, string targetPath, CancellationToken ct)
    {
        if (pages.Count == 0)
            throw new PdfEngineException("Нет изображений для сборки PDF.");

        using var doc = mupdf.mupdf.pdf_create_document();
        for (var i = 0; i < pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var spec = pages[i];
            if (spec.PixelWidth < 1 || spec.PixelHeight < 1 ||
                !(spec.WidthPoints > 1) || !(spec.HeightPoints > 1) ||
                spec.Bgra.Length < (long)spec.PixelWidth * spec.PixelHeight * 4)
                throw new PdfEngineException($"Некорректное изображение для страницы {i + 1}.");

            using var empty = MuPdfInterop.Buffer([]);
            var page = mupdf.mupdf.pdf_add_page(doc, new FzRect(0, 0, (float)spec.WidthPoints, (float)spec.HeightPoints),
                0, mupdf.mupdf.pdf_new_dict(doc, 1), empty);
            mupdf.mupdf.pdf_insert_page(doc, -1, page);
            MuPdfOverlayWriter.Apply(doc, i, [new ImageOverlay(
                spec.Bgra, spec.PixelWidth, spec.PixelHeight,
                0, 0, spec.WidthPoints, spec.HeightPoints, spec.EncodedJpeg)], 0, null);
        }
        MuPdfWriter.Save(doc, targetPath, MuPdfSaveMode.Full, null);
    }
}
