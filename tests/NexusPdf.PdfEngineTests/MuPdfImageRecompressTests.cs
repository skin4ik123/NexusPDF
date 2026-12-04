using System.Text;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.MuPdf;
using NexusPdf.Pdf.Pdfium;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Пересжатие отдельных изображений через MuPDF: плотность по размещению,
/// уменьшение до цели, выбор между JPEG и сжатием без потерь, отказ трогать
/// то, что пострадало бы (прозрачность, трафареты), и отказ менять картинку
/// на более тяжёлую.
/// </summary>
public sealed class MuPdfImageRecompressTests : IAsyncLifetime
{
    private readonly MuPdfCompressionEngine _mupdf = new();
    private readonly IPdfRenderEngine _pdfium = TestEngine.Create();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _pdfium.DisposeAsync();

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private Task<PdfCompressionResult> Compress(string source, string target, double dpi, int quality = 75) =>
        _mupdf.CompressAsync(source, target,
            new PdfCompressionRequest(dpi, quality, StructureOnly: false, SubsetFonts: false),
            CancellationToken.None);

    /// <summary>Шумное изображение (Flate его не жмёт) с заданным эффективным DPI на странице.</summary>
    private static ImagePageSpec NoisyPage(int pixelWidth, int pixelHeight, double dpi)
    {
        var bgra = new byte[pixelWidth * pixelHeight * 4];
        uint seed = 12345;
        for (var i = 0; i < bgra.Length; i += 4)
        {
            seed = seed * 1664525 + 1013904223; // детерминированный LCG
            bgra[i] = (byte)(seed >> 24);
            bgra[i + 1] = (byte)(seed >> 16);
            bgra[i + 2] = (byte)(seed >> 8);
            bgra[i + 3] = 0xFF;
        }
        return new ImagePageSpec(
            bgra, pixelWidth, pixelHeight,
            pixelWidth / dpi * 72.0, pixelHeight / dpi * 72.0);
    }

    /// <summary>
    /// Действительно несжимаемый шум. Берётся СТАРШИЙ байт: у младших битов
    /// LCG период 256, и такой «шум» Flate ужимает в сотню раз.
    /// </summary>
    private static byte[] NoisyRgb(int width, int height)
    {
        var rgb = new byte[width * height * 3];
        uint seed = 777;
        for (var i = 0; i < rgb.Length; i++)
        {
            seed = seed * 1664525 + 1013904223;
            rgb[i] = (byte)(seed >> 16);
        }
        return rgb;
    }

