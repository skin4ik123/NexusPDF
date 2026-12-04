using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Слои документа целиком: чтение списка из структуры PDF и переключение
/// видимости с проверкой, что выключенный слой ДЕЙСТВИТЕЛЬНО перестаёт
/// рисоваться, а включённый возвращается.
/// </summary>
public sealed class LayerServiceTests : IAsyncLifetime
{
    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.Create();
        return Task.CompletedTask;
    }

    private async Task<IReadOnlyList<PdfLayer>> LayersAsync(string path)
    {
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        return await doc.GetLayersAsync(CancellationToken.None);
    }

    private async Task SetAsync(string path, IReadOnlyDictionary<string, bool> visibility, string target)
    {
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        await doc.SaveWithLayerVisibilityAsync(visibility, target, CancellationToken.None);
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    private static double DarkFraction(
        NexusPdf.Pdf.Abstractions.RenderedPageImage image, int rowFrom, int rowTo)
    {
        var dark = 0;
        var total = 0;
        for (var y = Math.Max(0, rowFrom); y < Math.Min(image.PixelHeight, rowTo); y++)
        {
            for (var x = 0; x < image.PixelWidth; x++)
            {
                var o = y * image.Stride + x * 4;
                total++;
                if (image.Bgra[o] < 128 && image.Bgra[o + 1] < 128 && image.Bgra[o + 2] < 128)
                    dark++;
            }
        }
        return total == 0 ? 0 : (double)dark / total;
    }

    private async Task<(double One, double Two)> InkAsync(string path)
    {
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        var image = await doc.RenderPageAsync(0, 612, 792, 0, CancellationToken.None);
        return (DarkFraction(image, 66, 94), DarkFraction(image, 166, 194));
    }

    [Fact]
    public async Task Layers_Are_Listed_With_Names_And_Current_Visibility()
    {
        var path = PdfFixture.WriteLayersToTemp("layers.pdf", offLayer: 2);

        var layers = await LayersAsync(path);

        Assert.Equal(2, layers.Count);
        Assert.Equal("Layer one", layers[0].Name);
        Assert.True(layers[0].IsVisible);
        Assert.Equal("Layer two", layers[1].Name);
        Assert.False(layers[1].IsVisible); // выключен в /OCProperties /D /OFF
    }

    [Fact]
    public async Task Turning_A_Layer_Off_Actually_Hides_It_And_Back_On_Restores_It()
    {
        var path = PdfFixture.WriteLayersToTemp("layers.pdf");
        var dir = Path.GetDirectoryName(path)!;

        var before = await InkAsync(path);
        Assert.True(before.One > 0.005 && before.Two > 0.005, "сначала видны оба слоя");

        var layers = await LayersAsync(path);
        var hidden = Path.Combine(dir, "hidden.pdf");
        await SetAsync(path, new Dictionary<string, bool> { [layers[1].Reference] = false }, hidden);

        var afterHide = await InkAsync(hidden);
        Assert.True(afterHide.One > 0.005, "первый слой должен остаться");
        Assert.True(afterHide.Two < 0.0005,
            $"второй слой должен исчезнуть, а тёмных пикселей {afterHide.Two:P2}");

        // Состояние читается обратно из файла.
        var reread = await LayersAsync(hidden);
        Assert.True(reread[0].IsVisible);
        Assert.False(reread[1].IsVisible);

        // И слой возвращается: содержимое страницы не удалялось.
        var restored = Path.Combine(dir, "restored.pdf");
        await SetAsync(hidden, new Dictionary<string, bool> { [reread[1].Reference] = true }, restored);

        var afterRestore = await InkAsync(restored);
        Assert.True(afterRestore.Two > 0.005,
            $"включённый обратно слой должен снова рисоваться, а тёмных {afterRestore.Two:P2}");
    }

    [Fact]
    public async Task Document_Without_Layers_Reports_None()
    {
        var path = PdfFixture.WriteToTemp("plain.pdf", new PdfFixture.PageSpec(300, 300));

        Assert.Empty(await LayersAsync(path));
    }

    [Fact]
    public async Task The_Copy_Keeps_The_Original_Bytes_And_Only_Appends_A_Revision()
    {
        // Подписи и всё содержимое остаются байт в байт: меняется одна конфигурация слоёв.
        var path = PdfFixture.WriteLayersToTemp("layers.pdf");
        var target = Path.Combine(Path.GetDirectoryName(path)!, "appended.pdf");
        var layers = await LayersAsync(path);
        await SetAsync(path, new Dictionary<string, bool> { [layers[0].Reference] = false }, target);

        var original = File.ReadAllBytes(path);
        var copy = File.ReadAllBytes(target);
        Assert.True(copy.Length > original.Length);
        Assert.Equal(original, copy[..original.Length]);
        Assert.False((await LayersAsync(target))[0].IsVisible);
    }

    [Fact]
    public async Task Layers_Nested_In_The_Order_Are_Listed_Once_In_Display_Order()
    {
        var path = PdfFixture.WriteLayersToTemp("layers.pdf", offLayer: 2, nestedOrder: true);
        var layers = await LayersAsync(path);

        Assert.Equal(new[] { "Layer two", "Layer one" }, layers.Select(l => l.Name));
        Assert.False(layers[0].IsVisible);
        Assert.True(layers[1].IsVisible);
    }

    private static (double One, double Two) Ink(RenderedPageImage image) =>
        (DarkFraction(image, 66, 94), DarkFraction(image, 166, 194));

    [Fact]
    public async Task Layers_Switch_In_The_Open_Document_Without_Touching_The_File()
    {
        var path = PdfFixture.WriteLayersToTemp("layers.pdf");
        var bytes = File.ReadAllBytes(path);
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        var layers = await doc.GetLayersAsync(CancellationToken.None);

        await doc.SetLayerVisibilityAsync(
            new Dictionary<string, bool> { [layers[1].Reference] = false }, CancellationToken.None);
        var hidden = Ink(await doc.RenderPageAsync(0, 612, 792, 0, CancellationToken.None));
        Assert.True(hidden.One > 0.005, "первый слой остаётся");
        Assert.True(hidden.Two < 0.0005, $"второй слой скрыт сразу, а тёмных {hidden.Two:P2}");
        var listed = await doc.GetLayersAsync(CancellationToken.None);
        Assert.True(listed[0].IsVisible);
        Assert.False(listed[1].IsVisible);

        await doc.SetLayerVisibilityAsync(
            new Dictionary<string, bool> { [layers[1].Reference] = true }, CancellationToken.None);
        Assert.True(Ink(await doc.RenderPageAsync(0, 612, 792, 0, CancellationToken.None)).Two > 0.005,
            "слой возвращается");
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task A_Page_With_Unsaved_Edits_Is_Drawn_With_The_Same_Layers()
    {
        // Слой выключен в файле; страница с правками рисуется из временной
        // копии — и в ней слой тоже выключен, как и переключённый на лету.
        var path = PdfFixture.WriteLayersToTemp("layers.pdf", offLayer: 2);
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        var baked = Ink(await _engine.RenderPageWithOverlaysAsync(
            doc, 0, 0, Array.Empty<PageOverlay>(), 612, 792, CancellationToken.None));
        Assert.True(baked.One > 0.005, "включённый слой виден");
        Assert.True(baked.Two < 0.0005, $"выключенный в файле слой не проступает, а тёмных {baked.Two:P2}");

        var layers = await doc.GetLayersAsync(CancellationToken.None);
        await doc.SetLayerVisibilityAsync(new Dictionary<string, bool>
        {
            [layers[0].Reference] = false,
            [layers[1].Reference] = true,
        }, CancellationToken.None);
        var switched = Ink(await _engine.RenderPageWithOverlaysAsync(
            doc, 0, 0, Array.Empty<PageOverlay>(), 612, 792, CancellationToken.None));
        Assert.True(switched.One < 0.0005, $"выключенный на лету слой скрыт, а тёмных {switched.One:P2}");
        Assert.True(switched.Two > 0.005, "включённый на лету слой виден");
    }

    [Fact]
    public async Task A_New_File_From_Pages_Keeps_The_Layers_And_Their_Default_Visibility()
    {
        var path = PdfFixture.WriteLayersToTemp("layers.pdf", offLayer: 2);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "extracted.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, CancellationToken.None))
            await _engine.ComposeAsync(new[] { new ComposedPage(doc, 0, 0) }, target, CancellationToken.None);

        var layers = await LayersAsync(target);
        Assert.Equal(new[] { "Layer one", "Layer two" }, layers.Select(l => l.Name));
        Assert.True(layers[0].IsVisible);
        Assert.False(layers[1].IsVisible);
        var ink = await InkAsync(target);
        Assert.True(ink.One > 0.005 && ink.Two < 0.0005, $"в новом файле слой выключен, тёмных {ink.Two:P2}");
    }
}
