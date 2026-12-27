using System.Runtime.InteropServices;
using System.Text;
using mupdf;
using NexusPdf.Imaging;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Улучшение отсканированных страниц: выравнивание наклона, удаление мусора
/// сканера, выравнивание фона.
///
/// Наклон исправляется НЕ перерисовкой страницы в картинку, а поворотом всего
/// её содержимого (матрица в начале потока). Страница-скан обычно несёт ещё и
/// невидимый текстовый слой распознавания: растеризация убила бы поиск по
/// документу и качество, поворот сохраняет и то, и другое — пиксели вообще не
/// пересчитываются.
///
/// Мусор и фон — работа с пикселями, поэтому они применяются к РАСТРАМ
/// страницы: каждое крупное изображение вынимается, чистится и кладётся
/// обратно на своё место без изменения размещения. Остальной поток страницы
/// остаётся байт в байт.
/// </summary>
internal static class MuPdfScanEnhancer
{
    /// <summary>DPI отрисовки для поиска наклона. Выше не уточняет, ниже — теряет строки.</summary>
    private const double DetectDpi = 120;

    /// <summary>
    /// Какую часть страницы должен занимать растр, чтобы считаться сканом.
    /// Логотип в углу договора чистить не надо — там нет шума сканера, зато
    /// есть аккуратная графика, которую чистка испортит.
    /// </summary>
    private const double ScanCoverage = 0.5;

    public static ScanEnhanceStats Enhance(
        string sourcePath, string? password, string targetPath,
        ScanEnhanceOptions options, IProgress<int>? progress, CancellationToken ct)
    {
        using var source = Open(sourcePath, password, "Не удалось открыть документ для улучшения сканов.");
        source.Settle();
        var doc = source.Pdf;
        var pageCount = mupdf.mupdf.pdf_count_pages(doc);
        var wanted = options.Pages is { Count: > 0 } ? new HashSet<int>(options.Pages) : null;
        var processed = 0;
        var straightened = 0;
        var maxAngle = 0.0;
        var imagesCleaned = 0;
        var speckles = 0;
        var edgesTrimmed = 0;

        for (var index = 0; index < pageCount; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (wanted != null && !wanted.Contains(index))
                continue;

            processed++;
            var pageObj = mupdf.mupdf.pdf_lookup_page_obj(doc, index);
            SkewEstimate? skew = null;
            if (options.Deskew)
            {
                var found = DetectSkew(doc, index, ct);
                if (found.IsWorthFixing)
                {
                    skew = found;
                    straightened++;
                    maxAngle = Math.Max(maxAngle, Math.Abs(found.AngleDegrees));
                }
            }

            byte[]? content = null;
            if (options.Despeckle || options.LevelBackground || options.TrimDarkEdges ||
                options.Contrast > 0 || options.Sharpness > 0)
            {
                var (cleaned, removed, edges, edited) = CleanPageImages(doc, pageObj, options, ct);
                imagesCleaned += cleaned;
                speckles += removed;
                edgesTrimmed += edges;
                content = edited;
            }

            if (skew != null)
            {
                content ??= MuPdfContent.Read(doc, pageObj);
                content = Rotated(pageObj, skew.Value.AngleDegrees, content);
            }
            if (content != null)
                MuPdfContent.Replace(doc, pageObj, content);
            progress?.Report(index + 1);
        }

        MuPdfWriter.Save(doc, targetPath, MuPdfSaveMode.Full, source);
        return new ScanEnhanceStats(processed, straightened, maxAngle, imagesCleaned, speckles, edgesTrimmed);
    }

    /// <summary>
    /// Измерение наклона без единой правки: окно показывает пользователю, что
    /// именно найдено, ДО того как он согласится менять документ.
    /// </summary>
    public static IReadOnlyList<PageSkew> MeasureSkew(
        string sourcePath, string? password, IReadOnlyList<int>? pages, CancellationToken ct)
    {
        using var source = Open(sourcePath, password, "Не удалось открыть документ для разбора наклона.");
        var result = new List<PageSkew>();
        var pageCount = mupdf.mupdf.pdf_count_pages(source.Pdf);
        var wanted = pages is { Count: > 0 } ? new HashSet<int>(pages) : null;
        for (var index = 0; index < pageCount; index++)
        {
            ct.ThrowIfCancellationRequested();
            if (wanted != null && !wanted.Contains(index))
                continue;
            var skew = DetectSkew(source.Pdf, index, ct);
            result.Add(new PageSkew(index, skew.AngleDegrees, skew.Confidence));
        }
        return result;
    }

