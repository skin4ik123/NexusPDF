using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Поле, повёрнутое автором формы (/MK /R): текст в нём идёт поперёк поля,
/// и курсор стоит и ходит вдоль этого текста, а не так, будто поле прямое.
/// </summary>
public sealed class RotatedFieldTests : IAsyncLifetime
{
    private static readonly CancellationToken None = CancellationToken.None;

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>
    /// Страница 400×200, узкое высокое поле [100 20 130 180], повёрнутое на
    /// 90°: текст идёт снизу вверх от y = 22 (координаты PDF), верхом букв
    /// влево; строка занимает x примерно от 109 до 121.
    /// </summary>
    private async Task<IPdfDocumentHandle> OpenFieldAsync()
    {
        var path = RawPdf.Write(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] /DA (/Helv 12 Tf 0 g) " +
            "/DR << /Font << /Helv 4 0 R >> >> >> >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 400 200] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [5 0 R] >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [100 20 130 180] /F 4 /FT /Tx /T (text) /MK << /R 90 >> >>");
        var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.FormClickAsync(0, 0, 115, 100, None);
        return doc;
    }

    private static async Task TypeAsync(IPdfDocumentHandle doc, string text)
    {
        foreach (var c in text)
            await doc.FormCharAsync(c, None);
    }

    /// <summary>Есть ли тёмная точка в прямоугольнике страницы (пункты, y сверху): на экране или на бумаге.</summary>
    private static async Task<bool> HasInkAsync(IPdfDocumentHandle doc, bool onScreen, double x0, double y0, double x1, double y1)
    {
        var image = onScreen
            ? await doc.RenderPageAsync(0, 800, 400, 0, None)
            : await doc.RenderPageForPrintAsync(0, 800, 400, 0, PrintContentOptions.Default, None);
        for (var y = (int)(y0 * 2); y < (int)(y1 * 2); y++)
        for (var x = (int)(x0 * 2); x < (int)(x1 * 2); x++)
        {
            var i = y * image.Stride + x * 4;
            if (image.Bgra[i] < 80 && image.Bgra[i + 1] < 80 && image.Bgra[i + 2] < 80)
                return true;
        }
        return false;
    }

    [Fact]
    public async Task The_Caret_Lies_Across_A_Turned_Field_Where_Its_Text_Begins()
    {
        await using var doc = await OpenFieldAsync();

        // Начало текста — внизу поля (y = 22 в PDF, 178 на экране сверху):
        // курсор там лежит поперёк поля.
        Assert.True(await HasInkAsync(doc, onScreen: true, 111, 176.5, 119, 179), "курсор должен лежать у начала текста");
        Assert.False(await HasInkAsync(doc, onScreen: true, 101, 96, 103.5, 104), "курсору не место там, где он стоял бы в прямом поле");
        Assert.False(await HasInkAsync(doc, onScreen: false, 100, 20, 130, 180));
    }

    [Fact]
    public async Task A_Click_In_A_Turned_Field_Puts_The_Caret_Between_The_Letters_Under_The_Mouse()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "WWW");

        // Буквы по 11,3 пт вверх от y = 22: щелчок у y = 42 — ближе всего место за второй «W».
        await doc.FormClickAsync(0, 0, 115, 158, None);
        await TypeAsync(doc, "X");

        Assert.Equal("WWXW", (await doc.GetFormFieldValuesAsync(0, None)).Single().Value);
    }
}
