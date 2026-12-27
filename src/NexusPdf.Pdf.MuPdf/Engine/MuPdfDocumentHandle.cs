using System.Runtime.InteropServices;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Открытый документ движка MuPDF.
///
/// Все обращения к MuPDF идут через очередь <see cref="MuPdfThread"/>; сам
/// дескриптор потокобезопасен для вызывающего. Координаты интерфейса двух
/// видов: «отображаемые пункты» (от левого верхнего угла страницы, с
/// добавочным поворотом) и «координаты страницы PDF» (пространство
/// пользователя без поворота, начало в левом нижнем углу).
/// </summary>
internal sealed partial class MuPdfDocumentHandle : IPdfDocumentHandle, IPrintRegionRenderer, IScreenRegionRenderer
{
    private readonly MuPdfRenderEngine _engine;
    private readonly MuPdfThread _thread;
    private readonly object _admissionGate = new();
    private bool _disposed;

    internal MuPdfDocumentHandle(MuPdfRenderEngine engine, MuPdfThread thread, string filePath,
        MuPdfSource source, string? password, InitialPageRequest? preview = null, CancellationToken ct = default)
    {
        _engine = engine;
        _thread = thread;
        FilePath = filePath;
        Source = source;
        Password = password;
        Info = ReadInfo(source, preview, ct);
    }

    public string FilePath { get; }
    public PdfDocumentInfo Info { get; }

    internal MuPdfSource Source { get; }
    internal PdfDocument Pdf => Source.Pdf;
    internal FzDocument Document => Source.Document;

    /// <summary>Пароль, которым открыт файл: им же открываются сохранённые копии.</summary>
    internal string? Password { get; }

    /// <summary>
    /// Размеры страниц — из их объектов (MediaBox, CropBox, Rotate, UserUnit),
    /// тем же расчётом, что у MuPDF при загрузке страницы, но без самой
    /// загрузки: она читает все аннотации и поля страницы, и анкета на сотню
    /// страниц с тысячами полей открывалась на полсекунды дольше. Страница с
    /// испорченным объектом загружается обычным путём.
    /// </summary>
    private PdfDocumentInfo ReadInfo(MuPdfSource source, InitialPageRequest? preview, CancellationToken ct)
    {
        var count = mupdf.mupdf.fz_count_pages(source.Document);
        var pages = new List<PdfPageDescriptor>(count);
        using var box = new FzRect();
        using var ctm = new FzMatrix();
        for (var i = 0; i < count; i++)
        {
            if ((i & 63) == 0) ct.ThrowIfCancellationRequested();
            FzRect bounds;
            try
            {
                using var pageObject = mupdf.mupdf.pdf_lookup_page_obj(source.Pdf, i);
                mupdf.mupdf.pdf_page_obj_transform(pageObject, box, ctm);
                bounds = mupdf.mupdf.fz_transform_rect(box, ctm);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                using var page = mupdf.mupdf.fz_load_page(source.Document, i);
                bounds = mupdf.mupdf.fz_bound_page(page);
            }
            using (bounds)
                pages.Add(new PdfPageDescriptor(bounds.x1 - bounds.x0, bounds.y1 - bounds.y0));
            if (i == 0 && count >= 128 && preview != null)
                TryPublishThumbnail(preview, pages[0]);
        }
        return new PdfDocumentInfo(count, pages);
    }

    private void TryPublishThumbnail(InitialPageRequest request, PdfPageDescriptor size)
    {
        try
        {
            // Do not initialise forms until Info is complete and password masking is available.
            if (MuPdfFormFields.FormType(Pdf) != 0 || request.PixelWidth is < 1 or > 512) return;
            int height = (int)Math.Clamp(size.HeightPoints * (request.PixelWidth / Math.Max(1.0, size.WidthPoints)), 16, 4096);
            using var page = MuPdfPage.Load(Document, 0);
            PrepareFormsForRender(page);
            request.Publish(RenderPage(page, request.PixelWidth, height, 0, RenderContent.Screen, null));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Optional preview. The normal path will retry after reading the complete page tree.
            System.Diagnostics.Debug.WriteLine(ex.Message);
        }
    }

    // ----- общий доступ -----

    /// <summary>Постановка работы в очередь движка с проверкой, что документ ещё открыт.</summary>
    private Task<T> Run<T>(Func<T> work, CancellationToken ct)
    {
        lock (_admissionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _thread.InvokeAsync(work, ct);
        }
    }

    private Task Run(Action work, CancellationToken ct)
    {
        lock (_admissionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _thread.InvokeAsync(work, ct);
        }
    }

    /// <summary>Документ уже закрыт на потоке движка (для операций движка над чужими дескрипторами).</summary>
    internal bool Closed { get; private set; }

