using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Как поля формы выглядят и ведут себя на странице: то, что человек видит
/// на экране, совпадает с тем, что уйдёт в файл и на бумагу.
/// </summary>
public sealed class FormLookTests : IAsyncLifetime
{
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>";

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>Страница 400×200 с виджетами — объекты с пятого; <paramref name="extra"/> — объекты после них.</summary>
    /// <param name="acroForm">Дополнительные записи словаря формы.</param>
    /// <param name="fields">Поля формы, если это не сами виджеты.</param>
    private static string WriteForm(string[] widgets, string acroForm = "", string? fields = null, params string[] extra)
    {
        var refs = string.Join(" ", widgets.Select((_, i) => $"{5 + i} 0 R"));
        return RawPdf.Write(
        [
            $"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{fields ?? refs}] /DA (/Helv 12 Tf 0 g) " +
            $"/DR << /Font << /Helv 4 0 R >> >> {acroForm} >> >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 400 200] >>",
            $"<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [{refs}] >>",
            Helvetica,
            .. widgets.Select(w => $"<< /Type /Annot /Subtype /Widget /P 3 0 R {w} >>"),
            .. extra,
        ]);
    }

    /// <summary>Два поля: верхнее [50 130 350 160] и нижнее [50 40 350 70].</summary>
    private static string WriteTwoFields(string upper, string lower, string acroForm = "") =>
        WriteForm([$"/Rect [50 130 350 160] {upper}", $"/Rect [50 40 350 70] {lower}"], acroForm);

    /// <summary>Одно поле, поставленное на страницу дважды, на те же места: значение хранит общий родитель.</summary>
    private static string WriteFieldTwice(string field) => WriteForm(
        ["/Rect [50 130 350 160] /F 4 /Parent 7 0 R", "/Rect [50 40 350 70] /F 4 /Parent 7 0 R"],
        fields: "7 0 R", extra: $"<< {field} /Kids [5 0 R 6 0 R] >>");

    /// <summary>Одно высокое поле [50 40 350 160]: восемь строк текста в 12 пунктов.</summary>
    private static string WriteTallField(string field) => WriteForm([$"/Rect [50 40 350 160] /F 4 {field}"]);

    // Середины полей в отображаемых координатах (y сверху).
    private const double FieldX = 200, UpperY = 55, LowerY = 145;

    private static readonly CancellationToken None = CancellationToken.None;

    private static string Beside(string path, string name) => Path.Combine(Path.GetDirectoryName(path)!, name);

    private static async Task<string?> ValueAsync(IPdfDocumentHandle doc, string field) =>
        (await doc.GetFormFieldValuesAsync(0, None)).FirstOrDefault(v => v.Name == field)?.Value;

    private static async Task TypeAsync(IPdfDocumentHandle doc, string text)
    {
        foreach (var c in text)
            await doc.FormCharAsync(c, None);
    }

    /// <summary>
    /// Ширина написанного в поле, пункты: от первой до последней тёмной точки
    /// внутри его рамки (растр 2 точки на пункт). 0 — в поле пусто.
    /// </summary>
    private static async Task<double> InkWidthAsync(IPdfDocumentHandle doc, double middleY)
    {
        var image = await doc.RenderPageAsync(0, 800, 400, 0, None);
        int first = int.MaxValue, last = -1;
        for (var y = (int)(middleY - 13) * 2; y < (int)(middleY + 13) * 2; y++)
        for (var x = 52 * 2; x < 348 * 2; x++)
        {
            var i = y * image.Stride + x * 4;
            if (image.Bgra[i] > 110 || image.Bgra[i + 1] > 110 || image.Bgra[i + 2] > 110)
                continue;
            first = Math.Min(first, x);
            last = Math.Max(last, x);
        }
        return last < 0 ? 0 : (last - first + 1) / 2.0;
    }

    /// <summary>
    /// Написанное в поле на бумаге (без подсветки полей и курсора): ширина и
    /// высота от первой до последней тёмной точки, пункты.
    /// </summary>
    private static async Task<(double Width, double Height)> PaperInkAsync(IPdfDocumentHandle doc, double middleY)
    {
        var image = await doc.RenderPageForPrintAsync(0, 800, 400, 0, PrintContentOptions.Default, None);
        int left = int.MaxValue, right = -1, top = int.MaxValue, bottom = -1;
        for (var y = (int)(middleY - 13) * 2; y < (int)(middleY + 13) * 2; y++)
        for (var x = 52 * 2; x < 348 * 2; x++)
        {
            var i = y * image.Stride + x * 4;
            if (image.Bgra[i] > 110 || image.Bgra[i + 1] > 110 || image.Bgra[i + 2] > 110)
                continue;
            (left, right) = (Math.Min(left, x), Math.Max(right, x));
            (top, bottom) = (Math.Min(top, y), Math.Max(bottom, y));
        }
        return right < 0 ? (0, 0) : ((right - left + 1) / 2.0, (bottom - top + 1) / 2.0);
    }

    /// <summary>Запись первого поля сохранённого файла — текстом; null — записи нет.</summary>
    private static string? FieldText(string path, string key)
    {
        using var doc = mupdf.mupdf.pdf_open_document(path);
        var field = mupdf.mupdf.pdf_array_get(
            mupdf.mupdf.pdf_dict_getp(mupdf.mupdf.pdf_trailer(doc), "Root/AcroForm/Fields"), 0);
        var value = mupdf.mupdf.pdf_dict_gets(field, key);
        return mupdf.mupdf.pdf_is_string(value) != 0 ? mupdf.mupdf.pdf_to_text_string(value) : null;
    }

    /// <summary>Цвет точки страницы на бумаге (без подсветки полей режима заполнения).</summary>
    private static async Task<(int R, int G, int B)> PaperAsync(IPdfDocumentHandle doc, double xPt, double yPt)
    {
        var image = await doc.RenderPageForPrintAsync(0, 800, 400, 0, PrintContentOptions.Default, None);
        var i = (int)(yPt * 2) * image.Stride + (int)(xPt * 2) * 4;
        return (image.Bgra[i + 2], image.Bgra[i + 1], image.Bgra[i]);
    }

    private static bool IsMarked((int R, int G, int B) colour) => colour.B > colour.R + 30 && colour.R < 215;

