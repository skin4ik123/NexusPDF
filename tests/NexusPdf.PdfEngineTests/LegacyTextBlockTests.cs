using NexusPdf.Pdf.Abstractions.TextBlocks;
using NexusPdf.TestSupport;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Блоки, сохранённые прежней версией программы (запись через PDFium),
/// открываются для правки целыми и заменяются без следа старого текста.
/// Файл-образец записан той версией и лежит рядом с тестами.
/// </summary>
public sealed class LegacyTextBlockTests : IAsyncLifetime
{
    internal const string FixtureName = "legacy-pdfium-text-blocks.pdf";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", "legacy-" + Guid.NewGuid().ToString("N"));
    private IPdfRenderEngine _engine = null!;

    private static TextStyle Sans(double size = 12) => new("Liberation Sans", size);

    /// <summary>Блоки первой страницы: начертания, кегли, цвета; интервал, подчёркивание и зачёркивание.</summary>
    internal static TextBlockOverlay[] FirstPageBlocks =>
    [
        new(40, 40, 260, 10, 0, TextBlockWidthMode.Fixed, true, false,
        [
            new TextParagraph([
                new TextRun("Bold ", Sans() with { Bold = true }), new TextRun("larger ", Sans(14)),
                new TextRun("blue", Sans(10) with { ColorArgb = 0xFF1A1AB4 })], TextAlign.Center),
            new TextParagraph([new TextRun("Вторая строка блока", Sans())]),
        ], Guid.Parse("6f1d2c3b4a5948e7a1b2c3d4e5f60718")),
        new(40, 150, 300, 10, 0, TextBlockWidthMode.Fixed, true, false,
        [
            new TextParagraph([new TextRun("Spaced out", Sans() with { LetterSpacingPercent = 25 })]),
            new TextParagraph([new TextRun("under and struck", Sans() with { Underline = true, Strike = true, ColorArgb = 0xFFD3282F })],
                TextAlign.Justify),
        ], Guid.Parse("0a1b2c3d4e5f40718293a4b5c6d7e8f9")),
    ];

    /// <summary>Блок второй страницы (/Rotate 90), сам повёрнут на 30°.</summary>
    internal static TextBlockOverlay SecondPageBlock =>
        new(50, 60, 160, 10, 30, TextBlockWidthMode.Fixed, true, false,
            [new TextParagraph([new TextRun("turned twice over", Sans())])],
            Guid.Parse("9e8d7c6b5a4940398877665544332211"));

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _engine = TestEngine.Create(FontCatalog.Scan([TestFontPaths.Directory]));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _engine.DisposeAsync();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "Fixtures", FixtureName);

    private static void AssertSameBlock(TextBlockOverlay expected, StoredTextBlock stored)
    {
        Assert.True(stored.Intact);
        Assert.NotNull(stored.Block);
        Assert.Equal(TextBlockCodec.EncodeStructure(expected), TextBlockCodec.EncodeStructure(stored.Block!));
        Assert.Equal(expected.Paragraphs.Select(p => p.Text), stored.Block!.Paragraphs.Select(p => p.Text));
    }

    [Fact]
    public async Task Blocks_Saved_By_The_Previous_Version_Reopen_Intact()
    {
        await using var doc = await _engine.OpenAsync(Fixture, null, CancellationToken.None);

        var first = await doc.GetTextBlocksAsync(0, 0, CancellationToken.None);
        foreach (var expected in FirstPageBlocks)
            AssertSameBlock(expected, Assert.Single(first, b => b.Id == expected.BlockId));
        AssertSameBlock(SecondPageBlock, Assert.Single(await doc.GetTextBlocksAsync(1, 0, CancellationToken.None)));
    }

    [Fact]
    public async Task Previous_Version_Block_Is_Replaced_Without_A_Trace()
    {
        var target = Path.Combine(_dir, "replaced.pdf");
        var old = FirstPageBlocks[1];
        var replacement = old with { Paragraphs = [new TextParagraph([new TextRun("Fresh words", Sans())])] };
        await using (var doc = await _engine.OpenAsync(Fixture, null, CancellationToken.None))
        {
            await _engine.ComposeAsync(
                [new ComposedPage(doc, 0, 0, [new TextBlockReplacement(old.BlockId, replacement)]), new ComposedPage(doc, 1, 0, [])],
                target, CancellationToken.None);
        }

        await using var saved = await _engine.OpenAsync(target, null, CancellationToken.None);
        var blocks = await saved.GetTextBlocksAsync(0, 0, CancellationToken.None);
        Assert.Equal(2, blocks.Count);
        AssertSameBlock(replacement, Assert.Single(blocks, b => b.Id == old.BlockId));
        AssertSameBlock(FirstPageBlocks[0], Assert.Single(blocks, b => b.Id == FirstPageBlocks[0].BlockId));
        var text = await saved.GetPageTextAsync(0, CancellationToken.None);
        Assert.Contains("Fresh words", text);
        Assert.DoesNotContain("struck", text);
        Assert.DoesNotContain("S p a c e d", text);
    }
}
