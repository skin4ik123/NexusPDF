using NexusPdf.Application;
using NexusPdf.Printing;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Векторная печать: страница записывается командами рисования в координатах
/// листа. Запись проверяется обратным воспроизведением через MuPDF — оно
/// обязано совпасть с растром того же листа, иначе принтер получил бы не то,
/// что показывает предпросмотр.
/// </summary>
public sealed class VectorPrintTests : IAsyncLifetime
{
    private IPdfRenderEngine _engine = null!;
    private string _dir = "";

    private static readonly SizePt A4 = new(595.28, 841.89);
    private static readonly PaperSizeOption A4Paper = new("A4", A4);

    public Task InitializeAsync()
    {
        _engine = TestEngine.Create();
        _dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    private static PrinterCapabilities Caps() => new()
    {
        PrinterName = "Тест",
        IsVirtual = true,
        SupportsColor = true,
        PaperSizes = new[] { A4Paper },
        HardMarginsByPaper = new Dictionary<string, MarginsPt> { ["A4"] = MarginsPt.Uniform(14.17) },
    };

    // Чёрная полоса вдоль верхнего края, синий круг, текст и пунктирная рамка.
    private const string Content =
        "0 0 0 rg 0 802 595 40 re f " +
        "0 0 1 rg 300 400 m 300 455 255 500 200 500 c 145 500 100 455 100 400 c 100 345 145 300 200 300 c 255 300 300 345 300 400 c f " +
        "1 0 0 RG 2 w [6 3] 0 d 40 40 515 720 re S " +
        "BT /F1 36 Tf 0 0 0 rg 120 600 Td (Vector) Tj ET";

    private async Task<OpenedDocument> OpenAsync(int pages, string content = Content, string? resources = null)
    {
        var path = Path.Combine(_dir, $"doc{Guid.NewGuid():N}.pdf");
        var specs = Enumerable.Range(0, pages)
            .Select(_ => new PdfFixture.PageSpec(595, 842, RawContent: content, ExtraResources: resources))
            .ToArray();
        File.WriteAllBytes(path, PdfFixture.Build(specs));
        return await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
    }

    private static SheetPlan Sheet(OpenedDocument document, LayoutSettings settings)
    {
        var pages = Enumerable.Range(0, document.Session.Model.Pages.Count)
            .Select(i => new SourcePage("doc", i, A4))
            .ToList();
        return new PrintLayoutEngine().BuildSheets(pages, settings, A4Paper, Caps())[0];
    }

    /// <summary>Векторный лист → растр через воспроизведение записи с обрезкой каждой страницы.</summary>
    private static RenderedPageImage Replay(VectorSheet sheet, ComposedSheet composed)
    {
        var all = new VectorDrawing();
        foreach (var page in sheet.Pages)
        {
            var c = page.ClipPt;
            var box = new VectorPath(
                [VectorVerb.Move, VectorVerb.Line, VectorVerb.Line, VectorVerb.Line, VectorVerb.Close],
                [(float)c.XPt, (float)c.YPt, (float)(c.XPt + c.WidthPt), (float)c.YPt,
                 (float)(c.XPt + c.WidthPt), (float)(c.YPt + c.HeightPt), (float)c.XPt, (float)(c.YPt + c.HeightPt)]);
            all.Ops.Add(new VectorClip(box, VectorMatrix.Identity, false));
            all.Ops.AddRange(page.Drawing.Ops);
            all.Ops.Add(VectorPop.Instance);
        }
        return VectorReplay.ToImage(all, composed.WidthPx, composed.HeightPx, composed.Dpi / 72.0);
    }

    private static bool IsDark(RenderedPageImage image, int x, int y)
    {
        var o = y * image.Stride + x * 4;
        return image.Bgra[o] < 80 && image.Bgra[o + 1] < 80 && image.Bgra[o + 2] < 80;
    }

    [Fact]
    public async Task Two_Up_Turns_The_Page_Instead_Of_Squashing_It()
    {
        await using var document = await OpenAsync(2);
        var sheet = Sheet(document, new LayoutSettings
        {
            Imposition = ImpositionMode.NUp,
            Orientation = OrientationMode.Portrait,
            NUp = new NUpSettings { Rows = 2, Columns = 1 },
        });
        var placed = sheet.Pages[0];
        Assert.Equal(90, placed.RotationDegrees % 180); // в альбомной ячейке книжная страница повёрнута

        var composed = SheetComposer.Compose(sheet, 100);
        var image = await new PrintPlanRenderer(document).RenderSheetAsync(composed, CancellationToken.None);
        var cell = composed.Pages[0].TargetPx;
        var midY = cell.Y + cell.Height / 2;

        // Верх страницы после поворота по часовой — у правого края ячейки: полоса
        // идёт вертикально, а не лежит сплющенной вдоль верхнего края.
        Assert.True(IsDark(image, cell.Right - 3, midY), "полосы у правого края нет");
        Assert.False(IsDark(image, cell.X + 3, midY), "у левого края не должно быть полосы");
        Assert.False(IsDark(image, cell.X + cell.Width / 2, cell.Y + 2), "полоса легла вдоль верха — страница сплющена");
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(2, 2)]
    public async Task Vector_Sheet_Matches_The_Raster_Sheet(int rows, int columns)
    {
        await using var document = await OpenAsync(rows * columns);
        var settings = rows * columns == 1
            ? new LayoutSettings { Size = SizeMode.Fit, Orientation = OrientationMode.Portrait }
            : new LayoutSettings
            {
                Imposition = ImpositionMode.NUp,
                Orientation = OrientationMode.Portrait,
                NUp = new NUpSettings { Rows = rows, Columns = columns },
            };
        var plan = Sheet(document, settings);
        var composed = SheetComposer.Compose(plan, 100);
        var renderer = new PrintPlanRenderer(document);

        var vector = await renderer.RecordSheetAsync(plan, 100, CancellationToken.None);
        Assert.NotNull(vector);
        Assert.Null(renderer.LastRasterReason);
        Assert.Equal(plan.Pages.Count, vector!.Pages.Count);
        // Текст пришёл контурами, а не картинкой.
        Assert.DoesNotContain(vector.Pages.SelectMany(p => p.Drawing.Ops), op => op is VectorImage);

        var raster = await renderer.RenderSheetAsync(composed, CancellationToken.None);
        var replay = Replay(vector, composed);
        var (mean, bad) = VectorReplay.Compare(raster, replay);
        Assert.True(mean < 3 && bad < 0.03, $"векторный лист отличается от растра: средняя разница {mean:0.00}, точек {bad:P2}");
    }

    [Fact]
    public async Task Blend_Modes_Fall_Back_To_Raster()
    {
        await using var document = await OpenAsync(1,
            "/GS1 gs 1 1 0 rg 100 100 200 200 re f",
            "/ExtGState << /GS1 << /BM /Multiply >> >>");
        var plan = Sheet(document, new LayoutSettings { Size = SizeMode.Fit });
        var renderer = new PrintPlanRenderer(document);

        Assert.Null(await renderer.RecordSheetAsync(plan, 100, CancellationToken.None));
        Assert.NotNull(renderer.LastRasterReason);
    }

    [Fact]
    public async Task Print_As_Image_Keeps_The_Raster_Path()
    {
        await using var document = await OpenAsync(1);
        var plan = Sheet(document, new LayoutSettings { PrintAsImage = true });

        Assert.Null(await new PrintPlanRenderer(document).RecordSheetAsync(plan, 300, CancellationToken.None));
    }

    [Fact]
    public async Task Images_Are_Kept_At_Their_Own_Resolution_Not_The_Sheet_Raster()
    {
        // Сглаживаемая картинка 4×4 пикселя на всю страницу: в векторной записи
        // она остаётся картинкой 4×4, а не растягивается в растр листа на 600 dpi.
        await using var document = await OpenAsync(1,
            "q 400 0 0 400 100 200 cm BI /W 4 /H 4 /CS /RGB /BPC 8 /I true /F /AHx ID " +
            string.Concat(Enumerable.Repeat("FF8000", 16)) + "> EI Q");
        var plan = Sheet(document, new LayoutSettings { Size = SizeMode.Fit });

        var vector = await new PrintPlanRenderer(document).RecordSheetAsync(plan, 600, CancellationToken.None);
        var image = Assert.Single(vector!.Pages.SelectMany(p => p.Drawing.Ops).OfType<VectorImage>());
        Assert.Equal((4, 4), (image.Width, image.Height));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upscaled_Picture_Without_Interpolate_Stays_Blocky(bool interpolate)
    {
        // Штрихкод из 8 полос, растянутый на 400 пунктов. Без /Interpolate MuPDF
        // рисует его ступенями, и запись размножает точки до разрешения листа:
        // принтер не размоет полосы. С /Interpolate картинка остаётся своей.
        await using var document = await OpenAsync(1,
            "q 400 0 0 40 100 400 cm BI /W 8 /H 1 /CS /G /BPC 8 " + (interpolate ? "/I true " : "") +
            "/F /AHx ID 00FF00FF00FF00FF> EI Q");
        var plan = Sheet(document, new LayoutSettings { Size = SizeMode.Fit });

        var vector = await new PrintPlanRenderer(document).RecordSheetAsync(plan, 300, CancellationToken.None);
        var image = Assert.Single(vector!.Pages.SelectMany(p => p.Drawing.Ops).OfType<VectorImage>());
        if (interpolate)
        {
            Assert.True(image.Interpolate);
            Assert.Equal((8, 1), (image.Width, image.Height));
            return;
        }

        Assert.False(image.Interpolate);
        Assert.Equal(0, image.Width % 8);
        var stripe = image.Width / 8;
        Assert.True(stripe >= 100, $"полоса {stripe} точек — меньше разрешения листа");
        // Граница полос — без полутонов: последняя точка чёрной полосы чёрная, первая белой — белая.
        Assert.Equal(0, image.Pbgra[(stripe - 1) * 4]);
        Assert.Equal(255, image.Pbgra[stripe * 4]);
    }
}
