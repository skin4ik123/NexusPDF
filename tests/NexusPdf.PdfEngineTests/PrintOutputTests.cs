using NexusPdf.Application;
using NexusPdf.Printing;
using Xunit.Abstractions;
using MuDocument = MuPDF.NET.Document;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Печать проверяется без принтера: тот же PrintJobPlan, который ушёл бы в
/// очередь, выводится в файл. Проверяется не «не упало», а геометрия
/// результата — число листов, их физический размер и то, что содержимое
/// действительно легло туда, куда обещал план.
/// </summary>
public sealed class PrintOutputTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private IPdfRenderEngine _engine = null!;
    private string _dir = "";

    public PrintOutputTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync()
    {
        _engine = TestEngine.Create();
        _dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    private static readonly SizePt A4 = new(595.28, 841.89);
    private static readonly PaperSizeOption A4Paper = new("A4", A4);

    private static PrinterCapabilities Caps() => new()
    {
        PrinterName = "Вывод в файл",
        IsVirtual = true,
        SupportsColor = true,
        PaperSizes = new[] { A4Paper },
        HardMarginsByPaper = new Dictionary<string, MarginsPt> { ["A4"] = MarginsPt.Uniform(14.17) },
    };

    /// <summary>Документ с различимыми страницами: иначе перестановку не увидеть.</summary>
    private string MakeDocument(int pages)
    {
        var path = Path.Combine(_dir, $"src{pages}.pdf");
        var specs = Enumerable.Range(1, pages)
            .Select(i => new PdfFixture.PageSpec(595, 842, Text: $"PAGE {i}"))
            .ToArray();
        File.WriteAllBytes(path, PdfFixture.Build(specs));
        return path;
    }

    private async Task<PrintToFileResult> RunAsync(
        OpenedDocument document, LayoutSettings settings, string name, double dpi = 150)
    {
        var pages = Enumerable.Range(0, document.Session.Model.Pages.Count)
            .Select(i =>
            {
                var size = document.GetLogicalPageSize(i);
                return new SourcePage("doc", i, new SizePt(size.WidthPoints, size.HeightPoints));
            })
            .ToList();

        var sheets = new PrintLayoutEngine().BuildSheets(pages, settings, A4Paper, Caps());
        var plan = new PrintJobPlan
        {
            JobName = name,
            PrinterName = "Вывод в файл",
            Capabilities = Caps(),
            Sheets = sheets,
            Duplex = settings.Duplex,
        };
        plan = plan with { Issues = Preflight.Analyze(plan) };

        foreach (var issue in plan.Issues)
            _output.WriteLine($"  [{issue.Level}] {issue.Message}");

        // Keep layout files separate even when the job name matches the input PDF.
        var outputDir = Directory.CreateDirectory(Path.Combine(_dir, "layouts"));
        var target = Path.Combine(outputDir.FullName, name + ".pdf");
        var result = await new PrintToFileService(_engine)
            .SaveAsync(document, plan, target, dpi, null, CancellationToken.None);

        _output.WriteLine($"{name}: листов {result.SheetsWritten}, фактический DPI {result.EffectiveDpi:F0}");
        return result;
    }

    [Fact]
    public async Task Single_Page_Per_Sheet_Writes_One_Sheet_Per_Page()
    {
        var document = await OpenedDocument.OpenAsync(_engine, MakeDocument(3), null, CancellationToken.None);
        await using (document)
        {
            var result = await RunAsync(document, new LayoutSettings(), "single");
            Assert.Equal(3, result.SheetsWritten);

            await using var check = await _engine.OpenAsync(result.Path, null, CancellationToken.None);
            Assert.Equal(3, check.Info.PageCount);
            // Физический размер листа обязан остаться A4, а не превратиться в размер растра.
            Assert.Equal(A4.WidthPt, check.Info.Pages[0].WidthPoints, 0);
            Assert.Equal(A4.HeightPt, check.Info.Pages[0].HeightPoints, 0);
        }
    }

    [Fact]
    public async Task Long_Layout_Is_Written_In_Parts_Without_Losing_Sheets()
    {
        // Сырые растры листов больше не копятся в памяти до конца: при малом
        // бюджете каждый лист уходит во временную часть, а итоговый файл
        // собирается из частей — с тем же числом листов в том же размере.
        var document = await OpenedDocument.OpenAsync(_engine, MakeDocument(5), null, CancellationToken.None);
        await using (document)
        {
            var pages = Enumerable.Range(0, 5)
                .Select(i => new SourcePage("doc", i, A4))
                .ToList();
            var plan = new PrintJobPlan
            {
                JobName = "parts",
                PrinterName = "Вывод в файл",
                Capabilities = Caps(),
                Sheets = new PrintLayoutEngine().BuildSheets(pages, new LayoutSettings(), A4Paper, Caps()),
            };
            var target = Path.Combine(_dir, "parts.pdf");
            var result = await new PrintToFileService(_engine, batchBudgetBytes: 1)
                .SaveAsync(document, plan, target, 72, null, CancellationToken.None);

            Assert.Equal(5, result.SheetsWritten);
            await using var check = await _engine.OpenAsync(target, null, CancellationToken.None);
            Assert.Equal(5, check.Info.PageCount);
            Assert.All(check.Info.Pages, p => Assert.Equal(A4.HeightPt, p.HeightPoints, 0));
            Assert.DoesNotContain(Directory.GetDirectories(Path.GetTempPath(), "NexusPDF-layout-*"),
                d => Directory.GetLastWriteTimeUtc(d) > DateTime.UtcNow.AddMinutes(-1));
        }
    }

    [Fact]
    public async Task Four_Up_Puts_Four_Pages_On_One_Sheet()
    {
        var document = await OpenedDocument.OpenAsync(_engine, MakeDocument(8), null, CancellationToken.None);
        await using (document)
        {
            var result = await RunAsync(document, new LayoutSettings
            {
                Imposition = ImpositionMode.NUp,
                NUp = new NUpSettings { Rows = 2, Columns = 2 },
            }, "nup4");

            Assert.Equal(2, result.SheetsWritten); // 8 страниц по 4 на лист
        }
    }

    [Fact]
    public async Task Booklet_Of_Six_Pages_Rounds_Up_To_Two_Sheets()
    {
        var document = await OpenedDocument.OpenAsync(_engine, MakeDocument(6), null, CancellationToken.None);
        await using (document)
        {
            var result = await RunAsync(document, new LayoutSettings
            {
                Imposition = ImpositionMode.Booklet,
            }, "booklet");

            // 6 страниц округляются до 8 = 2 листа = 4 стороны.
            Assert.Equal(4, result.SheetsWritten);
        }
    }

    [Fact]
    public async Task Poster_Splits_One_Page_Across_Sheets()
    {
        var path = Path.Combine(_dir, "big.pdf");
        // Страница вдвое больше A4 по обеим сторонам.
        File.WriteAllBytes(path, PdfFixture.Build(
            new PdfFixture.PageSpec(1190, 1684, Text: "POSTER")));

        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var result = await RunAsync(document, new LayoutSettings
            {
                Imposition = ImpositionMode.Poster,
                Orientation = OrientationMode.Portrait,
                Poster = new PosterSettings { Scale = 1.0, OverlapPt = 14.17 },
            }, "poster");

            Assert.True(result.SheetsWritten >= 4,
                $"плакат 2×2 листа должен дать минимум 4 листа, получено {result.SheetsWritten}");
        }
    }

    [Fact]
    public async Task Layout_File_Keeps_Text_As_Text()
    {
        // Листы ложатся в файл векторами: текст страниц остаётся текстом —
        // ищется и копируется, а не превращается в картинку листа.
        var document = await OpenedDocument.OpenAsync(_engine, MakeDocument(4), null, CancellationToken.None);
        await using (document)
        {
            var result = await RunAsync(document, new LayoutSettings
            {
                Imposition = ImpositionMode.NUp,
                NUp = new NUpSettings { Rows = 2, Columns = 1 },
            }, "vector");
            Assert.Equal(2, result.SheetsWritten);
            Assert.Equal(2, result.VectorSheets);

            await using var check = await _engine.OpenAsync(result.Path, null, CancellationToken.None);
            var first = await check.GetPageTextAsync(0, CancellationToken.None);
            var second = await check.GetPageTextAsync(1, CancellationToken.None);
            Assert.Contains("PAGE 1", first);
            Assert.Contains("PAGE 2", first);
            Assert.Contains("PAGE 3", second);
            Assert.Contains("PAGE 4", second);
        }
    }

    [Fact]
    public async Task Sheets_With_Transparency_Are_Saved_As_Pictures_In_Their_Place()
    {
        // Вторая страница полупрозрачная: её лист сохраняется картинкой (как в
        // предпросмотре), остальные — векторами, и порядок листов не путается.
        const string transparent = "/GS1 gs 0 0 1 rg 100 100 300 300 re f BT /F1 24 Tf 72 72 Td (PAGE 2) Tj ET";
        var path = Path.Combine(_dir, "mixed.pdf");
        File.WriteAllBytes(path, PdfFixture.Build(
            new PdfFixture.PageSpec(595, 842, Text: "PAGE 1"),
            new PdfFixture.PageSpec(595, 842, RawContent: transparent, ExtraResources: "/ExtGState << /GS1 << /ca 0.5 >> >>"),
            new PdfFixture.PageSpec(595, 842, Text: "PAGE 3")));
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var original = await File.ReadAllBytesAsync(path);
            var result = await RunAsync(document, new LayoutSettings(), "mixed");
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Equal(3, result.SheetsWritten);
            Assert.Equal(2, result.VectorSheets);

            await using var check = await _engine.OpenAsync(result.Path, null, CancellationToken.None);
            Assert.Equal(3, check.Info.PageCount);
            Assert.Contains("PAGE 1", await check.GetPageTextAsync(0, CancellationToken.None));
            Assert.True(string.IsNullOrWhiteSpace(await check.GetPageTextAsync(1, CancellationToken.None)),
                "полупрозрачный лист должен быть картинкой");
            Assert.Contains("PAGE 3", await check.GetPageTextAsync(2, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Document_That_Forbids_Copying_Is_Saved_As_Pictures()
    {
        // Печать разрешена, копирование — нет: векторный файл раскладки стал бы
        // способом вынуть текст, поэтому листы сохраняются картинками.
        var plain = MakeDocument(1);
        var path = Path.Combine(_dir, "nocopy.pdf");
        using (var mu = new MuDocument(plain))
            mu.Save(path, garbage: 1, encryption: 5, userPW: "", ownerPW: "owner", permissions: 4 | 2048);
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var original = await File.ReadAllBytesAsync(path);
            var result = await RunAsync(document, new LayoutSettings(), "nocopy");
            Assert.Equal(original, await File.ReadAllBytesAsync(path));
            Assert.Equal(1, result.SheetsWritten);
            Assert.Equal(0, result.VectorSheets);

            await using var check = await _engine.OpenAsync(result.Path, null, CancellationToken.None);
            Assert.True(string.IsNullOrWhiteSpace(await check.GetPageTextAsync(0, CancellationToken.None)),
                "текст защищённого от копирования документа попал в файл раскладки");
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task PrintRegionMatchesCroppedPageAndPreservesMargins(int rotation)
    {
        var path = Path.Combine(_dir, $"tile{rotation}.pdf");
        File.WriteAllBytes(path, PdfFixture.Build(new PdfFixture.PageSpec(300, 400,
            RawContent: "0 0 1 rg 10 21 256 302 re f 1 0 0 rg 25 25 170 202 re f " +
                        "0.7 w 0.1 0.8 0 RG 75 0 m 75 400 l S")));
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        var renderer = Assert.IsAssignableFrom<IPrintRegionRenderer>(doc);
        var full = await doc.RenderPageForPrintAsync(0, 619, 803, rotation,
            PrintContentOptions.DocumentOnly, CancellationToken.None);
        var sheet = new RenderedPageImage(501, 583, 2020, new byte[583 * 2020]);
        Array.Fill(sheet.Bgra, (byte)77);
        var expected = (byte[])sheet.Bgra.Clone();
        var area = new PrintRasterRegion(73, 105, 460, 536, sheet, 18, 29);
        for (var y = 0; y < area.Height; y++)
            Buffer.BlockCopy(full.Bgra, (105 + y) * full.Stride + 73 * 4,
                expected, (29 + y) * sheet.Stride + 18 * 4, 460 * 4);

        await renderer.RenderPrintRegionAsync(0, 619, 803, rotation,
            PrintContentOptions.DocumentOnly, area, CancellationToken.None);
        Assert.True(expected.AsSpan().SequenceEqual(sheet.Bgra));
        await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderPrintRegionAsync(0,
            619, 803, rotation, PrintContentOptions.DocumentOnly, area with { Left = 500 }, CancellationToken.None));
    }

    [Fact]
    public async Task LargePosterRendersOnlyTheRequestedRegion()
    {
        var path = Path.Combine(_dir, "poster-region.pdf");
        File.WriteAllBytes(path, PdfFixture.Build(new PdfFixture.PageSpec(300, 400,
            RawContent: "1 0 0 rg 0 0 300 400 re f")));
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        var renderer = Assert.IsAssignableFrom<IPrintRegionRenderer>(doc);
        var sheet = new RenderedPageImage(180, 140, 720, new byte[720 * 140]);
        var region = new PrintRasterRegion(14005, 17009, 180, 140, sheet, 0, 0);
        await renderer.RenderPrintRegionAsync(0, 15000, 20000, 0, PrintContentOptions.DocumentOnly,
            region, CancellationToken.None);
        Assert.True(sheet.Bgra[0] == 0 && sheet.Bgra[2] == 255 && sheet.Bgra[^2] == 255);
    }

    [Fact]
    public async Task Rendered_Sheet_Has_White_Margins_And_Ink_Inside()
    {
        // Прямая проверка обещания: содержимое лежит внутри печатаемой области,
        // а непечатаемые поля остаются чистыми.
        var document = await OpenedDocument.OpenAsync(_engine, MakeDocument(1), null, CancellationToken.None);
        await using (document)
        {
            var pages = new[] { new SourcePage("doc", 0, A4) };
            var settings = new LayoutSettings { Size = SizeMode.Fit, Orientation = OrientationMode.Portrait };
            var sheet = new PrintLayoutEngine().BuildSheets(pages, settings, A4Paper, Caps()).Single();

            var composed = SheetComposer.Compose(sheet, 150);
            var image = await new PrintPlanRenderer(document)
                .RenderSheetAsync(composed, CancellationToken.None);

            Assert.Equal(composed.WidthPx, image.PixelWidth);
            Assert.Equal(composed.HeightPx, image.PixelHeight);

            // Угол листа — в непечатаемом поле, там обязана быть чистая бумага.
            Assert.True(IsWhite(image, 2, 2), "угол листа должен остаться белым");

            // Внутри области содержимого должны быть небелые пиксели: иначе
            // «напечатался» бы пустой лист, и тест бы этого не заметил.
            Assert.True(HasInk(image, composed.PrintableAreaPx),
                "в печатаемой области нет ни одного небелого пикселя");
        }
    }

    private static bool IsWhite(NexusPdf.Pdf.Abstractions.RenderedPageImage image, int x, int y)
    {
        var offset = y * image.Stride + x * 4;
        return image.Bgra[offset] > 250 && image.Bgra[offset + 1] > 250 && image.Bgra[offset + 2] > 250;
    }

    private static bool HasInk(NexusPdf.Pdf.Abstractions.RenderedPageImage image, RectPx area)
    {
        for (var y = area.Y; y < Math.Min(area.Bottom, image.PixelHeight); y += 2)
        for (var x = area.X; x < Math.Min(area.Right, image.PixelWidth); x += 2)
        {
            if (!IsWhite(image, x, y)) return true;
        }
        return false;
    }
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ScreenRegionMatchesReaderPixels(int rotation)
    {
        var path = Path.Combine(_dir, $"screen{rotation}.pdf");
        File.WriteAllBytes(path, PdfFixture.Build(new PdfFixture.PageSpec(300, 400,
            RawContent: "0 0 1 rg 10 21 256 302 re f 1 0 0 rg 25 25 170 202 re f 0.1 w 75 0 m 75 400 l S")));
        await using var doc = await _engine.OpenAsync(path, null, default);
        var renderer = Assert.IsAssignableFrom<IScreenRegionRenderer>(doc);
        var full = await doc.RenderPageAsync(0, 619, 803, rotation, default);
        var sheet = new RenderedPageImage(320, 400, 1280, new byte[400 * 1280]);
        var area = new PrintRasterRegion(73, 105, 320, 400, sheet, 0, 0);
        await renderer.RenderScreenRegionAsync(0, 619, 803, rotation, area, default);
        for (var y = 0; y < area.Height; y++)
            Assert.True(full.Bgra.AsSpan((105+y)*full.Stride+73*4, 1280)
                .SequenceEqual(sheet.Bgra.AsSpan(y*1280, 1280)));
    }
}
