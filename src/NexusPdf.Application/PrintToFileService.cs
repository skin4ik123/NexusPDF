using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Printing;

namespace NexusPdf.Application;

/// <summary>
/// Итог вывода печатной раскладки в файл. <paramref name="VectorSheets"/> —
/// сколько листов легло векторами; остальные сохранены картинкой
/// <paramref name="EffectiveDpi"/> точек на дюйм.
/// </summary>
public sealed record PrintToFileResult(int SheetsWritten, double EffectiveDpi, string Path, int VectorSheets = 0);

/// <summary>Почему раскладку нельзя сохранить: код для перевода в интерфейсе.</summary>
public sealed class PrintToFileException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>
/// «Сохранить печатную раскладку в PDF». Это не запасной вариант, а полноценный
/// выход задания: тот же PrintJobPlan, та же раскладка листов, только вместо
/// очереди принтера — файл. Благодаря этому раскладку можно проверить глазами
/// и без принтера, а результат сравнить с предпросмотром.
///
/// Листы ложатся в файл векторами: страницы проигрываются PDF-устройством
/// движка, текст остаётся текстом со своими шрифтами, линии — линиями. Лист,
/// который по правилам печатается изображением (см.
/// <see cref="PrintPlanRenderer.DescribeSheetForFile"/>) или который устройство
/// записать не смогло, сохраняется картинкой, как раньше. Документ, который
/// запрещает копировать содержимое, тоже сохраняется только картинками:
/// иначе файл раскладки стал бы способом вынуть из него текст.
///
/// Исходный документ не меняется: создаётся отдельный новый файл.
/// </summary>
public sealed class PrintToFileService
{
    /// <summary>
    /// Сколько сырых растров листов держать в памяти до записи на диск. Раньше
    /// в памяти копились ВСЕ листы задания (около 35 МБ на лист A4 при 300 dpi)
    /// и ещё раз копировались в новый документ — длинный документ кончался
    /// нехваткой памяти. Теперь листы пишутся пачками во временные части, а
    /// итоговый файл собирается из уже сжатых частей.
    /// </summary>
    public const long DefaultBatchBudgetBytes = 384L * 1024 * 1024;

    /// <summary>
    /// Листов в одной векторной части. Движок держит часть в памяти до записи,
    /// а картинки сканов копируются в неё сжатыми — длинный документ пишется
    /// частями, как и растр.
    /// </summary>
    public const int VectorBatchSheets = 64;

    private const uint CopyBit = 1u << 4;           // бит 5 разрешений PDF — копирование содержимого

    private readonly IPdfRenderEngine _engine;
    private readonly long _batchBudgetBytes;

    public PrintToFileService(IPdfRenderEngine engine, long batchBudgetBytes = DefaultBatchBudgetBytes)
    {
        _engine = engine;
        _batchBudgetBytes = Math.Max(1, batchBudgetBytes);
    }

