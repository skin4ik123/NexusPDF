using NexusPdf.Application;
using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Signing;

namespace NexusPdf.PdfEngineTests;

public sealed class ReadingAndMarkTests : IAsyncLifetime
{
    private readonly IPdfRenderEngine _engine = TestEngine.Create();
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _engine.DisposeAsync();

    [Theory]
    [InlineData(ImageLayer.BehindPage, false)]
    [InlineData(ImageLayer.BehindPage, true)]
    [InlineData(ImageLayer.Multiply, true)]
    [InlineData(ImageLayer.Foreground, true)]
    public async Task Layer_survives_preview_and_export(ImageLayer layer, bool opaque)
    {
        var source = PdfFixture.WriteToTemp("ink-test.pdf", new PdfFixture.PageSpec(100, 100,
            RawContent: (opaque ? "1 g 0 0 100 100 re f " : "") + "0 g 45 0 10 100 re f"));
        var bgra = new byte[] { 238, 21, 6, 255 };
        var mark = new ImageOverlay(bgra, 1, 1, 10, 10, 80, 80) { Layer = layer, Opacity = 180 };
        await using var doc = await OpenedDocument.OpenAsync(_engine, source, null, default);
        doc.Session.Apply(new AddOverlayOperation(0, mark));
        void Check(RenderedPageImage image)
        {
            var strip = image.Bgra[50*image.Stride + 50*4];
            var side = 50*image.Stride + 30*4;
            if (layer == ImageLayer.Foreground) Assert.True(strip > 130);
            else Assert.True(strip < 16, $"Text lost at {strip}");
            if (layer == ImageLayer.BehindPage && opaque) Assert.True(image.Bgra[side+2] > 245);
            else
            {
                Assert.True(image.Bgra[side] > 190);
                Assert.InRange((int)image.Bgra[side+2], 45, 110);
            }
        }
        Check(await doc.RenderLogicalPageAsync(0, 100, 100, default));
        var target = Path.Combine(Path.GetDirectoryName(source)!, "marked.pdf");
        await _engine.ComposeAsync(new[] { new ComposedPage(doc.PrimaryHandle, 0, 0, new[] { mark }) }, target, default);
        await using var saved = await _engine.OpenAsync(target, null, default);
        Check(await saved.RenderPageAsync(0, 100, 100, 0, default));
    }

    [Fact]
    public async Task Region_uses_the_visible_page_after_rotation_and_an_edit()
    {
        var source = PdfFixture.WriteToTemp("capture.pdf", new PdfFixture.PageSpec(144, 216,
            RawContent: "0 0 1 rg 0 144 72 72 re f"));
        await using var doc = await OpenedDocument.OpenAsync(_engine, source, null, default);
        static byte[] Sample(RegionCapture r) => r.Image.Bgra[(r.Image.Stride * 5 + 20)..(r.Image.Stride * 5 + 23)];
        var first = await RegionCapture.ReadAsync(doc, 0, 9, 9, 36, 36, default);
        Assert.Equal(300, first.Dpi);
        Assert.Equal((150, 150), (first.Image.PixelWidth, first.Image.PixelHeight));
        Assert.True(Sample(first)[0] > 180 && Sample(first)[2] < 40);
        doc.Session.Apply(new RotatePagesOperation(new[] { 0 }, 1));
        var next = await RegionCapture.ReadAsync(doc, 0, 153, 9, 36, 36, default);
        Assert.Equal(Sample(first), Sample(next));
        var mark = new ImageOverlay(new byte[] { 0, 0, 255, 255 }, 1, 1, 144, 0, 72, 72);
        doc.Session.Apply(new AddOverlayOperation(0, mark));
        var updated = await RegionCapture.ReadAsync(doc, 0, 153, 9, 36, 36, default);
        Assert.True(Sample(updated)[2] > 180 && Sample(updated)[0] < 40);
    }

