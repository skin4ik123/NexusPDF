using NexusPdf.Application;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Имя в PDF — строка байтов, а не текст: состояние флажка «Да» в
/// кодировке Windows-1251 (/#C4#E0) или в UTF-16 — обычное дело для бланков,
/// сделанных не в Acrobat. Копирование словаря обязано сохранить такие ключи
/// байт в байт: иначе флажок остаётся отмеченным в данных, а рисунок отметки
/// по своему имени уже не находится — в других программах он пуст.
/// </summary>
public sealed class NonUtf8NameTests : IAsyncLifetime
{
    // «Да» в Windows-1251: не разбирается как UTF-8.
    private const string Yes = "/#C4#E0";
    private const string BlueCross = "q 0 0 1 RG 4 w 2 2 m 18 18 l 2 18 m 18 2 l S Q";
    private const string BlueSquare = "0 0 1 rg 30 30 40 40 re f";

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>Флажок [40 40 60 60] с отметкой — синим крестом — под именем состояния <see cref="Yes"/>.</summary>
    private static string WriteCheckBox(string state) => RawPdf.Write(
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] >> >>",
        "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 100 100] >>",
        "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [4 0 R] >>",
        $"<< /Type /Annot /Subtype /Widget /FT /Btn /T (agree) /Rect [40 40 60 60] /F 4 /P 3 0 R /V {state} /AS {state} " +
        $"/AP << /N << {Yes} 5 0 R /Off 6 0 R >> >> >>",
        RawPdf.Form(BlueCross),
        RawPdf.Form(" "));

    /// <summary>Синяя ли точка в середине страницы 100×100 (растр 200×200).</summary>
    private async Task<bool> IsBlueInTheMiddleAsync(string path)
    {
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        var bgra = (await doc.RenderPageAsync(0, 200, 200, 0, CancellationToken.None)).Bgra;
        var i = (100 * 200 + 100) * 4;
        return bgra[i] > 180 && bgra[i + 2] < 100;
    }

    [Fact]
    public async Task A_Ticked_Box_Keeps_Its_Mark_After_Saving()
    {
        var path = WriteCheckBox("/Off");
        var target = Path.Combine(Path.GetDirectoryName(path)!, "saved.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var handle = document.PrimaryHandle;
            Assert.True(await handle.InitFormsAsync(CancellationToken.None));
            Assert.Equal(PdfFormFieldKind.CheckBox, await handle.FormClickAsync(0, 0, 50, 50, CancellationToken.None));
            await handle.FormKillFocusAsync(CancellationToken.None);
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }

        Assert.True(await IsBlueInTheMiddleAsync(target), "отметка флажка должна остаться рисунком из документа");
    }

    [Fact]
    public async Task A_Ticked_Box_Keeps_Its_Mark_When_Pages_Are_Assembled()
    {
        var path = WriteCheckBox(Yes);
        Assert.True(await IsBlueInTheMiddleAsync(path));
        var target = Path.Combine(Path.GetDirectoryName(path)!, "assembled.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, CancellationToken.None))
            await _engine.ComposeAsync([new ComposedPage(doc, 0, 0, [])], target, CancellationToken.None);

        Assert.True(await IsBlueInTheMiddleAsync(target), "отметка флажка должна остаться рисунком из документа");
    }

    [Fact]
    public async Task Page_Resources_Stay_Reachable_When_Pages_Are_Assembled()
    {
        var path = RawPdf.Write(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 100 100] >>",
            $"<< /Type /Page /Parent 2 0 R /Resources << /XObject << {Yes} 5 0 R >> >> /Contents 4 0 R >>",
            RawPdf.Stream("", $"{Yes} Do"),
            RawPdf.Form(BlueSquare, "[0 0 100 100]"));
        Assert.True(await IsBlueInTheMiddleAsync(path));
        var target = Path.Combine(Path.GetDirectoryName(path)!, "assembled.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, CancellationToken.None))
            await _engine.ComposeAsync([new ComposedPage(doc, 0, 0, [])], target, CancellationToken.None);

        Assert.True(await IsBlueInTheMiddleAsync(target), "рисунок страницы должен находиться по своему имени");
    }
}
