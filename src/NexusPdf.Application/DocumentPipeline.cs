using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Application;

/// <summary>Этап обработки — для строки состояния и полосы выполнения.</summary>
public enum ProcessingStage
{
    Preparing,
    Enhancing,
    Compressing,
    Optimizing,
    Applying,
}

/// <param name="Done">Сколько сделано внутри этапа; 0, если этап не считает поштучно.</param>
public readonly record struct ProcessingProgress(ProcessingStage Stage, int Done, int Total);

/// <summary>
/// Что сделать с документом за один заход.
///
/// Порядок шагов задан не полями записи, а конвейером, и он не случаен:
/// сначала чистка растров, потом пересжатие, потом структура. Наоборот
/// нельзя — чистка кладёт растры несжатыми, и пересжатие обязано идти ПОСЛЕ
/// неё, иначе весь выигрыш тут же теряется. Структурная оптимизация идёт
/// последней: она работает с уже готовым файлом.
/// </summary>
/// <param name="Enhance">Чистка сканов; null — не трогать.</param>
/// <param name="Compress">Пересжатие изображений; null — не трогать.</param>
/// <param name="OptimizeStructure">Потоки объектов, сжатая таблица ссылок, линеаризация.</param>
public sealed record ProcessingPlan(
    ScanEnhanceOptions? Enhance = null,
    PdfCompressionRequest? Compress = null,
    bool OptimizeStructure = false, bool ReviewResult = false)
{
    /// <summary>Делать нечего — окно не должно запускать пустую обработку.</summary>
    public bool IsEmpty => Enhance == null && Compress == null && !OptimizeStructure;
}

/// <param name="BytesBefore">Размер документа в его нынешнем виде, до обработки.</param>
/// <param name="BytesAfter">Размер обработанного файла.</param>
/// <param name="StructureOptimized">Структурная оптимизация действительно отработала.</param>
/// <param name="Images">Чем стали картинки при пересжатии; null — пересжатия не было.</param>
public sealed record ProcessingResult(
    long BytesBefore, long BytesAfter,
    ScanEnhanceStats Enhance, int Recompressed, int Skipped,
    bool StructureOptimized, int PageCount, PdfCompressionImageReport? Images = null);

public sealed partial class DocumentToolsService
{
    /// <summary>
    /// Обработка ОТКРЫТОГО документа: чистка, пересжатие и оптимизация одним
    /// конвейером, результат которого становится содержимым вкладки.
    ///
    /// Файл на диске не трогается вообще. Обработанный документ живёт во
    /// временном файле и подставляется источником страниц, документ помечается
    /// изменённым — сохранить его пользователь может куда угодно и когда угодно,
    /// а «Отменить» возвращает документ к тому, что было.
    /// </summary>
    /// <param name="tempFolder">Куда класть промежуточные и итоговый файлы.</param>
    public async Task<ProcessingResult> ProcessInPlaceAsync(
        OpenedDocument document, ProcessingPlan plan, string tempFolder,
        IProgress<ProcessingProgress>? progress, CancellationToken ct,
        Func<string, string, CancellationToken, Task<bool>>? approve = null)
    {
        if (plan.IsEmpty)
            throw new InvalidOperationException("В плане обработки не выбрано ни одного действия.");
        // До чистки: отказ в конце долгого конвейера стоил бы пользователю времени.
        if (plan.Compress is { } wanted)
            ThrowIfCannotCompressImages(wanted);

        // Один общий отказ на все три операции: раньше сжатие и чистка
        // защищённые документы отклоняли, а оптимизация молча снимала с них
        // шифрование.
        var metadata = await document.PrimaryHandle.GetMetadataAsync(ct).ConfigureAwait(false);
        if (document.Password != null || metadata.IsEncrypted)
            throw new PdfEngineException(
                "Обработка защищённых документов не поддерживается: сохранение сняло бы шифрование молча. " +
                "Сначала сохраните копию без защиты.");

        foreach (var handle in document.Handles.Values)
            await handle.FormKillFocusAsync(ct).ConfigureAwait(false);
        var stamp = document.Session.ChangeStamp;
        var revisions = document.Handles.Values.Select(h => (Handle: h, Initial: h.FormChangeStamp)).ToArray();
        bool Unchanged() => document.Session.ChangeStamp == stamp &&
            revisions.All(r => r.Handle.FormChangeStamp == r.Initial);
        Directory.CreateDirectory(tempFolder);

        var stem = Path.Combine(tempFolder, $"processed-{Guid.NewGuid():N}");
        var intermediates = new List<string>();
        var enhanceStats = new ScanEnhanceStats();
        var recompressed = 0;
        var skipped = 0;
        PdfCompressionImageReport? images = null;
        var structureDone = false;

        try
        {
            // ---- Исходное состояние документа со всеми несохранёнными правками ----
            progress?.Report(new ProcessingProgress(ProcessingStage.Preparing, 0, 0));
            await using var baked = await document.BuildCompositionBakedAsync(_renderEngine, ct).ConfigureAwait(false);
            var composition = baked.Composition;

            var current = stem + "-0.pdf";
            intermediates.Add(current);
            // Исходное состояние — правкой копии документа, а не пересборкой:
            // закладки, форма и вложения доходят до обработанного файла.
            await new SaveService(_renderEngine).WriteCurrentStateAsync(
                document, composition, current, default, ct).ConfigureAwait(false);
            var bytesBefore = new FileInfo(current).Length;

            // ---- 1. Чистка сканов ----
            if (plan.Enhance is { } enhance)
            {
                ct.ThrowIfCancellationRequested();
                var next = stem + "-1.pdf";
                intermediates.Add(next);
                var pages = new Progress<int>(done =>
                    progress?.Report(new ProcessingProgress(ProcessingStage.Enhancing, done, composition.Count)));
                enhanceStats = await _renderEngine
                    .EnhanceScansAsync(current, null, next, enhance, pages, ct).ConfigureAwait(false);
                current = next;
            }

            // ---- 2. Пересжатие изображений ----
            // Строго после чистки: вычищенные растры кладутся в PDF без сжатия,
            // и без этого шага «улучшенный» документ оказывается в разы тяжелее
            // исходного.
            if (plan.Compress is { } compress)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new ProcessingProgress(ProcessingStage.Compressing, 0, composition.Count));
                var next = stem + "-2.pdf";
                intermediates.Add(next);

                if (_compression?.IsAvailable == true)
                {
                    var result = await _compression.CompressAsync(current, next, compress, ct).ConfigureAwait(false);
                    recompressed = result.Recompressed;
                    skipped = result.Skipped;
                    images = result.Images;
                    // Движок отдал исходник: сжимать было нечего или стало хуже.
                    if (result.KeptOriginal) File.Copy(current, next, overwrite: true);
                }
                else
                {
                    // Только структура (проверено в начале): картинки не трогаются.
                    File.Copy(current, next, overwrite: true);
                }
                current = next;
            }

