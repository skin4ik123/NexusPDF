using NexusPdf.Application;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Текст, вписанный в поля формы, — часть текста страницы: его находит
/// поиск, он копируется и сравнивается, как в Acrobat. Раньше текст страницы
/// читался без полей, и найти заполненную анкету по фамилии было нельзя.
/// Пароль и значки флажков в текст не попадают.
/// </summary>
public sealed class FieldTextSearchTests : IAsyncLifetime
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
    /// Страница 400×300: надпись «Name:» и поле «name» [80 250 300 270] со
    /// значением Alice; отмеченный флажок [20 200 40 220] (вид — галочка
    /// шрифтом ZapfDingbats); поле-пароль [80 160 300 180] со значением secret.
    /// </summary>
    private static string WriteForm() => RawPdf.Write(
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R 6 0 R 7 0 R] /DA (/Helv 12 Tf 0 g) " +
        "/DR << /Font << /Helv 4 0 R >> >> >> >>",
        "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 400 300] >>",
        "<< /Type /Page /Parent 2 0 R /Resources << /Font << /F1 4 0 R >> >> /Contents 8 0 R /Annots [5 0 R 6 0 R 7 0 R] >>",
        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [80 250 300 270] /F 4 /FT /Tx /T (name) /V (Alice) >>",
        "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [20 200 40 220] /F 4 /FT /Btn /T (ok) /V /Yes /AS /Yes " +
        "/AP << /N << /Yes 9 0 R >> >> >>",
        "<< /Type /Annot /Subtype /Widget /P 3 0 R /Rect [80 160 300 180] /F 4 /FT /Tx /Ff 8192 /T (pw) /V (secret) >>",
        RawPdf.Stream("", "BT /F1 12 Tf 20 255 Td (Name:) Tj ET"),
        RawPdf.Stream("/Type /XObject /Subtype /Form /BBox [0 0 20 20] /Resources << /Font << /ZaDb 10 0 R >> >>",
            "BT /ZaDb 14 Tf 3 4 Td (4) Tj ET"),
        "<< /Type /Font /Subtype /Type1 /BaseFont /ZapfDingbats >>");

    [Fact]
    public async Task The_Value_Of_A_Field_Is_Part_Of_The_Page_Text()
    {
        await using var doc = await _engine.OpenAsync(WriteForm(), null, None);

        var text = await doc.GetPageTextAsync(0, None);

        Assert.Contains("Name:", text);
        Assert.Contains("Alice", text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("*", text);
        Assert.DoesNotContain("4", text);
        // Найденное в поле подсвечивается там, где оно на странице.
        var at = text.IndexOf("Alice", StringComparison.Ordinal);
        var box = Assert.Single(await doc.GetTextRectsAsync(0, at, 5, None));
        Assert.InRange(box.Left, 80, 120);
        Assert.InRange((box.Top + box.Bottom) / 2, 250, 270);
    }

    [Fact]
    public async Task A_Value_Typed_Just_Now_Is_Found_And_The_Old_One_Is_Not()
    {
        var document = await OpenedDocument.OpenAsync(_engine, WriteForm(), null, None);
        await using (document)
        {
            var search = new SearchService();
            Assert.Single(await search.SearchAsync(document, "Alice", false, None));

            var doc = document.PrimaryHandle;
            Assert.True(await doc.InitFormsAsync(None));
            await doc.FormClickAsync(0, 0, 190, 40, None);
            await doc.FormKeyDownAsync(End, false, None);
            for (var i = 0; i < 5; i++)
                await doc.FormCharAsync('\b', None);
            foreach (var c in "Bob")
                await doc.FormCharAsync(c, None);

            Assert.Single(await search.SearchAsync(document, "Bob", false, None));
            Assert.Empty(await search.SearchAsync(document, "Alice", false, None));
        }
    }
}