    /// <summary>Схема: плоские заливки и резкие границы — случай для Flate.</summary>
    private static byte[] Diagram(int w, int h)
    {
        var rgb = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var o = (y * w + x) * 3;
            var dark = (x / 50 + y / 50) % 2 == 0;
            rgb[o] = (byte)(dark ? 0x1F : 0xFF);
            rgb[o + 1] = (byte)(dark ? 0x6F : 0xFF);
            rgb[o + 2] = (byte)(dark ? 0xEB : 0xFF);
        }
        return rgb;
    }

    /// <summary>Фотография: градиент плюс шум сенсора.</summary>
    private static byte[] PhotoRgb(int w, int h)
    {
        var rgb = new byte[w * h * 3];
        uint seed = 4242;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            seed = seed * 1664525 + 1013904223;
            var o = (y * w + x) * 3;
            rgb[o] = (byte)Math.Clamp(x / 3 + (int)((seed >> 24) % 40), 0, 255);
            rgb[o + 1] = (byte)Math.Clamp(y / 3 + (int)((seed >> 16) % 40), 0, 255);
            rgb[o + 2] = (byte)Math.Clamp((x + y) / 6 + (int)((seed >> 8) % 40), 0, 255);
        }
        return rgb;
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var z = new System.IO.Compression.ZLibStream(
                   output, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            z.Write(data);
        return output.ToArray();
    }

    /// <summary>Минимальный PDF с одной страницей 300x300 pt из сырых объектов (для /SMask, ImageMask, матриц).</summary>
    private static string WriteRawPdf(string dir, string name, string imageObjects, string contentOps, string resources)
    {
        var raw = "%PDF-1.4\n" +
                  "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n" +
                  "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n" +
                  "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] " +
                  $"/Contents 4 0 R /Resources << /XObject << {resources} >> >> >>\nendobj\n" +
                  $"4 0 obj\n<< /Length {contentOps.Length} >>\nstream\n{contentOps}\nendstream\nendobj\n" +
                  imageObjects +
                  "trailer\n<< /Size 9 /Root 1 0 R >>\nstartxref\n0\n%%EOF\n";
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(raw));
        return path;
    }

    private static string ImageObject(int number, int width, int height, byte[] rgb, string extraKeys, bool compress = true)
    {
        var data = compress ? Deflate(rgb) : rgb;
        var filter = compress ? "/Filter /FlateDecode " : "";
        var body = $"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} " +
                   $"/ColorSpace /DeviceRGB /BitsPerComponent 8 {filter}/Length {data.Length} {extraKeys} >>";
        return $"{number} 0 obj\n{body}\nstream\n{Encoding.Latin1.GetString(data)}\nendstream\nendobj\n";
    }

    /// <summary>Размеры всех JPEG в файле (по маркерам SOF): "ШxВ".</summary>
    internal static List<string> FindJpegs(byte[] bytes)
    {
        var result = new List<string>();
        for (var i = 0; i + 3 < bytes.Length; i++)
        {
            if (bytes[i] != 0xFF || bytes[i + 1] != 0xD8 || bytes[i + 2] != 0xFF)
                continue;
            var p = i + 2;
            while (p + 9 < bytes.Length && bytes[p] == 0xFF)
            {
                var marker = bytes[p + 1];
                if (marker is 0xC0 or 0xC1 or 0xC2)
                {
                    var h = (bytes[p + 5] << 8) | bytes[p + 6];
                    var w = (bytes[p + 7] << 8) | bytes[p + 8];
                    result.Add($"{w}x{h}");
                    break;
                }
                var len = (bytes[p + 2] << 8) | bytes[p + 3];
                if (len < 2) break;
                p += 2 + len;
            }
            i = p;
        }
        return result;
    }

    private async Task<RenderedPageImage> Render(string path, int page, int width, int height)
    {
        await using var doc = await _pdfium.OpenAsync(path, null, CancellationToken.None);
        return await doc.RenderPageAsync(page, width, height, 0, CancellationToken.None);
    }

    [Fact]
    public async Task HighDpi_Image_Is_Recompressed_And_File_Shrinks()
    {
        var dir = NewDir();
        var source = Path.Combine(dir, "noisy300.pdf");
        await _pdfium.CreateImageDocumentAsync(new[] { NoisyPage(1200, 1600, 300) }, source, CancellationToken.None);
        var before = new FileInfo(source).Length;
        var target = Path.Combine(dir, "compressed.pdf");

        var result = await Compress(source, target, 100);

        Assert.Equal(1, result.Recompressed);
        Assert.True(result.BytesAfter < before / 2, $"Файл должен ужаться минимум вдвое: {before} → {result.BytesAfter}");
        // 1200 px на 4 дюйма = 300 DPI → цель 100 DPI → 400x533.
        Assert.Equal(new[] { "400x533" }, FindJpegs(File.ReadAllBytes(target)));
        var render = await Render(target, 0, 200, 267);
        var center = 133 * render.Stride + 100 * 4;
        Assert.False(render.Bgra[center] > 250 && render.Bgra[center + 1] > 250 && render.Bgra[center + 2] > 250,
            "Центр страницы не должен быть белым — изображение обязано остаться.");
    }

    [Fact]
    public async Task Image_With_SMask_Is_Skipped_Not_Flattened()
    {
        var dir = NewDir();
        // Красный RGB 600x600 (300 DPI на 144pt) с ПОЛНОСТЬЮ прозрачной /SMask.
        var red = new byte[600 * 600 * 3];
        for (var i = 0; i < red.Length; i += 3) red[i] = 0xFF;
        var smask = Deflate(new byte[600 * 600]);
        var images =
            ImageObject(5, 600, 600, red, "/SMask 6 0 R") +
            "6 0 obj\n<< /Type /XObject /Subtype /Image /Width 600 /Height 600 " +
            $"/ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode /Length {smask.Length} >>\n" +
            $"stream\n{Encoding.Latin1.GetString(smask)}\nendstream\nendobj\n";
        var path = WriteRawPdf(dir, "smask.pdf", images, "q 144 0 0 144 50 50 cm /Im1 Do Q", "/Im1 5 0 R");
        var target = Path.Combine(dir, "smask-out.pdf");

        var result = await Compress(path, target, 100);

        Assert.Equal(0, result.Recompressed);
        var render = await Render(target, 0, 300, 300);
        var center = 150 * render.Stride + 120 * 4;
        Assert.True(render.Bgra[center + 1] > 250 && render.Bgra[center + 2] > 250,
            "Полностью прозрачное изображение не должно проявиться на странице.");
    }

    [Fact]
    public async Task Stencil_ImageMask_Is_Skipped()
    {
        var dir = NewDir();
        var bits = Deflate(new byte[600 / 8 * 600]);
        var images =
            "5 0 obj\n<< /Type /XObject /Subtype /Image /Width 600 /Height 600 " +
            $"/ImageMask true /BitsPerComponent 1 /Filter /FlateDecode /Length {bits.Length} >>\n" +
            $"stream\n{Encoding.Latin1.GetString(bits)}\nendstream\nendobj\n";
        var path = WriteRawPdf(dir, "stencil.pdf", images, "q 1 0 0 rg 144 0 0 144 50 50 cm /Im1 Do Q", "/Im1 5 0 R");
        var target = Path.Combine(dir, "stencil-out.pdf");

        var result = await Compress(path, target, 100);

        Assert.Equal(0, result.Recompressed);
        var render = await Render(target, 0, 300, 300);
        var center = 150 * render.Stride + 120 * 4;
        Assert.True(render.Bgra[center + 2] > 200 && render.Bgra[center + 1] < 60,
            "Красный трафарет обязан остаться видимым.");
    }

    [Fact]
    public async Task Rotated_Placement_Uses_Matrix_Dpi_Not_Metadata()
    {
        var dir = NewDir();
        // 600x150 px, размещено с поворотом 90°: истинные 300 DPI по обеим осям.
        var images = ImageObject(5, 600, 150, NoisyRgb(600, 150), "");
        var path = WriteRawPdf(dir, "rotated.pdf", images, "q 0 144 -36 0 150 50 cm /Im1 Do Q", "/Im1 5 0 R");
        var target = Path.Combine(dir, "rotated-out.pdf");

        var result = await Compress(path, target, 150);

        Assert.Equal(1, result.Recompressed);
        // 300 DPI → цель 150: ровно вдвое по каждой оси.
        Assert.Equal(new[] { "300x75" }, FindJpegs(File.ReadAllBytes(target)));
    }

    [Fact]
    public async Task Shared_Image_Is_Replaced_Once_For_Its_Largest_Placement()
    {
        var dir = NewDir();
        // Одно изображение на двух страницах: крупное (300 DPI) и мелкое.
        var spec = NoisyPage(1200, 1200, 300);
        var source = Path.Combine(dir, "shared.pdf");
        await _pdfium.CreateImageDocumentAsync(
            new[] { spec, spec with { WidthPoints = 72, HeightPoints = 72 } }, source, CancellationToken.None);
        var target = Path.Combine(dir, "shared-out.pdf");

        var result = await Compress(source, target, 150);

        await using var reopened = await _pdfium.OpenAsync(target, null, CancellationToken.None);
        Assert.Equal(2, reopened.Info.PageCount);
        // pdfium мог записать картинку дважды; тогда каждая решается по своему показу.
        var jpegs = FindJpegs(File.ReadAllBytes(target));
        Assert.Contains("600x600", jpegs);
        Assert.Equal(jpegs.Count, result.Recompressed);
    }

    [Fact]
    public async Task One_XObject_On_Two_Pages_Is_Encoded_Once_At_The_Larger_Size()
    {
        var dir = NewDir();
        // Один и тот же объект /Im1 показан на 144 pt и на 36 pt.
        var images = ImageObject(9, 600, 600, NoisyRgb(600, 600), "");
        var raw = "%PDF-1.4\n" +
                  "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n" +
                  "2 0 obj\n<< /Type /Pages /Kids [3 0 R 4 0 R] /Count 2 >>\nendobj\n" +
                  "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 5 0 R " +
                  "/Resources << /XObject << /Im1 9 0 R >> >> >>\nendobj\n" +
                  "4 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 300] /Contents 6 0 R " +
                  "/Resources << /XObject << /Im1 9 0 R >> >> >>\nendobj\n" +
                  "5 0 obj\n<< /Length 32 >>\nstream\nq 144 0 0 144 20 20 cm /Im1 Do Q\nendstream\nendobj\n" +
                  "6 0 obj\n<< /Length 30 >>\nstream\nq 36 0 0 36 20 20 cm /Im1 Do Q\nendstream\nendobj\n" +
                  images + "trailer\n<< /Size 10 /Root 1 0 R >>\nstartxref\n0\n%%EOF\n";
        var source = Path.Combine(dir, "xobject.pdf");
        File.WriteAllBytes(source, Encoding.Latin1.GetBytes(raw));
        var target = Path.Combine(dir, "xobject-out.pdf");

        var result = await Compress(source, target, 150);

        Assert.Equal(1, result.Recompressed);
        Assert.Equal(new[] { "300x300" }, FindJpegs(File.ReadAllBytes(target)));
        var small = await Render(target, 1, 300, 300);
        var inside = (300 - 38) * small.Stride + 38 * 4;
        Assert.False(small.Bgra[inside] > 250 && small.Bgra[inside + 1] > 250 && small.Bgra[inside + 2] > 250,
            "Второе размещение обязано показывать ту же картинку.");
    }

    /// <summary>Поток в пару килобайт не окупает ни риска, ни потери качества.</summary>
    [Fact]
    public async Task Tiny_Image_Is_Left_Untouched()
    {
        var dir = NewDir();
        var source = Path.Combine(dir, "noisy96.pdf");
        await _pdfium.CreateImageDocumentAsync(new[] { NoisyPage(24, 24, 96) }, source, CancellationToken.None);
        var target = Path.Combine(dir, "untouched.pdf");

        var result = await Compress(source, target, 150);

        Assert.Equal(0, result.Recompressed);
    }

    /// <summary>
    /// Разрешение в норме, а вес — нет: несжатый растр весит сотни килобайт при
    /// 96 DPI. Он перекодируется с выбранным качеством без уменьшения.
    /// </summary>
    [Fact]
    public async Task Heavy_LowDpi_Image_Is_Recoded_At_The_Chosen_Quality()
    {
        var dir = NewDir();
        var source = Path.Combine(dir, "heavy96.pdf");
        await _pdfium.CreateImageDocumentAsync(new[] { NoisyPage(400, 500, 96) }, source, CancellationToken.None);
        var before = new FileInfo(source).Length;
        var target = Path.Combine(dir, "recoded.pdf");

        var result = await Compress(source, target, 150);

        Assert.Equal(1, result.Recompressed);
        Assert.True(result.BytesAfter < before / 2, $"Тяжёлый растр обязан ужаться: {before} → {result.BytesAfter}.");
        Assert.Equal(new[] { "400x500" }, FindJpegs(File.ReadAllBytes(target)));
    }

    /// <summary>Если перекодирование не делает картинку легче, остаётся исходный поток.</summary>
    [Fact]
    public async Task Already_Compact_Image_Is_Not_Replaced_With_A_Bigger_One()
    {
        var dir = NewDir();
        // Байты повторяются каждые 256 значений: Flate ужимает их в разы лучше JPEG.
        var tricky = new byte[600 * 600 * 3];
        uint seed = 777;
        for (var i = 0; i < tricky.Length; i++)
        {
            seed = seed * 1664525 + 1013904223;
            tricky[i] = (byte)seed;
        }
        var path = WriteRawPdf(dir, "tricky.pdf", ImageObject(5, 600, 600, tricky, ""),
            "q 144 0 0 144 50 50 cm /Im1 Do Q", "/Im1 5 0 R");
        var before = new FileInfo(path).Length;
        var target = Path.Combine(dir, "tricky-out.pdf");

        var result = await Compress(path, target, 150);

        Assert.Equal(0, result.Recompressed);
        Assert.True(new FileInfo(target).Length <= before * 1.1,
            $"Файл не должен вырасти от «оптимизации»: {before} → {new FileInfo(target).Length}.");
    }

    [Fact]
    public async Task Diagram_Is_Kept_Lossless_And_Still_Shrinks()
    {
        var dir = NewDir();
        // Несжатая схема 600x600 на 144 pt (300 DPI): есть что уменьшать.
        var source = WriteRawPdf(dir, "diagram.pdf", ImageObject(5, 600, 600, Diagram(600, 600), "", compress: false),
            "q 144 0 0 144 50 50 cm /Im1 Do Q", "/Im1 5 0 R");
        var target = Path.Combine(dir, "diagram-out.pdf");

        var result = await Compress(source, target, 150);

        Assert.Equal(1, result.Recompressed);
        Assert.Empty(FindJpegs(File.ReadAllBytes(target)));   // JPEG к схеме не применён
        Assert.True(result.BytesAfter < new FileInfo(source).Length / 10,
            $"Схема без потерь обязана уменьшиться: {new FileInfo(source).Length} → {result.BytesAfter}.");
    }

    [Fact]
    public async Task Diagram_Keeps_Its_Flat_Fills_Exactly()
    {
        var dir = NewDir();
        var source = WriteRawPdf(dir, "flat.pdf", ImageObject(5, 600, 600, Diagram(600, 600), "", compress: false),
            "q 144 0 0 144 50 50 cm /Im1 Do Q", "/Im1 5 0 R");
        var target = Path.Combine(dir, "flat-out.pdf");
        await Compress(source, target, 150);

        var render = await Render(target, 0, 600, 600);
        // Пиксель изображения → пиксель растра страницы (2 px на point).
        (int X, int Y) At(int imageX, int imageY)
        {
            var xPt = 50 + 144.0 * imageX / 600;
            var yPt = 194 - 144.0 * imageY / 600;
            return ((int)(xPt * 2), (int)((300 - yPt) * 2));
        }

        var (wx, wy) = At(75, 25);
        var white = wy * render.Stride + wx * 4;
        Assert.True(render.Bgra[white] > 250 && render.Bgra[white + 1] > 250 && render.Bgra[white + 2] > 250,
            $"Белая заливка обязана остаться белой без ореолов: BGR " +
            $"{render.Bgra[white]},{render.Bgra[white + 1]},{render.Bgra[white + 2]}.");
        var (bx, by) = At(75, 75);
        var blue = by * render.Stride + bx * 4;
        Assert.Equal(0xEB, render.Bgra[blue]);
        Assert.Equal(0x6F, render.Bgra[blue + 1]);
        Assert.Equal(0x1F, render.Bgra[blue + 2]);
    }

    [Fact]
    public async Task Photograph_Still_Goes_Through_Jpeg()
    {
        var dir = NewDir();
        var source = WriteRawPdf(dir, "photo.pdf", ImageObject(5, 600, 600, PhotoRgb(600, 600), ""),
            "q 144 0 0 144 50 50 cm /Im1 Do Q", "/Im1 5 0 R");
        var target = Path.Combine(dir, "photo-out.pdf");

        var result = await Compress(source, target, 150);

        Assert.Equal(1, result.Recompressed);
        Assert.Equal(new[] { "300x300" }, FindJpegs(File.ReadAllBytes(target)));
        Assert.Equal(1, result.Images?.Pictures);
        // Отчёт для строки состояния: 300 px на 2 дюйма — 150 DPI.
        Assert.Equal("150", result.Images?.PictureDpi.ToString());
    }
}
