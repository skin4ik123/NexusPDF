
namespace NexusPdf.PdfEngineTests;

/// <summary>Выпадающие списки форм: обнаружение в точке, опции, выбор и прямое сохранение значения.</summary>
public sealed class ComboFieldTests : IAsyncLifetime
{
    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.Create();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    [Fact]
    public async Task Combo_Is_Detected_With_Options_And_Selection_Persists()
    {
        var path = PdfFixture.WriteComboFieldToTemp("combo.pdf", "city", "One", "Two", "Three");
        await using var handle = await _engine.OpenAsync(path, null, CancellationToken.None);
        Assert.True(await handle.InitFormsAsync(CancellationToken.None));

        // Поле /Rect [100 600 400 640] на странице 612x792: отображаемая точка
        // центра поля — (250, 792-620=172).
        var combo = await handle.GetFormComboAtAsync(0, 0, 250, 172, CancellationToken.None);
        Assert.NotNull(combo);
        Assert.Equal(new[] { "One", "Two", "Three" }, combo!.Options);
        Assert.False(combo.IsListBox);
        // Рамка поля в отображаемых пунктах.
        Assert.InRange(combo.XPt, 95, 105);
        Assert.InRange(combo.YPt, 147, 157);

        // Точка мимо поля — не combo.
        Assert.Null(await handle.GetFormComboAtAsync(0, 0, 50, 50, CancellationToken.None));

        // Выбор второго пункта и прямое сохранение.
        await handle.SetFormComboSelectionAsync(0, 0, 250, 172, 1, CancellationToken.None);
        await handle.FormKillFocusAsync(CancellationToken.None);
        var saved = Path.Combine(Path.GetDirectoryName(path)!, "combo-saved.pdf");
        await handle.SaveCurrentAsync(saved, CancellationToken.None);

        await using var reopened = await _engine.OpenAsync(saved, null, CancellationToken.None);
        var annotations = await reopened.GetAnnotationsAsync(0, CancellationToken.None);
        var widget = Assert.Single(annotations, a => a.Subtype == 20);
        Assert.Equal("Two", widget.Value);
        Assert.False(combo.IsEditable);
    }

    [Fact]
    public async Task Editable_Combo_Takes_Own_Text_Besides_The_List()
    {
        // Список с флагом Edit: пункт можно выбрать, а можно вписать своё.
        var path = PdfFixture.WriteComboFieldToTemp("edit-combo.pdf", "city", editable: true, "One", "Two");
        await using var handle = await _engine.OpenAsync(path, null, CancellationToken.None);
        Assert.True(await handle.InitFormsAsync(CancellationToken.None));

        var combo = await handle.GetFormComboAtAsync(0, 0, 250, 172, CancellationToken.None);
        Assert.True(combo!.IsEditable);

        Assert.Equal(PdfFormFieldKind.ComboBox, await handle.FormClickAsync(0, 0, 250, 172, CancellationToken.None));
        foreach (var c in "Riga")
            await handle.FormCharAsync(c, CancellationToken.None);
        await handle.FormKillFocusAsync(CancellationToken.None);
        var typed = Path.Combine(Path.GetDirectoryName(path)!, "typed.pdf");
        await handle.SaveCurrentAsync(typed, CancellationToken.None);

        await using (var reopened = await _engine.OpenAsync(typed, null, CancellationToken.None))
        {
            var widget = Assert.Single(await reopened.GetAnnotationsAsync(0, CancellationToken.None), a => a.Subtype == 20);
            Assert.Equal("Riga", widget.Value);
            // Вписанное видно и на странице: внешний вид поля перерисован.
            var image = await reopened.RenderPageAsync(0, 612, 792, 0, CancellationToken.None);
            var ink = 0;
            for (var y = 154; y < 190; y++)
                for (var x = 102; x < 398; x++)
                    if (image.Bgra[y * image.Stride + x * 4 + 1] < 128) ink++;
            Assert.True(ink > 40, $"в поле нет текста: {ink} тёмных точек");
        }

        // Пункт из списка после вписанного текста заменяет его.
        await handle.SetFormComboSelectionAsync(0, 0, 250, 172, 1, CancellationToken.None);
        await handle.FormKillFocusAsync(CancellationToken.None);
        var picked = Path.Combine(Path.GetDirectoryName(path)!, "picked.pdf");
        await handle.SaveCurrentAsync(picked, CancellationToken.None);
        await using var again = await _engine.OpenAsync(picked, null, CancellationToken.None);
        Assert.Equal("Two", Assert.Single(await again.GetAnnotationsAsync(0, CancellationToken.None), a => a.Subtype == 20).Value);
    }
}
