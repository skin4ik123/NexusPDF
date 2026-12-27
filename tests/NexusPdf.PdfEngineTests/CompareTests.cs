using NexusPdf.Application;

namespace NexusPdf.PdfEngineTests;

/// <summary>Визуальное сравнение документов, метаданные и детект заявленного PDF/A.</summary>
public sealed class CompareTests : IAsyncLifetime
{
    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.Create();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Identical_Files_Compare_Equal()
    {
        var dir = TempDir();
        var bytes = PdfFixture.Build(
            new PdfFixture.PageSpec(612, 792, Text: "Same content"),
            new PdfFixture.PageSpec(612, 792, Text: "Second page"));
        var a = Path.Combine(dir, "a.pdf");
        var b = Path.Combine(dir, "b.pdf");
        File.WriteAllBytes(a, bytes);
        File.WriteAllBytes(b, bytes);

        await using var session = await CompareSession.OpenAsync(_engine, a, null, b, null, CancellationToken.None);
        var summary = await session.AnalyzeAsync(null, CancellationToken.None);
        Assert.Equal(0, summary.DifferentPages);
        Assert.All(summary.Pages, p => Assert.False(p.IsDifferent));
    }

    [Fact]
    public async Task Changed_Text_Extra_Page_And_Size_Are_Reported()
    {
        var dir = TempDir();
        var a = Path.Combine(dir, "a.pdf");
        var b = Path.Combine(dir, "b.pdf");
        File.WriteAllBytes(a, PdfFixture.Build(
            new PdfFixture.PageSpec(612, 792, Text: "Original text"),
            new PdfFixture.PageSpec(612, 792, Text: "Same page")));
        File.WriteAllBytes(b, PdfFixture.Build(
            new PdfFixture.PageSpec(612, 792, Text: "CHANGED text!!"),
            new PdfFixture.PageSpec(612, 792, Text: "Same page"),
            new PdfFixture.PageSpec(500, 500, Text: "Extra page")));

        await using var session = await CompareSession.OpenAsync(_engine, a, null, b, null, CancellationToken.None);
        var summary = await session.AnalyzeAsync(null, CancellationToken.None);

        Assert.Equal(3, summary.Pages.Count);
        Assert.True(summary.Pages[0].IsDifferent, "Изменённый текст должен дать отличие");
        Assert.True(summary.Pages[0].DiffPercent > 0.01);
        Assert.False(summary.Pages[1].IsDifferent, "Одинаковые страницы не должны отличаться");
        Assert.True(summary.Pages[2].OnlyInSecond);
        Assert.Equal(2, summary.DifferentPages);

        // Растры пары и маска отличий по требованию.
        var images = await session.GetPageImagesAsync(0, CancellationToken.None);
        Assert.NotNull(images.First);
        Assert.NotNull(images.Second);
        Assert.NotNull(images.DiffMask);
        Assert.Contains(images.DiffMask!, b1 => b1 == 1);
    }

    [Fact]
    public async Task Text_Diff_Reports_Changed_Words()
    {
        var dir = TempDir();
        var a = Path.Combine(dir, "a.pdf");
        var b = Path.Combine(dir, "b.pdf");
        File.WriteAllBytes(a, PdfFixture.Build(
            new PdfFixture.PageSpec(612, 792, Text: "Total amount is 1000 dollars")));
        File.WriteAllBytes(b, PdfFixture.Build(
            new PdfFixture.PageSpec(612, 792, Text: "Total amount is 9999 dollars")));

        await using var session = await CompareSession.OpenAsync(_engine, a, null, b, null, CancellationToken.None);
        var fragments = await session.GetPageTextDiffAsync(0, CancellationToken.None);

        Assert.Contains(fragments, f => f.Kind == TextDiffKind.Removed && f.Text == "1000");
        Assert.Contains(fragments, f => f.Kind == TextDiffKind.Added && f.Text == "9999");
        // Неизменившиеся слова не попадают в изменённые фразы.
        Assert.DoesNotContain(fragments, f => f.Kind != TextDiffKind.Same && f.Text.Contains("dollars"));

        // Идентичные тексты — пустой diff.
        await using var same = await CompareSession.OpenAsync(_engine, a, null, a, null, CancellationToken.None);
        Assert.Empty(await same.GetPageTextDiffAsync(0, CancellationToken.None));
    }

