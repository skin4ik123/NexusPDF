using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Набор текста в поле формы с клавиатуры: новая строка, место курсора,
/// стрелки, знаки из двух половин, вставка из буфера обмена.
/// </summary>
public sealed class FormTypingTests : IAsyncLifetime
{
    private const int Multiline = 1 << 12;
    private const int End = 0x23, Home = 0x24, Left = 0x25, Up = 0x26, Down = 0x28, Delete = 0x2E;

    // Смайлик — знак из двух половин (суррогатная пара).
    private const string Smile = "\U0001F600";

    private static readonly CancellationToken None = CancellationToken.None;

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>
    /// Страница 400×200 с одним текстовым полем [50 40 350 160], шрифт 12
    /// пунктов. На экране поле занимает y от 40 до 160; строки многострочного
    /// текста идут в нём сверху через 13,4 пт, текст начинается у x = 52.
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

    private static async Task<string?> ValueAsync(IPdfDocumentHandle doc) =>
        (await doc.GetFormFieldValuesAsync(0, None)).Single().Value;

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

    // ----- Новая строка -----

    [Fact]
    public async Task Enter_Starts_A_New_Line_In_A_Field_Of_Several_Lines()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");
        await TypeAsync(doc, "ab\rcd");

        Assert.Equal("ab\ncd", await ValueAsync(doc));
        // Вторая строка текста — под первой.
        Assert.True(await HasInkAsync(doc, onScreen: false, 52, 59, 70, 70), "вторая строка должна быть написана ниже первой");
    }

    [Fact]
    public async Task Enter_Leaves_A_Field_Of_One_Line_As_It_Is()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "ab\rcd");

        Assert.Equal("abcd", await ValueAsync(doc));
    }

    [Fact]
    public async Task The_Caret_Follows_Enter_Onto_The_New_Line()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");
        await TypeAsync(doc, "ab\r");

        // Курсор — в начале второй строки: на экране он есть, на бумаге его нет.
        Assert.True(await HasInkAsync(doc, onScreen: true, 50.5, 60, 54, 68), "курсор должен встать в начало новой строки");
        Assert.False(await HasInkAsync(doc, onScreen: false, 50.5, 60, 54, 68));
    }

    [Fact]
    public async Task The_Caret_Of_An_Empty_Field_Of_Several_Lines_Stands_Where_The_Text_Will_Begin()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");

        // Текст такого поля начинается сверху: там же и курсор, а не посередине поля.
        Assert.True(await HasInkAsync(doc, onScreen: true, 50.5, 46, 54, 56), "курсор должен стоять у первой строки");
        Assert.False(await HasInkAsync(doc, onScreen: true, 50.5, 92, 54, 108), "курсору не место посередине поля");
    }

    [Fact]
    public async Task A_Click_On_A_Line_Puts_The_Caret_On_That_Line()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");
        await TypeAsync(doc, "ab\rcd");

        // Щелчок левее второй строки — курсор перед её первой буквой.
        await doc.FormClickAsync(0, 0, 51, 66, None);
        await TypeAsync(doc, "X");
        Assert.Equal("ab\nXcd", await ValueAsync(doc));

        // Щелчок далеко справа от первой строки — курсор в её конце.
        await doc.FormClickAsync(0, 0, 300, 51, None);
        await TypeAsync(doc, "Y");
        Assert.Equal("abY\nXcd", await ValueAsync(doc));
    }

    [Fact]
    public async Task The_Caret_On_A_Line_That_Did_Not_Fit_Is_Not_Drawn_Outside_The_Field()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");
        // Двенадцать строк в поле, где помещается девять: курсор — в последней.
        await TypeAsync(doc, string.Concat(Enumerable.Repeat("a\r", 11)));

        Assert.False(await HasInkAsync(doc, onScreen: true, 50.5, 162, 54, 200), "под полем курсора быть не должно");
    }

    // ----- Стрелки -----

    [Fact]
    public async Task The_Up_And_Down_Arrows_Move_The_Caret_Between_Lines()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");
        await TypeAsync(doc, "abcd\rabcd");

        // Со второй строки — на первую, под ту же букву.
        await PressAsync(doc, Left, Left, Up);
        await TypeAsync(doc, "X");
        Assert.Equal("abXcd\nabcd", await ValueAsync(doc));

        // И обратно: курсор за «X» ближе всего к месту за «c» второй строки.
        await PressAsync(doc, Down);
        await TypeAsync(doc, "Y");
        Assert.Equal("abXcd\nabcYd", await ValueAsync(doc));
    }

    [Fact]
    public async Task Home_And_End_Go_To_The_Ends_Of_The_Line_With_The_Caret()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");
        await TypeAsync(doc, "abcd\refgh");

        await PressAsync(doc, Home);
        await TypeAsync(doc, "X");
        Assert.Equal("abcd\nXefgh", await ValueAsync(doc));

        await PressAsync(doc, Up, End);
        await TypeAsync(doc, "Y");
        Assert.Equal("abcdY\nXefgh", await ValueAsync(doc));
    }

    // ----- Знак из двух половин -----

    [Fact]
    public async Task A_Letter_Made_Of_Two_Halves_Is_Stepped_Over_And_Erased_Whole()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "a" + Smile + "b");
        Assert.Equal("a" + Smile + "b", await ValueAsync(doc));

        // Стрелка проходит знак целиком, а не встаёт между его половинами.
        await PressAsync(doc, Left, Left);
        await TypeAsync(doc, "X");
        Assert.Equal("aX" + Smile + "b", await ValueAsync(doc));

        await PressAsync(doc, Delete);
        Assert.Equal("aXb", await ValueAsync(doc));

        await TypeAsync(doc, Smile + "\b");
        Assert.Equal("aXb", await ValueAsync(doc));
    }

    [Fact]
    public async Task A_Letter_Made_Of_Two_Halves_Does_Not_Enter_A_Full_Field_By_Half()
    {
        await using var doc = await OpenFieldAsync("/MaxLen 3");
        await TypeAsync(doc, "ab" + Smile);

        Assert.Equal("ab", await ValueAsync(doc));
    }

    // ----- Вставка -----

    [Fact]
    public async Task Pasted_Text_Goes_In_At_The_Caret()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "ad");
        await PressAsync(doc, Left);

        await doc.FormPasteAsync("bc", None);
        await TypeAsync(doc, "!");
        Assert.Equal("abc!d", await ValueAsync(doc));
    }

    [Fact]
    public async Task Pasted_Lines_Become_One_Line_In_A_Field_Of_One_Line()
    {
        await using var doc = await OpenFieldAsync();

        await doc.FormPasteAsync("one\r\ntwo\tthree\n", None);
        Assert.Equal("one two three", await ValueAsync(doc));
    }

    [Fact]
    public async Task Pasted_Lines_Stay_Lines_In_A_Field_Of_Several_Lines()
    {
        await using var doc = await OpenFieldAsync($"/Ff {Multiline}");

        await doc.FormPasteAsync("one\r\ntwo\rthree", None);
        Assert.Equal("one\ntwo\nthree", await ValueAsync(doc));
    }

    [Fact]
    public async Task A_Paste_Too_Long_For_The_Field_Is_Cut_To_What_Fits()
    {
        await using var doc = await OpenFieldAsync("/MaxLen 5");
        await TypeAsync(doc, "ab");

        await doc.FormPasteAsync("cd" + Smile + "e", None);
        // Влезают ещё три знака; смайлик занимает два и целиком не влезает.
        Assert.Equal("abcd", await ValueAsync(doc));
    }

    [Fact]
    public async Task A_Paste_Into_A_Field_Without_The_Caret_Changes_Nothing()
    {
        await using var doc = await OpenFieldAsync();
        await TypeAsync(doc, "ab");
        await doc.FormKillFocusAsync(None);

        await doc.FormPasteAsync("cd", None);
        Assert.Equal("ab", await ValueAsync(doc));
    }
}
