using NexusPdf.Application;
using NexusPdf.Domain;
using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Printing;

namespace NexusPdf.PdfEngineTests;

public sealed class CopySafetyTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
    private readonly IPdfRenderEngine _engine = TestEngine.CreateFull();
    private string Source => Path.Combine(_dir, "source.pdf");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        var white = new ImagePageSpec(Enumerable.Repeat((byte)255, 4 * 32 * 32).ToArray(), 32, 32, 595, 842);
        await _engine.CreateImageDocumentAsync([white, white], Source, default);
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public async Task PrintAndSummaryRejectAliasOfTheActiveSource()
    {
        var original = await File.ReadAllBytesAsync(Source);
        await using var doc = await OpenedDocument.OpenAsync(_engine, Source, null, default);
        string alias = Path.Combine(_dir, ".", "source.pdf");
        var plan = new PrintJobPlan
        {
            JobName = "copy", PrinterName = "test", Sheets = [],
            Capabilities = new PrinterCapabilities { PrinterName = "test", PaperSizes = [] },
        };
        await Assert.ThrowsAsync<PdfEngineException>(() =>
            new PrintToFileService(_engine).SaveAsync(doc, plan, alias, 150, null, default));
        await Assert.ThrowsAsync<PdfEngineException>(() =>
            new CommentSummaryService(_engine).BuildAsync(doc, alias, new CommentSummarySettings(), "copy", default));
        Assert.Equal(original, await File.ReadAllBytesAsync(Source));
    }

    [Fact]
    public async Task BackupFollowsSaveAsTargetAndSurvivesSubsequentSaves()
    {
        string target = Path.Combine(_dir, "other.pdf");
        await File.WriteAllTextAsync(target, "PRIOR");
        var original = await File.ReadAllBytesAsync(Source);
        await using var doc = await OpenedDocument.OpenAsync(_engine, Source, null, default);
        var save = new SaveService(_engine);
        doc.Session.Apply(new RotatePagesOperation(new[] { 0 }, 1));
        await save.SaveAsAsync(doc, Source, true, default);
        await save.SaveAsAsync(doc, target, true, default);
        await save.SaveAsAsync(doc, target, true, default);
        Assert.True(SaveService.HasBackupFor(doc, Source));
        Assert.True(SaveService.HasBackupFor(doc, target));
        // Returning to either path must not replace the first backup with an edited revision.
        doc.Session.Apply(new RotatePagesOperation(new[] { 1 }, 1));
        await save.SaveAsAsync(doc, Source, true, default);
        await save.SaveAsAsync(doc, target, true, default);
        Assert.Equal(original, await File.ReadAllBytesAsync(Source + ".bak"));
        Assert.Equal("PRIOR", await File.ReadAllTextAsync(target + ".bak"));
    }

    [Fact]
    public async Task MissingBackupIsCreatedAgainOnTheNextSave()
    {
        await using var doc = await OpenedDocument.OpenAsync(_engine, Source, null, default);
        var save = new SaveService(_engine);
        await save.SaveAsAsync(doc, Source, true, default);
        var lastSaved = await File.ReadAllBytesAsync(Source);
        File.Delete(Source + ".bak");
        Assert.False(SaveService.HasBackupFor(doc, Source));
        doc.Session.Apply(new RotatePagesOperation(new[] { 0 }, 1));
        await save.SaveAsAsync(doc, Source, true, default);
        Assert.Equal(lastSaved, await File.ReadAllBytesAsync(Source + ".bak"));
    }

    [Fact]
    public async Task CheckReadsTheFileWithoutChangingTheEditorsHistory()
    {
        var original = await File.ReadAllBytesAsync(Source);
        await using var doc = await OpenedDocument.OpenAsync(_engine, Source, null, default);
        doc.Session.Apply(new RotatePagesOperation(new[] { 0 }, 1));
        var service = new CopyCheckService(_engine);
        var report = await service.InspectAsync(Source, null, null, default);
        Assert.Equal(2, report.PageCount);
        Assert.Equal(original.LongLength, report.Bytes);
        Assert.True(doc.Session.IsDirty);
        Assert.True(doc.Session.History.CanUndo);
        Assert.Equal(original, await File.ReadAllBytesAsync(Source));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.InspectAsync(Source, null, null, new CancellationToken(true)));
    }
}
