using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Заполнение формы без мыши: Tab ведёт по полям и страницам, пробел ставит
/// отметку, стрелки выбирают в списке; поле с фокусом видно и известно окну.
/// </summary>
public sealed class FormKeyboardTests : IAsyncLifetime
{
    private const int Tab = 0x09, Up = 0x26, Down = 0x28;

    private static readonly CancellationToken None = CancellationToken.None;

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>
    /// Две страницы 400×200. На первой по порядку: текстовое поле «a»
    /// [50 140 200 170], флажок «c» [50 100 70 120] и список «l» [50 20 200 90]
    /// из пунктов one, two, three; на второй — текстовое поле «b»
    /// [50 140 200 170]. Курсор ставится щелчком в «a».
    /// </summary>
    private async Task<IPdfDocumentHandle> OpenFormAsync(string check = "")
    {
        var path = RawPdf.Write(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 7 0 R 8 0 R 9 0 R] /DA (/Helv 12 Tf 0 g) " +
            "/DR << /Font << /Helv 5 0 R >> >> >> >>",
            "<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] /MediaBox [0 0 400 200] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [6 0 R 7 0 R 8 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [9 0 R] >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [50 140 200 170] /F 4 /FT /Tx /T (a) >>",
            "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [50 100 70 120] /F 4 /FT /Btn /T (c) /V /Off /AS /Off " +
            $"/AP << /N << /Yes 10 0 R /Off 11 0 R >> >> {check} >>",
            "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [50 20 200 90] /F 4 /FT /Ch /T (l) /Opt [(one) (two) (three)] >>",
            "<< /Type /Annot /Subtype /Widget /P 4 0 R /Rect [50 140 200 170] /F 4 /FT /Tx /T (b) >>",
            RawPdf.Form("0 0 20 20 re f"),
            RawPdf.Form(" "));
        var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.FormClickAsync(0, 0, 100, 45, None);
        return doc;
    }

    private static async Task PressAsync(IPdfDocumentHandle doc, params int[] keys)
    {
        foreach (var key in keys)
            await doc.FormKeyDownAsync(key, false, None);
    }

    /// <summary>Значение поля; null — поле пустое или отметка снята.</summary>
    private static async Task<string?> ValueAsync(IPdfDocumentHandle doc, int page, string name) =>
        (await doc.GetFormFieldValuesAsync(page, None)).FirstOrDefault(f => f.Name == name)?.Value;

    /// <summary>Есть ли синяя линия у верхнего края флажка: на экране или на бумаге.</summary>
    private static async Task<bool> IsCheckFramedAsync(IPdfDocumentHandle doc, bool onScreen)
    {
        var image = onScreen
            ? await doc.RenderPageAsync(0, 800, 400, 0, None)
            : await doc.RenderPageForPrintAsync(0, 800, 400, 0, PrintContentOptions.Default, None);
        // Верхний край флажка — y = 80 пунктов от верха страницы, x от 50 до 70.
        for (var y = 156; y < 165; y++)
        for (var x = 104; x < 136; x++)
        {
            var i = y * image.Stride + x * 4;
            if (image.Bgra[i] > 150 && image.Bgra[i + 2] < 120)
                return true;
        }
        return false;
    }

    // ----- Пробел -----

    [Fact]
    public async Task Space_Puts_And_Takes_Off_The_Mark_Of_The_Check_Box_With_The_Focus()
    {
        await using var doc = await OpenFormAsync();
        await PressAsync(doc, Tab);

        await doc.FormCharAsync(' ', None);
        Assert.Equal("Yes", await ValueAsync(doc, 0, "c"));

        await doc.FormCharAsync(' ', None);
        Assert.Null(await ValueAsync(doc, 0, "c"));
    }

    [Fact]
    public async Task Space_Does_Not_Mark_A_Check_Box_That_Is_Read_Only()
    {
        await using var doc = await OpenFormAsync("/Ff 1");
        await PressAsync(doc, Tab);

        await doc.FormCharAsync(' ', None);
        Assert.Null(await ValueAsync(doc, 0, "c"));
    }

    // ----- Стрелки в списке -----

    [Fact]
    public async Task The_Arrows_Choose_In_The_List_With_The_Focus()
    {
        await using var doc = await OpenFormAsync();
        await PressAsync(doc, Tab, Tab);

        await PressAsync(doc, Down);
        Assert.Equal("one", await ValueAsync(doc, 0, "l"));
        await PressAsync(doc, Down);
        Assert.Equal("two", await ValueAsync(doc, 0, "l"));
        await PressAsync(doc, Up);
        Assert.Equal("one", await ValueAsync(doc, 0, "l"));

        // Выше первого и ниже последнего пункта выбор не уходит.
        await PressAsync(doc, Up);
        Assert.Equal("one", await ValueAsync(doc, 0, "l"));
        await PressAsync(doc, Down, Down, Down, Down);
        Assert.Equal("three", await ValueAsync(doc, 0, "l"));
    }

    // ----- Tab по страницам -----

    [Fact]
    public async Task Tab_Past_The_Last_Field_Of_A_Page_Goes_To_The_Next_Page()
    {
        await using var doc = await OpenFormAsync();
        await PressAsync(doc, Tab, Tab, Tab);

        Assert.Equal(1, await doc.GetFormFocusPageAsync(None));
        await doc.FormCharAsync('x', None);
        Assert.Equal("x", await ValueAsync(doc, 1, "b"));

        // Shift+Tab — обратно, к последнему полю первой страницы: списку.
        await doc.FormKeyDownAsync(Tab, true, None);
        Assert.Equal(0, await doc.GetFormFocusPageAsync(None));
        await PressAsync(doc, Down);
        Assert.Equal("one", await ValueAsync(doc, 0, "l"));
    }

    [Fact]
    public async Task Tab_Past_The_Last_Field_Of_The_Document_Goes_To_Its_First_Field()
    {
        await using var doc = await OpenFormAsync();
        await doc.FormClickAsync(1, 0, 100, 45, None);

        await PressAsync(doc, Tab);
        Assert.Equal(0, await doc.GetFormFocusPageAsync(None));
        await doc.FormCharAsync('y', None);
        Assert.Equal("y", await ValueAsync(doc, 0, "a"));
    }

    // ----- Поле с фокусом -----

    [Fact]
    public async Task The_Field_With_The_Focus_Is_Known_With_Its_Place_On_The_Page()
    {
        await using var doc = await OpenFormAsync();

        var area = await doc.GetFormFocusAreaAsync(0, None);
        Assert.NotNull(area);
        Assert.Equal(PdfFormFieldKind.Text, area.Kind);
        Assert.Equal((50, 30, 150, 30), (area.XPt, area.YPt, area.WidthPt, area.HeightPt));

        await doc.FormKillFocusAsync(None);
        Assert.Null(await doc.GetFormFocusPageAsync(None));
        Assert.Null(await doc.GetFormFocusAreaAsync(0, None));
    }

    [Fact]
    public async Task A_Check_Box_With_The_Focus_Is_Framed_On_Screen_And_Not_On_Paper()
    {
        await using var doc = await OpenFormAsync();
        Assert.False(await IsCheckFramedAsync(doc, onScreen: true), "без фокуса рамки нет");

        await PressAsync(doc, Tab);
        Assert.True(await IsCheckFramedAsync(doc, onScreen: true), "флажок с фокусом должен быть в рамке");
        Assert.False(await IsCheckFramedAsync(doc, onScreen: false), "на бумаге рамки фокуса нет");
    }

    // ----- Какие страницы перерисовать -----

    [Fact]
    public async Task A_Field_Shown_On_Two_Pages_Changes_Both_And_Both_Are_Named_Once()
    {
        // Поле «n» стоит на обеих страницах: набранное на первой видно и на второй.
        var path = RawPdf.Write(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] /DA (/Helv 12 Tf 0 g) " +
            "/DR << /Font << /Helv 5 0 R >> >> >> >>",
            "<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] /MediaBox [0 0 400 200] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [7 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [8 0 R] >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /FT /Tx /T (n) /Kids [7 0 R 8 0 R] >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /P 3 0 R /Rect [50 140 200 170] /F 4 >>",
            "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /P 4 0 R /Rect [50 140 200 170] /F 4 >>");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.FormClickAsync(0, 0, 100, 45, None);
        Assert.Empty(await doc.TakeFormChangedPagesAsync(None));

        await doc.FormCharAsync('x', None);
        Assert.Equal([0, 1], await doc.TakeFormChangedPagesAsync(None));
        Assert.Empty(await doc.TakeFormChangedPagesAsync(None));
    }
}
