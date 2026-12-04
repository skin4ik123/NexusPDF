using System.IO.Compression;
using System.Text;
using NexusPdf.Application;
using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Потоки, записанные шестнадцатеричным текстом поверх другого фильтра
/// (/Filter [/ASCIIHexDecode /FlateDecode]). При сжатии MuPDF снимает первый
/// фильтр и правит при этом массивы самого документа: пустой /DecodeParms
/// обрывал сохранение, а общий для двух потоков массив после первого потока
/// описывал второй неверно — он попадал в файл нечитаемым.
/// </summary>
public sealed class HexFilterSaveTests : IAsyncLifetime
{
    private const string BlueSquare = "0 0 1 rg 20 20 60 60 re f";
    private const string RedSquare = "1 0 0 rg 110 20 60 60 re f";

    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.CreateFull();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    /// <summary>Содержимое: сжато, затем записано шестнадцатеричным текстом.</summary>
    private static string HexFlate(byte[] data)
    {
        using var packed = new MemoryStream();
        using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(data);
        return Convert.ToHexString(packed.ToArray()) + ">";
    }

    /// <summary>Строки по <paramref name="columns"/> байт с предсказанием PNG «вверх» — без /DecodeParms это мусор.</summary>
    private static byte[] PngUp(string content, int columns)
    {
        var data = Encoding.ASCII.GetBytes(content);
        var rows = (data.Length + columns - 1) / columns;
        var padded = Enumerable.Repeat((byte)' ', rows * columns).ToArray();
        data.CopyTo(padded, 0);
        var result = new byte[rows * (columns + 1)];
        for (var row = 0; row < rows; row++)
        {
            result[row * (columns + 1)] = 2;
            for (var column = 0; column < columns; column++)
            {
                var above = row > 0 ? padded[(row - 1) * columns + column] : (byte)0;
                result[row * (columns + 1) + 1 + column] = unchecked((byte)(padded[row * columns + column] - above));
            }
        }
        return result;
    }

    /// <summary>Файл из объектов «как есть» (номера с первого), каталог — первый.</summary>
    private static string Write(params string[] objects)
    {
        var body = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(body.Length);
            body.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        var xref = body.Length;
        body.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            body.Append(offset.ToString("D10")).Append(" 00000 n \n");
        body.Append("trailer\n<< /Root 1 0 R /Size ").Append(objects.Length + 1)
            .Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");

        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "src.pdf");
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(body.ToString()));
        return path;
    }

    private static string Stream(string dictionary, string data) =>
        $"<< /Length {data.Length} {dictionary} >>\nstream\n{data}\nendstream";

    private const string Catalog = "<< /Type /Catalog /Pages 2 0 R >>";
    private const string Pages = "<< /Type /Pages /Count 1 /Kids [3 0 R] /MediaBox [0 0 200 100] >>";

    private async Task<byte[]> RenderAsync(string path)
    {
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        return (await doc.RenderPageAsync(0, 400, 200, 0, CancellationToken.None)).Bgra;
    }

    private static (byte B, byte G, byte R) Pixel(byte[] bgra, int x, int y) =>
        (bgra[(y * 400 + x) * 4], bgra[(y * 400 + x) * 4 + 1], bgra[(y * 400 + x) * 4 + 2]);

    private async Task<string> ComposeAsync(string path)
    {
        var saved = Path.Combine(Path.GetDirectoryName(path)!, "out.pdf");
        await using var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        await _engine.ComposeAsync([new ComposedPage(doc, 0, 0, [])], saved, CancellationToken.None);
        return saved;
    }

    [Fact]
    public async Task Empty_DecodeParms_Does_Not_Stop_The_Save()
    {
        var path = Write(Catalog, Pages,
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Contents 4 0 R >>",
            Stream("/Filter [/ASCIIHexDecode /FlateDecode] /DecodeParms []",
                HexFlate(Encoding.ASCII.GetBytes(BlueSquare))));
        var before = await RenderAsync(path);
        Assert.Equal((255, 0, 0), Pixel(before, 100, 100));

        var saved = await ComposeAsync(path);

        Assert.Equal(before, await RenderAsync(saved));
    }

    [Fact]
    public async Task Empty_DecodeParms_Does_Not_Stop_Saving_The_Opened_Document()
    {
        var path = Write(Catalog, Pages,
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Contents 4 0 R >>",
            Stream("/Filter [/ASCIIHexDecode /FlateDecode] /DecodeParms 5 0 R",
                HexFlate(Encoding.ASCII.GetBytes(BlueSquare))),
            "[]");
        var before = await RenderAsync(path);

        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            document.Session.Apply(new AddOverlayOperation(0, new NoteAnnotationDraft(150, 50, "заметка", "Тест")));
            await new SaveService(_engine).SaveAsAsync(document, path, keepBackup: false, CancellationToken.None);
        }

        var after = await RenderAsync(path);
        Assert.Equal(Pixel(before, 100, 100), Pixel(after, 100, 100));
    }

    [Fact]
    public async Task Streams_Sharing_Their_Filter_Arrays_All_Stay_Readable()
    {
        const int columns = 8;
        var path = Write(Catalog, Pages,
            "<< /Type /Page /Parent 2 0 R /Resources << >> /Contents [4 0 R 5 0 R] >>",
            Stream("/Filter 6 0 R /DecodeParms 7 0 R", HexFlate(PngUp(BlueSquare, columns))),
            Stream("/Filter 6 0 R /DecodeParms 7 0 R", HexFlate(PngUp(RedSquare, columns))),
            "[/ASCIIHexDecode /FlateDecode]",
            $"[null << /Predictor 12 /Columns {columns} >>]");
        var before = await RenderAsync(path);
        Assert.Equal((255, 0, 0), Pixel(before, 100, 100));   // синий квадрат первого потока
        Assert.Equal((0, 0, 255), Pixel(before, 280, 100));   // красный квадрат второго

        var saved = await ComposeAsync(path);

        Assert.Equal(before, await RenderAsync(saved));
    }
}
