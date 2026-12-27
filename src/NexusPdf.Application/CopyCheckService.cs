using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Signing;

namespace NexusPdf.Application;

public sealed record CopyCheckReport(long Bytes, int PageCount, PdfDocumentMetadata Metadata,
    PdfActiveContent ActiveContent, int FormType, IReadOnlyList<PdfSignatureInfo> Signatures);

/// <summary>Read the actual outgoing file, independently from the editor and its render cache.</summary>
public sealed class CopyCheckService(IPdfRenderEngine engine)
{
    public async Task<CopyCheckReport> InspectAsync(string path, string? password,
        IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var revision = FileRevision.Read(path);
        if (!revision.Exists) throw new FileNotFoundException(null, path);

        await using var pdf = await engine.OpenAsync(path, password, ct).ConfigureAwait(false);
        var info = pdf.Info;
        if (info.PageCount < 1 || info.Pages.Count != info.PageCount) throw new InvalidDataException();
        var meta = await pdf.GetMetadataAsync(ct).ConfigureAwait(false);
        var active = await pdf.GetActiveContentAsync(ct).ConfigureAwait(false);
        var form = await pdf.GetFormTypeAsync(ct).ConfigureAwait(false);
        for (int i = 0; i < info.PageCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var page = info.Pages[i];
            if (!double.IsFinite(page.WidthPoints) || !double.IsFinite(page.HeightPoints) ||
                page.WidthPoints < 1 || page.HeightPoints < 1) throw new InvalidDataException();
            // Decode every sheet, keeping at most one thumbnail live. A page tree alone
            // does not establish that content and image streams can actually render.
            var scale = 144d / Math.Max(page.WidthPoints, page.HeightPoints);
            int width = Math.Max(1, (int)Math.Round(page.WidthPoints * scale));
            int height = Math.Max(1, (int)Math.Round(page.HeightPoints * scale));
            var rendered = await pdf.RenderPageAsync(i, width, height, 0, ct).ConfigureAwait(false);
            if (rendered.PixelWidth < 1 || rendered.PixelHeight < 1 ||
                rendered.Stride < 4L * rendered.PixelWidth ||
                rendered.Bgra.LongLength < (long)rendered.Stride * rendered.PixelHeight)
                throw new InvalidDataException();
            progress?.Report((i + 1, info.PageCount));
        }
        var signatures = await PdfSignatureInspector.InspectAsync(path, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        revision.AssertUnchanged(path);
        return new(revision.Length, info.PageCount, meta, active, form, signatures);
    }
}
