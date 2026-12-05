using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Кнопки формы с переходом — «Далее», «В начало», «На сайт»: в интерактивных
/// PDF это кнопки (виджеты), а не ссылки, и MuPDF ссылками их не считает.
/// Программа показывает и открывает их как ссылки.
/// </summary>
public sealed class ButtonLinkTests : IAsyncLifetime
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
    /// Три страницы 400×200; на второй — кнопка [100 50 200 80] с действием
    /// <paramref name="action"/> и дополнительными записями <paramref name="extra"/>.
    /// Именованная цель «end» — третья страница.
    /// </summary>
    private async Task<IPdfDocumentHandle> OpenAsync(string action, string extra = "")
    {
        var path = RawPdf.Write(
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [6 0 R] >> /Names << /Dests << /Names [(end) [5 0 R /Fit]] >> >> >>",
            "<< /Type /Pages /Count 3 /Kids [3 0 R 4 0 R 5 0 R] /MediaBox [0 0 400 200] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [6 0 R] >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> >>",
            $"<< /Type /Annot /Subtype /Widget /P 4 0 R /Rect [100 50 200 80] /F 4 /FT /Btn /Ff 65536 /T (go) {action} {extra} >>");
        return await _engine.OpenAsync(path, null, None);
    }

    [Theory]
    [InlineData("/A << /S /GoTo /D [5 0 R /Fit] >>", 2)]
    [InlineData("/A << /S /GoTo /D (end) >>", 2)]
    [InlineData("/A << /S /Named /N /NextPage >>", 2)]
    [InlineData("/A << /S /Named /N /PrevPage >>", 0)]
    [InlineData("/A << /S /Named /N /FirstPage >>", 0)]
    [InlineData("/A << /S /Named /N /LastPage >>", 2)]
    // Переход — после другого действия в цепочке и в действии отпускания кнопки.
    [InlineData("/A << /S /ResetForm /Next << /S /Named /N /PrevPage >> >>", 0)]
    [InlineData("/AA << /U << /S /Named /N /NextPage >> >>", 2)]
    public async Task A_Button_That_Goes_To_A_Page_Is_A_Link_To_It(string action, int target)
    {
        await using var doc = await OpenAsync(action);

        var link = Assert.Single(await doc.GetPageLinksAsync(1, None));
        Assert.Equal(target, link.TargetPageIndex);
        Assert.Null(link.Uri);
        // Рамка кнопки: от 100 до 200 по ширине, от 50 до 80 по высоте страницы.
        Assert.Equal((100, 80, 200, 50), (link.RectPt.Left, link.RectPt.Top, link.RectPt.Right, link.RectPt.Bottom));
        // Щелчок посередине кнопки — по ней (сверху страницы до середины 135 пунктов).
        Assert.Equal(target, (await doc.GetLinkAtAsync(1, 0, 150, 135, None))?.TargetPageIndex);
    }

    [Fact]
    public async Task A_Button_That_Opens_An_Address_Is_A_Link_To_It()
    {
        await using var doc = await OpenAsync("/A << /S /URI /URI (https://example.com/form) >>");

        var link = Assert.Single(await doc.GetPageLinksAsync(1, None));
        Assert.Equal("https://example.com/form", link.Uri);
    }

    [Theory]
    [InlineData("/A << /S /ResetForm >>", "")]
    [InlineData("/A << /S /Launch /F (calc.exe) >>", "")]
    [InlineData("/A << /S /URI /URI (file:///C:/Windows/notepad.exe) >>", "")]
    [InlineData("/A << /S /Named /N /NextPage >>", "/F 2")]
    public async Task A_Button_That_Goes_Nowhere_Or_Is_Hidden_Is_Not_A_Link(string action, string extra)
    {
        await using var doc = await OpenAsync(action, extra);

        Assert.Empty(await doc.GetPageLinksAsync(1, None));
    }
}
