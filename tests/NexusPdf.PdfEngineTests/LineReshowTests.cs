using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Правка строки, записанной массивом TJ. Сдвиги между буквами — это кернинг,
/// выключка и (у TeX) сами промежутки между словами: всё, что человек не
/// трогал, обязано остаться как было, а не пересчитаться «в одну строку».
/// </summary>
public sealed class LineReshowTests : IAsyncLifetime
{
    /// <summary>Шрифт без пробела: код 32 в нём ничего не рисует и ничего не значит (как у шрифтов TeX).</summary>
    private const string NoSpaceFont =
        "/F5 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica " +
        "/Encoding << /Type /Encoding /BaseEncoding /WinAnsiEncoding /Differences [32 /.notdef 160 /.notdef] >> >>";

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.Create();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    private static string Write(string content, string? extraFonts = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "src.pdf");
        File.WriteAllBytes(path, PdfFixture.Build(
            new PdfFixture.PageSpec(612, 792, RawContent: content, ExtraFonts: extraFonts)));
        return path;
    }

    private async Task<PageTextLayout> LayoutAsync(string path)
    {
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        return await doc.GetPageTextLayoutAsync(0, 0, CancellationToken.None);
    }

    private async Task<string> EditAsync(string path, params PageOverlay[] edits)
    {
        var saved = Path.Combine(Path.GetDirectoryName(path)!, "out-" + Guid.NewGuid().ToString("N") + ".pdf");
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        await _engine.ComposeAsync([new ComposedPage(doc, 0, 0, edits)], saved, CancellationToken.None);
        return saved;
    }

    private async Task<byte[]> RenderAsync(string path)
    {
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        return (await doc.RenderPageAsync(0, 918, 1188, 0, CancellationToken.None)).Bgra;
    }

    private const string Kerned = "BT /F1 14 Tf 72 720 Td [(K) 80 (erned) -250 (w) 15 (ords) -120 (!)] TJ ( next) Tj ET";

    [Fact]
    public async Task Unchanged_Line_Is_Drawn_Exactly_As_Before()
    {
        var path = Write(Kerned);
        var before = (await LayoutAsync(path)).Objects[0];

        Assert.Equal("Kerned words!", before.EditText);
        var saved = await EditAsync(path, new TextObjectReplacement(before.Path, before.EditText));

        var after = (await LayoutAsync(saved)).Objects[0];
        Assert.Equal(before.Text, after.Text);
        Assert.Equal(before.CharAdvancesPt, after.CharAdvancesPt);
        Assert.Equal(await RenderAsync(path), await RenderAsync(saved));
    }

    [Fact]
    public async Task Colour_Change_Keeps_The_Kerning_Too()
    {
        var path = Write(Kerned);
        var before = (await LayoutAsync(path)).Objects[0];

        var saved = await EditAsync(path, new TextObjectReplacement(before.Path, before.EditText, ColorArgb: 0xFF2563EB));

        var after = (await LayoutAsync(saved)).Objects[0];
        Assert.Equal(0xFF2563EBu, after.ColorArgb);
        Assert.Equal(before.CharAdvancesPt.Count, after.CharAdvancesPt.Count);
        for (var i = 0; i < before.CharAdvancesPt.Count; i++)
            Assert.Equal(before.CharAdvancesPt[i], after.CharAdvancesPt[i], 3);
    }

    [Fact]
    public async Task Changing_One_Word_Leaves_The_Others_Where_They_Were()
    {
        var path = Write(Kerned);
        var layout = await LayoutAsync(path);
        var (before, next) = (layout.Objects[0], layout.Objects[1]);
        Assert.Equal("Kernedwords!", before.Text);

        // «words» → «birds»: начало «Kerned » и конец «rds!» не тронуты.
        var saved = await EditAsync(path, new TextObjectReplacement(before.Path, "Kerned birds!"));

        var after = await LayoutAsync(saved);
        Assert.Equal("Kernedbirds!", after.Objects[0].Text);
        // Кернинг «K|erned» и промежуток после слова остались.
        for (var i = 0; i < 6; i++)
            Assert.Equal(before.CharAdvancesPt[i], after.Objects[0].CharAdvancesPt[i], 3);
        Assert.Contains(5, after.Objects[0].SpaceAfter!);
        // И сдвиг перед «!» — тоже: это конец строки, его не трогали.
        Assert.Equal(before.CharAdvancesPt[^2], after.Objects[0].CharAdvancesPt[^2], 3);
        // Текст за строкой не съехал.
        Assert.Equal(next.OriginXPt, after.Objects[1].OriginXPt, 2);
    }

    [Fact]
    public async Task Gaps_Between_Words_Are_Shown_As_Spaces_In_The_Editor()
    {
        // Так пишет TeX: пробелов-букв нет, слова разделены сдвигом.
        var path = Write("BT /F1 12 Tf 72 720 Td [(This) -333 (is) -333 (some) -333 (text)] TJ ET");
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);

        var found = await doc.GetTextObjectAtAsync(0, 0, 80, 68, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal("This is some text", found!.Text);
    }

    [Fact]
    public async Task Typed_Space_Becomes_A_Gap_When_The_Font_Has_No_Space()
    {
        var path = Write("BT /F5 12 Tf 72 720 Td [(This) -333 (is) -333 (text)] TJ ( tail) Tj ET", NoSpaceFont);
        var layout = await LayoutAsync(path);
        var (before, tail) = (layout.Objects[0], layout.Objects[1]);
        await using (var doc = await _engine.OpenAsync(path, null, CancellationToken.None))
        {
            // Шрифт строки пробела не знает, но слово с пробелом он напишет: пробел станет сдвигом.
            Assert.True(await doc.CanFontRenderTextAsync(0, before.Path, "This is new text", CancellationToken.None));
        }

        var saved = await EditAsync(path, new TextObjectReplacement(before.Path, "This is new text"));

        var after = await LayoutAsync(saved);
        Assert.Equal("Thisisnewtext", after.Objects[0].Text);
        Assert.Equal(before.FontName, after.Objects[0].FontName);
        Assert.Equal([3, 5, 8], after.Objects[0].SpaceAfter!);
        Assert.Equal(tail.OriginXPt, after.Objects[1].OriginXPt, 2);
        await using var reopened = await _engine.OpenAsync(saved, null, CancellationToken.None);
        Assert.Equal("This is new text", (await reopened.GetTextObjectAtAsync(0, 0, 80, 68, CancellationToken.None))!.Text);
    }

    [Fact]
    public async Task Removing_Words_Needs_No_Glyphs_At_All()
    {
        // Удаление букв новых глифов не требует — строка остаётся при своём шрифте.
        var path = Write("BT /F5 12 Tf 72 720 Td [(This) -333 (is) -333 (text)] TJ ET", NoSpaceFont);
        var before = (await LayoutAsync(path)).Objects[0];

        var saved = await EditAsync(path, new TextObjectReplacement(before.Path, "This text"));

        var after = (await LayoutAsync(saved)).Objects[0];
        Assert.Equal("Thistext", after.Text);
        Assert.Equal(before.FontName, after.FontName);
        Assert.Equal([3], after.SpaceAfter!);
    }

    [Fact]
    public async Task Quote_Operators_Keep_Their_Line_Move()
    {
        var path = Write("BT /F1 12 Tf 14 TL 72 720 Td (First) Tj (Second line) ' 1 0.5 (Third line) \" (Fourth) ' ET");
        var before = await LayoutAsync(path);

        var saved = await EditAsync(path,
            new TextObjectReplacement(before.Objects[1].Path, "Second changed"),
            new TextObjectReplacement(before.Objects[2].Path, "Third changed"));

        var after = await LayoutAsync(saved);
        Assert.Equal(["First", "Second changed", "Third changed", "Fourth"], after.Objects.Select(o => o.Text));
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(before.Objects[i].OriginXPt, after.Objects[i].OriginXPt, 2);
            Assert.Equal(before.Objects[i].OriginYPt, after.Objects[i].OriginYPt, 2);
        }
        // Интервалы оператора " действуют и на следующую строку — как до правки.
        Assert.Equal(before.Objects[3].BoundsPt.WidthPt, after.Objects[3].BoundsPt.WidthPt, 2);
    }
}
