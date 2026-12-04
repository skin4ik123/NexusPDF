using System.IO;
using MuPDF.NET;
using FileInfo = System.IO.FileInfo;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf;

/// <summary>
/// Сжатие через MuPDF (Artifex): структура, шрифты и дедупликация — движком
/// (garbage=4, урезание шрифтов), а изображения — СВОИМ конвейером по одному
/// (<see cref="MuPdfImageRecompressor"/>): уменьшение по фактическому
/// размещению, JPEG с откатом, а сканы документов на белой бумаге — чёткий
/// 1-битный текст CCITT G4 целиком или слоями поверх лёгкого фона.
///
/// Результат проверяется перед выдачей: открывается, держит все страницы,
/// текст, оглавление и ссылки, картинки на месте и страницы не пустые. Не
/// прошёл — пользователь получает исходник, а не испорченный файл.
///
/// Лицензия MuPDF — AGPL-3.0 (см. docs/DEPENDENCY_AND_LICENSE_MATRIX.md).
/// Нативная библиотека не потокобезопасна для одновременных документов: все
/// вызовы под семафором.
/// </summary>
public sealed class MuPdfCompressionEngine : IPdfCompressionEngine
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private readonly Lazy<string?> _probe = new(Probe);

    /// <summary>
    /// Файл считается годным, только если стал заметно меньше: выигрыш в
    /// полпроцента не стоит пересобранного документа.
    /// </summary>
    private const double WorthwhileFileRatio = 0.985;

    public bool IsAvailable => _probe.Value == null;

    public string UnavailableReason => _probe.Value ?? "";

    /// <summary>Проверка нативной библиотеки: без неё честно говорим, что движка нет.</summary>
    private static string? Probe()
    {
        try
        {
            using var doc = new Document();
            return null;
        }
        catch (Exception ex)
        {
            return $"Библиотека MuPDF недоступна: {ex.Message}";
        }
    }

    public async Task<PdfCompressionResult> CompressAsync(
        string sourcePath, string targetPath, PdfCompressionRequest request, CancellationToken ct)
    {
        if (!IsAvailable)
            throw new PdfEngineException(UnavailableReason);

        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => CompressCore(sourcePath, targetPath, request, ct), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static PdfCompressionResult CompressCore(
        string sourcePath, string targetPath, PdfCompressionRequest request, CancellationToken ct)
    {
        var before = new FileInfo(sourcePath).Length;
        var work = targetPath + ".mupdf";
        var images = new MuPdfImageRecompressor.Outcome();
        var expectedPages = 0;
        try
        {
            ct.ThrowIfCancellationRequested();
            using (var doc = new Document(sourcePath))
            {
                if (doc.NeedsPass && doc.Authenticate("") == 0)
                    throw new PdfEngineException(
                        "Документ защищён паролем: пересохранение сняло бы защиту.");

                expectedPages = doc.PageCount;
                if (!request.StructureOnly)
                {
                    // Декодирование трогает кэши MuPDF: читаем из отдельной копии,
                    // сохраняемый документ видит только принятые замены.
                    using var inspection = new Document(sourcePath);
                    images = MuPdfImageRecompressor.Run(doc, inspection, request, ct);
                }

                ct.ThrowIfCancellationRequested();
                if (request.SubsetFonts)
                    SubsetFonts(doc);

                ct.ThrowIfCancellationRequested();
                // garbage=4 — единственный доступный нам способ выбросить
                // ПОВТОРЯЮЩИЕСЯ объекты: ни PDFium, ни qpdf этого не делают.
                doc.Save(work,
                    garbage: 4, clean: 1, deflate: 1, deflateImages: 1, deflateFonts: 1,
                    useObjstms: 1, preserveMetadata: 1);
            }

            // Пересобранный документ обязан быть тем же документом: молча
            // отдать битый файл — хуже, чем не сжать вовсе.
            if (!OutputLooksRight(sourcePath, work, expectedPages, images.Pages))
            {
                File.Copy(sourcePath, targetPath, overwrite: true);
                return new PdfCompressionResult(before, before, 0, images.Replaced + images.Kept, KeptOriginal: true);
            }

            var after = new FileInfo(work).Length;
            if (after >= before * WorthwhileFileRatio)
            {
                // Файл не стал меньше — отдаём исходник как есть. Пересобранный
                // документ без выигрыша в размере это только риск и потеря качества.
                File.Copy(sourcePath, targetPath, overwrite: true);
                return new PdfCompressionResult(before, before, 0, images.Replaced + images.Kept, KeptOriginal: true);
            }

            File.Move(work, targetPath, overwrite: true);
            return new PdfCompressionResult(before, after, images.Replaced, images.Kept, KeptOriginal: false,
                images.Report());
        }
        finally
        {
            try { if (File.Exists(work)) File.Delete(work); } catch { /* лучшая попытка */ }
        }
    }

    /// <summary>
    /// Оставить во встроенных шрифтах только нужные глифы: экспорт из Word и
    /// LibreOffice часто везёт шрифты целиком (две трети файла). Поля форм и
    /// примечания могут набрать или показать глифы, которых на странице нет,
    /// поэтому такие документы сохраняют шрифты целиком — как и любой, который
    /// MuPDF урезать не смог.
    /// </summary>
    private static void SubsetFonts(Document doc)
    {
        try
        {
            if (doc.IsFormPdf) return;
            for (var i = 0; i < doc.PageCount; i++)
                if (doc[i].FirstAnnot != null) return;
            doc.SubsetFonts();
        }
        catch (Exception)
        {
            // Урезание шрифтов — приятный бонус, а не обязанность.
        }
    }

    /// <summary>
    /// Страницы, живые потоки картинок, текст, оглавление и ссылки — как в
    /// исходнике; страницы с заменёнными картинками не стали пустыми. Одного
    /// числа страниц мало: оно пропускает файлы, где картинки пропали.
    /// </summary>
    internal static bool OutputLooksRight(string sourcePath, string resultPath, int expectedPages, ICollection<int> touchedPages)
    {
        try
        {
            using var result = new Document(resultPath);
            if (result.PageCount != expectedPages || result.PageCount <= 0) return false;
            using var original = new Document(sourcePath);
            if (!SameToc(original, result)) return false;
            for (var i = 0; i < expectedPages; i++)
            {
                using var before = original[i];
                using var after = result[i];
                foreach (var image in result.GetPageImages(i, false))
                    if (image.Xref > 0 && result.XrefStreamRaw(image.Xref) is not { Length: > 0 })
                        return false;
                if ((string)before.GetText() != (string)after.GetText()) return false;
                if (before.GetLinks().Count != after.GetLinks().Count) return false;
                if (HasContents(original, before) && !HasContents(result, after))
                    return false;
                if (touchedPages.Contains(i) && TurnedBlank(before, after)) return false;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Есть ли у страницы непустое содержимое. Через потоки документа, а не
    /// Page.ReadContents: тот в MuPDF.NET 4.2 держит файл открытым до сборки
    /// мусора, и на Windows готовый файл нельзя было поставить на место
    /// результата («файл занят другим процессом»).
    /// </summary>
    private static bool HasContents(Document doc, Page page) =>
        page.GetContents().Any(xref => doc.XrefStream(xref) is { Length: > 0 });

    private static bool SameToc(Document a, Document b)
    {
        var x = a.GetToc();
        var y = b.GetToc();
        if (x.Count != y.Count) return false;
        using var ex = x.GetEnumerator();
        using var ey = y.GetEnumerator();
        while (ex.MoveNext() && ey.MoveNext())
        {
            if (ex.Current.Item1 != ey.Current.Item1 || ex.Current.Item2 != ey.Current.Item2 ||
                ex.Current.Item3 != ey.Current.Item3)
                return false;
        }
        return true;
    }

    /// <summary>Страница с содержимым стала однотонной — замена картинки не удалась.</summary>
    private static bool TurnedBlank(Page before, Page after)
    {
        var size = Math.Max(Math.Max(before.Rect.Width, before.Rect.Height), Math.Max(after.Rect.Width, after.Rect.Height));
        var zoom = (float)Math.Min(0.5, 2048 / Math.Max(1.0, size));
        var matrix = new Matrix(zoom, zoom);
        using var a = before.GetPixmap(matrix, Colorspace.Gray, alpha: false);
        using var b = after.GetPixmap(matrix, Colorspace.Gray, alpha: false);
        var (aMin, aMax) = Range(a.Samples);
        var (bMin, bMax) = Range(b.Samples);
        return aMax - aMin >= 16 && bMax - bMin < 4;
    }

    private static (int Min, int Max) Range(byte[] samples)
    {
        int min = 255, max = 0;
        foreach (var v in samples)
        {
            if (v < min) min = v;
            if (v > max) max = v;
        }
        return (min, max);
    }
}