    private static MuPdfSource Open(string path, string? password, string failure)
    {
        try
        {
            return MuPdfSource.Open(path, password);
        }
        catch (Exception ex) when (ex is not PdfEngineException and not OperationCanceledException and not OutOfMemoryException)
        {
            throw new PdfEngineException(failure, ex);
        }
    }

    /// <summary>
    /// Наклон страницы по её отрисовке (без аннотаций) — так видно и картинку,
    /// и текстовый слой. Рисуется сразу в полутон: детектору цвет не нужен.
    /// </summary>
    private static SkewEstimate DetectSkew(PdfDocument doc, int index, CancellationToken ct)
    {
        var pageObj = mupdf.mupdf.pdf_lookup_page_obj(doc, index);
        double widthPt, heightPt;
        try
        {
            (widthPt, heightPt, _) = MuPdfContent.Frame(pageObj);
        }
        catch (PdfEngineException)
        {
            return new SkewEstimate(0, 0);
        }
        if (widthPt < 1 || heightPt < 1)
            return new SkewEstimate(0, 0);

        var width = Math.Clamp((int)Math.Round(widthPt / 72.0 * DetectDpi), 64, 2000);
        var height = Math.Clamp((int)Math.Round(heightPt / 72.0 * DetectDpi), 64, 2600);

        using var page = mupdf.mupdf.pdf_load_page(doc, index);
        using var pixmap = new FzPixmap(mupdf.mupdf.fz_device_gray(), width, height, new FzSeparations(), 0);
        pixmap.fz_clear_pixmap_with_value(255);
        using (var device = mupdf.mupdf.fz_new_draw_device(Affine.Identity.ToFz(), pixmap))
        {
            try
            {
                mupdf.mupdf.pdf_run_page_contents(page, device,
                    Affine.Scale(width / widthPt, height / heightPt).ToFz(), new FzCookie());
            }
            finally
            {
                mupdf.mupdf.fz_close_device(device);
            }
        }
        ct.ThrowIfCancellationRequested();

        var pixels = new byte[width * height];
        var samples = (IntPtr)pixmap.fz_pixmap_samples_int();
        var stride = pixmap.fz_pixmap_stride();
        for (var y = 0; y < height; y++)
            Marshal.Copy(samples + y * stride, pixels, y * width, width);
        return SkewDetector.Detect(new GrayImage(pixels, width, height));
    }

    /// <summary>
    /// Поворот ВСЕГО содержимого страницы вокруг центра её видимой рамки.
    /// Угол задан на экране (ось y вниз, с учётом /Rotate), матрица пишется в
    /// координатах PDF. Она ставится в самое начало потока без q…Q: лишний Q
    /// в старом содержимом не может её отменить — ниже исходного состояния
    /// страницы стек не опускается.
    /// </summary>
    private static byte[] Rotated(PdfObj pageObj, double angleDegrees, byte[] content)
    {
        var (width, height, pageToUser) = MuPdfContent.Frame(pageObj);
        var radians = angleDegrees * Math.PI / 180.0;
        var (cos, sin) = (Math.Cos(radians), Math.Sin(radians));
        var turn = Affine.Translate(-width / 2, -height / 2)
            .Then(new Affine(cos, sin, -sin, cos, 0, 0))
            .Then(Affine.Translate(width / 2, height / 2));
        var m = pageToUser.Invert().Then(turn).Then(pageToUser);
        var prefix = string.Join(' ', new[] { m.A, m.B, m.C, m.D, m.E, m.F }.Select(MuPdfContent.Num)) + " cm\n";
        return [.. Encoding.Latin1.GetBytes(prefix), .. content];
    }

