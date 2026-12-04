using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.MuPdf;
using NexusPdf.Pdf.Pdfium;
using Mu = MuPDF.NET;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Сканы документов: на белой бумаге текст становится чётким 1-битным слоем
/// (CCITT G4), печати и подписи остаются цветными, бумага уходит в лёгкий фон.
/// Всё остальное — тонированная бумага, «Бережный» режим — остаётся JPEG.
/// Страницы рисуются здесь же: нейтральная анкета, синий штамп, шум сканера.
/// </summary>
public sealed class MuPdfScanCompressionTests : IAsyncLifetime
{
    private readonly MuPdfCompressionEngine _mupdf = new();
    private readonly IPdfRenderEngine _pdfium = TestEngine.Create();

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() => await _pdfium.DisposeAsync();

    private const float A4Width = 595, A4Height = 842;

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>Страница анкеты, отрисованная MuPDF в RGB (сглаженный текст, как у сканера).</summary>
    private static (byte[] Rgb, int Width, int Height) FormPage(int dpi)
    {
        using var doc = new Mu.Document();
        var page = doc.NewPage(width: A4Width, height: A4Height);
        page.InsertText(new Mu.Point(60, 80), "Application form", fontSize: 18);
        for (var k = 0; k < 40; k++)
            page.InsertText(new Mu.Point(60, 120 + k * 15),
                $"Line {k:00} of the form: name, address and the date of the request", fontSize: 10);
        using var pix = page.GetPixmap(dpi: dpi);
        return (MuPdfTestRaster.Rgb(pix), pix.Width, pix.Height);
    }

    /// <summary>Бумага, синий штамп с подписью, шум и лёгкая расфокусировка сканера.</summary>
    private static byte[] Office(byte[] rgb, int w, int h, (int R, int G, int B) paper, bool stamp, int dpi)
    {
        var img = (byte[])rgb.Clone();
        for (var i = 0; i < img.Length; i += 3)
        {
            img[i] = (byte)(img[i] * paper.R / 255);
            img[i + 1] = (byte)(img[i + 1] * paper.G / 255);
            img[i + 2] = (byte)(img[i + 2] * paper.B / 255);
        }
        if (stamp)
        {
            var scale = dpi / 300.0;
            var (cx, cy, r) = (w * 0.70, h * 0.86, w * 0.09);
            Ring(img, w, h, cx, cy, r, 12 * scale, (40, 70, 175));
            Ring(img, w, h, cx, cy, r - 40 * scale, 6 * scale, (40, 70, 175));
            for (var t = 0; t < 110; t++)
            {
                var x = w * 0.12 + t * 6 * scale;
                var y = h * 0.87 + 60 * scale * Math.Sin(t / 9.0);
                Ring(img, w, h, x, y, 0, 4 * scale, (25, 35, 120));
            }
        }
        uint seed = 99;
        for (var i = 0; i < img.Length; i++)
        {
            seed = seed * 1664525 + 1013904223;
            var noise = 128 + ((int)(seed >> 24) - 128) / 7;
            img[i] = (byte)Math.Clamp((int)Math.Round(img[i] * 0.97 + noise * 0.03), 0, 255);
        }
        return Blur(img, w, h);
    }

