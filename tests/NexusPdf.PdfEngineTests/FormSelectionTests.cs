using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Выделение текста внутри поля формы: Shift со стрелками, Home и End,
/// мышью, двойным щелчком и Ctrl+A. Набранное заменяет выделенное, Backspace
/// и Delete его стирают, выделенное копируется и вырезается. Подсветка
/// выделения — только на экране.
/// </summary>
public sealed class FormSelectionTests : IAsyncLifetime
{
    private const int Multiline = 1 << 12, Password = 1 << 13;
    private const int End = 0x23, Home = 0x24, Left = 0x25, Up = 0x26, Right = 0x27, Delete = 0x2E;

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
    /// Helvetica 12 пунктов: текст начинается у x = 52, однострочный — по
    /// середине поля (y около 100 на экране), многострочный — сверху.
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

    private static async Task PressAsync(IPdfDocumentHandle doc, bool shift, params int[] keys)
    {
        foreach (var key in keys)
            await doc.FormKeyDownAsync(key, shift, None);
    }

    private static async Task<string?> ValueAsync(IPdfDocumentHandle doc) =>
        (await doc.GetFormFieldValuesAsync(0, None)).SingleOrDefault()?.Value ?? "";

    /// <summary>Есть ли в прямоугольнике страницы (пункты, y сверху) голубая подсветка: на экране или на бумаге.</summary>
    private static async Task<bool> HasHighlightAsync(IPdfDocumentHandle doc, bool onScreen, double x0, double y0, double x1, double y1)
    {
        var image = onScreen
            ? await doc.RenderPageAsync(0, 800, 400, 0, None)
            : await doc.RenderPageForPrintAsync(0, 800, 400, 0, PrintContentOptions.Default, None);
        for (var y = (int)(y0 * 2); y < (int)(y1 * 2); y++)
        for (var x = (int)(x0 * 2); x < (int)(x1 * 2); x++)
        {
            var i = y * image.Stride + x * 4;
            if (image.Bgra[i] > image.Bgra[i + 2] + 60)
                return true;
        }
        return false;
    }

    /// <summary>Есть ли тёмная точка (текст под подсветкой полей — тёмно-серый) в прямоугольнике страницы на экране (пункты, y сверху).</summary>
    private static async Task<bool> HasInkAsync(IPdfDocumentHandle doc, double x0, double y0, double x1, double y1)
    {
        var image = await doc.RenderPageAsync(0, 800, 400, 0, None);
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
    public async Task Typing_Replaces_The_Text_Selected_With_Shift_And_An_Arrow()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "abcdef");

        await PressAsync(doc, shift: true, Left, Left);
        await TypeAsync(doc, "X");

        Assert.Equal("abcdX", await ValueAsync(doc));
    }

    [Fact]
    public async Task Backspace_And_Delete_Erase_The_Selection()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "abc def");

        await PressAsync(doc, shift: true, Home);
        await TypeAsync(doc, "\b");
        Assert.Equal("", await ValueAsync(doc));

        await TypeAsync(doc, "abc def");
        await PressAsync(doc, shift: false, Home);
        await PressAsync(doc, shift: true, Right, Right, Right, Right);
        await PressAsync(doc, shift: false, Delete);
        Assert.Equal("def", await ValueAsync(doc));
    }

    [Fact]
    public async Task An_Arrow_Without_Shift_Drops_The_Selection_At_Its_Edge()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "abcdef");

        await doc.FormSelectAllAsync(None);
        await PressAsync(doc, shift: false, Left);
        await TypeAsync(doc, "X");
        Assert.Equal("Xabcdef", await ValueAsync(doc));

        await doc.FormSelectAllAsync(None);
        await PressAsync(doc, shift: false, Right);
        await TypeAsync(doc, "Y");
        Assert.Equal("XabcdefY", await ValueAsync(doc));
    }

    [Fact]
    public async Task Shift_And_Up_Select_To_The_Line_Above()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");
        await TypeAsync(doc, "abc\rdef");

        await PressAsync(doc, shift: true, Up);
        await TypeAsync(doc, "X");

        Assert.Equal("abcX", await ValueAsync(doc));
    }

    [Fact]
    public async Task The_Selection_Is_Copied_And_Cut()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "hello world");

        Assert.Null(await doc.FormCopyAsync(cut: false, None));

        await doc.FormSelectAllAsync(None);
        Assert.Equal("hello world", await doc.FormCopyAsync(cut: false, None));
        Assert.Equal("hello world", await ValueAsync(doc));

        Assert.Equal("hello world", await doc.FormCopyAsync(cut: true, None));
        Assert.Equal("", await ValueAsync(doc));
    }

    [Fact]
    public async Task A_Password_Is_Neither_Copied_Nor_Cut()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Password}");
        await TypeAsync(doc, "secret");

        await doc.FormSelectAllAsync(None);
        Assert.Null(await doc.FormCopyAsync(cut: false, None));
        Assert.Null(await doc.FormCopyAsync(cut: true, None));
        // Звёздочки на месте: пароль из поля не вырезан (значение пароля наружу не отдаётся).
        await PressAsync(doc, shift: false, End);
        Assert.True(await HasInkAsync(doc, 52, 92, 75, 108), "пароль должен остаться в поле");
    }

    [Fact]
    public async Task Dragging_The_Mouse_Selects_Text()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "abcdef");

        // Кнопка нажата перед «a» и отпущена за «b» (буквы по 6,67 пт от x = 52).
        await doc.FormClickAsync(0, 0, 51, 100, None);
        await doc.FormSelectToAsync(0, 0, 66, 100, None);
        Assert.Equal("ab", await doc.FormCopyAsync(cut: false, None));

        await TypeAsync(doc, "X");
        Assert.Equal("Xcdef", await ValueAsync(doc));
    }

    [Fact]
    public async Task A_Double_Click_Selects_The_Word_Under_The_Mouse()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "one two three");

        // «two» стоит примерно от x = 75 до x = 94.
        await doc.FormClickAsync(0, 0, 85, 100, None);
        await doc.FormSelectWordAsync(0, 0, 85, 100, None);

        Assert.Equal("two", await doc.FormCopyAsync(cut: false, None));
    }

    [Fact]
    public async Task The_Selection_Is_Highlighted_On_The_Screen_But_Not_On_Paper()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "WWWW");
        Assert.False(await HasHighlightAsync(doc, onScreen: true, 55, 92, 95, 108));

        await doc.FormSelectAllAsync(None);

        Assert.True(await HasHighlightAsync(doc, onScreen: true, 55, 92, 95, 108), "выделенное должно быть подсвечено");
        Assert.False(await HasHighlightAsync(doc, onScreen: true, 120, 92, 200, 108), "подсвечено только выделенное");
        Assert.False(await HasHighlightAsync(doc, onScreen: false, 50, 40, 350, 160));
    }

    [Fact]
    public async Task A_Keystroke_Script_Sees_The_Replaced_Selection()
    {
        // Числовое поле: скрипт нажатия пропускает цифры и получает выделение.
        await using var doc = await OpenFieldAsync(
            "/AA << /K << /S /JavaScript /JS (AFNumber_Keystroke\\(0, 0, 0, 0, \"\", true\\);) >> >>");
        await TypeAsync(doc, "123");

        await PressAsync(doc, shift: true, Home);
        await TypeAsync(doc, "7");

        Assert.Equal("7", await ValueAsync(doc));
    }
}