    /// <summary>
    /// Чистка крупных растров страницы. Возвращает счётчики и новое содержимое
    /// (null — ничего не поменялось).
    /// </summary>
    private static (int Cleaned, int Speckles, int Edges, byte[]? Content) CleanPageImages(
        PdfDocument doc, PdfObj pageObj, ScanEnhanceOptions options, CancellationToken ct)
    {
        var (width, height, pageToUser) = MuPdfContent.Frame(pageObj);
        var pageArea = width * height * Math.Abs(pageToUser.A * pageToUser.D - pageToUser.B * pageToUser.C);
        if (!(pageArea > 0))
            return (0, 0, 0, null);

        using var model = MuPdfContentModel.Read(doc, pageObj, descendForms: false, ct);
        var resources = mupdf.mupdf.pdf_dict_get_inheritable(pageObj, mupdf.mupdf.pdf_new_name("Resources"));
        var editor = new MuPdfContentEditor(model);
        var cleaned = 0;
        var speckles = 0;
        var edges = 0;
        foreach (var obj in model.Objects)
        {
            ct.ThrowIfCancellationRequested();
            if (obj.Kind != ContentObjectKind.Image)
                continue;

            // Только крупные растры: страница-скан — это картинка во весь лист.
            var placedArea = Math.Abs(obj.Ctm.A * obj.Ctm.D - obj.Ctm.B * obj.Ctm.C);
            if (placedArea < pageArea * ScanCoverage)
                continue;

            // Прозрачную картинку не трогаем: перезапись без маски потеряла бы
            // настоящую прозрачность.
            if (MuPdfDocumentHandle.DecodeImageObject(doc, resources, model, obj, MuPdfDocumentHandle.DecodeOpaque)
                is not var (bgra, w, h) || w < 32 || h < 32)
                continue;

            // Порядок обязателен. Кайма стирается ПЕРВОЙ: тёмная полоса по краю
            // тянет вниз оценку фона в своих плитках. Фон выравнивается ВТОРЫМ:
            // после него порог Оцу отделяет краску от бумаги честно, а не по
            // тени. Мусор убирается ПОСЛЕДНИМ — по уже ровному листу.
            var changed = false;
            if (options.TrimDarkEdges)
            {
                var trimmed = ScanCleanup.TrimDarkEdges(bgra, w, h);
                edges += trimmed;
                changed |= trimmed > 0;
            }
            if (options.LevelBackground)
                changed |= ScanCleanup.LevelBackground(bgra, w, h,
                    new ScanCleanup.BackgroundOptions(options.BackgroundStrength, options.NeutralizeTint));
            if (options.Despeckle)
            {
                var removed = ScanCleanup.Despeckle(bgra, w, h, options.MaxSpeckleArea);
                speckles += removed;
                changed |= removed > 0;
            }

            changed |= ScanDetail.Apply(bgra, w, h, options.Contrast, options.Sharpness, ct);

            // Пропущенное фото или уже чистая страница сохраняют свой сжатый
            // поток: запись тех же пикселей заново только раздула бы файл.
            if (!changed)
                continue;
            var xobject = MuPdfImageWriter.Add(doc, bgra, w, h, null);
            CopyImageProperties(obj.XObject, xobject);
            var name = MuPdfContent.AddResource(doc, pageObj, "XObject", "NxIm", xobject);
            editor.Replace(obj.Start, obj.End, "/" + name + " Do");
            cleaned++;
        }
        return (cleaned, speckles, edges, editor.Changed ? editor.Build() : null);
    }

    /// <summary>
    /// Свойства показа прежнего изображения, которые от пикселей не зависят:
    /// слой (/OC), сглаживание при масштабе, намерение цветопередачи.
    /// </summary>
    private static void CopyImageProperties(PdfObj? from, PdfObj to)
    {
        if (from == null)
            return;
        foreach (var key in new[] { "OC", "Interpolate", "Intent" })
        {
            var value = mupdf.mupdf.pdf_dict_gets(from, key);
            if (!MuPdfInterop.IsNull(value))
                mupdf.mupdf.pdf_dict_puts(to, key, value);
        }
    }
}
