using System.Numerics;
using System.Runtime.InteropServices;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Application;

public sealed record SizeFitResult(long Bytes, bool Reached, int Attempts, PdfCompressionRequest? Chosen);

/// <summary>Opt-in budget for a new copy. Never feed a lossy candidate back into the compressor.</summary>
public static class SizeFit
{
    // Ordered by visual fidelity, not by assumed output size. Fonts, bilevel scans and
    // colour separation can make sizes non-monotonic. Keep the existing presets intact.
    private static readonly PdfCompressionRequest[] Candidates =
    [
        new(260, 92, false, false, false), new(220, 85, false, false, false),
        new(190, 82, false, false), new(150, 76, false, false),
        new(135, 68, false, false), new(120, 60, false, false),
        new(105, 52, false, false), new(96, 45, false, false)
    ];

    public static async Task<SizeFitResult> WriteAsync(IPdfCompressionEngine compressor, string source, string output,
        long limit, Func<string, CancellationToken, Task<bool>> verify, Action<int>? progress, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ct.ThrowIfCancellationRequested();
        if (File.Exists(output)) throw new IOException(Path.GetFileName(output));
        var file = new FileInfo(output);
        string best = file.FullName + "." + Guid.NewGuid().ToString("N") + ".best.pdf";
        string trial = best + ".trial.pdf";
        long bestBytes = new FileInfo(source).Length;
        PdfCompressionRequest? chosen = null;
        int attempts = 0;
        try
        {
            foreach (var candidate in Candidates)
            {
                if (bestBytes <= limit) break;
                ct.ThrowIfCancellationRequested();
                attempts++;
                progress?.Invoke(attempts);
                await compressor.CompressAsync(source, trial, candidate, ct).ConfigureAwait(false);
                var size = new FileInfo(trial).Length;
                if (size > 0 && size < bestBytes && await verify(trial, ct).ConfigureAwait(false))
                {
                    File.Move(trial, best, true);
                    bestBytes = size;
                    chosen = candidate;
                }
                else File.Delete(trial);
            }
            ct.ThrowIfCancellationRequested();
            if (chosen == null) File.Copy(source, best);
            ct.ThrowIfCancellationRequested();
            File.Move(best, output);
            return new(bestBytes, bestBytes <= limit, attempts, chosen);
        }
        finally
        {
            File.Delete(trial);
            File.Delete(best);
        }
    }
}

public readonly record struct InkSample(int Dark, int Colour)
{
    public static InkSample Measure(RenderedPageImage image)
    {
        int dark = 0, colour = 0;
        var darkCounts = Vector<uint>.Zero;
        var colourCounts = Vector<uint>.Zero;
        var mask = new Vector<uint>(255);
        for (int y = 0; y < image.PixelHeight; ++y)
        {
            var row = image.Bgra.AsSpan(checked(y * image.Stride), checked(image.PixelWidth * 4));
            int i = 0;
            if (Vector.IsHardwareAccelerated && BitConverter.IsLittleEndian)
            {
                var pixels = MemoryMarshal.Cast<byte, uint>(row);
                for (; i <= pixels.Length - Vector<uint>.Count; i += Vector<uint>.Count)
                {
                    var p = new Vector<uint>(pixels.Slice(i, Vector<uint>.Count));
                    var b = p & mask;
                    var g = (p >> 8) & mask;
                    var r = (p >> 16) & mask;
                    var delta = Vector.Max(b, Vector.Max(g, r)) - Vector.Min(b, Vector.Min(g, r));
                    // Each true lane is all ones. Subtracting it increments the count.
                    darkCounts -= Vector.LessThan(b + g + g + r, new Vector<uint>(720));
                    colourCounts -= Vector.GreaterThan(delta, new Vector<uint>(55));
                }
            }
            for (int k = i * 4; k < row.Length; k += 4)
            {
                int b = row[k], g = row[k + 1], r = row[k + 2];
                if (b + g * 2 + r < 720) dark++;
                if (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) > 55) colour++;
            }
        }
        return new(dark + (int)Vector.Sum(darkCounts), colour + (int)Vector.Sum(colourCounts));
    }

    public bool RetainedBy(InkSample candidate) =>
        (Dark < 40 || candidate.Dark >= Dark * .65) &&
        (Colour < 20 || candidate.Colour >= Colour * .55);
}
