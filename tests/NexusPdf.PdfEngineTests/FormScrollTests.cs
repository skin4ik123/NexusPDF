using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Текст, который не помещается в поле, прокручивается за курсором: в
/// многострочном поле — по вертикали, в однострочном — по горизонтали. Как в
/// Acrobat, прокрутка — только на экране и только пока в поле курсор: на
/// бумаге и после ухода из поля текст стоит с начала.
/// </summary>
public sealed class FormScrollTests : IAsyncLifetime
{
    private const int Multiline = 1 << 12;
    private const int Home = 0x24, Up = 0x26, Down = 0x28;

    private static readonly CancellationToken None = CancellationToken.None;

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>
    /// Страница 400×200 с одним текстовым полем [50 40 350 160], шрифт
    /// Helvetica 12 пунктов: строки по 13,4 пт, помещается девять.
    /// </summary>
    private async Task<IPdfDocumentHandle> OpenFieldAsync(string field = "")
    {
        var path = RawPdf.Write(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] /DA (/Helv 12 Tf 0 g) " +
            "/DR << /Font << /Helv 4 0 R >> >> >> >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 400 200] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [5 0 R] >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [50 40 350 160] /F 4 /FT /Tx /T (text) {field} >>");
        var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.FormClickAsync(0, 0, 200, 100, None);
        return doc;
    }

    private static async Task TypeAsync(IPdfDocumentHandle doc, string text)
    {
        foreach (var c in text)
            await doc.FormCharAsync(c, None);
    }

    private static async Task PressAsync(IPdfDocumentHandle doc, params int[] keys)
    {
        foreach (var key in keys)
            await doc.FormKeyDownAsync(key, false, None);
    }

    /// <summary>Есть ли тёмная точка (текст под подсветкой полей — тёмно-серый) в прямоугольнике страницы (пункты, y сверху): на экране или на бумаге.</summary>
    private static async Task<bool> HasInkAsync(IPdfDocumentHandle doc, bool onScreen, double x0, double y0, double x1, double y1)
    {
        var image = onScreen
            ? await doc.RenderPageAsync(0, 800, 400, 0, None)
            : await doc.RenderPageForPrintAsync(0, 800, 400, 0, PrintContentOptions.Default, None);
        for (var y = (int)(y0 * 2); y < (int)(y1 * 2); y++)
        for (var x = (int)(x0 * 2); x < (int)(x1 * 2); x++)
        {
            var i = y * image.Stride + x * 4;
            if (image.Bgra[i] < 110 && image.Bgra[i + 1] < 110 && image.Bgra[i + 2] < 110)
                return true;
        }
        return false;
    }

    [Fact]
    public async Task A_Field_Of_Several_Lines_Scrolls_Down_To_The_Caret_On_The_Screen_Only()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");
        // Одиннадцать коротких строк и широкая двенадцатая — ниже края поля.
        await TypeAsync(doc, string.Concat(Enumerable.Repeat("a\r", 11)) + "WWWW");

        Assert.True(await HasInkAsync(doc, onScreen: true, 65, 140, 95, 159), "строка с курсором должна быть видна");
        Assert.False(await HasInkAsync(doc, onScreen: false, 65, 40, 95, 160), "на бумаге текст стоит с начала");

        // Курсор вверх, к первой строке, — и текст обратно.
        await PressAsync(doc, Enumerable.Repeat(Up, 11).ToArray());
        Assert.False(await HasInkAsync(doc, onScreen: true, 65, 140, 95, 159));
        Assert.True(await HasInkAsync(doc, onScreen: true, 52, 43, 59, 56), "первая строка должна быть видна");

        // Обратно вниз — и после ухода из поля текст снова стоит с начала.
        await PressAsync(doc, Enumerable.Repeat(Down, 11).ToArray());
        Assert.True(await HasInkAsync(doc, onScreen: true, 65, 140, 95, 159));
        await doc.FormKillFocusAsync(None);
        Assert.False(await HasInkAsync(doc, onScreen: true, 65, 140, 95, 159));
    }

    [Fact]
    public async Task A_Field_Of_One_Line_Scrolls_Sideways_To_The_Caret()
    {
        await using var doc = await OpenFieldAsync();
        // Сто точек шириной 334 пт — шире поля; за ними «WWW».
        await TypeAsync(doc, new string('.', 100) + "WWW");

        Assert.True(await HasInkAsync(doc, onScreen: true, 315, 90, 345, 100), "конец текста должен быть виден");
        Assert.False(await HasInkAsync(doc, onScreen: false, 315, 90, 345, 100), "на бумаге текст стоит с начала");

        await PressAsync(doc, Home);
        Assert.False(await HasInkAsync(doc, onScreen: true, 315, 90, 345, 100));
    }
}