    /// <summary>Страница документа с её геометрией. Только на потоке движка.</summary>
    internal MuPdfPage LoadPage(int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= Info.PageCount)
            throw new PdfEngineException($"Страницы {pageIndex + 1} в документе нет.");
        return MuPdfPage.Load(Document, pageIndex);
    }

    // ----- рендер -----

    public Task<RenderedPageImage> RenderPageAsync(int pageIndex, int pixelWidth, int pixelHeight, int extraQuarterTurns, CancellationToken ct) =>
        Run(() => Render(pageIndex, pixelWidth, pixelHeight, extraQuarterTurns, RenderContent.Screen), ct);

    public Task<RenderedPageImage> RenderPageContentOnlyAsync(int pageIndex, int pixelWidth, int pixelHeight, int extraQuarterTurns, CancellationToken ct) =>
        Run(() => Render(pageIndex, pixelWidth, pixelHeight, extraQuarterTurns, RenderContent.ContentOnly), ct);

    public Task<RenderedPageImage> RenderPageForRecognitionAsync(int pageIndex, int pixelWidth, int pixelHeight, int extraQuarterTurns, CancellationToken ct) =>
        Run(() => Render(pageIndex, pixelWidth, pixelHeight, extraQuarterTurns, RenderContent.Recognition), ct);

    public Task<RenderedPageImage> RenderPageForPrintAsync(
        int pageIndex, int pixelWidth, int pixelHeight, int extraQuarterTurns,
        PrintContentOptions options, CancellationToken ct) =>
        Run(() => Render(pageIndex, pixelWidth, pixelHeight, extraQuarterTurns, ForPrint(options)), ct);

    public Task RenderScreenRegionAsync(int pageIndex, int pageWidth, int pageHeight, int extraQuarterTurns,
        PrintRasterRegion region, CancellationToken ct)
    {
        region.Validate(pageWidth, pageHeight);
        return Run(() => Render(pageIndex, pageWidth, pageHeight, extraQuarterTurns, RenderContent.Screen, region), ct);
    }

    public Task RenderPrintRegionAsync(int pageIndex, int pageWidth, int pageHeight, int extraQuarterTurns,
        PrintContentOptions options, PrintRasterRegion region, CancellationToken ct)
    {
        region.Validate(pageWidth, pageHeight);
        return Run(() => Render(pageIndex, pageWidth, pageHeight, extraQuarterTurns, ForPrint(options), region), ct);
    }

    public Task<VectorDrawing> RecordPageForPrintAsync(
        int pageIndex, int extraQuarterTurns, PrintContentOptions options,
        VectorMatrix toSheet, double dpi, CancellationToken ct) =>
        Run(() =>
        {
            var content = ForPrint(options);
            using var page = LoadPage(pageIndex);
            if (content.FormFields)
                PrepareFormsForRender(page);
            var quarters = ((extraQuarterTurns % 4) + 4) % 4;
            var (displayedW, displayedH) = quarters % 2 == 0 ? (page.Width, page.Height) : (page.Height, page.Width);
            var sheet = new Affine(toSheet.A, toSheet.B, toSheet.C, toSheet.D, toSheet.E, toSheet.F);
            var ctm = Affine.PageToDisplayed(quarters, page.Width, page.Height).Then(sheet);
            using var recorder = new MuPdfVectorRecorder(dpi / 72.0, sheet.ApplyRect(0, 0, displayedW, displayedH));
            try
            {
                RunPage(page, recorder, ctm.ToFz(), content, hiddenAnnotations: null, over: null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Векторная запись — улучшение, а не условие печати: что бы
                // ни случилось, страница уйдёт растром.
                recorder.Drawing.RasterReason ??= "ошибка записи: " + ex.Message;
            }
            finally
            {
                mupdf.mupdf.fz_close_device(recorder);
            }
            return recorder.Drawing;
        }, ct);

    /// <summary>
    /// Страница на лист раскладки, на устройство <paramref name="device"/> чужого
    /// документа (PDF-устройство нового файла). Состав — как при печати. Только
    /// на потоке движка. Страницу с прозрачностью не пишет (см.
    /// <see cref="MuPdfTransparencyProbe"/>): исключение — и лист уйдёт растром.
    /// </summary>
    internal void DrawPageOnSheet(FzDevice device, SheetPageSpec spec)
    {
        var content = ForPrint(spec.Options);
        using var page = LoadPage(spec.PageIndex);
        if (content.FormFields)
            PrepareFormsForRender(page);
        using (var probe = new MuPdfTransparencyProbe())
        {
            RunPage(page, probe, new FzMatrix(), content, hiddenAnnotations: null, over: null);
            mupdf.mupdf.fz_close_device(probe);
            if (probe.Found != null)
                throw new PdfEngineException("на странице " + probe.Found);
        }
        var quarters = ((spec.ExtraQuarterTurns % 4) + 4) % 4;
        var m = spec.ToSheet;
        var ctm = Affine.PageToDisplayed(quarters, page.Width, page.Height)
            .Then(new Affine(m.A, m.B, m.C, m.D, m.E, m.F));
        using var clip = mupdf.mupdf.fz_new_path();
        clip.fz_rectto((float)spec.ClipX, (float)spec.ClipY,
            (float)(spec.ClipX + spec.ClipWidth), (float)(spec.ClipY + spec.ClipHeight));
        device.fz_clip_path(clip, 0, new FzMatrix(), new FzRect(FzRect.Fixed.Fixed_INFINITE));
        RunPage(page, device, ctm.ToFz(), content, hiddenAnnotations: null, over: null);
        device.fz_pop_clip();
    }

    private static RenderContent ForPrint(PrintContentOptions options) => new(
        Annotations: options.IncludeAnnotations,
        FormFields: options.IncludeAnnotations && options.IncludeFormFields,
        OnlyPrintable: options.OnlyPrintableAnnotations,
        ForOutput: true,
        HideTextBlocks: false);

    /// <summary>Что рисовать на растре.</summary>
    internal readonly record struct RenderContent(
        bool Annotations, bool FormFields, bool OnlyPrintable, bool ForOutput, bool HideTextBlocks)
    {
        public static RenderContent Screen { get; } = new(true, true, false, false, false);
        public static RenderContent ContentOnly { get; } = new(false, false, false, false, false);
        public static RenderContent Recognition { get; } = new(false, false, false, false, true);
    }

    // Флаги аннотации PDF (таблица 8.16 спецификации).
    private const int AnnotFlagHidden = 1 << 1;
    private const int AnnotFlagPrint = 1 << 2;
    private const int AnnotFlagNoView = 1 << 5;

    private RenderedPageImage Render(int pageIndex, int width, int height, int extraQuarterTurns, RenderContent content,
        PrintRasterRegion? region = null)
    {
        if (width < 1 || height < 1)
            throw new ArgumentOutOfRangeException(nameof(width), "Размер растра должен быть положительным.");
        using var page = LoadPage(pageIndex);
        if (content.FormFields)
            PrepareFormsForRender(page);
        return RenderPage(page, width, height, extraQuarterTurns, content, hiddenAnnotations: null, region: region);
    }

    /// <summary>
    /// Отрисовка уже открытой страницы в BGRA точно заданного размера: белый
    /// фон, содержимое, затем аннотации и поля — каждая аннотация решается
    /// отдельно по своим флагам, документ ради картинки не меняется.
    /// </summary>
    /// <summary>Самая тонкая линия на экране, в пикселях.</summary>
    private const float ScreenMinLineWidthPx = 1.0f;

    internal RenderedPageImage RenderPage(MuPdfPage page, int width, int height, int extraQuarterTurns,
        RenderContent content, ISet<int>? hiddenAnnotations, bool transparent = false, MuPdfPage? over = null,
        PrintRasterRegion? region = null)
    {
        var quarters = ((extraQuarterTurns % 4) + 4) % 4;
        var (displayedW, displayedH) = quarters % 2 == 0 ? (page.Width, page.Height) : (page.Height, page.Width);
        var ctm = Affine.PageToDisplayed(quarters, page.Width, page.Height)
            .Then(Affine.Scale(width / displayedW, height / displayedH));

        // Начало pixmap в системе координат целой страницы. CTM остаётся
        // прежней, поэтому шрифты и штрихи на соседних листах совпадают.
        using var bbox = region == null ? null : new FzIrect(region.SourceX, region.SourceY,
            region.SourceX + region.Width, region.SourceY + region.Height);
        using var separations = new FzSeparations();
        using var pixmap = bbox == null
            ? new FzPixmap(mupdf.mupdf.fz_device_bgr(), width, height, separations, 1)
            : new FzPixmap(mupdf.mupdf.fz_device_bgr(), bbox, separations, 1);
        if (transparent)
            pixmap.fz_clear_pixmap();
        else
            pixmap.fz_clear_pixmap_with_value(255);
        // Тонкие линии бланков и таблиц (0,25–0,5 пт) при обычном масштабе
        // тоньше пикселя, и MuPDF рисует их бледно-серыми — форма выглядит
        // выцветшей. На экране линия не тоньше пикселя, как у Acrobat
        // («Усиление тонких линий») и прежнего движка; в печать и экспорт
        // идёт точная толщина.
        var minLineWidth = mupdf.mupdf.fz_graphics_min_line_width();
        if (!content.ForOutput)
            mupdf.mupdf.fz_set_graphics_min_line_width(ScreenMinLineWidthPx);
        using (var draw = mupdf.mupdf.fz_new_draw_device(Affine.Identity.ToFz(), pixmap))
        using (var thin = content.ForOutput ? null : new MuPdfThinLineDevice(draw))
        {
            FzDevice device = (FzDevice?)thin ?? draw;
            try
            {
                RunPage(page, device, ctm.ToFz(), content, hiddenAnnotations, over);
            }
            finally
            {
                mupdf.mupdf.fz_close_device(device);
                mupdf.mupdf.fz_set_graphics_min_line_width(minLineWidth);
            }
            thin?.ThrowIfFailed();
        }
        DrawFormDecorations(page, pixmap, ctm, content);
        var image = ToImage(pixmap, width, height, region);
        if (transparent)
            Unpremultiply(image.Bgra);
        return image;
    }

    /// <summary>
    /// Содержимое страницы, затем аннотации и поля — на любое устройство:
    /// растр экрана и печати, векторная запись для принтера.
    /// </summary>
    private void RunPage(MuPdfPage page, FzDevice device, FzMatrix matrix, RenderContent content,
        ISet<int>? hiddenAnnotations, MuPdfPage? over)
    {
        var usage = content.ForOutput ? "Print" : "View";
        if (content.HideTextBlocks)
            RunContentsWithoutTextBlocks(page, device, matrix, usage);
        else
            mupdf.mupdf.pdf_run_page_contents_with_usage(page.Pdf, device, matrix, usage, new FzCookie());
        // Правки поверх — тем же порядком, что у испечённой страницы:
        // их содержимое сразу за содержимым страницы, их аннотации —
        // за её аннотациями.
        if (over != null)
            mupdf.mupdf.pdf_run_page_contents_with_usage(over.Pdf, device, matrix, usage, new FzCookie());

        if (content.Annotations || content.FormFields)
        {
            // Прокрученный текст поля с курсором — только на экране.
            var scroll = content.FormFields && !content.ForOutput ? _forms?.ScrollOn(page.Index) : null;
            RunAnnotations(page, device, matrix, content, hiddenAnnotations, scroll);
            if (over != null)
                RunAnnotations(over, device, matrix, content, null);
        }
    }

    /// <summary>Цвет полупрозрачных точек — без домножения на прозрачность (как у обычного BGRA).</summary>
    private static void Unpremultiply(byte[] bgra)
    {
        for (var i = 0; i + 3 < bgra.Length; i += 4)
        {
            var a = bgra[i + 3];
            if (a is 0 or 255)
                continue;
            for (var c = 0; c < 3; c++)
                bgra[i + c] = (byte)Math.Min(255, (bgra[i + c] * 255 + a / 2) / a);
        }
    }

    /// <summary>Рендер на потоке движка, без очереди: для временных документов самого движка.</summary>
    /// <param name="over">Документ с правками на пустой странице той же геометрии: они дорисовываются поверх.</param>
    internal RenderedPageImage RenderOnThread(int pageIndex, int width, int height, int extraQuarterTurns,
        bool transparent, MuPdfDocumentHandle? over = null)
    {
        if (width < 1 || height < 1)
            throw new ArgumentOutOfRangeException(nameof(width), "Размер растра должен быть положительным.");
        using var page = LoadPage(pageIndex);
        PrepareFormsForRender(page);
        if (over == null)
            return RenderPage(page, width, height, extraQuarterTurns, RenderContent.Screen, null, transparent);
        using var marks = over.LoadPage(0);
        over.PrepareFormsForRender(marks);
        return RenderPage(page, width, height, extraQuarterTurns, RenderContent.Screen, null, transparent, marks);
    }

    /// <summary>Закрытие временного документа движка на его потоке.</summary>
    internal void CloseOnThread()
    {
        lock (_admissionGate)
            _disposed = true;
        Closed = true;
        DisposeForms();
        Source.Dispose();
    }

    /// <summary>
    /// Аннотации и поля по одной. Правила те же, что у Acrobat: скрытые не
    /// рисуются никогда; на экране — всё, кроме «не показывать»; на печати —
    /// помеченные к печати, а «все видимые» добавляют то, что видно на экране.
    /// Кнопки бланка («Печать», «Очистить»), не помеченные к печати, на
    /// бумагу так не попадают.
    /// </summary>
    private static void RunAnnotations(MuPdfPage page, FzDevice device, FzMatrix ctm, RenderContent content,
        ISet<int>? hiddenAnnotations, MuPdfFormSession.FieldScroll? scroll = null)
    {
        // Недостающие виды аннотаций дорисовываются до показа.
        mupdf.mupdf.pdf_update_page(page.Pdf);
        using var looks = new MuPdfAnnotationLooks(page, device, ctm);
        var annots = MuPdfPage.AnnotsArray(page.Pdf);
        for (var annot = mupdf.mupdf.pdf_first_annot(page.Pdf); annot.m_internal != null; annot = mupdf.mupdf.pdf_next_annot(annot))
            RunAnnotation(annot, isWidget: false);
        if (content.FormFields)
        {
            for (var widget = mupdf.mupdf.pdf_first_widget(page.Pdf); widget.m_internal != null; widget = mupdf.mupdf.pdf_next_widget(widget))
                RunAnnotation(widget, isWidget: true);
        }

        void RunAnnotation(PdfAnnot annot, bool isWidget)
        {
            if (!isWidget && !content.Annotations)
                return;
            var flags = mupdf.mupdf.pdf_annot_flags(annot);
            if ((flags & AnnotFlagHidden) != 0)
                return;
            var printable = (flags & AnnotFlagPrint) != 0;
            if (content.ForOutput)
            {
                if (content.OnlyPrintable && !printable)
                    return;
                if (!content.OnlyPrintable && !printable && (flags & AnnotFlagNoView) != 0)
                    return;
            }
            else if ((flags & AnnotFlagNoView) != 0)
            {
                return;
            }
            if (hiddenAnnotations != null && hiddenAnnotations.Count > 0)
            {
                var index = MuPdfPage.IndexInArray(annots, mupdf.mupdf.pdf_annot_obj(annot));
                if (index >= 0 && hiddenAnnotations.Contains(index))
                    return;
            }
            // Печатное идёт на бумагу по правилам печати: «не показывать, но
            // печатать» для экрана MuPDF не рисует вовсе, а у слоя бывает своё
            // правило для печати (/Usage /Print). Непечатное (печать «всех
            // аннотаций») — по экранным: с назначением «Print» MuPDF его пропустит.
            var usage = content.ForOutput && printable ? "Print" : "View";
            if (isWidget && looks.IsEmptySignature(annot))
            {
                // Вид, заданный автором бланка, — везде; флажок «SIGN» поверх
                // него — подсказка для экрана, на бумаге его нет.
                looks.RunSignaturePlace(annot, usage);
                if (content.ForOutput)
                    return;
            }
            if (isWidget && scroll is { } shift &&
                MuPdfFormSession.Identity(mupdf.mupdf.pdf_annot_obj(annot)) == shift.Field)
                looks.RunScrolled(annot, usage, shift.FieldToUser, shift.X, shift.Y);
            else
                looks.Run(annot, usage);
        }
    }

    private static RenderedPageImage ToImage(FzPixmap pixmap, int width, int height,
        PrintRasterRegion? region = null)
    {
        var rowBytes = checked((region?.Width ?? width) * 4);
        var rows = region?.Height ?? height;
        var image = region?.Sheet ?? new RenderedPageImage(width, height, rowBytes,
            GC.AllocateUninitializedArray<byte>(checked(rowBytes * height)));
        var start = region == null ? 0 : region.Top * image.Stride + region.Left * 4;
        var source = (IntPtr)pixmap.fz_pixmap_samples_int();
        var stride = pixmap.fz_pixmap_stride();
        if (stride == rowBytes && image.Stride == rowBytes)
            Marshal.Copy(source, image.Bgra, start, checked(rowBytes * rows));
        else
            for (var y = 0; y < rows; y++)
                Marshal.Copy(source + checked(y * stride), image.Bgra, start + y * image.Stride, rowBytes);
        GC.KeepAlive(pixmap);
        return image;
    }

    // ----- сведения о документе -----

    public Task<PdfDocumentMetadata> GetMetadataAsync(CancellationToken ct) =>
        Run(() =>
        {
            var version = mupdf.mupdf.pdf_version(Pdf);
            var versionText = version > 0 ? $"{version / 10}.{version % 10}" : "";
            var encryption = mupdf.mupdf.fz_lookup_metadata2(Document, "encryption") ?? "";
            var encrypted = encryption.Length > 0 && !encryption.Equals("None", StringComparison.OrdinalIgnoreCase);
            return new PdfDocumentMetadata(
                versionText, encrypted,
                Meta("Title"), Meta("Author"), Meta("Subject"),
                Meta("Creator"), Meta("Producer"),
                Meta("CreationDate"), Meta("ModDate"));
        }, ct);

    /// <summary>Строка словаря /Info как есть (даты — в записи PDF «D:...»).</summary>
    private string Meta(string key)
    {
        var info = MuPdfInterop.Get(mupdf.mupdf.pdf_trailer(Pdf), "Info");
        return mupdf.mupdf.pdf_is_dict(info) != 0 ? MuPdfInterop.TextOf(info, key) : "";
    }

    public Task<uint> GetPermissionsAsync(CancellationToken ct) =>
        Run(() =>
        {
            // Без шифрования ограничений нет; открытый паролем владельца
            // документ тоже ничем не ограничен — как у Acrobat и PDFium.
            if (!IsEncrypted() || Source.Authentication >= 4)
                return uint.MaxValue;
            return unchecked((uint)mupdf.mupdf.pdf_document_permissions(Pdf));
        }, ct);

    private bool IsEncrypted() =>
        !MuPdfInterop.IsNull(MuPdfInterop.Get(mupdf.mupdf.pdf_trailer(Pdf), "Encrypt"));

    public Task<int> GetPageRotationAsync(int pageIndex, CancellationToken ct) =>
        Run(() =>
        {
            using var page = LoadPage(pageIndex);
            return page.RotationQuarters;
        }, ct);

    // ----- активное содержимое -----

    /// <summary>
    /// Проверка идёт по своей копии файла на фоновом потоке: она обходит все
    /// объекты документа, и в большом файле первая страница ждала бы её на
    /// потоке движка. Копия не открылась (файл удалён или заменён) — проверка
    /// идёт по документу движка, как раньше.
    /// </summary>
    public async Task<PdfActiveContent> GetActiveContentAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (path, password, length) = (FilePath, Password, Source.Length);
        try
        {
            return await Background.Run(() =>
            {
                using var copy = MuPdfSource.Open(path, password);
                return copy.Length == length ? ActiveContent(copy.Pdf) : null;
            }, ct).ConfigureAwait(false) ?? await Run(() => ActiveContent(Pdf), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return await Run(() => ActiveContent(Pdf), ct).ConfigureAwait(false);
        }
    }

    private static PdfActiveContent ActiveContent(PdfDocument pdf)
    {
        var scripts = new List<string>();
        var scriptCount = 0;
        foreach (var (name, _) in NameTree(pdf, "JavaScript"))
        {
            // В журнал и интерфейс попадает только ИМЯ скрипта:
            // тело — содержимое документа, его не показываем.
            if (scripts.Count < 50)
                scripts.Add(name.Length > 0 ? name : $"#{scriptCount + 1}");
            scriptCount++;
        }

        var attachments = ReadAttachments(pdf);
        var attachmentNames = attachments.Take(50).Select(a => a.Name).ToList();
        return new PdfActiveContent(scriptCount, scripts, attachments.Count, attachmentNames, CountLaunchActions(pdf));
    }

    /// <summary>
    /// Launch-действия (запуск внешней программы по клику) — настоящим обходом
    /// объектов документа, а не поиском строки в байтах файла: сжатые потоки
    /// объектов больше не прячут их, а слово в тексте не даёт ложной тревоги.
    /// Программа их всё равно никогда не выполняет; это предупреждение.
    /// </summary>
    private static int CountLaunchActions(PdfDocument pdf)
    {
        var count = 0;
        var length = mupdf.mupdf.pdf_xref_len(pdf);
        for (var number = 1; number < length; number++)
        {
            PdfObj obj;
            try
            {
                obj = mupdf.mupdf.pdf_load_object(pdf, number);
            }
            catch
            {
                continue; // битый объект не повод молчать об остальных
            }
            if (mupdf.mupdf.pdf_is_dict(obj) != 0 && MuPdfInterop.NameOf(obj, "S") == "Launch")
                count++;
        }
        return count;
    }

    /// <summary>Пары (имя, значение) дерева имён каталога /Names /<paramref name="tree"/>.</summary>
    private static List<(string Name, PdfObj Value)> NameTree(PdfDocument pdf, string tree)
    {
        var result = new List<(string, PdfObj)>();
        var root = MuPdfInterop.Get(mupdf.mupdf.pdf_trailer(pdf), "Root");
        var names = MuPdfInterop.Get(MuPdfInterop.Get(root, "Names"), tree);
        if (mupdf.mupdf.pdf_is_dict(names) == 0)
            return result;
        var seen = new HashSet<int>();
        Walk(names, 0);
        return result;

        void Walk(PdfObj node, int depth)
        {
            if (depth > 32 || result.Count > 10000)
                return;
            var number = mupdf.mupdf.pdf_to_num(node);
            if (number > 0 && !seen.Add(number))
                return;
            var pairs = MuPdfInterop.Get(node, "Names");
            if (mupdf.mupdf.pdf_is_array(pairs) != 0)
            {
                var n = mupdf.mupdf.pdf_array_len(pairs);
                for (var i = 0; i + 1 < n; i += 2)
                {
                    var key = mupdf.mupdf.pdf_array_get(pairs, i);
                    var name = mupdf.mupdf.pdf_is_string(key) != 0 ? mupdf.mupdf.pdf_to_text_string(key) ?? "" : "";
                    result.Add((name, mupdf.mupdf.pdf_array_get(pairs, i + 1)));
                }
            }
            var kids = MuPdfInterop.Get(node, "Kids");
            if (mupdf.mupdf.pdf_is_array(kids) != 0)
            {
                var n = mupdf.mupdf.pdf_array_len(kids);
                for (var i = 0; i < n; i++)
                    Walk(mupdf.mupdf.pdf_array_get(kids, i), depth + 1);
            }
        }
    }

    // ----- вложения -----

    public Task<IReadOnlyList<PdfAttachment>> GetAttachmentsAsync(CancellationToken ct) =>
        Run<IReadOnlyList<PdfAttachment>>(() => ReadAttachments(Pdf), ct);

    private static List<PdfAttachment> ReadAttachments(PdfDocument pdf)
    {
        var result = new List<PdfAttachment>();
        var index = 0;
        foreach (var (name, spec) in NameTree(pdf, "EmbeddedFiles"))
        {
            var fileName = FileSpecName(spec);
            result.Add(new PdfAttachment(index, fileName.Length > 0 ? fileName : name.Length > 0 ? name : $"#{index + 1}",
                EmbeddedSize(spec), FileSpecDescription(spec)));
            index++;
        }
        return result;
    }

    /// <summary>Имя файла вложения: /UF (юникод), затем /F, как показывают его читалки.</summary>
    private static string FileSpecName(PdfObj spec)
    {
        if (mupdf.mupdf.pdf_is_dict(spec) == 0)
            return "";
        var name = MuPdfInterop.TextOf(spec, "UF");
        return name.Length > 0 ? name : MuPdfInterop.TextOf(spec, "F");
    }

    /// <summary>
    /// Описание вложения (/Desc) одной строкой: переводы строк и повторные
    /// пробелы схлопываются, чтобы длинное описание не раздувало список.
    /// </summary>
    private static string FileSpecDescription(PdfObj spec)
    {
        if (mupdf.mupdf.pdf_is_dict(spec) == 0)
            return "";
        var text = MuPdfInterop.TextOf(spec, "Desc");
        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static PdfObj EmbeddedStream(PdfObj spec)
    {
        var ef = MuPdfInterop.Get(spec, "EF");
        var stream = MuPdfInterop.Get(ef, "UF");
        return mupdf.mupdf.pdf_is_stream(stream) != 0 ? stream : MuPdfInterop.Get(ef, "F");
    }

    private static long EmbeddedSize(PdfObj spec)
    {
        var stream = EmbeddedStream(spec);
        if (mupdf.mupdf.pdf_is_stream(stream) == 0)
            return 0;
        var declared = MuPdfInterop.Get(MuPdfInterop.Get(stream, "Params"), "Size");
        if (mupdf.mupdf.pdf_is_int(declared) != 0 && mupdf.mupdf.pdf_to_int64(declared) >= 0)
            return mupdf.mupdf.pdf_to_int64(declared);
        try
        {
            return MuPdfInterop.Bytes(mupdf.mupdf.pdf_load_stream(stream)).LongLength;
        }
        catch
        {
            return 0;
        }
    }

    public Task<byte[]> ReadAttachmentAsync(int index, CancellationToken ct) =>
        Run(() =>
        {
            var tree = NameTree(Pdf, "EmbeddedFiles");
            if (index < 0 || index >= tree.Count)
                throw new PdfEngineException("Вложение с таким номером в документе отсутствует.");
            var stream = EmbeddedStream(tree[index].Value);
            if (mupdf.mupdf.pdf_is_stream(stream) == 0)
                throw new PdfEngineException("Не удалось прочитать вложение.");
            try
            {
                return MuPdfInterop.Bytes(mupdf.mupdf.pdf_load_stream(stream));
            }
            catch (Exception ex)
            {
                throw new PdfEngineException($"Вложение прочитано не полностью ({ex.Message}).");
            }
        }, ct);

    // ----- оглавление и ссылки -----

    private const int BookmarkMaxDepth = 32;      // защита от циклов в /Outlines
    private const int BookmarkMaxPerLevel = 5000; // и от бесконечных цепочек Next

    public Task<IReadOnlyList<PdfBookmark>> GetBookmarksAsync(CancellationToken ct) =>
        Run<IReadOnlyList<PdfBookmark>>(() =>
        {
            FzOutline root;
            try
            {
                root = mupdf.mupdf.fz_load_outline(Document);
            }
            catch
            {
                return Array.Empty<PdfBookmark>();
            }
            return root.m_internal == null ? Array.Empty<PdfBookmark>() : ReadOutlineLevel(root.m_internal, 0);
        }, ct);

    private List<PdfBookmark> ReadOutlineLevel(fz_outline? node, int depth)
    {
        var result = new List<PdfBookmark>();
        if (depth >= BookmarkMaxDepth)
            return result;
        while (node != null && result.Count < BookmarkMaxPerLevel)
        {
            var title = node.title ?? "";
            result.Add(new PdfBookmark(
                title.Length > 0 ? title : "(без названия)",
                OutlinePage(node),
                ReadOutlineLevel(node.down, depth + 1)));
            node = node.next;
        }
        return result;
    }

    /// <summary>Страница закладки: только переход внутри документа. Launch/URI из оглавления не выполняем.</summary>
    private int OutlinePage(fz_outline node)
    {
        var uri = node.uri;
        if (string.IsNullOrEmpty(uri) || mupdf.mupdf.fz_is_external_link(uri) != 0)
            return -1;
        var page = node.page?.page ?? -1;
        return page >= 0 && page < Info.PageCount ? page : -1;
    }

    public Task<IReadOnlyList<PdfPageLink>> GetPageLinksAsync(int pageIndex, CancellationToken ct) =>
        Run<IReadOnlyList<PdfPageLink>>(() =>
        {
            using var page = LoadPage(pageIndex);
            var links = new List<PdfPageLink>();
            foreach (var (x0, y0, x1, y1, info) in ReadLinks(page))
            {
                // Рамка — в координатах страницы PDF: Top — большая ордината.
                var (l, b, r, t) = page.PageToUser.ApplyRect(x0, y0, x1, y1);
                links.Add(new PdfPageLink(new PdfTextRect(l, t, r, b), info.Uri, info.TargetPageIndex));
            }
            return links;
        }, ct);

    public Task<PdfLinkInfo?> GetLinkAtAsync(int pageIndex, int extraQuarterTurns, double xPt, double yPt, CancellationToken ct) =>
        Run<PdfLinkInfo?>(() =>
        {
            using var page = LoadPage(pageIndex);
            var (px, py) = page.DisplayedToPage(extraQuarterTurns).Apply(xPt, yPt);
            PdfLinkInfo? hit = null;
            foreach (var (x0, y0, x1, y1, info) in ReadLinks(page))
            {
                // Верхняя по порядку ссылка перекрывает нижние — как у Acrobat.
                if (px >= x0 && px <= x1 && py >= y0 && py <= y1)
                    hit = info;
            }
            return hit;
        }, ct);

    /// <summary>Ссылки страницы в пространстве страницы MuPDF; неподдерживаемые назначения отброшены.</summary>
    private List<(double X0, double Y0, double X1, double Y1, PdfLinkInfo Info)> ReadLinks(MuPdfPage page)
    {
        var result = new List<(double, double, double, double, PdfLinkInfo)>();
        FzLink first;
        try
        {
            first = mupdf.mupdf.fz_load_links(page.Fz);
        }
        catch
        {
            return result;
        }
        for (var link = first.m_internal; link != null; link = link.next)
        {
            var info = DescribeLink(link.uri);
            if (info == null)
                continue;
            var r = link.rect;
            result.Add((Math.Min(r.x0, r.x1), Math.Min(r.y0, r.y1), Math.Max(r.x0, r.x1), Math.Max(r.y0, r.y1), info));
        }
        // Кнопки формы с переходом («Далее», «На сайт»): MuPDF ссылками их не считает.
        foreach (var widget in MuPdfFormFields.PageWidgets(Pdf, page.Index))
        {
            if (widget.IsHidden || widget.Kind != PdfFormFieldKind.PushButton || ButtonLink(widget.Obj, page.Index) is not { } info)
                continue;
            var (x0, y0, x1, y1) = widget.Rect;
            var (px0, py0, px1, py1) = page.UserToPage.ApplyRect(x0, y0, x1, y1);
            result.Add((px0, py0, px1, py1, info));
        }
        return result;
    }

    /// <summary>
    /// Куда ведёт кнопка: первый переход в цепочке её действия (/A, а без
    /// него — отпускания кнопки /AA /U), как MuPDF читает ссылки. null —
    /// кнопка никуда не ведёт.
    /// </summary>
    private PdfLinkInfo? ButtonLink(PdfObj widget, int pageIndex)
    {
        var action = mupdf.mupdf.pdf_dict_gets(widget, "A");
        if (MuPdfInterop.IsNull(action))
            action = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(widget, "AA"), "U");
        try
        {
            var visits = 0;
            return ActionLink(action, pageIndex, ref visits, []);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private PdfLinkInfo? ActionLink(PdfObj action, int pageIndex, ref int visits, HashSet<int> seen)
    {
        // Действия из файла: каждое — не больше раза (цепочка может замыкаться,
        // а массивы — ссылаться друг на друга) и не больше 64 шагов всего.
        if (++visits > 64 || (mupdf.mupdf.pdf_is_indirect(action) != 0 && !seen.Add(mupdf.mupdf.pdf_to_num(action))))
            return null;
        if (mupdf.mupdf.pdf_is_array(action) != 0)
        {
            for (var i = 0; i < mupdf.mupdf.pdf_array_len(action); i++)
            {
                if (ActionLink(mupdf.mupdf.pdf_array_get(action, i), pageIndex, ref visits, seen) is { } found)
                    return found;
            }
            return null;
        }
        if (mupdf.mupdf.pdf_is_dict(action) == 0)
            return null;
        var info = MuPdfInterop.NameOf(action, "S") switch
        {
            "GoTo" => DestinationLink(mupdf.mupdf.pdf_dict_gets(action, "D")),
            "URI" => DescribeLink(mupdf.mupdf.pdf_to_text_string(mupdf.mupdf.pdf_dict_gets(action, "URI"))),
            "Named" => MuPdfInterop.NameOf(action, "N") switch
            {
                "NextPage" => PageLink(pageIndex + 1),
                "PrevPage" => PageLink(pageIndex - 1),
                "FirstPage" => PageLink(0),
                "LastPage" => PageLink(Info.PageCount - 1),
                _ => null,
            },
            _ => null,
        };
        return info ?? ActionLink(mupdf.mupdf.pdf_dict_gets(action, "Next"), pageIndex, ref visits, seen);
    }

    /// <summary>Страница назначения: явного ([страница /Fit]) или именованного.</summary>
    private PdfLinkInfo? DestinationLink(PdfObj dest)
    {
        if (mupdf.mupdf.pdf_is_name(dest) != 0 || mupdf.mupdf.pdf_is_string(dest) != 0)
            dest = mupdf.mupdf.pdf_lookup_dest(Pdf, dest);
        if (mupdf.mupdf.pdf_is_dict(dest) != 0)
            dest = mupdf.mupdf.pdf_dict_gets(dest, "D");
        if (mupdf.mupdf.pdf_is_array(dest) == 0)
            return null;
        var target = mupdf.mupdf.pdf_array_get(dest, 0);
        return PageLink(mupdf.mupdf.pdf_is_int(target) != 0
            ? mupdf.mupdf.pdf_to_int(target)
            : mupdf.mupdf.pdf_lookup_page_number(Pdf, target));
    }

    private PdfLinkInfo? PageLink(int page) => page >= 0 && page < Info.PageCount ? new PdfLinkInfo(null, page) : null;

    /// <summary>
    /// Назначение ссылки: страница документа или внешний адрес. Запуск файлов
    /// (Launch) и переходы в другие файлы (GoToR) намеренно не поддерживаются:
    /// открывать что-то с диска по клику в документе небезопасно.
    /// </summary>
    private PdfLinkInfo? DescribeLink(string? uri)
    {
        if (string.IsNullOrEmpty(uri))
            return null;
        if (mupdf.mupdf.fz_is_external_link(uri) != 0)
        {
            return uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                ? null
                : new PdfLinkInfo(uri, -1);
        }
        try
        {
            var location = mupdf.mupdf.fz_resolve_link(Document, uri, null, null);
            var page = location.page;
            return page >= 0 && page < Info.PageCount ? new PdfLinkInfo(null, page) : null;
        }
        catch
        {
            return null;
        }
    }

    // ----- аннотации -----

    public Task<IReadOnlyList<PdfAnnotationInfo>> GetAnnotationsAsync(int pageIndex, CancellationToken ct) =>
        Run<IReadOnlyList<PdfAnnotationInfo>>(() =>
        {
            using var page = LoadPage(pageIndex);
            var result = new List<PdfAnnotationInfo>();
            foreach (var (index, dict) in MuPdfPage.Annotations(page.Pdf))
            {
                var subtype = MuPdfPage.SubtypeCode(MuPdfInterop.NameOf(dict, "Subtype"));
                if (subtype is MuPdfPage.SubtypeLink or MuPdfPage.SubtypePopup)
                    continue;
                // Рамка нужна экспорту, чтобы привязать примечание к месту
                // текста. Её отсутствие не повод терять саму аннотацию.
                PdfTextRect? rect = MuPdfInterop.RectOf(dict, "Rect") is { } r
                    ? new PdfTextRect(r.X0, r.Y1, r.X1, r.Y0)
                    : null;
                result.Add(new PdfAnnotationInfo(index, subtype,
                    MuPdfInterop.TextOf(dict, "Contents"),
                    MuPdfInterop.TextOf(dict, "T"),
                    MuPdfInterop.TextOf(dict, "V"),
                    rect,
                    MuPdfInterop.TextOf(dict, "Subj")));
            }
            return result;
        }, ct);

    // ----- закрытие -----

    public async ValueTask DisposeAsync()
    {
        Task close;
        lock (_admissionGate)
        {
            if (_disposed)
                return;
            _disposed = true;
            close = _thread.InvokeAsync(() =>
            {
                Closed = true;
                DisposeForms();
                Source.Dispose();
            }, CancellationToken.None);
        }
        await close.ConfigureAwait(false);
    }
}