    private static void Ring(byte[] img, int w, int h, double cx, double cy, double r, double width, (int R, int G, int B) ink)
    {
        var outer = r + width / 2;
        for (var y = (int)Math.Max(0, cy - outer - 1); y <= Math.Min(h - 1, cy + outer + 1); y++)
        for (var x = (int)Math.Max(0, cx - outer - 1); x <= Math.Min(w - 1, cx + outer + 1); x++)
        {
            var d = Math.Abs(Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) - r);
            if (d > width / 2) continue;
            var o = (y * w + x) * 3;
            img[o] = (byte)Math.Min(img[o], ink.R);
            img[o + 1] = (byte)Math.Min(img[o + 1], ink.G);
            img[o + 2] = (byte)Math.Min(img[o + 2], ink.B);
        }
    }

    private static byte[] Blur(byte[] img, int w, int h)
    {
        var tmp = new byte[img.Length];
        var result = new byte[img.Length];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        for (var c = 0; c < 3; c++)
        {
            int At(int xx) => img[(y * w + Math.Clamp(xx, 0, w - 1)) * 3 + c];
            tmp[(y * w + x) * 3 + c] = (byte)((At(x - 1) + 2 * At(x) + At(x + 1) + 2) / 4);
        }
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        for (var c = 0; c < 3; c++)
        {
            int At(int yy) => tmp[(Math.Clamp(yy, 0, h - 1) * w + x) * 3 + c];
            result[(y * w + x) * 3 + c] = (byte)((At(y - 1) + 2 * At(y) + At(y + 1) + 2) / 4);
        }
        return result;
    }

    private static byte[] Jpeg(byte[] rgb, int w, int h, bool gray, int quality = 90)
    {
        using var pix = new Mu.Pixmap(Mu.Colorspace.Rgb, w, h, rgb, false);
        if (!gray) return pix.ToBytes("jpeg", quality);
        using var g = new Mu.Pixmap(Mu.Colorspace.Gray, pix);
        return g.ToBytes("jpeg", quality);
    }

    /// <summary>PDF из страниц A4, на каждой — скан на весь лист (по желанию одна картинка на всех).</summary>
    private static string WriteScanPdf(string path, IReadOnlyList<byte[]> jpegs, bool shareFirst = false,
        int rotate = 0, Action<Mu.Page>? extra = null)
    {
        using var doc = new Mu.Document();
        var shared = 0;
        foreach (var jpeg in jpegs)
        {
            var page = doc.NewPage(width: A4Width, height: A4Height);
            if (shareFirst && shared != 0)
                page.InsertImage(page.Rect, xref: shared);
            else
                shared = page.InsertImage(page.Rect, stream: jpeg);
            if (rotate != 0) page.SetRotation(rotate);
            extra?.Invoke(page);
        }
        doc.Save(path, garbage: 3, deflate: 1);
        return path;
    }

    private Task<PdfCompressionResult> Compress(string source, string target,
        double dpi = 130, int quality = 68, bool scanText = true) =>
        _mupdf.CompressAsync(source, target,
            new PdfCompressionRequest(dpi, quality, StructureOnly: false, SubsetFonts: false, scanText),
            CancellationToken.None);

    /// <summary>Средняя разница яркости двух файлов на странице при 50 DPI.</summary>
    private async Task<double> MeanDifference(string a, string b, int page = 0)
    {
        var (w, h) = (413, 585);
        await using var da = await _pdfium.OpenAsync(a, null, CancellationToken.None);
        await using var db = await _pdfium.OpenAsync(b, null, CancellationToken.None);
        var ra = await da.RenderPageAsync(page, w, h, 0, CancellationToken.None);
        var rb = await db.RenderPageAsync(page, w, h, 0, CancellationToken.None);
        double sum = 0;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var oa = y * ra.Stride + x * 4;
            var ob = y * rb.Stride + x * 4;
            for (var c = 0; c < 3; c++) sum += Math.Abs(ra.Bgra[oa + c] - rb.Bgra[ob + c]);
        }
        return sum / (w * h * 3.0);
    }

    /// <summary>
    /// Доля чернил при 100 DPI, у которых в другом файле нет чернил даже на
    /// соседнем пикселе. Средняя разница для 1-битного результата не годится:
    /// бумага в нём честно белая, а края штрихов на пиксель толще.
    /// </summary>
    private async Task<double> InkMismatch(string a, string b)
    {
        var (w, h) = (827, 1170);
        await using var da = await _pdfium.OpenAsync(a, null, CancellationToken.None);
        await using var db = await _pdfium.OpenAsync(b, null, CancellationToken.None);
        var ra = await da.RenderPageAsync(0, w, h, 0, CancellationToken.None);
        var rb = await db.RenderPageAsync(0, w, h, 0, CancellationToken.None);
        bool Ink(RenderedPageImage r, int x, int y) =>
            x >= 0 && y >= 0 && x < w && y < h && r.Bgra[y * r.Stride + x * 4 + 1] < 128;
        bool Near(RenderedPageImage r, int x, int y)
        {
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
                if (Ink(r, x + dx, y + dy)) return true;
            return false;
        }
        long ink = 0, lost = 0;
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var inkA = Ink(ra, x, y);
            var inkB = Ink(rb, x, y);
            if (!inkA && !inkB) continue;
            ink++;
            if ((inkA && !Near(rb, x, y)) || (inkB && !Near(ra, x, y))) lost++;
        }
        return ink == 0 ? 1 : (double)lost / ink;
    }

    /// <summary>Самый «синий» пиксель в окрестности точки страницы (в долях листа).</summary>
    private async Task<int> Blueness(string path, double fx, double fy)
    {
        var (w, h) = (827, 1170); // 100 DPI
        await using var doc = await _pdfium.OpenAsync(path, null, CancellationToken.None);
        var r = await doc.RenderPageAsync(0, w, h, 0, CancellationToken.None);
        var best = int.MinValue;
        var (cx, cy) = ((int)(w * fx), (int)(h * fy));
        for (var y = cy - 12; y <= cy + 12; y++)
        for (var x = cx - 12; x <= cx + 12; x++)
        {
            var o = y * r.Stride + x * 4;
            best = Math.Max(best, r.Bgra[o] - r.Bgra[o + 2]); // B − R
        }
        return best;
    }

    [Fact]
    public async Task White_Office_Scan_With_A_Stamp_Becomes_Layers_Within_The_Page_Budget()
    {
        var dir = NewDir();
        var (rgb, w, h) = FormPage(300);
        var source = WriteScanPdf(Path.Combine(dir, "office.pdf"),
            new[] { Jpeg(Office(rgb, w, h, (247, 247, 245), stamp: true, 300), w, h, gray: false) });
        var target = Path.Combine(dir, "office-out.pdf");

        var result = await Compress(source, target);

        Assert.Equal(1, result.Images?.LayeredScans);
        Assert.Equal("300", result.Images?.TextDpi.ToString());
        Assert.True(result.Images?.BackgroundDpi.Max <= 100);
        Assert.True(result.BytesAfter <= 110 * 1024, $"Страница A4 обязана уложиться в ~100 КБ: {result.BytesAfter} Б.");
        Assert.True(await MeanDifference(source, target) < 4, "Страница обязана выглядеть как исходная.");
        // Кольцо штампа (правый край: cx + r) осталось синим, а не чёрным.
        Assert.True(await Blueness(target, 0.70 + 0.09, 0.86) > 60, "Штамп обязан остаться синим.");
    }

    [Fact]
    public async Task Plain_Black_And_White_Text_Becomes_One_Bit_G4()
    {
        var dir = NewDir();
        var (rgb, w, h) = FormPage(300);
        var source = WriteScanPdf(Path.Combine(dir, "text.pdf"),
            new[] { Jpeg(Office(rgb, w, h, (250, 250, 250), stamp: false, 300), w, h, gray: true, quality: 88) });
        var target = Path.Combine(dir, "text-out.pdf");

        var result = await Compress(source, target);

        Assert.Equal(1, result.Images?.BilevelScans);
        Assert.Empty(MuPdfImageRecompressTests.FindJpegs(File.ReadAllBytes(target)));
        Assert.True(result.BytesAfter < result.BytesBefore / 3, $"{result.BytesBefore} → {result.BytesAfter}");
        var mismatch = await InkMismatch(source, target);
        Assert.True(mismatch < 0.01, $"Текст обязан остаться на месте: расходится {mismatch:P1} чернил.");
    }

    [Fact]
    public async Task Tinted_Paper_Stays_A_Picture()
    {
        var dir = NewDir();
        var (rgb, w, h) = FormPage(200);
        var source = WriteScanPdf(Path.Combine(dir, "tinted.pdf"),
            new[] { Jpeg(Office(rgb, w, h, (236, 222, 178), stamp: true, 200), w, h, gray: false) });
        var target = Path.Combine(dir, "tinted-out.pdf");

        var result = await Compress(source, target);

        Assert.Equal(0, result.Images?.LayeredScans ?? 0);
        Assert.Equal(0, result.Images?.BilevelScans ?? 0);
        await using var doc = await _pdfium.OpenAsync(result.KeptOriginal ? source : target, null, CancellationToken.None);
        var r = await doc.RenderPageAsync(0, 100, 141, 0, CancellationToken.None);
        var o = 5 * r.Stride + 5 * 4;
        Assert.True(r.Bgra[o + 2] - r.Bgra[o] > 30, "Жёлтая бумага обязана остаться жёлтой.");
    }

    [Fact]
    public async Task Careful_Mode_Keeps_Scans_As_Pictures()
    {
        var dir = NewDir();
        var (rgb, w, h) = FormPage(200);
        var source = WriteScanPdf(Path.Combine(dir, "careful.pdf"),
            new[] { Jpeg(Office(rgb, w, h, (247, 247, 245), stamp: true, 200), w, h, gray: false) });
        var target = Path.Combine(dir, "careful-out.pdf");

        var result = await Compress(source, target, dpi: 220, quality: 85, scanText: false);

        Assert.Equal(0, result.Images?.LayeredScans ?? 0);
        Assert.Equal(0, result.Images?.BilevelScans ?? 0);
    }

    [Fact]
    public async Task Ocr_Text_Layer_Survives_And_A_200_Dpi_Scan_Still_Gets_Sharp_Text()
    {
        var dir = NewDir();
        var (rgb, w, h) = FormPage(200);
        var source = WriteScanPdf(Path.Combine(dir, "ocr.pdf"),
            new[] { Jpeg(Office(rgb, w, h, (247, 247, 245), stamp: true, 200), w, h, gray: false) },
            extra: page =>
            {
                for (var k = 0; k < 40; k++)
                    page.InsertText(new Mu.Point(60, 120 + k * 15),
                        $"Line {k:00} of the form: name, address and the date of the request",
                        fontSize: 10, renderMode: 3);
            });
        var target = Path.Combine(dir, "ocr-out.pdf");

        var result = await Compress(source, target);

        // A4 из 1654 пикселей — это 199,99 DPI, а не «меньше 200».
        Assert.Equal(1, (result.Images?.LayeredScans ?? 0) + (result.Images?.BilevelScans ?? 0));
        Assert.Equal("200", result.Images?.TextDpi.ToString());
        await using var doc = await _pdfium.OpenAsync(target, null, CancellationToken.None);
        Assert.Contains("Line 07 of the form", await doc.GetPageTextAsync(0, CancellationToken.None));
    }

    [Fact]
    public async Task One_Scan_Shown_On_Three_Pages_Is_Encoded_Once_And_Rotation_Is_Kept()
    {
        var dir = NewDir();
        var (rgb, w, h) = FormPage(200);
        var jpeg = Jpeg(Office(rgb, w, h, (247, 247, 245), stamp: true, 200), w, h, gray: false);
        var source = WriteScanPdf(Path.Combine(dir, "shared.pdf"), new[] { jpeg, jpeg, jpeg }, shareFirst: true, rotate: 90);
        var target = Path.Combine(dir, "shared-out.pdf");

        var result = await Compress(source, target);

        Assert.Equal(1, result.Recompressed);
        await using var doc = await _pdfium.OpenAsync(target, null, CancellationToken.None);
        Assert.Equal(3, doc.Info.PageCount);
        for (var p = 0; p < 3; p++)
        {
            Assert.Equal(1, await doc.GetPageRotationAsync(p, CancellationToken.None)); // четверти оборота
            Assert.True(await MeanDifference(source, target, p) < 4, $"Страница {p + 1} обязана выглядеть как исходная.");
        }
    }

    [Fact]
    public async Task Stronger_Presets_Never_Give_A_Bigger_File()
    {
        var dir = NewDir();
        var (rgb, w, h) = FormPage(300);
        var source = WriteScanPdf(Path.Combine(dir, "presets.pdf"),
            new[] { Jpeg(Office(rgb, w, h, (247, 247, 245), stamp: true, 300), w, h, gray: false) });

        var smart = await Compress(source, Path.Combine(dir, "smart.pdf"), 130, 68);
        var balanced = await Compress(source, Path.Combine(dir, "balanced.pdf"), 120, 60);
        var aggressive = await Compress(source, Path.Combine(dir, "aggressive.pdf"), 96, 45);

        Assert.True(balanced.BytesAfter <= smart.BytesAfter, $"{balanced.BytesAfter} > {smart.BytesAfter}");
        Assert.True(aggressive.BytesAfter <= balanced.BytesAfter, $"{aggressive.BytesAfter} > {balanced.BytesAfter}");
    }
}

/// <summary>Отсчёты пиксмапа MuPDF как плотный RGB без альфы.</summary>
internal static class MuPdfTestRaster
{
    public static byte[] Rgb(Mu.Pixmap pix)
    {
        var source = pix;
        Mu.Pixmap? converted = null;
        if (pix.N - pix.Alpha != 3 || pix.Alpha != 0)
            source = converted = new Mu.Pixmap(Mu.Colorspace.Rgb, pix);
        try
        {
            var samples = source.Samples;
            var rgb = new byte[source.Width * source.Height * 3];
            for (var y = 0; y < source.Height; y++)
            for (var x = 0; x < source.Width; x++)
            {
                var s = y * source.Stride + x * source.N;
                var d = (y * source.Width + x) * 3;
                rgb[d] = samples[s];
                rgb[d + 1] = samples[s + 1];
                rgb[d + 2] = samples[s + 2];
            }
            return rgb;
        }
        finally
        {
            converted?.Dispose();
        }
    }
}