    [Fact]
    public async Task Metadata_Is_Read_From_Document()
    {
        var path = PdfFixture.WriteToTemp("meta.pdf", new PdfFixture.PageSpec(612, 792));
        await using var handle = await _engine.OpenAsync(path, null, CancellationToken.None);
        var meta = await handle.GetMetadataAsync(CancellationToken.None);
        Assert.Equal("1.4", meta.PdfVersion); // фикстура пишет %PDF-1.4
    }

    [Fact]
    public void PdfA_Claim_Is_Detected_And_Absent_Honestly()
    {
        var dir = TempDir();
        var plain = Path.Combine(dir, "plain.pdf");
        File.WriteAllBytes(plain, PdfFixture.Build(new PdfFixture.PageSpec(612, 792)));
        Assert.Null(PdfAClaimDetector.DetectClaim(plain));

        // Файл с XMP-заявлением PDF/A-2B (обе формы записи).
        var claimed = Path.Combine(dir, "claimed.pdf");
        var bytes = PdfFixture.Build(new PdfFixture.PageSpec(612, 792))
            .Concat(System.Text.Encoding.ASCII.GetBytes(
                "\n%<x:xmpmeta><rdf:Description pdfaid:part=\"2\" pdfaid:conformance=\"b\"/></x:xmpmeta>\n"))
            .ToArray();
        File.WriteAllBytes(claimed, bytes);
        Assert.Equal("PDF/A-2B", PdfAClaimDetector.DetectClaim(claimed));

        var elementForm = Path.Combine(dir, "element.pdf");
        var bytes2 = PdfFixture.Build(new PdfFixture.PageSpec(612, 792))
            .Concat(System.Text.Encoding.ASCII.GetBytes(
                "\n%<pdfaid:part>3</pdfaid:part><pdfaid:conformance>A</pdfaid:conformance>\n"))
            .ToArray();
        File.WriteAllBytes(elementForm, bytes2);
        Assert.Equal("PDF/A-3A", PdfAClaimDetector.DetectClaim(elementForm));
    }
    [Fact]
    public async Task AlignedInsertAndMoveUseOriginalIndicesForTextAndPixels()
    {
        var dir = TempDir();
        var a = Path.Combine(dir, "old.pdf");
        var b = Path.Combine(dir, "new.pdf");
        var scan = new PdfFixture.PageSpec(300,400, RawContent: "0 0 1 rg 10 21 256 302 re f");
        var first = new PdfFixture.PageSpec(300,400, Text:"First page");
        var second = new PdfFixture.PageSpec(300,400, Text:"Second page");
        var extra = new PdfFixture.PageSpec(300,400, Text:"Inserted page 123");
        File.WriteAllBytes(a, PdfFixture.Build(first, second, scan));
        File.WriteAllBytes(b, PdfFixture.Build(extra, scan, first, second));
        await using var session = await CompareSession.OpenAsync(_engine,a,null,b,null,default);
        var summary = await session.AnalyzeAsync(null,default,align:true,compareValues:true);
        Assert.Equal(2, summary.DifferentPages);
        var added = Assert.Single(summary.Pages, p => p.OnlyInSecond);
        var moved = Assert.Single(summary.Pages, p => p.Moved);
        Assert.Equal((2,1), (moved.FirstIndex,moved.SecondIndex));
        Assert.Equal(0, moved.DiffPixels);
        Assert.Equal(0, added.SecondIndex);
        Assert.Equal("123", Assert.Single(added.Values!.Changes).After);
        Assert.Equal(ValueScanStatus.MissingText, moved.Values!.Status);
        var images = await session.GetPageImagesAsync(added.PageIndex, default);
        Assert.Null(images.First);
        Assert.NotNull(images.Second);
        Assert.Contains(await session.GetPageTextDiffAsync(added.PageIndex, default),
            f => f.Kind == TextDiffKind.Added && f.Text.Contains("Inserted"));
        Assert.All(summary.Pages.Where(p => !p.OnlyInSecond), p => Assert.Equal(0, p.DiffPixels));
    }
}