    [Fact]
    public async Task Print_region_clips_the_edges_and_reopens_at_the_rotated_physical_size()
    {
        var source = PdfFixture.WriteToTemp("area-print.pdf", new PdfFixture.PageSpec(144, 216,
            RawContent: "0 1 0 rg 0 0 144 216 re f 1 0 0 rg 0 176 36 40 re f 0 0 1 rg 36 176 38 40 re f"));
        await using var doc = await OpenedDocument.OpenAsync(_engine, source, null, default);
        var capture = await RegionCapture.ReadAsync(doc, 0, -3, -2, 75.25, 38.75, default, viewQuarterTurns: 1);
        var page = capture.CreatePrintPage(default);
        Assert.Equal(36.75, page.WidthPoints);
        Assert.Equal(72.25, page.HeightPoints);
        Assert.Equal((153, 301), (page.PixelWidth, page.PixelHeight));
        var output = Path.ChangeExtension(source, ".area.pdf");
        await _engine.CreateImageDocumentAsync([page], output, default);
        await using var pdf = await _engine.OpenAsync(output, null, default);
        var size = Assert.Single(pdf.Info.Pages);
        Assert.Equal(36.75, size.WidthPoints, 2);
        Assert.Equal(72.25, size.HeightPoints, 2);
        var raster = await pdf.RenderPageAsync(0, 100, 200, 0, default);
        var top = raster.Stride * 25 + 50 * 4;
        var bottom = raster.Stride * 175 + 50 * 4;
        Assert.True(raster.Bgra[top + 2] > 180 && raster.Bgra[top + 1] < 50);
        Assert.True(raster.Bgra[bottom] > 180 && raster.Bgra[bottom + 1] < 50);
        Assert.True(string.IsNullOrWhiteSpace(await pdf.GetPageTextAsync(0, default)));
        Assert.Throws<OperationCanceledException>(() => capture.CreatePrintPage(new CancellationToken(true)));
        Assert.False(doc.Session.IsDirty);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("low")]
    public async Task Print_area_cannot_lift_original_print_permissions(string allowed)
    {
        await using var doc = await OpenRestrictedAreaAsync("--print=" + allowed);
        if (doc == null) return;
        var capture = await RegionCapture.ReadAsync(doc, 0, 4, 4, 72, 36, default);
        Assert.Equal(300, capture.Image.PixelWidth);
        if (allowed == "none")
            Assert.Throws<UnauthorizedAccessException>(() => capture.CreatePrintPage(default));
        else
        {
            var page = capture.CreatePrintPage(default);
            Assert.Equal((150, 75), (page.PixelWidth, page.PixelHeight));
            Assert.Equal((72d, 36d), (page.WidthPoints, page.HeightPoints));
        }
    }

    [Fact]
    public async Task Region_obeys_copy_restrictions()
    {
        await using var doc = await OpenRestrictedAreaAsync("--extract=n");
        if (doc == null) return;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            RegionCapture.ReadAsync(doc, 0, 4, 4, 40, 40, default));
    }

    private async Task<OpenedDocument?> OpenRestrictedAreaAsync(string restriction)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? tool = null;
        for (var i = 0; dir != null && i <= 6; ++i, dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "tools", "qpdf", "qpdf.exe");
            if (File.Exists(file)) { tool = file; break; }
        }
        if (tool == null) return null;
        var source = PdfFixture.WriteToTemp("area-protected.pdf", new PdfFixture.PageSpec(144, 216));
        var output = Path.ChangeExtension(source, ".restricted.pdf");
        var info = new System.Diagnostics.ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "--encrypt", "reader", "owner", "256", restriction, "--", source, output })
            info.ArgumentList.Add(arg);
        using var job = System.Diagnostics.Process.Start(info)!;
        await job.WaitForExitAsync();
        Assert.Equal(0, job.ExitCode);
        return await OpenedDocument.OpenAsync(_engine, output, "reader", default);
    }

    [Fact]
    public async Task Inspection_sees_a_marker_split_across_buffers()
    {
        var file = Path.GetTempFileName();
        try
        {
            var bytes = new byte[160000];
            await File.WriteAllBytesAsync(file, bytes);
            Assert.Empty(await PdfSignatureInspector.InspectAsync(file, default));
            "/ByteRange [ 0 900000 0 1 ]"u8.CopyTo(bytes.AsSpan(65531));
            await File.WriteAllBytesAsync(file, bytes);
            var expected = PdfSignatureInspector.Inspect(bytes);
            Assert.Single(expected);
            Assert.Equal(expected, await PdfSignatureInspector.InspectAsync(file, default));
        }
        finally { File.Delete(file); }
    }
}
