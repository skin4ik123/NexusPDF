using System.Text;
using NexusPdf.Application;
using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Файл с неверным адресом одного объекта в таблице ссылок. Открывается он
/// как исправный: MuPDF замечает поломку, только когда доходит до этого
/// объекта, и тогда перестраивает таблицу заново по содержимому файла —
/// вместе со всем, что успели изменить в памяти. Правки, сделанные до этого
/// момента, обязаны дойти до сохранённого файла.
/// </summary>
public sealed class LazyRepairSaveTests : IAsyncLifetime
{
    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>
    /// Две страницы: на первой текстовое поле, содержимое второй (объект 7)
    /// записано в таблице со сдвинутым адресом.
    /// </summary>
    /// <param name="freedObject">Объект, который таблица называет удалённым, хотя в файле он есть.</param>
    /// <param name="field">Добавка к словарю поля (флаги).</param>
    private static string WriteDamaged(int brokenObject = 7, int freedObject = 0, string field = "")
    {
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] /NeedAppearances true " +
            "/DA (/Helv 12 Tf 0 g) /DR << /Font << /Helv 5 0 R >> >> >> >>",
            "<< /Type /Pages /Kids [3 0 R 6 0 R] /Count 2 /MediaBox [0 0 612 792] >>",
            "<< /Type /Page /Parent 2 0 R /Annots [4 0 R] /Resources << /Font << /Helv 5 0 R >> >> >>",
            $"<< /Type /Annot /Subtype /Widget /FT /Tx /T (name1) /Rect [100 600 400 640] /F 4 /DA (/Helv 12 Tf 0 g) {field} >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Contents 7 0 R >>",
            "<< /Length 28 >>\nstream\n1 0 0 rg 100 100 200 200 re f\nendstream",
            // Объект, на который никто не ссылается (остался от прежней версии файла).
            "<< /Unused true >>",
        };
        var body = new StringBuilder("%PDF-1.5\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(body.Length + (i + 1 == brokenObject ? 7 : 0));
            body.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        var xref = body.Length;
        body.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        for (var i = 0; i < offsets.Count; i++)
        {
            body.Append(i + 1 == freedObject
                ? "0000000000 65535 f \n"
                : offsets[i].ToString("D10") + " 00000 n \n");
        }
        body.Append("trailer\n<< /Root 1 0 R /Size ").Append(objects.Length + 1)
            .Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");

        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "damaged.pdf");
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(body.ToString()));
        return path;
    }

    private static async Task TypeAsync(IPdfDocumentHandle handle, string text)
    {
        Assert.True(await handle.InitFormsAsync(CancellationToken.None));
        // Центр поля [100 600 400 640] в координатах сверху-слева.
        await handle.FormClickAsync(0, 0, 250, 172, CancellationToken.None);
        foreach (var c in text)
            await handle.FormCharAsync(c, CancellationToken.None);
        await handle.FormKillFocusAsync(CancellationToken.None);
    }

    private async Task<(string? Field, int Notes, bool SecondPagePainted)> ReadAsync(string path)
    {
        await using var saved = await _engine.OpenAsync(path, null, CancellationToken.None);
        Assert.Equal(2, saved.Info.PageCount);
        var annotations = await saved.GetAnnotationsAsync(0, CancellationToken.None);
        var second = (await saved.RenderPageAsync(1, 612, 792, 0, CancellationToken.None)).Bgra;
        var pixel = (592 * 612 + 200) * 4;   // внутри красного квадрата второй страницы
        return (annotations.FirstOrDefault(a => a.Subtype == 20)?.Value,
            annotations.Count(a => a.Subtype != 20),
            second[pixel] < 50 && second[pixel + 2] > 200);
    }

    [Fact]
    public async Task A_File_Whose_Table_Hides_The_Pages_Still_Opens()
    {
        // Каталог документа помечен в таблице удалённым: страниц «нет», пока
        // таблица не перестроена по содержимому файла.
        var path = WriteDamaged(brokenObject: 7, freedObject: 1);

        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);

        Assert.Equal(2, doc.Info.PageCount);
        var second = (await doc.RenderPageAsync(1, 612, 792, 0, CancellationToken.None)).Bgra;
        var pixel = (592 * 612 + 200) * 4;
        Assert.True(second[pixel] < 50 && second[pixel + 2] > 200, "вторая страница должна рисоваться");
    }

    [Fact]
    public async Task A_Typed_Value_Reaches_The_File()
    {
        var path = WriteDamaged();
        var target = Path.Combine(Path.GetDirectoryName(path)!, "saved.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            await TypeAsync(document.PrimaryHandle, "Hello 123");
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }

        var (field, _, painted) = await ReadAsync(target);
        Assert.Equal("Hello 123", field);
        Assert.True(painted);
    }

    /// <summary>
    /// Пароль в файл не пишется, но из открытого документа он не пропадает:
    /// после «Сохранить копию» документ остаётся открытым, и поле по-прежнему
    /// заполнено (на экране — звёздочки). Файл, чинившийся при открытии,
    /// записывался иначе, и пароль убирался прямо из открытого документа.
    /// </summary>
    [Fact]
    public async Task A_Password_Stays_In_The_Open_Document_After_A_Copy_Is_Saved()
    {
        var path = WriteDamaged(brokenObject: 7, freedObject: 1, field: "/Ff 8192");
        var copy = Path.Combine(Path.GetDirectoryName(path)!, "copy.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var handle = document.PrimaryHandle;
            await TypeAsync(handle, "secret");
            Assert.True(await HasStarsAsync(handle), "набранный пароль виден звёздочками");

            await new SaveService(_engine).SaveCopyAsync(document, copy, CancellationToken.None);

            Assert.True(await HasStarsAsync(handle), "пароль не должен пропасть из открытого документа");
        }

        await using var saved = await _engine.OpenAsync(copy, null, CancellationToken.None);
        // В файле поле пусто — ни значения, ни звёздочек.
        Assert.Equal("", (await saved.GetAnnotationsAsync(0, CancellationToken.None)).Single(a => a.Subtype == 20).Value ?? "");
        Assert.False(await HasStarsAsync(saved), "пароль не должен попасть в файл");
    }

    /// <summary>Есть ли тёмные знаки в поле [100 600 400 640] первой страницы.</summary>
    private static async Task<bool> HasStarsAsync(IPdfDocumentHandle handle)
    {
        // Вдвое крупнее страницы; знаки в поле выходят серыми (около 90), фон и подсветка — светлее 200.
        var image = await handle.RenderPageAsync(0, 1224, 1584, 0, CancellationToken.None);
        for (var y = 308; y < 380; y++)
        for (var x = 204; x < 796; x++)
        {
            var i = y * image.Stride + x * 4;
            if (image.Bgra[i] < 150 && image.Bgra[i + 1] < 150 && image.Bgra[i + 2] < 150)
                return true;
        }
        return false;
    }

    [Fact]
    public async Task Damage_In_An_Unused_Object_Does_Not_Stop_The_Save()
    {
        var path = WriteDamaged(brokenObject: 8);
        var target = Path.Combine(Path.GetDirectoryName(path)!, "saved.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            await TypeAsync(document.PrimaryHandle, "Hello 123");
            document.Session.Apply(new AddOverlayOperation(0, new NoteAnnotationDraft(50, 50, "заметка", "Тест")));
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }

        var (field, notes, painted) = await ReadAsync(target);
        Assert.Equal("Hello 123", field);
        Assert.Equal(1, notes);
        Assert.True(painted);
    }

    [Fact]
    public async Task A_Typed_Value_Survives_Looking_At_The_Damaged_Page()
    {
        var path = WriteDamaged();
        var target = Path.Combine(Path.GetDirectoryName(path)!, "saved.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var handle = document.PrimaryHandle;
            await TypeAsync(handle, "Hello 123");
            // Человек пролистал до второй страницы: здесь MuPDF и находит поломку.
            await handle.RenderPageAsync(1, 612, 792, 0, CancellationToken.None);

            var live = await handle.GetAnnotationsAsync(0, CancellationToken.None);
            Assert.Equal("Hello 123", Assert.Single(live, a => a.Subtype == 20).Value);
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }

        var (field, _, painted) = await ReadAsync(target);
        Assert.Equal("Hello 123", field);
        Assert.True(painted);
    }

    [Fact]
    public async Task An_Added_Note_Reaches_The_File()
    {
        var path = WriteDamaged();
        var target = Path.Combine(Path.GetDirectoryName(path)!, "saved.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            document.Session.Apply(new AddOverlayOperation(0, new NoteAnnotationDraft(50, 50, "заметка", "Тест")));
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }

        var (_, notes, painted) = await ReadAsync(target);
        Assert.Equal(1, notes);
        Assert.True(painted);
    }

    [Fact]
    public async Task A_Rotated_Page_Stays_Rotated()
    {
        var path = WriteDamaged();
        var target = Path.Combine(Path.GetDirectoryName(path)!, "saved.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            document.Session.Apply(new RotatePagesOperation(new[] { 0 }, 1));
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }

        await using var saved = await _engine.OpenAsync(target, null, CancellationToken.None);
        Assert.Equal(2, saved.Info.PageCount);
        var first = saved.Info.Pages[0];
        Assert.True(first.WidthPoints > first.HeightPoints, "первая страница должна остаться повёрнутой");
    }
}
