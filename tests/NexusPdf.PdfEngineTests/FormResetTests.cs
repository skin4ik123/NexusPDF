using NexusPdf.Application;
using NexusPdf.FormScripts;
using NexusPdf.Pdf.Abstractions;
using MuDocument = MuPDF.NET.Document;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Кнопка «Очистить форму» без скрипта (действие /ResetForm): поля
/// возвращаются к значениям по умолчанию (/DV), а у которых их нет —
/// пустеют. Список полей в действии ограничивает сброс ими, а с флагом
/// Include/Exclude — наоборот, сбрасывает все, кроме них.
/// </summary>
public sealed class FormResetTests : IAsyncLifetime
{
    private const int Tab = 0x09, Down = 0x28, End = 0x23;

    private static readonly CancellationToken None = CancellationToken.None;

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull(new JintFormScriptRuntimeFactory(() => true));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>
    /// Страница 400×300. По порядку: текстовое поле «a» [20 250 200 270]
    /// (по умолчанию «start»), текстовое «b» [20 210 200 230] без значения по
    /// умолчанию, флажок «c» [20 170 40 190] (по умолчанию снят), список «l»
    /// [20 100 200 160] из one, two, three (по умолчанию two) и кнопка «r»
    /// [250 20 350 50] с действием <paramref name="action"/>.
    /// </summary>
    private static string WriteForm(string action, string a = "/DV (start) /V (start)") => RawPdf.Write(
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R 6 0 R 7 0 R 8 0 R 9 0 R] /DA (/Helv 12 Tf 0 g) " +
        "/DR << /Font << /Helv 4 0 R >> >> >> >>",
        "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 400 300] >>",
        "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [5 0 R 6 0 R 7 0 R 8 0 R 9 0 R] >>",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        $"<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [20 250 200 270] /F 4 /FT /Tx /T (a) {a} >>",
        "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [20 210 200 230] /F 4 /FT /Tx /T (b) >>",
        "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [20 170 40 190] /F 4 /FT /Btn /T (c) /V /Off /AS /Off /DV /Off " +
        "/AP << /N << /Yes 10 0 R /Off 11 0 R >> >> >>",
        "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [20 100 200 160] /F 4 /FT /Ch /T (l) /Opt [(one) (two) (three)] " +
        "/DV (two) /V (two) >>",
        $"<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [250 20 350 50] /F 4 /FT /Btn /Ff 65536 /T (r) /A {action} >>",
        RawPdf.Form("0 0 20 20 re f"),
        RawPdf.Form(" "));

    /// <summary>Всё поменять: «a» — changed, «b» — x, флажок отметить, в списке — three.</summary>
    private static async Task FillAsync(IPdfDocumentHandle doc, string a = "changed")
    {
        await doc.FormClickAsync(0, 0, 110, 40, None);
        await doc.FormKeyDownAsync(End, false, None);
        for (var i = 0; i < 10; i++)
            await doc.FormCharAsync('\b', None);
        foreach (var c in a)
            await doc.FormCharAsync(c, None);
        await doc.FormKeyDownAsync(Tab, false, None);
        await doc.FormCharAsync('x', None);
        await doc.FormKeyDownAsync(Tab, false, None);
        await doc.FormCharAsync(' ', None);
        await doc.FormKeyDownAsync(Tab, false, None);
        await doc.FormKeyDownAsync(Down, false, None);
    }

    private static Task PressResetAsync(IPdfDocumentHandle doc) => doc.FormClickAsync(0, 0, 300, 265, None);

    /// <summary>Значения полей «a», «b», «c», «l»; null — пусто или отметка снята.</summary>
    private static async Task<(string?, string?, string?, string?)> ValuesAsync(IPdfDocumentHandle doc)
    {
        var values = await doc.GetFormFieldValuesAsync(0, None);
        string? Of(string name) => values.FirstOrDefault(v => v.Name == name)?.Value;
        return (Of("a"), Of("b"), Of("c"), Of("l"));
    }

    private async Task<IPdfDocumentHandle> OpenFilledAsync(string path)
    {
        var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await FillAsync(doc);
        Assert.Equal(("changed", "x", "Yes", "three"), await ValuesAsync(doc));
        return doc;
    }

    [Theory]
    [InlineData("<< /S /ResetForm >>")]
    // Сброс — не первое действие кнопки, а следующее за ним (/Next).
    [InlineData("<< /S /Named /N /NextPage /Next << /S /ResetForm >> >>")]
    public async Task The_Reset_Button_Puts_Every_Field_Back_To_Its_Default(string action)
    {
        await using var doc = await OpenFilledAsync(WriteForm(action));

        await PressResetAsync(doc);

        Assert.Equal(("start", null, null, "two"), await ValuesAsync(doc));
    }

    [Theory]
    [InlineData("", "start", "x", "Yes", "two")]
    [InlineData("/Flags 1", "changed", null, null, "three")]
    public async Task The_Fields_Named_In_The_Action_Are_Reset_Alone_Or_Spared(
        string flags, string? a, string? b, string? c, string? l)
    {
        // Поля названы по-разному: «a» — именем, список — ссылкой на сам объект.
        // Без флага сбрасываются только они; с флагом — все, кроме них.
        await using var doc = await OpenFilledAsync(WriteForm($"<< /S /ResetForm /Fields [(a) 8 0 R] {flags} >>"));

        await PressResetAsync(doc);

        Assert.Equal((a, b, c, l), await ValuesAsync(doc));
    }

    /// <summary>
    /// Итог «t» = «a» + «b» считается скриптом (/CO). После сброса слагаемые
    /// снова 1 и 2, а итог — их сумма, как у Acrobat, а не пустое поле:
    /// у итога нет значения по умолчанию.
    /// </summary>
    [Fact]
    public async Task After_A_Reset_The_Totals_Are_Calculated_Again()
    {
        var path = RawPdf.Write(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R 6 0 R 7 0 R 8 0 R] /CO [7 0 R] " +
            "/DA (/Helv 12 Tf 0 g) /DR << /Font << /Helv 4 0 R >> >> >> >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 400 300] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [5 0 R 6 0 R 7 0 R 8 0 R] >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [20 250 200 270] /F 4 /FT /Tx /T (a) /DV (1) /V (1) >>",
            "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [20 210 200 230] /F 4 /FT /Tx /T (b) /DV (2) /V (2) >>",
            "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [20 170 200 190] /F 4 /FT /Tx /T (t) /V (3) " +
            "/AA << /C << /S /JavaScript /JS (AFSimple_Calculate\\(\"SUM\", new Array\\(\"a\", \"b\"\\)\\);) >> >> >>",
            "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [250 20 350 50] /F 4 /FT /Btn /Ff 65536 /T (r) " +
            "/A << /S /ResetForm >> >>");
        await using var doc = await _engine.OpenAsync(path, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        await doc.FormClickAsync(0, 0, 110, 40, None);
        await doc.FormKeyDownAsync(End, false, None);
        await doc.FormCharAsync('\b', None);
        foreach (var c in "10")
            await doc.FormCharAsync(c, None);
        await doc.FormKeyDownAsync(Tab, false, None);
        Assert.Equal(("10", "2", "12"), await TotalsAsync(doc));

        await PressResetAsync(doc);

        Assert.Equal(("1", "2", "3"), await TotalsAsync(doc));
    }

    private static async Task<(string?, string?, string?)> TotalsAsync(IPdfDocumentHandle doc)
    {
        var values = await doc.GetFormFieldValuesAsync(0, None);
        string? Of(string name) => values.FirstOrDefault(v => v.Name == name)?.Value;
        return (Of("a"), Of("b"), Of("t"));
    }

    [Fact]
    public async Task A_Reset_Number_Is_Saved_As_Its_Default_And_Not_As_The_Number_Typed_Before()
    {
        // Поле с форматом числа хранит набранное отдельно от показанного
        // («1234.5» при «$1,234.50» на экране) и пишет набранное в файл.
        // После сброса в файл должно уйти значение по умолчанию.
        const string format = "/AA << /F << /S /JavaScript /JS (AFNumber_Format\\(2, 0, 0, 0, \"$\", true\\);) >> " +
                              "/K << /S /JavaScript /JS (AFNumber_Keystroke\\(2, 0, 0, 0, \"$\", true\\);) >> >>";
        var path = WriteForm("<< /S /ResetForm >>", "/DV (5) /V (5) " + format);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "reset.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, None);
        await using (document)
        {
            var doc = document.PrimaryHandle;
            Assert.True(await doc.InitFormsAsync(None));
            await FillAsync(doc, "1234.5");
            await doc.FormKillFocusAsync(None);
            Assert.Equal("$1,234.50", (await ValuesAsync(doc)).Item1);

            await PressResetAsync(doc);
            await doc.FormKillFocusAsync(None);
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, None);
        }

        using var mu = new MuDocument(target);
        Assert.Equal(("string", "5"), mu.XrefGetKey(5, "V"));
    }
}
