using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Линии бланков тоньше пикселя: на экране — чёткая полоса в пиксель (как у
/// Acrobat с «Усилением тонких линий»), а не бледная или пропавшая линия.
/// </summary>
public sealed class ThinLineRenderTests : IAsyncLifetime
{
    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.Create();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    private static string TempPdf(string content)
    {
        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "thin.pdf");
        File.WriteAllBytes(path, PdfFixture.Build(new PdfFixture.PageSpec(200, 200, RawContent: content)));
        return path;
    }

    /// <summary>Самая тёмная точка столбца x (0 — чёрный).</summary>
    private static int DarkestInColumn(RenderedPageImage image, int x)
    {
        var darkest = 255;
        for (var y = 0; y < image.PixelHeight; y++)
            darkest = Math.Min(darkest, image.Bgra[y * image.Stride + x * 4 + 1]);
        return darkest;
    }

    private static int DarkestInRow(RenderedPageImage image, int y)
    {
        var darkest = 255;
        for (var x = 0; x < image.PixelWidth; x++)
            darkest = Math.Min(darkest, image.Bgra[y * image.Stride + x * 4 + 1]);
        return darkest;
    }

    [Theory]
    // Залитый прямоугольник 0,12 пт (так рисуют линии Word и генераторы форм).
    [InlineData("0 0 0 rg 20 100.3 160 0.12 re f")]
    // Обводка 0,25 пт.
    [InlineData("0 0 0 RG 0.25 w 20 100.3 m 180 100.3 l S")]
    public async Task A_Hairline_Is_A_Solid_Pixel_On_Screen(string content)
    {
        var path = TempPdf(content);
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);

        var screen = await doc.RenderPageAsync(0, 200, 200, 0, CancellationToken.None);
        Assert.True(DarkestInColumn(screen, 100) < 40, $"линия бледная: {DarkestInColumn(screen, 100)}");
        // Ровно один ряд пикселей, а не размазанная полоса.
        var rows = 0;
        for (var y = 0; y < screen.PixelHeight; y++)
            if (screen.Bgra[y * screen.Stride + 100 * 4 + 1] < 200) rows++;
        Assert.Equal(1, rows);
    }

    [Fact]
    public async Task A_Dashed_Line_Of_Thin_Rectangles_Keeps_Its_Gaps()
    {
        // Пунктир одним путём из трёх тонких прямоугольников.
        var path = TempPdf("0 0 0 rg 20 100.3 30 0.12 re 80 100.3 30 0.12 re 140 100.3 30 0.12 re f");
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        var screen = await doc.RenderPageAsync(0, 200, 200, 0, CancellationToken.None);

        Assert.True(DarkestInColumn(screen, 35) < 40);
        Assert.Equal(255, DarkestInColumn(screen, 65)); // промежуток
        Assert.True(DarkestInColumn(screen, 95) < 40);
    }

    [Fact]
    public async Task Wide_Shapes_Are_Not_Touched()
    {
        // Обычная заливка и вертикальная тонкая линия рядом.
        var path = TempPdf("0 0 0 rg 20 20 50 50 re f 150.4 20 0.1 160 re f");
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        var screen = await doc.RenderPageAsync(0, 200, 200, 0, CancellationToken.None);

        // Квадрат 50×50 остаётся 50×50.
        var dark = 0;
        for (var x = 0; x < 200; x++)
            if (screen.Bgra[150 * screen.Stride + x * 4 + 1] < 128) dark++;
        Assert.InRange(dark, 50, 52); // 50 квадрата + пиксель вертикальной линии
        Assert.True(DarkestInRow(screen, 100) < 40, "вертикальная тонкая линия не видна");
    }
}
