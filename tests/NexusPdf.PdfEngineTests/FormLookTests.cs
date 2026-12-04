using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Как поля формы выглядят и ведут себя на странице: то, что человек видит
/// на экране, совпадает с тем, что уйдёт в файл и на бумагу.
/// </summary>
public sealed class FormLookTests : IAsyncLifetime
{
    private const string Catalog =
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R 5 0 R] /DA (/Helv 12 Tf 0 g) " +
        "/DR << /Font << /Helv 6 0 R >> >> >> >>";
    private const string Pages = "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 400 200] >>";
    private const string Page = "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [4 0 R 5 0 R] >>";
    private const string Helvetica = "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>";

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>Два поля страницы 400×200: верхнее [50 130 350 160] и нижнее [50 40 350 70].</summary>
    private static string WriteTwoFields(string upper, string lower) => RawPdf.Write(Catalog, Pages, Page,
        $"<< /Type /Annot /Subtype /Widget /Rect [50 130 350 160] /P 3 0 R {upper} >>",
        $"<< /Type /Annot /Subtype /Widget /Rect [50 40 350 70] /P 3 0 R {lower} >>",
        Helvetica);

    // Середины полей в отображаемых координатах (y сверху).
    private const double FieldX = 200, UpperY = 55, LowerY = 145;

    [Fact]
    public async Task A_Field_Kept_Off_The_Screen_Offers_Nothing_To_Click()
    {
        // /F 36 — «не показывать, но печатать»: на экране такого поля нет.
        var path = WriteTwoFields("/FT /Tx /T (shown) /F 4", "/FT /Tx /T (paper) /F 36");
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        Assert.True(await doc.InitFormsAsync(CancellationToken.None));

        var area = Assert.Single(await doc.GetFormFieldAreasAsync(0, 0, CancellationToken.None));

        Assert.True(area.Contains(FieldX, UpperY));
        Assert.Equal(PdfFormFieldKind.Unknown, await doc.FormClickAsync(0, 0, FieldX, LowerY, CancellationToken.None));
    }
}
