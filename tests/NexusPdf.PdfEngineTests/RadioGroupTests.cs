using NexusPdf.Pdf.Abstractions;
using MuDocument = MuPDF.NET.Document;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Группа переключателей, в которой у двух кнопок одно и то же «включённое»
/// состояние. По спецификации такие кнопки включаются вместе, только если
/// у поля есть флаг RadiosInUnison; без него включается одна — нажатая.
/// </summary>
public sealed class RadioGroupTests : IAsyncLifetime
{
    private const int Radio = 1 << 15, NoToggleToOff = 1 << 14, InUnison = 1 << 25;

    private static readonly CancellationToken None = CancellationToken.None;

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>
    /// Страница 400×200; группа «r» (объект 5) из трёх кнопок: 6 и 7 включаются
    /// состоянием /A, 8 — состоянием /B. Кнопки в ряд: [20 150 40 170],
    /// [60 150 80 170], [100 150 120 170].
    /// </summary>
    private static string WriteGroup(int flags) => RawPdf.Write(
        "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] >> >>",
        "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 400 200] >>",
        "<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [6 0 R 7 0 R 8 0 R] >>",
        "<< >>",
        $"<< /FT /Btn /Ff {flags} /T (r) /V /Off /Kids [6 0 R 7 0 R 8 0 R] >>",
        "<< /Type /Annot /Subtype /Widget /Parent 5 0 R /P 3 0 R /Rect [20 150 40 170] /F 4 /AS /Off /AP << /N << /A 9 0 R /Off 10 0 R >> >> >>",
        "<< /Type /Annot /Subtype /Widget /Parent 5 0 R /P 3 0 R /Rect [60 150 80 170] /F 4 /AS /Off /AP << /N << /A 9 0 R /Off 10 0 R >> >> >>",
        "<< /Type /Annot /Subtype /Widget /Parent 5 0 R /P 3 0 R /Rect [100 150 120 170] /F 4 /AS /Off /AP << /N << /B 9 0 R /Off 10 0 R >> >> >>",
        RawPdf.Form("0 0 20 20 re f"),
        RawPdf.Form(" "));

    /// <summary>Щелчки по кнопкам (0, 1, 2 — слева направо), затем состояния всех трёх в сохранённом файле.</summary>
    private async Task<(string, string, string)> ClickAndSaveAsync(int flags, params int[] buttons)
    {
        var path = WriteGroup(flags);
        var saved = Path.Combine(Path.GetDirectoryName(path)!, "saved.pdf");
        await using (var doc = await _engine.OpenAsync(path, null, None))
        {
            Assert.True(await doc.InitFormsAsync(None));
            foreach (var button in buttons)
                await doc.FormClickAsync(0, 0, 30 + 40 * button, 40, None);
            await doc.SaveCurrentAsync(saved, None);
        }
        using var mu = new MuDocument(saved);
        string State(int xref) => mu.XrefGetKey(xref, "AS").value.TrimStart('/');
        return (State(6), State(7), State(8));
    }

    [Theory]
    [InlineData(new[] { 0 }, "A", "Off", "Off")]
    [InlineData(new[] { 0, 1 }, "Off", "A", "Off")]
    [InlineData(new[] { 1, 2 }, "Off", "Off", "B")]
    public async Task Only_The_Pressed_Button_Turns_On(int[] buttons, string first, string second, string third)
    {
        Assert.Equal((first, second, third), await ClickAndSaveAsync(Radio | NoToggleToOff, buttons));
    }

    [Fact]
    public async Task Buttons_With_The_Same_State_Turn_On_Together_In_Unison()
    {
        Assert.Equal(("A", "A", "Off"), await ClickAndSaveAsync(Radio | NoToggleToOff | InUnison, 1));
    }
}
