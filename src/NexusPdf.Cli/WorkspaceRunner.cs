using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPdf.Application;
using NexusPdf.Infrastructure;
using NexusPdf.Ocr;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.MuPdf;
using NexusPdf.Pdf.Qpdf;
using NexusPdf.Signing;
using NexusPdf.Ux;

namespace NexusPdf.Cli;

internal sealed class WorkspaceRunner(IPdfRenderEngine engine, WorkspaceJob job, CancellationToken ct)
{
    private readonly MuPdfCompressionEngine _compressor = new();
    private readonly Dictionary<string, (string File, int Page)> _seen = new();
    private ITextRecognizer? _recognizer;
    private OcrService Ocr()
    {
        _recognizer ??= Program.CreateRecognizer(job.Engine, job.Language);
        if (!_recognizer.IsAvailable) throw new InvalidOperationException(_recognizer.UnavailableReason);
        return new OcrService(_recognizer);
    }

    private static void Send(WorkspaceEvent entry) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(entry));

    public static async Task<int> StartAsync(IPdfRenderEngine engine)
    {
        if (!Console.IsInputRedirected) return 1;
        Console.InputEncoding = new UTF8Encoding(false);
        var job = JsonSerializer.Deserialize<WorkspaceJob>(await Console.In.ReadLineAsync() ?? "") ??
            throw new InvalidDataException();
        using var stop = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            // Cancel on request or EOF when the parent disappears.
            try { await Console.In.ReadLineAsync(); stop.Cancel(); }
            catch (ObjectDisposedException) { }
        });
        var worker = new WorkspaceRunner(engine, job, stop.Token);
        try
        {
            if (job.Action is "index" or "search" or "forget")
                await ArchiveIndex.RunAsync(engine, job, worker.Ocr, Send, stop.Token);
            else if (job.Action == "process") await worker.ProcessAsync();
            else throw new ArgumentException(job.Action);
            return 0;
        }
        catch (OperationCanceledException) { return 4; }
        finally { worker._recognizer?.Dispose(); }
    }

    private string Temp() => Path.Combine(job.TaskFolder, Guid.NewGuid().ToString("N") + ".pdf");

    private async Task ProcessAsync()
    {
        if (job.TargetBytes < 0 || job.Files.Length == 0) throw new ArgumentException(nameof(job));
        Directory.CreateDirectory(job.TaskFolder);
        using var history = job.ResumeId.Length > 0 && !job.Merge
            ? WorkspaceRecovery.Open(Path.Combine(AppPaths.Root, "Unfinished"), job) : null;
        var staged = new List<string>();
        int totalPages = 0, failures = 0, index = 0;
        foreach (var file in job.Files)
        {
            ct.ThrowIfCancellationRequested();
            Send(new("Progress", file, ++index));
            try
            {
                // On Windows, hold a read-only share until publication so that
                // the checkpoint identifies the revision used by the PDF engine.
                await using var locked = history == null ? null : new FileStream(file, FileMode.Open,
                    FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                string hash = locked == null ? "" : await WorkspaceRecovery.FingerprintAsync(locked, ct);
                if (history != null && await history.MatchAsync(file, hash, ct) is { } done)
                {
                    // Rebuild any cross-file inspection state without recompressing the copy.
                    if (job.Inspect)
                    {
                        await using var original = await OpenedDocument.OpenAsync(engine, file, null, ct);
                        await InspectAsync(file, original.PrimaryHandle);
                    }
                    Send(new("Reused", done.Output));
                    continue;
                }
                var (ready, pages) = await PrepareAsync(file);
                if (job.Merge)
                {
                    staged.Add(ready);
                    totalPages = checked(totalPages + pages);
                }
                else if (job.Enhance || job.Ocr || job.Compress || job.TargetBytes > 0)
                {
                    var output = await FinishAsync(ready, file, pages);
                    if (history != null) await history.CommitAsync(file, hash, output);
                    if (ready != file) File.Delete(ready);
                }
                else Send(new("Checked", file, pages));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures++;
                Send(ex is PdfPasswordRequiredException ? new("Protected", file) : new("Error", file, Detail: ex.Message));
            }
        }
        if (!job.Merge)
        {
            if (failures == 0) history?.Complete();
            return;
        }
        if (failures != 0) { Send(new("Incomplete")); return; }
        var combined = staged[0];
        if (staged.Count > 1)
        {
            combined = Temp();
            Send(new("Joining"));
            await new ConvertService(engine).MergeAsync(staged, combined, ct);
        }
        await FinishAsync(combined, "NexusPDF.pdf", totalPages);
    }

    private async Task<(string Path, int Pages)> PrepareAsync(string file)
    {
        string input = file;
        int count;
        await using (var original = await OpenedDocument.OpenAsync(engine, file, null, ct))
        {
            var handle = original.PrimaryHandle;
            count = handle.Info.PageCount;
            if ((await handle.GetMetadataAsync(ct)).IsEncrypted) throw new InvalidOperationException("Encrypted PDF");
            if (job.Inspect) await InspectAsync(file, handle);
            if ((job.Merge || job.Compress || job.Enhance || job.Ocr || job.TargetBytes > 0)
                && (await PdfSignatureInspector.InspectAsync(file, ct)).Count > 0)
                throw new InvalidOperationException("Digitally signed PDF");
            if (job.Enhance)
            {
                Send(new("Cleaning", file));
                var qpdf = new QpdfEngine();
                var tools = new DocumentToolsService(engine, qpdf, qpdf, _compressor);
                input = Temp();
                await tools.EnhanceScansCopyAsync(original, input, new ScanEnhanceOptions(), null, ct);
            }
        }
        if (job.Ocr)
        {
            Send(new("Reading", file));
            await using var document = await OpenedDocument.OpenAsync(engine, input, null, ct);
            var result = await Ocr().RecognizeAsync(document, null, null, ct);
            if (result.Cancelled) throw new OperationCanceledException(ct);
            if (result.Error != null) throw new InvalidOperationException(result.Error);
            if (result.PagesRecognized > 0)
            {
                input = Temp();
                await new SaveService(engine).SaveCopyAsync(document, input, ct);
            }
            Send(new("Recognized", file, result.PagesRecognized));
        }
        return (input, count);
    }

    private static Task<RenderedPageImage> SampleAsync(IPdfDocumentHandle handle, int index, int maxSide, CancellationToken ct)
    {
        var size = handle.Info.Pages[index];
        double scale = maxSide / Math.Max(1d, Math.Max(size.WidthPoints, size.HeightPoints));
        return handle.RenderPageAsync(index, Math.Max(1, (int)Math.Round(size.WidthPoints * scale)),
            Math.Max(1, (int)Math.Round(size.HeightPoints * scale)), 0, ct);
    }

    private async Task InspectAsync(string file, IPdfDocumentHandle handle)
    {
        for (int i = 0; i < handle.Info.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var preview = await SampleAsync(handle, i, 480, ct);
            var ink = InkSample.Measure(preview);
            string text = (await handle.GetPageTextAsync(i, ct)).Trim();
            if (ink.Dark < 8 && ink.Colour < 8 && text.Length == 0)
            {
                Send(new("Blank", file, i + 1));
                continue;
            }
            var key = Convert.ToHexString(SHA256.HashData(preview.Bgra)) + ":" + handle.Info.Pages[i].WidthPoints +
                ":" + handle.Info.Pages[i].HeightPoints + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            if (_seen.TryGetValue(key, out var first))
                Send(new("Duplicate", file, i + 1, Path.GetFileName(first.File) + " · " + first.Page));
            else _seen.Add(key, (file, i + 1));
        }
    }

    public static async Task<SizeFitResult> FitAsync(IPdfRenderEngine engine, string source, string output,
        long limit, Action<int>? progress, CancellationToken ct)
    {
        var samples = new Dictionary<int, InkSample>();
        int count;
        await using (var original = await engine.OpenAsync(source, null, ct))
        {
            if ((await original.GetMetadataAsync(ct)).IsEncrypted) throw new InvalidOperationException("Encrypted PDF");
            count = original.Info.PageCount;
            if (count < 1) throw new InvalidDataException();
            foreach (var i in new[] { 0, count / 2, count - 1 }.Distinct())
                samples[i] = InkSample.Measure(await SampleAsync(original, i, 640, ct));
        }
        async Task<bool> Check(string file, CancellationToken token)
        {
            await using var doc = await engine.OpenAsync(file, null, token);
            if (doc.Info.PageCount != count) return false;
            foreach (var (i, ink) in samples)
                if (!ink.RetainedBy(InkSample.Measure(await SampleAsync(doc, i, 640, token)))) return false;
            return true;
        }
        return await SizeFit.WriteAsync(new MuPdfCompressionEngine(), source, output, limit, Check, progress, ct);
    }

    private async Task<string> FinishAsync(string input, string original, int pages)
    {
        string chosen = input;
        bool reached = true;
        if (job.TargetBytes > 0)
        {
            chosen = Temp();
            var fit = await FitAsync(engine, input, chosen, job.TargetBytes, n => Send(new("Trial", original, n)), ct);
            reached = fit.Reached;
        }
        else if (job.Compress)
        {
            Send(new("Compressing", original));
            CompressionSettings preset;
            await using (var doc = await engine.OpenAsync(input, null, ct))
            {
                var summary = await doc.GetImageSummaryAsync(DocumentImageProfile.SampleLimit, ct);
                preset = CompressionPresets.Resolve(CompressionPresetKind.Smart, new DocumentImageProfile(
                    doc.Info.PageCount, summary.Images, summary.TextLength, summary.SampledPages,
                    summary.AverageImageDpi, summary.ScanPages));
            }
            chosen = Temp();
            await _compressor.CompressAsync(input, chosen, new PdfCompressionRequest(preset.Dpi,
                preset.Quality, preset.StructureOnly, false, preset.ScanText), ct);
        }
        await using (var check = await engine.OpenAsync(chosen, null, ct))
            if (check.Info.PageCount != pages || pages == 0) throw new InvalidDataException("Page count");
        Directory.CreateDirectory(job.Output);
        string stem = Path.GetFileNameWithoutExtension(original);
        string stage = Path.Combine(job.Output, ".nexus-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool ownsStage = false;
        // Report the exact temporary name only after our exclusive CreateNew succeeds.
        try
        {
            await using (var src = File.OpenRead(chosen))
            await using (var dst = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                ownsStage = true;
                Send(new("Staging", stage));
                await src.CopyToAsync(dst, ct);
                dst.Flush(true);
            }
            for (int i = 1; ; i++)
            {
                ct.ThrowIfCancellationRequested();
                string target = Path.Combine(job.Output, stem + (i == 1 ? "" : $" ({i})") + ".pdf");
                try { File.Move(stage, target); }
                catch (IOException) when (File.Exists(target)) { continue; }
                ownsStage = false;
                Send(new(reached ? "Created" : "Oversize", target, pages, Size: new FileInfo(target).Length));
                return target;
            }
        }
        finally
        {
            if (ownsStage) File.Delete(stage);
            Send(new("Unstaged"));
            if (chosen != input) File.Delete(chosen);
        }
    }
}
