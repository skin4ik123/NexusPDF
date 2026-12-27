using NexusPdf.Application;
using NexusPdf.Pdf.Abstractions;
using Xunit;

namespace NexusPdf.UnitTests;

public sealed class TargetSizeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nx-target-").FullName;
    private string Source => Path.Combine(_folder, "source.pdf");
    private string Copy => Path.Combine(_folder, "copy.pdf");
    public TargetSizeTests() => File.WriteAllBytes(Source, new byte[5000]);
    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class Fake(params int[] sizes) : IPdfCompressionEngine
    {
        public List<string> Inputs { get; } = new();
        public bool IsAvailable => true;
        public string UnavailableReason => "";
        public Task<PdfCompressionResult> CompressAsync(string source, string target, PdfCompressionRequest request, CancellationToken ct)
        {
            int size = sizes[Inputs.Count % sizes.Length];
            Inputs.Add(source);
            File.WriteAllBytes(target, new byte[size]);
            return Task.FromResult(new PdfCompressionResult(5000, size, 1, 0, false));
        }
    }

    [Fact]
    public void Ink_Matches_Scalar_Including_Odd_Width_Alpha_Padding_And_Thresholds()
    {
        var random = new Random(321);
        foreach (var width in new[] { 1, 7, 8, 13, 16, 27, 481, 640 })
        {
            int stride = width * 4 + 5, dark = 0, colour = 0;
            var data = new byte[stride * 59];
            random.NextBytes(data);
            for (int y = 0; y < 59; ++y)
            for (int x = 0; x < width; ++x)
            {
                int p = y * stride + x * 4;
                if (y == 0) { data[p] = data[p+1] = data[p+2] = (byte)(179 + x % 2); }
                if (y == 1) { data[p] = data[p+1] = 10; data[p+2] = (byte)(65 + x % 2); }
                int b = data[p], g = data[p+1], r = data[p+2];
                if (b + 2 * g + r < 720) dark++;
                if (Math.Max(b, Math.Max(r, g)) - Math.Min(b, Math.Min(r, g)) > 55) colour++;
            }
            Assert.Equal(new InkSample(dark, colour), InkSample.Measure(new(width, 59, stride, data)));
        }
    }

    [Fact]
    public async Task BudgetAttemptsStartWithSourceAndRejectDamagedCandidates()
    {
        var fake = new Fake(2300, 600, 950, 800);
        var result = await SizeFit.WriteAsync(fake, Source, Copy, 1000,
            (file, _) => Task.FromResult(new FileInfo(file).Length != 600), null, default);
        Assert.True(result.Reached);
        Assert.Equal(950, new FileInfo(Copy).Length);
        Assert.Equal(3, result.Attempts);
        Assert.All(fake.Inputs, input => Assert.Equal(Source, input));
        Assert.Equal(5000, new FileInfo(Source).Length);
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public async Task OversizeReturnsBestAndNeverOverwrites()
    {
        var fake = new Fake(2310, 2400, 3100);
        var result = await SizeFit.WriteAsync(fake, Source, Copy, 1000, (_,_)=>Task.FromResult(true), null, default);
        Assert.False(result.Reached);
        Assert.Equal(2310, result.Bytes);
        await Assert.ThrowsAsync<IOException>(()=>SizeFit.WriteAsync(fake, Source, Copy, 3000, (_,_)=>Task.FromResult(true), null, default));
        Assert.Equal(2310, new FileInfo(Copy).Length);
    }

    [Fact]
    public async Task NoWorkInsideBudgetAndCancelRemovesStagingFiles()
    {
        var fake = new Fake(4100);
        var result = await SizeFit.WriteAsync(fake, Source, Copy, 5000, (_,_)=>Task.FromResult(true), null, default);
        Assert.True(result.Reached);
        Assert.Empty(fake.Inputs);
        File.Delete(Copy);
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>SizeFit.WriteAsync(fake, Source, Copy, 1000,
            (_,_)=>{ cts.Cancel(); return Task.FromResult(true); }, null, cts.Token));
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void TargetRequiresSomeInkAndColourToSurvive()
    {
        var ink = new InkSample(1000, 300);
        Assert.False(ink.RetainedBy(new(900, 0)));
        Assert.False(ink.RetainedBy(new(0, 250)));
        Assert.True(ink.RetainedBy(new(940, 225)));
        Assert.True(new InkSample(0, 0).RetainedBy(new(0, 0)));
    }

    [Fact]
    public void ArchiveQueryIgnoresCaseAndLineBreaks()
    {
        var text = ArchiveText.Normalize("Колонка\n№\t145    /  три");
        Assert.Equal("Колонка № 145 / три", ArchiveText.Excerpt(text,"КОЛОНКА № 145"));
        Assert.Null(ArchiveText.Excerpt(text,"146"));
        Assert.Null(ArchiveText.Excerpt(text,"  "));
    }
}