            // ---- 3. Структура ----
            if (plan.OptimizeStructure && _structure.IsAvailable)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new ProcessingProgress(ProcessingStage.Optimizing, 0, 0));
                var next = stem + "-3.pdf";
                intermediates.Add(next);
                try
                {
                    await _structure.OptimizeAsync(current, next, linearize: true, ct).ConfigureAwait(false);
                    // Оптимизация, которая сделала файл больше, не оптимизация.
                    if (new FileInfo(next).Length <= new FileInfo(current).Length)
                    {
                        current = next;
                        structureDone = true;
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    // qpdf не обязан справляться с любым файлом; терять из-за
                    // этого чистку и пересжатие нельзя.
                }
            }

            // ---- Проверка и подстановка ----
            ct.ThrowIfCancellationRequested();
            progress?.Report(new ProcessingProgress(ProcessingStage.Applying, 0, 0));
            var check = await _renderEngine.OpenAsync(current, null, ct).ConfigureAwait(false);
            await using (check.ConfigureAwait(false))
            {
                if (check.Info.PageCount != composition.Count)
                    throw new PdfEngineException(
                        $"Проверка обработанного документа не пройдена: было страниц {composition.Count}, стало {check.Info.PageCount}.");
            }

            var bytesAfter = new FileInfo(current).Length;
            // Compare actual PDFs only after all optional stages, while both files
            // belong to this operation. Rejecting leaves the live session untouched.
            if (plan.ReviewResult && (approve == null ||
                !await approve(intermediates[0], current, ct).ConfigureAwait(false)))
                throw new OperationCanceledException(ct);
            ct.ThrowIfCancellationRequested();
            var pageCount = await document.SwitchToProcessedFileAsync(_renderEngine, current, ct, Unchanged).ConfigureAwait(false);
            document.OwnTemporaryFile(current);
            // Итоговый файл теперь источник страниц вкладки — удалять его нельзя.
            intermediates.Remove(current);

            return new ProcessingResult(
                bytesBefore, bytesAfter, enhanceStats, recompressed, skipped, structureDone, pageCount, images);
        }
        finally
        {
            foreach (var path in intermediates)
            {
                try { File.Delete(path); } catch { /* лучшая попытка */ }
            }
        }
    }
}
