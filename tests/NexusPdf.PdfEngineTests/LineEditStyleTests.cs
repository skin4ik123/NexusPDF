using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Оформление строки при правке на месте: кегль — тот, что виден на странице
/// (а не число из Tf), смена цвета или кегля не подменяет шрифт документа,
/// соседний текст того же объекта остаётся как был, невидимый слой
/// распознавания под правку не подставляется.
/// </summary>
public sealed class LineEditStyleTests : IAsyncLifetime
{
    private const string BoldFont = "/F2 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold >>";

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

    private async Task<PdfTextObject?> AtAsync(string path, double x, double y)
    {
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        return await doc.GetTextObjectAtAsync(0, 0, x, y, CancellationToken.None);
    }

    /// <summary>Сохранить страницу с правками и вернуть описание текста результата.</summary>
    private async Task<PageTextLayout> EditAsync(string path, Func<PageTextLayout, PageOverlay[]> edits)
    {
        var saved = Path.Combine(Path.GetDirectoryName(path)!, "out.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, CancellationToken.None))
        {
            var layout = await doc.GetPageTextLayoutAsync(0, 0, CancellationToken.None);
            await _engine.ComposeAsync([new ComposedPage(doc, 0, 0, edits(layout))], saved, CancellationToken.None);
        }
        return await LayoutAsync(saved);
    }

    private static PageTextObject Line(PageTextLayout layout, string text) =>
        layout.Objects.Single(o => o.Text == text);

    // ----- Кегль строки -----

    [Theory]
    [InlineData("BT /F1 1 Tf 12 0 0 12 72 700 Tm (SCALED) Tj ET")]            // кегль в матрице текста
    [InlineData("q 2 0 0 2 0 0 cm BT /F1 6 Tf 36 350 Td (SCALED) Tj ET Q")]   // кегль в матрице страницы
    [InlineData("BT /F1 12 Tf 50 Tz 72 700 Td (SCALED) Tj ET")]               // сжатие по ширине кегль не меняет
    [InlineData("BT /F1 12 Tf 1 0 0.3 1 72 700 Tm (SCALED) Tj ET")]           // наклон матрицей — тоже
    public async Task Line_Size_Is_The_One_Seen_On_The_Page(string content)
    {
        var path = Write(content);

        var found = await AtAsync(path, 76, 88);
        Assert.NotNull(found);
        Assert.Equal(12, found!.FontSizePt, 2);

        Assert.Equal(12, Line(await LayoutAsync(path), "SCALED").FontSizePt, 2);
    }

    [Theory]
    [InlineData("BT /F1 1 Tf 12 0 0 12 72 700 Tm (SCALED) Tj ET")]
    [InlineData("q 2 0 0 2 0 0 cm BT /F1 6 Tf 36 350 Td (SCALED) Tj ET Q")]
    public async Task Requested_Size_Is_The_Size_On_The_Page(string content)
    {
        var path = Write(content);
        var before = Line(await LayoutAsync(path), "SCALED");

        var after = Line(await EditAsync(path, layout =>
            [new TextObjectReplacement(Line(layout, "SCALED").Path, "SCALED", FontSizePt: 24)]), "SCALED");

        Assert.Equal(24, after.FontSizePt, 1);
        Assert.Equal(before.OriginXPt, after.OriginXPt, 2);
        Assert.Equal(before.OriginYPt, after.OriginYPt, 2);
    }

    // ----- Шрифт документа остаётся, пока его не меняли -----

    [Fact]
    public async Task Changing_Only_The_Colour_Keeps_The_Document_Font()
    {
        var path = Write("BT /F2 14 Tf 72 700 Td (Bold heading) Tj ET", BoldFont);
        var before = Line(await LayoutAsync(path), "Bold heading");

        var after = Line(await EditAsync(path, layout =>
            [new TextObjectReplacement(Line(layout, "Bold heading").Path, "Bold heading", ColorArgb: 0xFF2563EB)]),
            "Bold heading");

        Assert.Equal("Helvetica-Bold", after.FontName);
        Assert.True(after.Bold);
        Assert.Equal(0xFF2563EBu, after.ColorArgb);
        Assert.Equal(14, after.FontSizePt, 2);
        Assert.Equal(before.OriginXPt, after.OriginXPt, 2);
        Assert.Equal(before.OriginYPt, after.OriginYPt, 2);
        Assert.Equal(before.BoundsPt.WidthPt, after.BoundsPt.WidthPt, 1);
    }

    [Fact]
    public async Task Changing_Only_The_Size_Keeps_The_Document_Font()
    {
        var path = Write("BT /F2 14 Tf 72 700 Td (Bold heading) Tj ET", BoldFont);

        var after = Line(await EditAsync(path, layout =>
            [new TextObjectReplacement(Line(layout, "Bold heading").Path, "Bold heading", FontSizePt: 21)]),
            "Bold heading");

        Assert.Equal("Helvetica-Bold", after.FontName);
        Assert.Equal(21, after.FontSizePt, 2);
    }

    [Fact]
    public async Task Restyle_With_New_Words_Keeps_Spacing_Of_The_Document_Font()
    {
        // Межбуквенный интервал, сжатие и подъём строки — часть её вида: при
        // том же шрифте они обязаны остаться.
        var path = Write("BT /F1 12 Tf 1.5 Tc 80 Tz 3 Ts 72 700 Td (Spaced) Tj ET");
        var before = Line(await LayoutAsync(path), "Spaced");

        var after = Line(await EditAsync(path, layout =>
            [new TextObjectReplacement(Line(layout, "Spaced").Path, "Spaced", ColorArgb: 0xFFDC2626)]), "Spaced");

        Assert.Equal(before.OriginXPt, after.OriginXPt, 2);
        Assert.Equal(before.OriginYPt, after.OriginYPt, 2);
        Assert.Equal(before.BoundsPt.WidthPt, after.BoundsPt.WidthPt, 1);
        Assert.Equal(before.CharAdvancesPt.Count, after.CharAdvancesPt.Count);
        for (var i = 0; i < before.CharAdvancesPt.Count; i++)
            Assert.Equal(before.CharAdvancesPt[i], after.CharAdvancesPt[i], 2);
    }

    [Fact]
    public async Task Face_Flags_Equal_To_The_Font_Keep_The_Document_Font()
    {
        // Панель редактора показывает «жирный» у жирной строки. Те же флаги —
        // не просьба сменить шрифт.
        var path = Write("BT /F2 14 Tf 72 700 Td (Bold heading) Tj ET", BoldFont);

        var after = Line(await EditAsync(path, layout =>
            [new TextObjectReplacement(Line(layout, "Bold heading").Path, "Bold heading",
                Bold: true, Italic: false, ColorArgb: 0xFF15803D)]), "Bold heading");

        Assert.Equal("Helvetica-Bold", after.FontName);
        Assert.Equal(0xFF15803Du, after.ColorArgb);
    }

    [Fact]
    public async Task Switching_The_Weight_Off_Rewrites_The_Line_In_A_Regular_Face()
    {
        if (PdfFontCatalog.ResolveDefaultPath() == null)
            return;
        var path = Write("BT /F2 14 Tf 72 700 Td (Bold heading) Tj ET", BoldFont);
        var before = Line(await LayoutAsync(path), "Bold heading");

        var after = Line(await EditAsync(path, layout =>
            [new TextObjectReplacement(Line(layout, "Bold heading").Path, "Bold heading", Bold: false, Italic: false)]),
            "Bold heading");

        Assert.False(after.Bold);
        Assert.Equal(14, after.FontSizePt, 2);
        Assert.Equal(before.OriginXPt, after.OriginXPt, 2);
        Assert.Equal(before.OriginYPt, after.OriginYPt, 2);
    }

    // ----- Соседний текст того же объекта -----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restyled_Line_Leaves_The_Rest_Of_Its_Text_Object_Alone(bool newFamily)
    {
        if (newFamily && PdfFontCatalog.ResolveDefaultPath() == null)
            return;
        var path = Write("BT /F1 12 Tf 0.2 0.4 0.6 rg 72 700 Td (FIRST) Tj ( SECOND) Tj 0 -20 Td (THIRD) Tj ET");
        var before = await LayoutAsync(path);

        var after = await EditAsync(path, layout =>
            [new TextObjectReplacement(Line(layout, "FIRST").Path, "FIRST", newFamily ? PdfFontCatalog.DefaultFamily : "",
                ColorArgb: 0xFFDC2626, FontSizePt: 18)]);

        Assert.Equal(0xFFDC2626u, Line(after, "FIRST").ColorArgb);
        Assert.Equal(18, Line(after, "FIRST").FontSizePt, 1);
        foreach (var text in new[] { " SECOND", "THIRD" })
        {
            var (was, now) = (Line(before, text), Line(after, text));
            Assert.Equal(was.OriginXPt, now.OriginXPt, 2);
            Assert.Equal(was.OriginYPt, now.OriginYPt, 2);
            Assert.Equal(was.FontSizePt, now.FontSizePt, 2);
            Assert.Equal(was.FontName, now.FontName);
            Assert.Equal(was.ColorArgb, now.ColorArgb);
        }
    }

    // ----- Начертание строки известно редактору -----

    [Fact]
    public async Task Found_Line_Reports_Its_Weight_And_Slant()
    {
        var path = Write("BT /F2 14 Tf 72 700 Td (Bold heading) Tj ET", BoldFont);

        var found = await AtAsync(path, 80, 88);

        Assert.NotNull(found);
        Assert.True(found!.Bold);
        Assert.False(found.Italic);
    }

    // ----- Невидимый текст -----

    [Fact]
    public async Task Hidden_Text_Is_Reported_As_Hidden()
    {
        // Скан с невидимым слоем распознавания: человек видит буквы картинки,
        // а правка скрытого слоя на странице ничего бы не изменила — редактору
        // это надо знать до того, как он откроет поле ввода.
        var path = Write("BT /F1 12 Tf 3 Tr 72 700 Td (HIDDEN) Tj ET");

        var found = await AtAsync(path, 80, 88);

        Assert.NotNull(found);
        Assert.True(found!.Invisible);
    }

    [Fact]
    public async Task Visible_Text_Under_An_Invisible_Layer_Is_Still_Found()
    {
        var path = Write("BT /F1 12 Tf 72 700 Td (SEEN) Tj ET BT /F1 12 Tf 3 Tr 72 700 Td (HIDDEN) Tj ET");

        var found = await AtAsync(path, 80, 88);

        Assert.NotNull(found);
        Assert.Equal("SEEN", found!.Text);
        Assert.False(found.Invisible);
    }

    // ----- Перевёрнутая пара «отрицательный кегль + матрица» -----

    [Fact]
    public async Task Negative_Size_With_A_Flipped_Matrix_Stays_Upright_After_A_Restyle()
    {
        if (PdfFontCatalog.ResolveDefaultPath() == null)
            return;
        var path = Write("BT /F1 -12 Tf -1 0 0 -1 72 700 Tm (Upright) Tj ET");
        var before = Line(await LayoutAsync(path), "Upright");
        Assert.Equal(12, before.FontSizePt, 2);

        var after = Line(await EditAsync(path, layout =>
            [new TextObjectReplacement(Line(layout, "Upright").Path, "Upright", PdfFontCatalog.DefaultFamily)]), "Upright");

        // Буквы стоят там же и так же: рамка не перевернулась вокруг начала строки.
        Assert.Equal(12, after.FontSizePt, 2);
        Assert.InRange(after.BoundsPt.XPt, before.BoundsPt.XPt - 2, before.BoundsPt.XPt + 2);
        Assert.InRange(after.BoundsPt.YPt, before.BoundsPt.YPt - 3, before.BoundsPt.YPt + 3);
    }

    [Fact]
    public async Task Font_Fallback_Keeps_Hidden_Text_Hidden()
    {
        if (PdfFontCatalog.ResolveDefaultPath() == null)
            return;
        // Кириллицы в Helvetica нет — строка пишется системным шрифтом. Режим
        // показа при этом остаётся: скрытый слой не проступает поверх скана.
        var path = Write("BT /F1 12 Tf 3 Tr 72 700 Td (HIDDEN) Tj ET");

        var after = await EditAsync(path, layout =>
            [new TextObjectReplacement(Line(layout, "HIDDEN").Path, "Скрытый")]);

        Assert.True(Line(after, "Скрытый").Invisible);
    }
}
