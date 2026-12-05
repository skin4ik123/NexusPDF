using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Поля формы, уехавшие со страницами в другой файл (извлечение страниц,
/// вставка страниц из другой формы), остаются полями: заполняются здесь и в
/// других программах, группа переключателей — группа, поле на двух
/// перенесённых страницах — одно поле. Совпавшее имя поля переименовывается:
/// иначе два разных поля стали бы одним.
/// </summary>
public sealed class ComposedFormTests : IAsyncLifetime
{
    private const int End = 0x23;

    private static readonly CancellationToken None = CancellationToken.None;

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>
    /// Две страницы 400×200. Поле «name» (значение Ann) стоит на обеих в
    /// [20 150 200 180]; на первой ещё группа переключателей «r» — кнопки A
    /// [20 100 40 120] и B [60 100 80 120]; на второй — поле «note» [20 100 200 130].
    /// </summary>
    private static string WriteForm() => RawPdf.Write(
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R 9 0 R 12 0 R] /DA (/Helv 12 Tf 0 g) " +
        "/DR << /Font << /Helv 5 0 R >> >> >> >>",
        "<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] /MediaBox [0 0 400 200] >>",
        "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [7 0 R 10 0 R 11 0 R] >>",
        "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [8 0 R 12 0 R] >>",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        "<< /FT /Tx /T (name) /V (Ann) /Kids [7 0 R 8 0 R] >>",
        "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /P 3 0 R /Rect [20 150 200 180] /F 4 >>",
        "<< /Type /Annot /Subtype /Widget /Parent 6 0 R /P 4 0 R /Rect [20 150 200 180] /F 4 >>",
        "<< /FT /Btn /Ff 49152 /T (r) /V /Off /Kids [10 0 R 11 0 R] >>",
        "<< /Type /Annot /Subtype /Widget /Parent 9 0 R /P 3 0 R /Rect [20 100 40 120] /F 4 /AS /Off " +
        "/AP << /N << /A 13 0 R /Off 14 0 R >> >> >>",
        "<< /Type /Annot /Subtype /Widget /Parent 9 0 R /P 3 0 R /Rect [60 100 80 120] /F 4 /AS /Off " +
        "/AP << /N << /B 13 0 R /Off 14 0 R >> >> >>",
        "<< /Type /Annot /Subtype /Widget /P 4 0 R /Rect [20 100 200 130] /F 4 /FT /Tx /T (note) /V (Zed) >>",
        RawPdf.Form("0 0 20 20 re f"),
        RawPdf.Form(" "));

    /// <summary>Страница 400×200 с одним своим полем «note» [20 100 200 130].</summary>
    private static string WriteOther() => RawPdf.Write(
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] /DA (/Helv 12 Tf 0 g) >> >>",
        "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 400 200] >>",
        "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [4 0 R] >>",
        "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [20 100 200 130] /F 4 /FT /Tx /T (note) /V (mine) >>");

    private static async Task<Dictionary<string, string?>> ValuesAsync(IPdfDocumentHandle doc, int page) =>
        (await doc.GetFormFieldValuesAsync(page, None)).ToDictionary(v => v.Name, v => v.Value);

    private static async Task TypeAsync(IPdfDocumentHandle doc, int page, double y, string text)
    {
        await doc.FormClickAsync(page, 0, 110, y, None);
        await doc.FormKeyDownAsync(End, false, None);
        for (var i = 0; i < 10; i++)
            await doc.FormCharAsync('\b', None);
        foreach (var c in text)
            await doc.FormCharAsync(c, None);
        await doc.FormKillFocusAsync(None);
    }

    [Fact]
    public async Task Extracted_Pages_Of_A_Form_Are_Still_A_Form()
    {
        var path = WriteForm();
        var extracted = Path.Combine(Path.GetDirectoryName(path)!, "extracted.pdf");
        await using (var source = await _engine.OpenAsync(path, null, None))
            await _engine.ComposeAsync([new ComposedPage(source, 0, 0), new ComposedPage(source, 1, 0)], extracted, None);

        await using var doc = await _engine.OpenAsync(extracted, null, None);
        Assert.True(await doc.InitFormsAsync(None), "в извлечённых страницах должна остаться форма");
        Assert.Equal("Ann", (await ValuesAsync(doc, 1))["name"]);

        // Поле на двух страницах — по-прежнему одно поле.
        await TypeAsync(doc, 0, 35, "Bob");
        Assert.Equal("Bob", (await ValuesAsync(doc, 1))["name"]);

        // Группа переключателей — по-прежнему группа: включена одна кнопка.
        await doc.FormClickAsync(0, 0, 30, 90, None);
        await doc.FormClickAsync(0, 0, 70, 90, None);
        var group = (await doc.GetFormFieldValuesAsync(0, None)).Where(v => v.Name.StartsWith('r')).ToList();
        Assert.Equal(("r", "B"), (Assert.Single(group).Name, group[0].Value));
    }

    [Fact]
    public async Task A_Page_Inserted_From_Another_Form_Brings_Its_Fields_Without_Merging_Them_With_Ours()
    {
        var formPath = WriteForm();
        var otherPath = WriteOther();
        var saved = Path.Combine(Path.GetDirectoryName(otherPath)!, "joined.pdf");
        await using (var working = await _engine.OpenAsync(otherPath, null, None))
        await using (var other = await _engine.OpenAsync(otherPath, null, None))
        await using (var form = await _engine.OpenAsync(formPath, null, None))
        {
            await _engine.SaveCompositionInPlaceAsync(working, other,
                [new ComposedPage(other, 0, 0), new ComposedPage(form, 1, 0)], saved, default, None);
        }

        await using var doc = await _engine.OpenAsync(saved, null, None);
        Assert.True(await doc.InitFormsAsync(None));
        var inserted = await ValuesAsync(doc, 1);
        Assert.Equal("Ann", inserted["name"]);
        // Своё поле «note» и пришедшее с чужой страницы — разные поля.
        var renamed = Assert.Single(inserted.Keys, k => k != "name");
        Assert.NotEqual("note", renamed);

        await TypeAsync(doc, 1, 85, "theirs");
        Assert.Equal("mine", (await ValuesAsync(doc, 0))["note"]);
        Assert.Equal("theirs", (await ValuesAsync(doc, 1))[renamed]);
    }
}
