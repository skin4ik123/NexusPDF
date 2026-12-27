using NexusPdf.Application;
using NexusPdf.Domain;
using NexusPdf.Ocr;

namespace NexusPdf.PdfEngineTests;

public sealed class PerformancePathTests : IAsyncLifetime
{
    private readonly IPdfRenderEngine _engine = TestEngine.Create();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        Directory.Delete(_dir, true);
    }

    private Task<OpenedDocument> OpenAsync(IEnumerable<PdfFixture.PageSpec> specs, InitialPageRequest? request = null)
    {
        var path = Path.Combine(_dir, "fixture.pdf");
        File.WriteAllBytes(path, PdfFixture.Build(specs.ToArray()));
        return OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None, request);
    }

    private sealed class Recognizer : ITextRecognizer
    {
        public string Id => "test";
        public string DisplayName => "Test";
        public bool IsAvailable => true;
        public string? UnavailableReason => null;
        public bool ReturnsWholeLines => false;
        public Task<OcrPageResult> RecognizeAsync(RenderedPageImage image, int renderDpi, CancellationToken ct) =>
            Task.FromResult(new OcrPageResult([new OcrWord("Mark", 10, 10, 60, 15, 95)], 95));
        public void Dispose() { }
    }

    private sealed class CancelAfter(CancellationTokenSource cts, int count) : IProgress<OcrProgress>
    {
        public void Report(OcrProgress value) { if (value.PagesDone == count) cts.Cancel(); }
    }

    [Theory]
    [InlineData(201)]
    [InlineData(205)]
    public async Task Ocr_over_history_capacity_retains_previous_edit_and_undoes_as_one_action(int completed)
    {
        await using var document = await OpenAsync(Enumerable.Repeat(new PdfFixture.PageSpec(32, 48, Text: ""), 205));
        var session = document.Session;
        session.Apply(new RotatePagesOperation([0], 1));
        session.MarkSaved();
        var changes = 0;
        session.Changed += (_, _) => changes++;
        using var cts = new CancellationTokenSource();
        using var recognizer = new Recognizer();
        var result = await new OcrService(recognizer).RecognizeAsync(document, null,
            new CancelAfter(cts, completed == 205 ? -1 : completed), cts.Token);
        Assert.Null(result.Error);
        Assert.Equal(completed < 205, result.Cancelled);
        Assert.Equal(completed, result.PagesRecognized);
        Assert.Equal(1, changes);
        Assert.Equal(completed, session.Model.Pages.Count(p => p.OverlayList.Count > 0));
        session.Undo();
        Assert.False(session.IsDirty);
        Assert.Equal(1, session.Model.Pages[0].RotationOffset);
        Assert.All(session.Model.Pages, p => Assert.Empty(p.OverlayList));
        session.Undo();
        Assert.Equal(0, session.Model.Pages[0].RotationOffset);
        session.Redo();
        session.Redo();
        Assert.Equal(completed, session.Model.Pages.Count(p => p.OverlayList.Count > 0));
        Assert.Equal(1, session.Model.Pages[0].RotationOffset);
    }

    [Fact]
    public async Task Single_page_editable_ocr_replaces_only_a_draft_search_layer()
    {
        await using var document = await OpenAsync([new PdfFixture.PageSpec(80, 100, Text: "")]);
        using var recognizer = new Recognizer();
        var service = new OcrService(recognizer);
        var first = await service.RecognizeAsync(document, null, null, CancellationToken.None);
        Assert.Equal(1, first.PagesRecognized);
        var original = document.Session.Model.Pages[0];
        var automatic = await service.RecognizeAsync(document, null, null, CancellationToken.None, true);
        Assert.Equal(1, automatic.PagesSkippedWithText);
        var explicitRun = await service.RecognizeAsync(document, [0], null, CancellationToken.None, true);
        Assert.Null(explicitRun.Error);
        Assert.Equal(1, explicitRun.PagesRecognized);
        Assert.IsType<OcrEditableTextOverlay>(Assert.Single(document.Session.Model.Pages[0].OverlayList));
        document.Session.Undo();
        Assert.Same(original, document.Session.Model.Pages[0]);
        Assert.IsType<OcrTextLayerOverlay>(Assert.Single(original.OverlayList));
        document.Session.Redo();
        Assert.IsType<OcrEditableTextOverlay>(Assert.Single(document.Session.Model.Pages[0].OverlayList));
    }

    [Fact]
    public async Task Early_thumbnail_keeps_exact_geometry_for_all_rotations()
    {
        var specs = Enumerable.Range(0, 160).Select(i =>
            new PdfFixture.PageSpec(200 + i, 300 + i, Rotate: (i + 1) % 4 * 90)).ToArray();
        RenderedPageImage? frame = null;
        await using var document = await OpenAsync(specs, new InitialPageRequest(150, image => frame = image));
        Assert.NotNull(frame);
        Assert.Equal((150, 100), (frame.PixelWidth, frame.PixelHeight));
        var full = await document.RenderLogicalPageAsync(0, 150, 100, CancellationToken.None);
        Assert.Equal(full.Bgra, frame.Bgra);
        for (var i = 0; i < specs.Length; i++)
        {
            var spec = specs[i];
            var rotated = spec.Rotate % 180 != 0;
            Assert.Equal(new PdfPageDescriptor(rotated ? spec.Height : spec.Width, rotated ? spec.Width : spec.Height),
                document.GetLogicalPageSize(i));
        }
    }

    [Fact]
    public async Task Search_yields_current_page_before_scan_and_cancels_warm_cache()
    {
        await using var document = await OpenAsync(Enumerable.Repeat(new PdfFixture.PageSpec(400, 600, Text: "Target"), 30));
        var search = new SearchService();
        Assert.Equal(30, (await search.SearchAsync(document, "target", false, CancellationToken.None)).Count);
        using var cts = new CancellationTokenSource();
        await using var reader = search.SearchBatchesAsync(document, "Target", true, 19, cts.Token).GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(19, Assert.Single(reader.Current.Matches).LogicalPageIndex);
        Assert.Equal(1, reader.Current.CheckedPages);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await reader.MoveNextAsync(); });
    }

    [Fact]
    public async Task Baked_page_eviction_does_not_close_a_live_reader()
    {
        await using var document = await OpenAsync(Enumerable.Repeat(new PdfFixture.PageSpec(400, 600, Text: ""), 10));
        for (var i = 0; i < 10; i++)
            document.Session.Apply(new AddOverlayOperation(i, new TextOverlay("Stamped", 40, 40, 16, 0xff000000, 0)));
        await using var first = await document.AcquireTextPageAsync(0, CancellationToken.None);
        for (var i = 1; i < 10; i++)
        {
            await using var next = await document.AcquireTextPageAsync(i, CancellationToken.None);
            Assert.NotSame(first.Handle, next.Handle);
        }
        await using var copy = await document.AcquireTextPageAsync(0, CancellationToken.None);
        Assert.NotSame(first.Handle, copy.Handle);
        await document.DropBakedPagesAsync();
        Assert.Contains("Stamped", await first.Handle.GetPageTextAsync(0, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Hidden_content_never_returns_from_warm_search_or_copy_but_other_pages_stay_searchable(bool erase)
    {
        await using var document = await OpenAsync([new PdfFixture.PageSpec(400, 600, Text: "Protected"),
            new PdfFixture.PageSpec(400, 600, Text: "Public")]);
        var search = new SearchService();
        var ct = CancellationToken.None;
        Assert.Single(await search.SearchAsync(document, "Protected", false, ct));
        PageOverlay mask = erase
            ? new RegionEraseDraft(0, 0, 400, 600, 0xffffffff)
            : new RedactionDraft(0, 0, 400, 600);
        document.Session.Apply(new AddOverlayOperation(0, mask));
        Assert.Empty(await search.SearchAsync(document, "Protected", false, ct));
        Assert.Equal(1, Assert.Single(await search.SearchAsync(document, "Public", false, ct)).LogicalPageIndex);
        await using (var page = await document.AcquireTextPageAsync(0, ct))
        {
            Assert.DoesNotContain("Protected", await page.Handle.GetPageTextAsync(page.PageIndex, ct));
            Assert.Equal(400, page.Handle.Info.Pages[page.PageIndex].WidthPoints);
        }
        document.Session.Apply(new AddOverlayOperation(0, new TextOverlay("After", 40, 40, 16, 0xff000000, 0)));
        Assert.Single(await search.SearchAsync(document, "After", false, ct));
        Assert.Empty(await search.SearchAsync(document, "Protected", false, ct));
        document.Session.Undo();
        document.Session.Undo();
        Assert.Single(await search.SearchAsync(document, "Protected", false, ct));
    }

    [Fact]
    public async Task Edited_tile_covers_redacted_region_and_undo_restores_source()
    {
        await using var document = await OpenAsync([new PdfFixture.PageSpec(400, 600, Text: "")]);
        document.Session.Apply(new AddOverlayOperation(0, new RedactionDraft(10, 10, 70, 70)));
        var pixels = new RenderedPageImage(32, 32, 128, new byte[4096]);
        var region = new PrintRasterRegion(200, 200, 32, 32, pixels, 0, 0);
        async Task DrawAsync()
        {
            await using var lease = await document.AcquireDisplayPageAsync(0, 0, CancellationToken.None);
            var renderer = Assert.IsAssignableFrom<IScreenRegionRenderer>(lease.Handle);
            await renderer.RenderScreenRegionAsync(lease.PageIndex, 4000, 6000, lease.ExtraRotation, region, CancellationToken.None);
        }
        await DrawAsync();
        Assert.Equal((byte)0, pixels.Bgra[0]);
        Assert.Equal((byte)255, pixels.Bgra[3]);
        document.Session.Undo();
        await DrawAsync();
        Assert.Equal((byte)255, pixels.Bgra[0]);
    }
}