    /// <param name="dpi">Разрешение растра листов. 150 — экран, 300 — печать, 600 — качество.</param>
    public async Task<PrintToFileResult> SaveAsync(
        OpenedDocument document,
        PrintJobPlan plan,
        string targetPath,
        double dpi,
        IProgress<(int Done, int Total)>? progress,
        CancellationToken ct)
    {
        SaveService.ThrowIfTargetIsOpenSource(document, targetPath);
        if (plan.Sheets.Count == 0)
            throw new PrintToFileException("PrintNoSheets");

        // Запрет печати нельзя обойти экспортом раскладки: это тот же вывод
        // содержимого, просто в файл, и разрешения документа тут те же.
        var flags = await document.PrimaryHandle.GetPermissionsAsync(ct).ConfigureAwait(false);
        var permissions = PrintPermissions.FromFlags(flags);
        if (!permissions.AllowPrint)
            throw new PrintToFileException("PrintToFileForbidden");
        dpi = permissions.LimitDpi(dpi);

        var renderer = new PrintPlanRenderer(document);
        var effectiveDpi = dpi;
        var workDir = Path.Combine(Path.GetTempPath(), "NexusPDF-layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var parts = new List<string>();
        var handles = new List<IPdfDocumentHandle>();
        try
        {
            var total = plan.Sheets.Count;
            var done = 0;
            // Откуда берётся каждый лист итогового файла: часть и страница в ней.
            var placedFrom = new (int Part, int Page)?[total];

            // 1. Векторные листы — частями.
            var vectors = permissions.AllowHighQuality && (flags == 0xFFFFFFFF || (flags & CopyBit) != 0);
            if (vectors)
            {
                var chunk = new List<(int Sheet, SheetSpec Spec)>();
                async Task FlushVectorsAsync()
                {
                    if (chunk.Count == 0) return;
                    var partPath = Path.Combine(workDir, $"part-{parts.Count:D4}.pdf");
                    var failed = await _engine.CreateSheetDocumentAsync(
                        chunk.Select(c => c.Spec).ToList(), partPath, ct).ConfigureAwait(false);
                    for (var j = 0; j < chunk.Count; j++)
                    {
                        if (failed.TryGetValue(j, out var reason))
                        {
                            Serilog.Log.Warning("Лист {Sheet} раскладки сохраняется картинкой: {Reason}",
                                chunk[j].Sheet + 1, reason);
                            continue;
                        }
                        placedFrom[chunk[j].Sheet] = (parts.Count, j);
                        done++;
                    }
                    parts.Add(partPath);
                    chunk = new List<(int, SheetSpec)>();
                    progress?.Report((done, total));
                }

                for (var i = 0; i < total; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (renderer.DescribeSheetForFile(plan.Sheets[i]) is not { } spec)
                        continue;
                    chunk.Add((i, spec));
                    if (chunk.Count >= VectorBatchSheets)
                        await FlushVectorsAsync().ConfigureAwait(false);
                }
                await FlushVectorsAsync().ConfigureAwait(false);
            }
            var vectorSheets = done;

            // 2. Остальные листы — растром, пачками по объёму.
            var batch = new List<ImagePageSpec>();
            var batchSheets = new List<int>();
            long batchBytes = 0;

            async Task FlushAsync()
            {
                if (batch.Count == 0) return;
                var partPath = Path.Combine(workDir, $"part-{parts.Count:D4}.pdf");
                await _engine.CreateImageDocumentAsync(batch, partPath, ct).ConfigureAwait(false);
                for (var j = 0; j < batchSheets.Count; j++)
                    placedFrom[batchSheets[j]] = (parts.Count, j);
                parts.Add(partPath);
                // Новый список, а не Clear: ссылки на растры должны уйти сразу.
                batch = new List<ImagePageSpec>();
                batchSheets = new List<int>();
                batchBytes = 0;
            }

            for (var i = 0; i < total; i++)
            {
                if (placedFrom[i] != null)
                    continue;
                ct.ThrowIfCancellationRequested();

                var composed = SheetComposer.Compose(plan.Sheets[i], dpi);
                effectiveDpi = Math.Min(effectiveDpi, composed.Dpi);

                var image = await renderer.RenderSheetAsync(composed, ct).ConfigureAwait(false);
                batch.Add(new ImagePageSpec(
                    image.Bgra, image.PixelWidth, image.PixelHeight,
                    // Размер страницы будущего файла — физический размер листа, а не
                    // размер растра: иначе A4 при 600 dpi стал бы страницей в метры.
                    composed.Sheet.PaperSizePt.WidthPt,
                    composed.Sheet.PaperSizePt.HeightPt));
                batchSheets.Add(i);
                batchBytes += image.Bgra.LongLength;
                if (batchBytes >= _batchBudgetBytes)
                    await FlushAsync().ConfigureAwait(false);

                progress?.Report((++done, total));
            }
            await FlushAsync().ConfigureAwait(false);

            foreach (var part in parts)
                handles.Add(await _engine.OpenAsync(part, null, ct).ConfigureAwait(false));
            var composition = placedFrom
                .Select(p => new ComposedPage(handles[p!.Value.Part], p.Value.Page, 0))
                .ToList();

            // Запись через временный файл с проверкой: обрубок вместо результата
            // недопустим ровно так же, как при обычном сохранении документа.
            await SafeFileReplace.WriteAndReplaceAsync(
                targetPath,
                tempPath => _engine.ComposeAsync(composition, tempPath, ct),
                async tempPath =>
                {
                    await using var check = await _engine.OpenAsync(tempPath, null, ct).ConfigureAwait(false);
                    if (check.Info.PageCount != plan.Sheets.Count)
                        throw new PdfEngineException(
                            $"Layout file has {check.Info.PageCount} sheets instead of {plan.Sheets.Count}.");
                },
                keepBackup: false,
                ct).ConfigureAwait(false);

            return new PrintToFileResult(plan.Sheets.Count, effectiveDpi, targetPath, vectorSheets);
        }
        finally
        {
            foreach (var handle in handles)
                await handle.DisposeAsync().ConfigureAwait(false);
            try
            {
                Directory.Delete(workDir, recursive: true);
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Временные части раскладки не удалились: {Dir}", workDir);
            }
        }
    }
}