    /// <summary>Запись поля сохранённого файла — числами; null — записи нет.</summary>
    private static int[]? FieldNumbers(string path, string key)
    {
        using var doc = mupdf.mupdf.pdf_open_document(path);
        var field = mupdf.mupdf.pdf_array_get(
            mupdf.mupdf.pdf_dict_getp(mupdf.mupdf.pdf_trailer(doc), "Root/AcroForm/Fields"), 0);
        var value = mupdf.mupdf.pdf_dict_gets(field, key);
        if (mupdf.mupdf.pdf_is_int(value) != 0)
            return [mupdf.mupdf.pdf_to_int(value)];
        if (mupdf.mupdf.pdf_is_array(value) == 0)
            return null;
        return [.. Enumerable.Range(0, mupdf.mupdf.pdf_array_len(value))
            .Select(i => mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_array_get(value, i)))];
    }

    // Список стран: в данные идёт код, человек видит название.
    // Ширина в Helvetica 12: «UA» — 17 пт, «Ukraine» — 41, «PL» — 15, «Poland» — 37.
    private const string Countries = "/FT /Ch /Opt [[(UA) (Ukraine)] [(PL) (Poland)]]";
    private const int Combo = 1 << 17, Edit = 1 << 18;

    [Fact]
    public async Task A_Field_Kept_Off_The_Screen_Offers_Nothing_To_Click()
    {
        // /F 36 — «не показывать, но печатать»: на экране такого поля нет.
        var path = WriteTwoFields("/FT /Tx /T (shown) /F 4", "/FT /Tx /T (paper) /F 36");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));

        var area = Assert.Single(await doc.GetFormFieldAreasAsync(0, 0, None));

        Assert.True(area.Contains(FieldX, UpperY));
        Assert.Equal(PdfFormFieldKind.Unknown, await doc.FormClickAsync(0, 0, FieldX, LowerY, None));
    }

    // ----- Выпадающий список -----

    [Theory]
    [InlineData("")]
    // Форма просит программу просмотра рисовать поля заново при каждом открытии.
    [InlineData("/NeedAppearances true")]
    public async Task A_Chosen_Item_Shows_Its_Name_Not_Its_Data_Code(string acroForm)
    {
        var path = WriteTwoFields($"{Countries} /Ff {Combo} /T (country) /F 4", "/FT /Tx /T (other) /F 4", acroForm);
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.SetFormComboSelectionAsync(0, 0, FieldX, UpperY, 0, None);
            await doc.FormKillFocusAsync(None);

            Assert.InRange(await InkWidthAsync(doc, UpperY), 36, 44);
            // Страница рисуется не один раз: название остаётся.
            Assert.InRange(await InkWidthAsync(doc, UpperY), 36, 44);
            Assert.Equal("UA", await ValueAsync(doc, "country"));
            await doc.SaveCurrentAsync(saved, None);
        }

        await using var again = await _engine.OpenAsync(saved, null, None);
        Assert.Equal("UA", await ValueAsync(again, "country"));
        if (acroForm.Length == 0)
            Assert.InRange(await InkWidthAsync(again, UpperY), 36, 44);
    }

    [Fact]
    public async Task A_Field_Placed_Twice_Shows_The_Name_In_Both_Places()
    {
        var path = WriteFieldTwice($"{Countries} /Ff {Combo} /T (country)");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.SetFormComboSelectionAsync(0, 0, FieldX, UpperY, 0, None);
            await doc.FormKillFocusAsync(None);

            Assert.InRange(await InkWidthAsync(doc, UpperY), 36, 44);
            Assert.InRange(await InkWidthAsync(doc, LowerY), 36, 44);
            await doc.SaveCurrentAsync(saved, None);
        }

        await using var again = await _engine.OpenAsync(saved, null, None);
        // Значение — код пункта, и только он: название осталось рисунком.
        Assert.Equal(["UA", "UA"], (await again.GetFormFieldValuesAsync(0, None)).Select(v => v.Value));
        Assert.InRange(await InkWidthAsync(again, LowerY), 36, 44);
    }

    [Fact]
    public async Task Choosing_The_Same_Item_Again_Keeps_The_Look_From_The_File()
    {
        // Вид поля нарисовал автор файла (здесь — красной плашкой): пока выбор
        // тот же, перерисовывать его незачем.
        var path = WriteForm(
            [$"/Rect [50 130 350 160] /F 4 {Countries} /Ff {Combo} /T (country) /V (UA) /AP << /N 6 0 R >>"],
            extra: RawPdf.Form("1 0 0 rg 0 0 300 30 re f", "[0 0 300 30]"));
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        Assert.Equal((255, 0, 0), await PaperAsync(doc, FieldX, UpperY));

        await doc.SetFormComboSelectionAsync(0, 0, FieldX, UpperY, 0, None);
        await doc.FormKillFocusAsync(None);

        Assert.Equal((255, 0, 0), await PaperAsync(doc, FieldX, UpperY));
    }

    [Fact]
    public async Task Another_Item_Replaces_The_Name_Shown_Before()
    {
        var path = WriteTwoFields($"{Countries} /Ff {Combo} /T (country) /F 4", "/FT /Tx /T (other) /F 4");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.SetFormComboSelectionAsync(0, 0, FieldX, UpperY, 0, None);
        await doc.FormKillFocusAsync(None);
        Assert.InRange(await InkWidthAsync(doc, UpperY), 39, 44);

        await doc.SetFormComboSelectionAsync(0, 0, FieldX, UpperY, 1, None);
        await doc.FormKillFocusAsync(None);

        Assert.Equal("PL", await ValueAsync(doc, "country"));
        Assert.InRange(await InkWidthAsync(doc, UpperY), 33, 38.5);
    }

    [Fact]
    public async Task A_Typed_Item_Name_Is_Stored_As_That_Item()
    {
        var path = WriteTwoFields($"{Countries} /Ff {Combo | Edit} /T (country) /F 4", "/FT /Tx /T (other) /F 4");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));

        Assert.Equal(PdfFormFieldKind.ComboBox, await doc.FormClickAsync(0, 0, FieldX, UpperY, None));
        await TypeAsync(doc, "Poland");
        await doc.FormKillFocusAsync(None);

        Assert.Equal("PL", await ValueAsync(doc, "country"));
        Assert.InRange(await InkWidthAsync(doc, UpperY), 33, 38.5);
    }

    [Fact]
    public async Task Editing_A_Chosen_Item_Starts_From_The_Name_On_The_Page()
    {
        var path = WriteTwoFields($"{Countries} /Ff {Combo | Edit} /T (country) /F 4", "/FT /Tx /T (other) /F 4");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.SetFormComboSelectionAsync(0, 0, FieldX, UpperY, 0, None);
        await doc.FormKillFocusAsync(None);

        // Щелчок в поле и Backspace: стирается последняя буква названия, а не кода.
        await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
        await doc.FormKeyDownAsync(0x23, false, None); // End
        await doc.FormCharAsync('\b', None);
        await doc.FormKillFocusAsync(None);

        Assert.Equal("Ukrain", await ValueAsync(doc, "country"));
    }

    // ----- Список -----

    // Строки списка в поле [50 40 350 160] идут сверху через 13,4 пт: середина
    // строки k на экране — у 51,6 + 13,4·k пунктов от верха страницы.
    private static double LineY(int line) => 51.6 + 13.392 * line;

    private const string Colours = "/FT /Ch /T (colour) /Opt [(Red) (Green) (Blue) (Black)]";

    [Fact]
    public async Task The_Chosen_Line_Of_A_List_Is_Marked()
    {
        var path = WriteTallField(Colours);
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 2, None);
            await doc.FormKillFocusAsync(None);

            Assert.True(IsMarked(await PaperAsync(doc, 300, LineY(2))), "выбранная строка должна быть отмечена");
            Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, LineY(1)));
            Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, LineY(3)));
            await doc.SaveCurrentAsync(saved, None);
        }

        await using var again = await _engine.OpenAsync(saved, null, None);
        Assert.Equal("Blue", await ValueAsync(again, "colour"));
        Assert.True(IsMarked(await PaperAsync(again, 300, LineY(2))), "отметка должна дойти до файла");
        Assert.Equal((255, 255, 255), await PaperAsync(again, 300, LineY(0)));
    }

    [Fact]
    public async Task Another_Line_Takes_The_Mark_Over()
    {
        var path = WriteTallField(Colours);
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 2, None);
        await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 0, None);
        await doc.FormKillFocusAsync(None);

        Assert.True(IsMarked(await PaperAsync(doc, 300, LineY(0))));
        Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, LineY(2)));
    }

    [Fact]
    public async Task A_Long_Item_Wrapped_Onto_Two_Lines_Does_Not_Shift_The_Mark()
    {
        // Первый пункт не помещается в ширину поля и занимает две строки;
        // второй — латиница с кириллицей, разными шрифтами.
        const string longItem = "The quick brown fox jumps over the lazy dog and keeps running far away";
        var second = "feff" + string.Concat("Second второй".Select(c => ((int)c).ToString("x4")));
        var path = WriteTallField($"/FT /Ch /T (item) /Opt [({longItem}) <{second}> (Third)]");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));

        await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 1, None);
        await doc.FormKillFocusAsync(None);

        Assert.True(IsMarked(await PaperAsync(doc, 300, LineY(2))), "отмечена третья строка — второй пункт");
        Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, LineY(1)));
        Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, LineY(3)));
    }

    [Fact]
    public async Task A_List_Placed_Twice_Shows_Its_Items_And_The_Mark_In_Both_Places()
    {
        // Пункты записаны у общего родителя двух виджетов.
        var path = WriteFieldTwice(Colours);
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.SetFormComboSelectionAsync(0, 0, FieldX, UpperY, 0, None);
            await doc.FormKillFocusAsync(None);
            await doc.SaveCurrentAsync(saved, None);
        }

        await using var again = await _engine.OpenAsync(saved, null, None);
        // Первая строка поля высотой 30 пт: её середина на 3,4 пт выше середины поля.
        Assert.True(IsMarked(await PaperAsync(again, 300, UpperY - 3.4)));
        Assert.True(IsMarked(await PaperAsync(again, 300, LowerY - 3.4)));
        Assert.InRange(await InkWidthAsync(again, LowerY), 15, 40);
        Assert.Equal(["Red", "Red"], (await again.GetFormFieldValuesAsync(0, None)).Select(v => v.Value));
    }

    [Fact]
    public async Task A_Line_Chosen_Below_The_Visible_Part_Comes_Into_View()
    {
        var names = string.Join(" ", Enumerable.Range(1, 20).Select(i => $"(Item {i})"));
        var path = WriteTallField($"/FT /Ch /T (item) /Opt [{names}]");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 15, None);
            await doc.FormKillFocusAsync(None);
            await doc.SaveCurrentAsync(saved, None);
        }

        await using var again = await _engine.OpenAsync(saved, null, None);
        // В поле помещается восемь строк: выбранная шестнадцатая — последняя из них.
        Assert.True(IsMarked(await PaperAsync(again, 300, LineY(7))), "выбранная строка должна быть видна и отмечена");
        Assert.Equal([8], FieldNumbers(saved, "TI") ?? []);
    }

    [Fact]
    public async Task The_List_Of_Chosen_Lines_In_The_File_Follows_The_Choice()
    {
        // Файл хранит выбор дважды: значением (/V) и номерами строк (/I).
        // Acrobat верит номерам — со старыми номерами он показал бы прежний выбор.
        var path = WriteTallField(Colours + " /V (Red) /I [0]");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 2, None);
            await doc.FormKillFocusAsync(None);
            await doc.SaveCurrentAsync(saved, None);
        }

        Assert.Equal([2], FieldNumbers(saved, "I") ?? []);
    }

    // ----- Пароль -----

    // Поле-пароль: набранное видно звёздочками. Семь звёздочек Helvetica 12 —
    // 33 пт в ширину и 3 пт в высоту; «Secret1» буквами — 41 на 9.
    private const int Password = 1 << 13;
    private const string Secret = "Secret1";

    private static async Task<string> LiveValueAsync(IPdfDocumentHandle doc) =>
        (await doc.GetAnnotationsAsync(0, None)).First(a => a.Subtype == 20).Value;

    [Theory]
    [InlineData("")]
    [InlineData("/NeedAppearances true")]
    public async Task A_Password_Is_Never_Shown_As_Typed(string acroForm)
    {
        var path = WriteTwoFields($"/FT /Tx /Ff {Password} /T (pass) /F 4", "/FT /Tx /T (other) /F 4", acroForm);
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
        await TypeAsync(doc, Secret);

        // Пока курсор в поле — и после ухода из него.
        for (var pass = 0; pass < 2; pass++)
        {
            var (width, height) = await PaperInkAsync(doc, UpperY);
            Assert.InRange(width, 28, 36);
            Assert.InRange(height, 2, 5);
            await doc.FormKillFocusAsync(None);
        }

        Assert.Equal(Secret, await LiveValueAsync(doc));
        // В выгрузку значений (Word, Excel) пароль не идёт.
        Assert.Null(await ValueAsync(doc, "pass"));
    }

    [Fact]
    public async Task A_Password_Stays_Hidden_However_Often_The_Page_Is_Drawn()
    {
        // Звёздочки рисуются при подставленном значении, после чего набранное
        // возвращается на место. Виды страницы обновляются перед каждым её
        // рисованием — и поле не должно перерисоваться по набранному.
        var path = WriteTwoFields($"/FT /Tx /Ff {Password} /T (pass) /F 4", "/FT /Tx /T (other) /F 4");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
        await TypeAsync(doc, Secret);
        await doc.FormKillFocusAsync(None);

        for (var pass = 0; pass < 3; pass++)
        {
            Assert.InRange(await InkWidthAsync(doc, UpperY), 28, 36);
            var (width, height) = await PaperInkAsync(doc, UpperY);
            Assert.InRange(width, 28, 36);
            Assert.InRange(height, 2, 5);
        }
        Assert.Equal(Secret, await LiveValueAsync(doc));
    }

    /// <summary>
    /// Пароль, которого здесь не набирали, тоже виден только звёздочками:
    /// записанный в файле без вида (вид строится при открытии) — и в режиме
    /// заполнения, и при простом просмотре, — и вставший в поле по кнопке
    /// «Очистить форму» из значения по умолчанию.
    /// </summary>
    [Theory]
    [InlineData("stored")]
    [InlineData("stored, only viewed")]
    [InlineData("reset")]
    public async Task A_Password_Not_Typed_Here_Is_Shown_Only_As_Stars(string how)
    {
        var path = how.StartsWith("stored", StringComparison.Ordinal)
            ? WriteTwoFields($"/FT /Tx /Ff {Password} /T (pass) /F 4 /V ({Secret})", "/FT /Tx /T (other) /F 4",
                "/NeedAppearances true")
            : WriteTwoFields($"/FT /Tx /Ff {Password} /T (pass) /F 4 /DV ({Secret})",
                "/FT /Btn /Ff 65536 /T (clear) /F 4 /A << /S /ResetForm >>");
        await using var doc = await _engine.OpenAsync(path, null, None);
        if (how != "stored, only viewed")
            Assert.True(await doc.InitFormsAsync(None));
        if (how == "reset")
        {
            await doc.FormClickAsync(0, 0, FieldX, LowerY, None);
            await doc.FormKillFocusAsync(None);
        }

        Assert.Equal(Secret, await LiveValueAsync(doc));
        var (width, height) = await PaperInkAsync(doc, UpperY);
        Assert.InRange(width, 28, 36);
        Assert.InRange(height, 2, 5);
        Assert.InRange(await InkWidthAsync(doc, UpperY), 28, 36);
    }

    [Fact]
    public async Task A_Password_Is_Edited_As_Ordinary_Text()
    {
        var path = WriteTwoFields($"/FT /Tx /Ff {Password} /T (pass) /F 4", "/FT /Tx /T (other) /F 4");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
        await TypeAsync(doc, "abc");
        await doc.FormCharAsync('\b', None);
        await TypeAsync(doc, "d");
        await doc.FormKillFocusAsync(None);

        Assert.Equal("abd", await LiveValueAsync(doc));
        Assert.InRange((await PaperInkAsync(doc, UpperY)).Width, 11, 16);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Typed_Password_Does_Not_Reach_The_File(bool incremental)
    {
        var path = WriteTwoFields($"/FT /Tx /Ff {Password} /T (pass) /F 4", "/FT /Tx /T (other) /F 4");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, Secret);
            await doc.FormClickAsync(0, 0, FieldX, LowerY, None);
            await TypeAsync(doc, "open");
            await doc.SaveCurrentAsync(saved, incremental, None);

            // Работа продолжается: в открытом документе пароль на месте.
            Assert.Equal(Secret, await LiveValueAsync(doc));
        }

        Assert.Null(FieldText(saved, "V"));
        Assert.DoesNotContain(Secret, Everything(saved));
        await using var again = await _engine.OpenAsync(saved, null, None);
        // В поле пусто — ни букв, ни звёздочек; соседнее поле сохранилось.
        Assert.Equal((0, 0), await PaperInkAsync(again, UpperY));
        Assert.Equal("open", await ValueAsync(again, "other"));
    }

    [Fact]
    public async Task A_Typed_Password_Does_Not_Travel_With_Its_Page()
    {
        var path = WriteTwoFields($"/FT /Tx /Ff {Password} /T (pass) /F 4", "/FT /Tx /T (other) /F 4");
        var assembled = Beside(path, "assembled.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, Secret);
            await doc.FormKillFocusAsync(None);
            await _engine.ComposeAsync([new ComposedPage(doc, 0, 0, [])], assembled, None);
        }

        // Поле уезжает со страницей, набранное в нём — нет.
        Assert.Equal("pass", WidgetText(assembled, "T"));
        Assert.Null(WidgetText(assembled, "V"));
        Assert.DoesNotContain(Secret, Everything(assembled));
    }

    /// <summary>Запись первого виджета первой страницы — текстом; null — записи нет.</summary>
    private static string? WidgetText(string path, string key)
    {
        using var doc = mupdf.mupdf.pdf_open_document(path);
        var widget = mupdf.mupdf.pdf_array_get(
            mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_lookup_page_obj(doc, 0), "Annots"), 0);
        var value = mupdf.mupdf.pdf_dict_gets(widget, key);
        return mupdf.mupdf.pdf_is_string(value) != 0 ? mupdf.mupdf.pdf_to_text_string(value) : null;
    }

    // ----- Поле для подписи -----

    // Пустое поле для подписи [50 40 350 160]. Движок рисует в его левом
    // верхнем углу оранжевый флажок со стрелкой — подсказку, где подписывать;
    // точка (133, 50) лежит в стрелке. Вид, заданный автором бланка, — синяя
    // рамка в 4 пункта по краю поля; точка (52, 100) лежит на её левой стороне.
    private const double FlagX = 133, FlagY = 50, FrameX = 52, FrameY = 100;
    private const string OwnFrame = "0 0 1 RG 4 w 2 2 296 116 re S";

    private static bool IsFlag((int R, int G, int B) colour) => colour.R > 200 && colour.G < 140 && colour.B < 110;

    private static bool IsFrame((int R, int G, int B) colour) => colour.B > 200 && colour.R < 80;

    /// <summary>Цвет точки страницы на экране.</summary>
    private static async Task<(int R, int G, int B)> ScreenAsync(IPdfDocumentHandle doc, double xPt, double yPt)
    {
        var image = await doc.RenderPageAsync(0, 800, 400, 0, None);
        var i = (int)(yPt * 2) * image.Stride + (int)(xPt * 2) * 4;
        return (image.Bgra[i + 2], image.Bgra[i + 1], image.Bgra[i]);
    }

    [Fact]
    public async Task Graphic_guide_gets_only_visible_empty_signature_geometry_without_enabling_form_editing()
    {
        var path = WriteForm([
            "/Rect [50 40 350 160] /F 4 /FT /Sig /T (empty)",
            "/Rect [15 20 260 75] /F 4 /FT /Sig /T (locked) /Ff 1",
            "/Rect [20 10 180 40] /F 2 /FT /Sig /T (hidden)",
            "/Rect [45 80 285 140] /F 4 /FT /Sig /T (assigned) /V << /Type /Sig >>"]);
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.Empty(await doc.GetFormFieldAreasAsync(0, 0, None));
        var field = Assert.Single(await doc.GetUnsignedSignatureAreasAsync(0, 0, None));
        Assert.Equal(PdfFormFieldKind.Signature, field.Kind);
        Assert.Equal(300, field.WidthPt, 3);
        Assert.Equal(120, field.HeightPt, 3);
        var turned = Assert.Single(await doc.GetUnsignedSignatureAreasAsync(0, 1, None));
        Assert.Equal(120, turned.WidthPt, 3);
        Assert.Equal(300, turned.HeightPt, 3);
        Assert.Empty(await doc.GetFormFieldAreasAsync(0, 1, None));
        Assert.False(doc.HasUnsavedFormChanges);
    }

    [Fact]
    public async Task The_Sign_Here_Flag_Of_An_Empty_Signature_Field_Stays_Off_Paper()
    {
        var path = WriteTallField("/FT /Sig /T (sign)");
        await using var doc = await _engine.OpenAsync(path, null, None);

        // На экране флажок подсказывает, где подписывать; на бумаге поле пусто.
        Assert.True(IsFlag(await ScreenAsync(doc, FlagX, FlagY)));
        Assert.Equal((255, 255, 255), await PaperAsync(doc, FlagX, FlagY));
    }

    [Fact]
    public async Task An_Empty_Signature_Field_Keeps_The_Look_Its_Author_Drew()
    {
        var path = WriteForm(
            ["/Rect [50 40 350 160] /F 4 /FT /Sig /T (sign) /AP << /N 6 0 R >>"],
            extra: RawPdf.Form(OwnFrame, "[0 0 300 120]"));
        await using var doc = await _engine.OpenAsync(path, null, None);

        // Рамка — и на экране, и на бумаге; флажок — только на экране.
        Assert.True(IsFrame(await ScreenAsync(doc, FrameX, FrameY)));
        Assert.True(IsFlag(await ScreenAsync(doc, FlagX, FlagY)));
        Assert.True(IsFrame(await PaperAsync(doc, FrameX, FrameY)));
        Assert.Equal((255, 255, 255), await PaperAsync(doc, FlagX, FlagY));
    }

    [Fact]
    public async Task An_Empty_Signature_Field_Without_A_Look_Gets_The_Frame_It_Describes()
    {
        // Вида в файле нет, но рамка и фон описаны (/MK): синяя рамка в 4 пункта
        // на жёлтом фоне. Без них на бумаге не видно, где расписаться.
        var path = WriteTallField("/FT /Sig /T (sign) /MK << /BC [0 0 1] /BG [1 1 0] >> /BS << /W 4 >>");
        await using var doc = await _engine.OpenAsync(path, null, None);

        Assert.True(IsFrame(await PaperAsync(doc, FrameX, FrameY)));
        Assert.Equal((255, 255, 0), await PaperAsync(doc, 200, 100));
        Assert.Equal((255, 255, 0), await PaperAsync(doc, FlagX, FlagY));
        // На экране — то же, и флажок поверх.
        Assert.True(IsFrame(await ScreenAsync(doc, FrameX, FrameY)));
        Assert.True(IsFlag(await ScreenAsync(doc, FlagX, FlagY)));
    }

    // ----- Пароль в гибридной форме (AcroForm + XFA) -----

    /// <summary>
    /// Гибридная форма с двумя полями на местах <see cref="WriteTwoFields"/>:
    /// верхнее — пароль, нижнее — пароль или обычный текст.
    /// </summary>
    /// <param name="shared">Оба поля привязаны к одному узлу данных: в Adobe Reader у них всегда одно значение.</param>
    /// <param name="stored">Значение, уже записанное в файл другой программой.</param>
    private static string WriteHybrid(bool lowerIsSecret, bool shared, string stored = "")
    {
        var (upper, lower) = shared ? ("Code", "Code") : ("Pin", "Note");
        var bind = shared ? "<bind match=\"global\"/>" : "";
        var template =
            "<template xmlns=\"http://www.xfa.org/schema/xfa-template/3.3/\"><subform name=\"form1\" layout=\"tb\">" +
            "<pageSet><pageArea name=\"Page1\"><contentArea x=\"0pt\" y=\"0pt\" w=\"400pt\" h=\"200pt\"/></pageArea></pageSet>" +
            $"<subform name=\"A\"><field name=\"{upper}\"><ui><passwordEdit/></ui>{bind}</field></subform>" +
            $"<subform name=\"B\"><field name=\"{lower}\"><ui><{(lowerIsSecret ? "passwordEdit" : "textEdit")}/></ui>{bind}</field></subform>" +
            "</subform></template>";
        var data = shared ? $"<Code>{stored}</Code>" : $"<A><Pin>{stored}</Pin></A><B><Note/></B>";
        var datasets =
            "<xfa:datasets xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\"><xfa:data>" +
            $"<form1>{data}</form1></xfa:data></xfa:datasets>";

        string Field(string name, bool secret, string value) =>
            $"/FT /Tx {(secret ? $"/Ff {Password} " : "")}/T ({name}) /F 4" + (value.Length > 0 ? $" /V ({value})" : "");
        return WriteForm(
            [
                $"/Rect [50 130 350 160] {Field(UpperName(shared), true, stored)}",
                $"/Rect [50 40 350 70] {Field(LowerName(shared), lowerIsSecret, shared ? stored : "")}",
            ],
            acroForm: "/XFA [(preamble) 7 0 R (template) 8 0 R (datasets) 9 0 R (postamble) 10 0 R]",
            extra:
            [
                RawPdf.Stream("", "<xdp:xdp xmlns:xdp=\"http://ns.adobe.com/xdp/\">"),
                RawPdf.Stream("", template),
                RawPdf.Stream("", datasets),
                RawPdf.Stream("", "</xdp:xdp>"),
            ]);
    }

    private static string UpperName(bool shared) => shared ? "form1[0].A[0].Code[0]" : "form1[0].A[0].Pin[0]";

    private static string LowerName(bool shared) => shared ? "form1[0].B[0].Code[0]" : "form1[0].B[0].Note[0]";

    /// <summary>Данные XFA сохранённого файла: значение узла <paramref name="node"/>; null — узла нет.</summary>
    private static string? DataNode(string path, string node)
    {
        var packet = XfaPackets.Read(path, null, "datasets") ?? throw new InvalidOperationException("В файле нет данных XFA.");
        var data = System.Xml.Linq.XDocument.Parse(System.Text.Encoding.UTF8.GetString(packet));
        return data.Descendants(node).SingleOrDefault()?.Value;
    }

    /// <summary>
    /// Всё, что лежит в файле: его байты как есть и те же объекты с
    /// распакованными потоками — искать то, чего в файле быть не должно.
    /// </summary>
    private static string Everything(string path)
    {
        var unpacked = Beside(path, "unpacked-" + Path.GetFileName(path));
        using (var doc = mupdf.mupdf.pdf_open_document(path))
        using (var options = new mupdf.PdfWriteOptions())
        {
            mupdf.mupdf.pdf_parse_write_options(options, "decompress");
            mupdf.mupdf.pdf_save_document(doc, unpacked, options);
        }
        return System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(path)) +
               System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(unpacked));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Typed_Password_Does_Not_Reach_The_Data_Of_A_Combined_Form(bool incremental)
    {
        var path = WriteHybrid(lowerIsSecret: false, shared: false);
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.Equal(3, await doc.GetFormTypeAsync(None));
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, Secret);
            await doc.FormClickAsync(0, 0, FieldX, LowerY, None);
            await TypeAsync(doc, "open");
            await doc.SaveCurrentAsync(saved, incremental, None);
        }

        Assert.DoesNotContain(Secret, Everything(saved));
        Assert.Equal("", DataNode(saved, "Pin"));
        // Обычное поле рядом записано — и полем, и в данные.
        Assert.Equal("open", DataNode(saved, "Note"));
        await using var again = await _engine.OpenAsync(saved, null, None);
        Assert.Equal("open", await ValueAsync(again, LowerName(shared: false)));
    }

    [Fact]
    public async Task A_Password_Kept_In_A_File_Leaves_Its_Data_Too_Once_Replaced()
    {
        // Файл другой программы, сохранившей пароль. Новый пароль в файл не
        // идёт, и прежний в данных не остаётся: иначе Adobe Reader показал бы
        // его как действующий, а остальные программы — пустое поле.
        var path = WriteHybrid(lowerIsSecret: false, shared: false, stored: "Former9");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, Secret);
            await doc.SaveCurrentAsync(saved, None);
        }

        Assert.Null(FieldText(saved, "V"));
        Assert.Equal("", DataNode(saved, "Pin"));
        Assert.DoesNotContain(Secret, Everything(saved));
        Assert.DoesNotContain("Former9", Everything(saved));
    }

    [Fact]
    public async Task A_Password_Shared_By_Two_Fields_Is_Hidden_In_Both()
    {
        var path = WriteHybrid(lowerIsSecret: true, shared: true);
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, Secret);
            await doc.FormKillFocusAsync(None);

            // Второе поле того же узла данных получило пароль — и тоже звёздочками.
            var (width, height) = await PaperInkAsync(doc, LowerY);
            Assert.InRange(width, 28, 36);
            Assert.InRange(height, 2, 5);
            await doc.SaveCurrentAsync(saved, None);
        }

        Assert.DoesNotContain(Secret, Everything(saved));
        Assert.Equal("", DataNode(saved, "Code"));
        await using var again = await _engine.OpenAsync(saved, null, None);
        Assert.Equal((0, 0), await PaperInkAsync(again, UpperY));
        Assert.Equal((0, 0), await PaperInkAsync(again, LowerY));
    }

    [Fact]
    public async Task A_Password_Does_Not_Spill_Into_An_Ordinary_Field_With_The_Same_Data()
    {
        // Пароль и обычное поле привязаны к одному узлу данных. Набранный
        // пароль не должен встать буквами в обычное поле — ни на экране, ни в файле.
        var path = WriteHybrid(lowerIsSecret: false, shared: true, stored: "kept");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, Secret);
            await doc.FormKillFocusAsync(None);

            Assert.Equal("kept", await ValueAsync(doc, LowerName(shared: true)));
            await doc.SaveCurrentAsync(saved, None);
        }

        Assert.DoesNotContain(Secret, Everything(saved));
        // Узел хранит значение обычного поля: пароль его не трогает.
        Assert.Equal("kept", DataNode(saved, "Code"));
        await using var again = await _engine.OpenAsync(saved, null, None);
        Assert.Equal("kept", await ValueAsync(again, LowerName(shared: true)));
    }

    // ----- Шрифт набранного -----

    // Кириллицу и греческий движок пишет в поле шрифтами «Helvetica с другими
    // буквами»: самого шрифта в файле нет, а буквы названы именами, которых
    // другие программы не знают («Acyrillic», «Omegagreek»), — там вместо таких
    // букв пусто. В файл шрифт идёт целиком, с именами букв как в нём самом.
    private const string TwoScripts = "Привет, Ёжик! Ωμέγα";

    /// <summary>
    /// Шрифты с собственным набором букв в виде первого поля первой страницы:
    /// имена букв, которых нет в шрифте, приложенном к файлу; null — шрифт не
    /// приложен.
    /// </summary>
    private static Dictionary<string, string[]?> LookFonts(string path)
    {
        using var doc = mupdf.mupdf.pdf_open_document(path);
        var field = mupdf.mupdf.pdf_array_get(
            mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_lookup_page_obj(doc, 0), "Annots"), 0);
        var fonts = mupdf.mupdf.pdf_dict_getp(field, "AP/N/Resources/Font");
        var result = new Dictionary<string, string[]?>();
        for (var i = 0; i < mupdf.mupdf.pdf_dict_len(fonts); i++)
        {
            var font = mupdf.mupdf.pdf_dict_get_val(fonts, i);
            var letters = mupdf.mupdf.pdf_dict_getp(font, "Encoding/Differences");
            if (mupdf.mupdf.pdf_is_array(letters) == 0)
                continue;
            var name = mupdf.mupdf.pdf_to_name(mupdf.mupdf.pdf_dict_get_key(fonts, i));
            var file = mupdf.mupdf.pdf_dict_getp(font, "FontDescriptor/FontFile3");
            if (mupdf.mupdf.pdf_is_stream(file) == 0)
            {
                result[name] = null;
                continue;
            }
            Assert.Equal("Type1C", mupdf.mupdf.pdf_to_name(mupdf.mupdf.pdf_dict_gets(file, "Subtype")));
            using var data = mupdf.mupdf.pdf_load_stream(file);
            using var attached = mupdf.mupdf.fz_new_font_from_buffer("attached", data, 0, 0);
            var known = Enumerable.Range(0, attached.m_internal.glyph_count).Select(attached.fz_get_glyph_name2).ToHashSet();
            result[name] = Enumerable.Range(0, mupdf.mupdf.pdf_array_len(letters))
                .Select(n => mupdf.mupdf.pdf_array_get(letters, n))
                .Where(n => mupdf.mupdf.pdf_is_name(n) != 0)
                .Select(n => mupdf.mupdf.pdf_to_name(n))
                .Where(n => !known.Contains(n)).ToArray();
        }
        return result;
    }

    /// <summary>Оба шрифта набранного приложены к файлу, и каждая буква в них находится по имени.</summary>
    private static void AssertBothFontsCame(string path)
    {
        var fonts = LookFonts(path);
        Assert.Equal(2, fonts.Count);
        Assert.All(fonts, font =>
        {
            Assert.True(font.Value != null, $"шрифт {font.Key} к файлу не приложен");
            Assert.Empty(font.Value!);
        });
    }

    /// <summary>Текст первой страницы вместе с написанным в полях — как его читает программа просмотра.</summary>
    private static string TextWithFields(string path)
    {
        using var doc = mupdf.mupdf.fz_open_document(path);
        using var page = mupdf.mupdf.fz_load_page(doc, 0);
        using var text = new mupdf.FzStextPage(mupdf.mupdf.fz_bound_page(page));
        using var options = new mupdf.FzStextOptions();
        using (var device = mupdf.mupdf.fz_new_stext_device(text, options))
        {
            using var cookie = new mupdf.FzCookie();
            mupdf.mupdf.fz_run_page(page, device, new mupdf.FzMatrix(), cookie);
            mupdf.mupdf.fz_close_device(device);
        }
        using var buffer = mupdf.mupdf.fz_new_buffer_from_stext_page(text);
        return System.Text.Encoding.UTF8.GetString(MuPDF.NET.Utils.BinFromBuffer(buffer));
    }

    private static async Task<byte[]> PaperPictureAsync(IPdfDocumentHandle doc) =>
        (await doc.RenderPageForPrintAsync(0, 800, 400, 0, PrintContentOptions.Default, None)).Bgra;

    [Theory]
    [InlineData("Helv", false)]
    [InlineData("Helv", true)]
    [InlineData("TiRo", false)]
    [InlineData("Cour", false)]
    public async Task Cyrillic_And_Greek_Typed_Into_A_Field_Bring_Their_Font_Into_The_File(string fieldFont, bool incremental)
    {
        var path = WriteTwoFields($"/FT /Tx /T (text) /F 4 /DA (/{fieldFont} 12 Tf 0 g)", "/FT /Tx /T (other) /F 4");
        var saved = Beside(path, "saved.pdf");
        byte[] shown;
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, TwoScripts);
            await doc.FormKillFocusAsync(None);
            shown = await PaperPictureAsync(doc);
            await doc.SaveCurrentAsync(saved, incremental, None);
            // Открытый документ запись не меняет.
            Assert.Equal(shown, await PaperPictureAsync(doc));
        }

        AssertBothFontsCame(saved);
        // Картинка и текст — те же, что до записи.
        await using var again = await _engine.OpenAsync(saved, null, None);
        Assert.Equal(shown, await PaperPictureAsync(again));
        Assert.Contains(TwoScripts, TextWithFields(saved));
    }

    [Fact]
    public async Task Cyrillic_Typed_Into_A_Field_Keeps_Its_Font_On_A_Page_Put_Into_Another_Document()
    {
        var path = WriteTwoFields("/FT /Tx /T (text) /F 4", "/FT /Tx /T (other) /F 4");
        var assembled = Beside(path, "assembled.pdf");
        byte[] shown;
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, TwoScripts);
            await doc.FormKillFocusAsync(None);
            shown = await PaperPictureAsync(doc);
            await _engine.ComposeAsync([new ComposedPage(doc, 0, 0, [])], assembled, None);
        }

        AssertBothFontsCame(assembled);
        await using var again = await _engine.OpenAsync(assembled, null, None);
        Assert.Equal(shown, await PaperPictureAsync(again));
        Assert.Contains(TwoScripts, TextWithFields(assembled));
    }

    [Fact]
    public async Task A_Font_Left_Without_Text_Is_Not_Brought_Into_The_File()
    {
        // Набрали не в той раскладке и исправили: шрифт для кириллицы движок
        // уже завёл, но им ничего не написано — тащить его в файл незачем.
        var path = WriteTwoFields("/FT /Tx /T (text) /F 4", "/FT /Tx /T (other) /F 4");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, "Руддщ");
            await doc.FormKillFocusAsync(None);
            await PaperPictureAsync(doc);
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            for (var i = 0; i < 5; i++)
                await doc.FormCharAsync('\b', None);
            await TypeAsync(doc, "Hello");
            await doc.FormKillFocusAsync(None);
            await doc.SaveCurrentAsync(saved, true, None);
        }

        Assert.Equal("Hello", FieldText(saved, "V"));
        Assert.DoesNotContain("FontFile", Everything(saved));
    }

    /// <summary>Файл, заполненный движком без программы: шрифты набранного к нему не приложены.</summary>
    private static string WriteFilledElsewhere()
    {
        var path = WriteTwoFields("/FT /Tx /T (text) /F 4", "/FT /Tx /T (other) /F 4");
        var filled = Beside(path, "filled.pdf");
        using var doc = mupdf.mupdf.pdf_open_document(path);
        using var page = mupdf.mupdf.pdf_load_page(doc, 0);
        mupdf.mupdf.pdf_set_text_field_value(mupdf.mupdf.pdf_first_widget(page), TwoScripts);
        mupdf.mupdf.pdf_update_page(page);
        using var options = new mupdf.PdfWriteOptions();
        mupdf.mupdf.pdf_save_document(doc, filled, options);
        return filled;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_File_Filled_Without_Its_Fonts_Gets_Them_Only_Where_It_Is_Typed_Anew(bool incremental)
    {
        var path = WriteFilledElsewhere();
        Assert.All(LookFonts(path).Values, Assert.Null);
        var untouched = Beside(path, "untouched.pdf");
        var retyped = Beside(path, "retyped.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, LowerY, None);
            await TypeAsync(doc, "abc");
            await doc.FormKillFocusAsync(None);
            await doc.SaveCurrentAsync(untouched, incremental, None);

            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await TypeAsync(doc, "!");
            await doc.FormKillFocusAsync(None);
            await doc.SaveCurrentAsync(retyped, incremental, None);
        }

        // Того, чего не меняла, программа не трогает — в том числе шрифтов.
        var kept = LookFonts(untouched);
        Assert.Equal(2, kept.Count);
        Assert.All(kept.Values, Assert.Null);
        AssertBothFontsCame(retyped);
        await using var again = await _engine.OpenAsync(retyped, null, None);
        Assert.Equal("abc", await ValueAsync(again, "other"));
        Assert.Equal(TwoScripts + "!", await ValueAsync(again, "text"));
    }

    [Fact]
    public async Task A_Font_With_Letters_Of_Its_Own_That_The_Engine_Did_Not_Make_Stays_As_It_Is()
    {
        // Чужой шрифт без программы, буквы названы общепринятыми именами: его
        // показывает шрифт той программы, которая открыла файл.
        var path = WriteForm(
            ["/Rect [50 130 350 160] /FT /Tx /T (text) /F 4 /V (abc) /AP << /N 6 0 R >>"],
            extra:
            [
                RawPdf.Stream("/Type /XObject /Subtype /Form /BBox [0 0 300 30] /Resources << /Font << /F1 7 0 R >> >>",
                    "BT /F1 12 Tf 2 10 Td (abc) Tj ET"),
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica " +
                "/Encoding << /BaseEncoding /WinAnsiEncoding /Differences [128 /Euro /bullet] >> >>",
            ]);
        var assembled = Beside(path, "assembled.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
            await _engine.ComposeAsync([new ComposedPage(doc, 0, 0, [])], assembled, None);

        Assert.Equal([null], LookFonts(assembled).Values);
    }

    // ----- Текст со знаками вне обычных наборов и поля со своим стилем -----

    // Латиницу, греческий и кириллицу движок пишет в поле сам и размер к полю
    // подбирает. Текст с любым другим знаком («Ł», «№») он верстает как абзац:
    // размер — по высоте поля, а не вошедшее в строку уходит на следующую,
    // под рамку. Так же свёрстано поле со своим стилем (/DS).
    private const string PolishLine = "Łukasz Kowalczyk, ul. Długa 15, 80-831 Gdańsk, Polska, tel. 123 456 789";
    private const string PlainLine = "Lukasz Kowalczyk, ul. Dluga 15, 80-831 Gdansk, Polska, tel. 123 456 789";
    private const string AnySize = "/DA (/Helv 0 Tf 0 g)";

    /// <summary>
    /// Написанное в прямоугольнике страницы на бумаге (без подсветки полей и
    /// курсора): края от первой до последней тёмной точки, пункты, y сверху.
    /// </summary>
    private static async Task<(double Left, double Top, double Right, double Bottom)> PaperInkBoxAsync(
        IPdfDocumentHandle doc, double x0, double y0, double x1, double y1)
    {
        var image = await doc.RenderPageForPrintAsync(0, 800, 400, 0, PrintContentOptions.Default, None);
        int left = int.MaxValue, right = -1, top = int.MaxValue, bottom = -1;
        for (var y = (int)(y0 * 2); y < (int)(y1 * 2); y++)
        for (var x = (int)(x0 * 2); x < (int)(x1 * 2); x++)
        {
            var i = y * image.Stride + x * 4;
            if (image.Bgra[i] > 110 || image.Bgra[i + 1] > 110 || image.Bgra[i + 2] > 110)
                continue;
            (left, right) = (Math.Min(left, x), Math.Max(right, x));
            (top, bottom) = (Math.Min(top, y), Math.Max(bottom, y));
        }
        Assert.True(right >= 0, "в прямоугольнике пусто");
        return (left / 2.0, top / 2.0, (right + 1) / 2.0, (bottom + 1) / 2.0);
    }

    /// <summary>Строка PDF с любыми знаками (UTF-16).</summary>
    private static string Unicode(string text) =>
        "<FEFF" + Convert.ToHexString(System.Text.Encoding.BigEndianUnicode.GetBytes(text)) + ">";

    private async Task FillAsync(IPdfDocumentHandle doc, double y, string text)
    {
        await doc.FormClickAsync(0, 0, FieldX, y, None);
        await TypeAsync(doc, text);
        await doc.FormKillFocusAsync(None);
    }

    [Fact]
    public async Task A_Long_Text_With_A_Letter_Beyond_The_Common_Sets_Shrinks_To_Its_Field_Like_Any_Other()
    {
        var path = WriteTwoFields($"/FT /Tx /T (text) /F 4 {AnySize}", $"/FT /Tx /T (other) /F 4 {AnySize}");
        var saved = Beside(path, "saved.pdf");
        byte[] shown;
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await FillAsync(doc, UpperY, PolishLine);
            await FillAsync(doc, LowerY, PlainLine);

            // Строка видна целиком — такой же ширины и высоты, что и без «Ł».
            var (width, height) = await PaperInkAsync(doc, UpperY);
            var usual = await PaperInkAsync(doc, LowerY);
            Assert.InRange(width, usual.Width * 0.93, usual.Width * 1.02);
            Assert.InRange(height, usual.Height * 0.85, usual.Height * 1.2);

            shown = await PaperPictureAsync(doc);
            await doc.SaveCurrentAsync(saved, None);
        }

        // В файле то же, что на экране, а размер поле по-прежнему подбирает само.
        await using var again = await _engine.OpenAsync(saved, null, None);
        Assert.Equal(shown, await PaperPictureAsync(again));
        Assert.Equal("/Helv 0 Tf 0 g", FieldText(saved, "DA"));
        Assert.Contains(PolishLine, TextWithFields(saved));
    }

    [Fact]
    public async Task A_Short_Text_With_Such_A_Letter_Is_As_Large_As_Any_Other()
    {
        var path = WriteTwoFields($"/FT /Tx /T (text) /F 4 {AnySize}", $"/FT /Tx /T (other) /F 4 {AnySize}");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await FillAsync(doc, UpperY, "Łukasz");
        await FillAsync(doc, LowerY, "Lukasz");

        var (width, height) = await PaperInkAsync(doc, UpperY);
        var usual = await PaperInkAsync(doc, LowerY);
        Assert.InRange(width, usual.Width * 0.97, usual.Width * 1.03);
        Assert.InRange(height, usual.Height * 0.95, usual.Height * 1.05);
    }

    [Fact]
    public async Task A_Text_With_Such_A_Letter_Fits_A_Field_Turned_On_Its_Side()
    {
        // Два узких высоких поля, текст в них идёт снизу вверх.
        const string turned = "/FT /Tx /F 4 /MK << /R 90 >> " + AnySize;
        var path = WriteForm([$"/Rect [50 20 80 180] /T (text) {turned}", $"/Rect [150 20 180 180] /T (other) {turned}"]);
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.FormClickAsync(0, 0, 65, 100, None);
        await TypeAsync(doc, "Łukasz Kowalczyk, ul. Długa 15, Gdańsk");
        await doc.FormClickAsync(0, 0, 165, 100, None);
        await TypeAsync(doc, "Lukasz Kowalczyk, ul. Dluga 15, Gdansk");
        await doc.FormKillFocusAsync(None);

        var text = await PaperInkBoxAsync(doc, 51, 21, 79, 179);
        var usual = await PaperInkBoxAsync(doc, 151, 21, 179, 179);
        Assert.InRange(text.Bottom - text.Top, (usual.Bottom - usual.Top) * 0.93, (usual.Bottom - usual.Top) * 1.02);
        Assert.InRange(text.Right - text.Left, (usual.Right - usual.Left) * 0.85, (usual.Right - usual.Left) * 1.2);
    }

    [Fact]
    public async Task A_Text_With_Such_A_Letter_Stands_In_A_Field_Of_Cells_As_In_A_Plain_One()
    {
        // По клеткам движок расставляет только обычный текст; такой встаёт
        // в поле строкой — того же размера и на том же месте, что в поле без клеток.
        var path = WriteTwoFields($"/FT /Tx /T (text) /F 4 /Ff 16777216 /MaxLen 10 {AnySize}", $"/FT /Tx /T (other) /F 4 {AnySize}");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await FillAsync(doc, UpperY, "ŁÓDŹ 12345");
        await FillAsync(doc, LowerY, "ŁÓDŹ 12345");

        var text = await PaperInkBoxAsync(doc, 52, UpperY - 14, 348, UpperY + 14);
        var usual = await PaperInkBoxAsync(doc, 52, LowerY - 14, 348, LowerY + 14);
        Assert.Equal(usual.Right - usual.Left, text.Right - text.Left, 1.0);
        Assert.Equal(usual.Top - LowerY, text.Top - UpperY, 1.0);
        Assert.Equal(usual.Bottom - LowerY, text.Bottom - UpperY, 1.0);
    }

    [Fact]
    public async Task A_Long_Drop_Down_Choice_With_Such_A_Letter_Fits_Its_Field_Too()
    {
        var path = WriteTwoFields(
            $"/FT /Ch /Ff 131072 /T (list) /F 4 {AnySize} /Opt [[(a) (-)] [(b) {Unicode(PolishLine)}]]",
            $"/FT /Ch /Ff 131072 /T (other) /F 4 {AnySize} /Opt [[(a) (-)] [(b) ({PlainLine})]]");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.SetFormComboSelectionAsync(0, 0, FieldX, UpperY, 1, None);
        await doc.SetFormComboSelectionAsync(0, 0, FieldX, LowerY, 1, None);
        await doc.FormKillFocusAsync(None);

        var (width, height) = await PaperInkAsync(doc, UpperY);
        var usual = await PaperInkAsync(doc, LowerY);
        Assert.InRange(width, usual.Width * 0.93, usual.Width * 1.02);
        Assert.InRange(height, usual.Height * 0.85, usual.Height * 1.2);
    }

    // Строки списка с таким знаком в поле [50 40 350 160] идут сверху через
    // 14,4 пт: середина строки k — у 49,2 + 14,4·k пунктов от верха страницы.
    private static double ParagraphLineY(int line) => 49.2 + 14.4 * line;

    private static string Items(params string[] names) => string.Join(" ", names.Select(Unicode));

    [Fact]
    public async Task The_Chosen_Line_Of_A_List_With_Such_A_Letter_Is_Marked()
    {
        // Во втором пункте «ffi»: эти три буквы MuPDF рисует одним знаком.
        var path = WriteTallField($"/FT /Ch /T (city) /Opt [{Items("Łódź", "Biuro (office)", "Kraków", "Warszawa")}]");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 2, None);
            await doc.FormKillFocusAsync(None);

            Assert.True(IsMarked(await PaperAsync(doc, 300, ParagraphLineY(2))), "выбранная строка должна быть отмечена");
            Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, ParagraphLineY(1)));
            Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, ParagraphLineY(3)));
            await doc.SaveCurrentAsync(saved, None);
        }

        await using var again = await _engine.OpenAsync(saved, null, None);
        Assert.Equal("Kraków", await ValueAsync(again, "city"));
        Assert.True(IsMarked(await PaperAsync(again, 300, ParagraphLineY(2))), "отметка должна дойти до файла");
        Assert.Equal((255, 255, 255), await PaperAsync(again, 300, ParagraphLineY(0)));
    }

    [Fact]
    public async Task A_Long_Item_With_Such_A_Letter_Wrapped_Onto_Two_Lines_Does_Not_Shift_The_Mark()
    {
        var path = WriteTallField($"/FT /Ch /T (item) /Opt [{Items(PolishLine, "Poznań", "Wrocław")}]");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));

        await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 1, None);
        await doc.FormKillFocusAsync(None);

        Assert.True(IsMarked(await PaperAsync(doc, 300, ParagraphLineY(2))), "отмечена третья строка — второй пункт");
        Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, ParagraphLineY(1)));
        Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, ParagraphLineY(3)));
    }

    [Fact]
    public async Task An_Empty_Item_In_Such_A_List_Does_Not_Shift_The_Mark()
    {
        // Пустой пункт — строка, в которой ничего не нарисовано.
        var path = WriteTallField($"/FT /Ch /T (city) /Opt [{Items("Łódź", "", "Gdańsk", "Kraków")}]");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));

        await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 3, None);
        await doc.FormKillFocusAsync(None);

        Assert.True(IsMarked(await PaperAsync(doc, 300, ParagraphLineY(3))), "отмечена четвёртая строка");
        Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, ParagraphLineY(2)));
        Assert.Equal((255, 255, 255), await PaperAsync(doc, 300, ParagraphLineY(4)));
    }

    [Fact]
    public async Task A_Line_With_Such_A_Letter_Chosen_Below_The_Visible_Part_Comes_Into_View()
    {
        var names = Items([.. Enumerable.Range(1, 20).Select(i => $"Pozycja № {i}")]);
        var path = WriteTallField($"/FT /Ch /T (item) /Opt [{names}]");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.SetFormComboSelectionAsync(0, 0, FieldX, 100, 15, None);
            await doc.FormKillFocusAsync(None);
            await doc.SaveCurrentAsync(saved, None);
        }

        await using var again = await _engine.OpenAsync(saved, null, None);
        // В поле помещается восемь строк: выбранная шестнадцатая — последняя из них.
        Assert.True(IsMarked(await PaperAsync(again, 300, ParagraphLineY(7))), "выбранная строка должна быть видна и отмечена");
        Assert.Equal([8], FieldNumbers(saved, "TI") ?? []);
    }

    [Fact]
    public async Task A_Text_In_A_Field_With_A_Style_Of_Its_Own_Stands_In_The_Middle_Whatever_The_Size_Entry()
    {
        const string style = "/DS (font: Helvetica 12pt; color:#000000)";
        var path = WriteTwoFields($"/FT /Tx /T (text) /F 4 {AnySize} {style}", $"/FT /Tx /T (other) /F 4 /DA (/Helv 12 Tf 0 g) {style}");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await FillAsync(doc, UpperY, "Hxg");
        await FillAsync(doc, LowerY, "Hxg");

        // Поля одной высоты: буквы стоят в них на одной высоте и одного размера.
        var text = await PaperInkBoxAsync(doc, 52, UpperY - 14, 348, UpperY + 14);
        var usual = await PaperInkBoxAsync(doc, 52, LowerY - 14, 348, LowerY + 14);
        Assert.InRange(text.Top - UpperY, usual.Top - LowerY - 0.75, usual.Top - LowerY + 0.75);
        Assert.InRange(text.Bottom - UpperY, usual.Bottom - LowerY - 0.75, usual.Bottom - LowerY + 0.75);
    }

    private const string Formatted =
        "<?xml version=\"1.0\"?><body xmlns=\"http://www.w3.org/1999/xhtml\">" +
        "<p style=\"font-family:Helvetica;font-size:12pt\">Old <span style=\"font-weight:bold\">text</span></p></body>";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Typed_Text_Takes_The_Place_Of_A_Formatted_Value(bool onTwoPlaces)
    {
        // Поле с форматированным текстом хранит его дважды: значением и
        // разметкой. Разметка, оставшаяся от прежнего значения, заслоняла бы
        // набранное — и здесь, и в другой программе.
        var field = $"/FT /Tx /T (text) /Ff 33554432 /V (Old text) /RV ({Formatted}) /DS (font: Helvetica 12pt)";
        var path = onTwoPlaces ? WriteFieldTwice(field) : WriteTwoFields(field + " /F 4", "/FT /Tx /T (other) /F 4");
        var saved = Beside(path, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, FieldX, UpperY, None);
            await doc.FormKeyDownAsync(0x23, false, None); // End
            await TypeAsync(doc, " and some new words");
            await doc.FormKillFocusAsync(None);

            Assert.Equal("Old text and some new words", await ValueAsync(doc, "text"));
            // «Old text» — около 45 пунктов; с набранным — втрое шире.
            Assert.InRange((await PaperInkAsync(doc, UpperY)).Width, 120, 190);
            await doc.SaveCurrentAsync(saved, None);
        }

        Assert.Equal("Old text and some new words", FieldText(saved, "V"));
        Assert.Null(FieldText(saved, "RV"));
        Assert.Contains("Old text and some new words", TextWithFields(saved));
    }
}
