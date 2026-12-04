using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using MuPDF.NET;
using NexusPdf.Imaging.Scans;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf;

/// <summary>
/// Изображения документа — каждое своим решением, у каждого решения откат.
///
///  - Плотность считается по ФАКТИЧЕСКОМУ размещению на страницах (матрица
///    показа), а не по заголовку: скан «2000 пикселей на всю A4» — это 171 DPI.
///    Одна картинка на многих страницах решается один раз по самому крупному показу.
///  - Заметно плотнее цели — уменьшение до цели и JPEG; в цели — JPEG с
///    выбранным качеством, но только при ощутимом выигрыше.
///  - Скан документа на белой бумаге (картинка почти на весь лист, не меньше
///    200 DPI) может стать чётким 1-битным текстом: чисто чёрно-белый — целиком
///    CCITT G4, с печатями, подписями и оттенками — слоями (текст до 300 DPI,
///    цветные чернила, бумага около 100 DPI). Слои принимаются, только если
///    на глаз не хуже JPEG, который они заменяют.
///  - Схемы, графики и скриншоты (соседние пиксели совпадают) уменьшаются без
///    потерь (Flate): JPEG дал бы ореолы вокруг линий и букв. JPEG им достаётся,
///    только если без потерь выходит втрое тяжелее.
///  - Не трогаются: прозрачность, трафареты и 1-битные, CCITT/JBIG2/JPX,
///    плашечные цвета и Lab.
///  - CMYK приводится к RGB и остаётся JPEG; собственный ICC-профиль
///    сохраняется, если каналы не менялись.
///  - Замена засчитывается, только если новые данные меньше старых минимум на 15 %.
/// </summary>
internal static class MuPdfImageRecompressor
{
    private const double WorthwhileImageRatio = 0.85;
    private const double DownsampleTrigger = 1.30;
    private const double ScanCover = 0.80;
    private const int MinStreamBytes = 2048;
    private const double BilevelDpi = 300;
    private const double BilevelMinDpi = 200;

    /// <summary>КБ на скан листа A4 за единицу качества JPEG: «умное» (68) ≈ 100 КБ.</summary>
    private const double PageBudgetPerQuality = 1.45;

    /// <summary>Защита памяти: больше этого изображение не декодируется.</summary>
    private const long MaxPixels = 80_000_000;

    private static readonly string[] KeepOnReplace = { "OC", "Interpolate" };

    internal sealed class Outcome
    {
        public int Replaced;
        public int Kept;
        public int Layered;
        public int Bilevel;
        public int Pictures;
        public DpiRange TextDpi;
        public DpiRange BackgroundDpi;
        public DpiRange PictureDpi;
        public HashSet<int> Pages { get; } = new();

        public PdfCompressionImageReport Report() =>
            new(Layered, Bilevel, Pictures, TextDpi, BackgroundDpi, PictureDpi);
    }

    internal sealed class Placement
    {
        public double WidthPt;
        public double HeightPt;
        public double Cover;
        public int FirstPage = int.MaxValue;
        public List<int> Pages { get; } = new();
        public bool Known => WidthPt > 1 && HeightPt > 1;
    }

    private sealed record ImageMeta(
        int Width, int Height, bool Jpeg, string ColourSpace, bool Icc, int Components,
        long Length, bool HasOptionalContent);

    private sealed record ScanJob(double Dpi, int Budget, bool Layers, double BackgroundDpi, int BackgroundQuality);

    private abstract record Decision(long Bytes);

    private sealed record JpegDecision(byte[] Data, int Width, int Height, int Channels, string KeepColourSpace)
        : Decision(Data.Length);

    private sealed record FlateDecision(byte[] Data, int Width, int Height, int Channels, string KeepColourSpace)
        : Decision(Data.Length);

    private sealed record BilevelDecision(G4Image Image) : Decision(Image.Data.Length);

    private sealed record LayersDecision(ScanLayers Layers, string KeepColourSpace) : Decision(Layers.TotalBytes);

    /// <param name="doc">Документ, в котором заменяются изображения (сохраняется потом).</param>
    /// <param name="inspection">Отдельная копия только для чтения: декодирование
    /// трогает кэши MuPDF, а сохраняемый документ должен видеть лишь принятые замены.</param>
    public static Outcome Run(Document doc, Document inspection, PdfCompressionRequest request, CancellationToken ct)
    {
        var outcome = new Outcome();
        var plan = CollectPlan(inspection, ct);
        foreach (var (xref, placement) in plan.OrderBy(p => p.Value.FirstPage))
        {
            ct.ThrowIfCancellationRequested();
            Decision? decision;
            try
            {
                decision = Decide(inspection, xref, placement, request);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // Одна несговорчивая картинка не должна срывать сжатие документа.
                decision = null;
            }

            if (decision == null)
            {
                outcome.Kept++;
                continue;
            }

            try
            {
                Apply(doc, xref, decision);
            }
            catch (Exception ex)
            {
                // Объект мог остаться наполовину изменённым: такой документ не сохраняется.
                throw new PdfEngineException("Не удалось безопасно заменить изображение; исходный документ сохранён.", ex);
            }

            outcome.Replaced++;
            foreach (var page in placement.Pages) outcome.Pages.Add(page);
            Record(outcome, decision, placement);
        }
        return outcome;
    }

    private static void Record(Outcome outcome, Decision decision, Placement placement)
    {
        var inches = placement.Known ? placement.WidthPt / 72.0 : 0;
        double Dpi(int pixels) => inches > 0 ? pixels / inches : 0;
        switch (decision)
        {
            case BilevelDecision b:
                outcome.Bilevel++;
                outcome.TextDpi = outcome.TextDpi.Include(Dpi(b.Image.Width));
                break;
            case LayersDecision l:
                outcome.Layered++;
                outcome.TextDpi = outcome.TextDpi.Include(Dpi(l.Layers.Text.Width));
                outcome.BackgroundDpi = outcome.BackgroundDpi.Include(Dpi(l.Layers.BackgroundWidth));
                break;
            case JpegDecision j:
                outcome.Pictures++;
                outcome.PictureDpi = outcome.PictureDpi.Include(Dpi(j.Width));
                break;
            case FlateDecision f:
                outcome.Pictures++;
                outcome.PictureDpi = outcome.PictureDpi.Include(Dpi(f.Width));
                break;
        }
    }

    // ----- План: где и насколько крупно показана каждая картинка -----

    internal static Dictionary<int, Placement> CollectPlan(Document inspection, CancellationToken ct)
    {
        var plan = new Dictionary<int, Placement>();
        for (var pageIndex = 0; pageIndex < inspection.PageCount; pageIndex++)
        {
            ct.ThrowIfCancellationRequested();
            var page = inspection[pageIndex];
            var rect = page.Rect;
            var area = Math.Max(1.0, Math.Abs(rect.Width * rect.Height));
            try
            {
                foreach (var info in page.GetImageInfo(false, true))
                {
                    if (info.Xref <= 0) continue; // встроенные картинки заменять нечем
                    var placement = Get(plan, info.Xref, pageIndex);
                    var (w, h) = ShownSize(info);
                    placement.WidthPt = Math.Max(placement.WidthPt, w);
                    placement.HeightPt = Math.Max(placement.HeightPt, h);
                    placement.Cover = Math.Max(placement.Cover, w * h / area);
                }
            }
            catch (Exception)
            {
                // Размещение не прочиталось — плотность останется неизвестной,
                // решение по этой картинке будет осторожным.
            }

            // Картинки из ресурсов, которые трассировка не нашла (внутри форм и
            // т.п.), тоже участвуют — без уменьшения, раз плотность неизвестна.
            try
            {
                foreach (var entry in inspection.GetPageImages(pageIndex, false))
                    if (entry.Xref > 0) Get(plan, entry.Xref, pageIndex);
            }
            catch (Exception)
            {
                // список ресурсов не прочитался — работаем с тем, что нашли
            }
        }
        return plan;
    }

    private static Placement Get(Dictionary<int, Placement> plan, int xref, int pageIndex)
    {
        if (!plan.TryGetValue(xref, out var placement))
            plan[xref] = placement = new Placement();
        placement.FirstPage = Math.Min(placement.FirstPage, pageIndex);
        if (!placement.Pages.Contains(pageIndex)) placement.Pages.Add(pageIndex);
        return placement;
    }

    /// <summary>
    /// Показанный размер в пунктах — из матрицы размещения. Описанный
    /// прямоугольник у повёрнутой картинки врёт: скан «на боку» выглядел бы
    /// в полтора раза плотнее.
    /// </summary>
    private static (double Width, double Height) ShownSize(Block info)
    {
        var m = info.Transform;
        var w = Math.Sqrt((double)m.A * m.A + (double)m.B * m.B);
        var h = Math.Sqrt((double)m.C * m.C + (double)m.D * m.D);
        if (w > 0.01 && h > 0.01) return (w, h);
        var b = info.Bbox;
        return (Math.Abs(b.Width), Math.Abs(b.Height));
    }

    /// <summary>Байт на скан страницы: около 100 КБ на A4 в «умном» режиме, по площади показа.</summary>
    internal static int PageBudget(int quality, Placement placement)
    {
        var area = Math.Clamp(placement.WidthPt * placement.HeightPt / (595.0 * 842.0), 0.25, 4.0);
        return (int)(Math.Clamp(PageBudgetPerQuality * quality, 45.0, 130.0) * 1024 * area);
    }

    // ----- Решение по одной картинке -----

    private static Decision? Decide(Document inspection, int xref, Placement placement, PdfCompressionRequest request)
    {
        var meta = ReadMeta(inspection, xref);
        if (meta == null || meta.Length <= MinStreamBytes) return null;
        if (meta.Width < 16 || meta.Height < 16 || (long)meta.Width * meta.Height > MaxPixels) return null;

        double sx = 1, sy = 1;
        (int Width, int Height)? scanSize = null;
        ScanJob? scan = null;
        if (placement.Known)
        {
            var dpiX = meta.Width / (placement.WidthPt / 72.0);
            var dpiY = meta.Height / (placement.HeightPt / 72.0);
            // Скан листа, достаточно плотный для 1-битного текста, читается до
            // 300 DPI; дальше выбор между 1-битом, слоями и JPEG. CMYK остаётся
            // JPEG: его цвета после перевода в RGB путают классификатор.
            if (request.ScanText && meta.Components is 1 or 3 && placement.Cover >= ScanCover &&
                Math.Min(dpiX, dpiY) >= BilevelMinDpi * 0.98) // 200 DPI выходит 199,99 из-за округления
            {
                var fx = BilevelDpi / dpiX < 0.95 ? BilevelDpi / dpiX : 1.0;
                var fy = BilevelDpi / dpiY < 0.95 ? BilevelDpi / dpiY : 1.0;
                scanSize = (Math.Max(16, (int)Math.Round(meta.Width * fx)), Math.Max(16, (int)Math.Round(meta.Height * fy)));
                scan = new ScanJob(
                    Math.Min(dpiX * fx, dpiY * fy),
                    PageBudget(request.Quality, placement),
                    // слоям нужны квадратные пиксели (факс 204×98 — только 1-бит или JPEG),
                    // а картинка под необязательным содержимым (/OC) остаётся картинкой
                    Math.Abs(dpiX - dpiY) <= 0.03 * Math.Max(dpiX, dpiY) && !meta.HasOptionalContent,
                    Math.Clamp(request.TargetDpi * 0.77, 60, 100),
                    Math.Clamp(request.Quality - 18, 35, 55));
            }
            if (Math.Max(dpiX, dpiY) > request.TargetDpi * DownsampleTrigger)
            {
                // каждая ось к цели отдельно: растянутый скан не теряет менее плотную ось
                sx = Math.Min(1.0, request.TargetDpi / dpiX);
                sy = Math.Min(1.0, request.TargetDpi / dpiY);
            }
        }

        var owned = new List<Pixmap>();
        try
        {
            // MuPDF сам применяет Decode, Indexed и ICC.
            var pix = new Pixmap(inspection, xref);
            owned.Add(pix);
            if (pix.Alpha != 0)
            {
                pix = new Pixmap(pix, 0);
                owned.Add(pix);
            }
            var converted = false;
            if (pix.N >= 4)
            {
                // CMYK → RGB: четырёхкомпонентный JPEG читают не все программы
                pix = new Pixmap(Colorspace.Rgb, pix);
                owned.Add(pix);
                converted = true;
            }
            if (pix.N is not (1 or 3)) return null;

            var raster = MuPdfScanCodec.ToRaster(pix);
            var newW = Math.Max(16, (int)Math.Round(meta.Width * sx));
            var newH = Math.Max(16, (int)Math.Round(meta.Height * sy));
            var picturePix = newW == pix.Width && newH == pix.Height ? pix : new Pixmap(pix, newW, newH, null!);
            if (!ReferenceEquals(picturePix, pix)) owned.Add(picturePix);
            var jpeg = picturePix.ToBytes("jpeg", request.Quality);
            var keepCs = meta.Icc && !converted ? meta.ColourSpace : "";
            Decision best = new JpegDecision(jpeg, picturePix.Width, picturePix.Height, picturePix.N, keepCs);

            // Схема или скриншот: без потерь, пока это не втрое тяжелее JPEG.
            // У JPEG-исходника совпадающих соседей не бывает, его не проверяем.
            if (!meta.Jpeg)
            {
                var picture = ReferenceEquals(picturePix, pix) ? raster : MuPdfScanCodec.ToRaster(picturePix);
                if (ImageCodecChooser.LooksLikeGraphics(picture.Pixels, picture.Width, picture.Height, picture.Channels))
                {
                    var flate = Deflate(picture.Pixels);
                    if (ImageCodecChooser.LosslessWins(flate.Length, jpeg.Length))
                        best = new FlateDecision(flate, picture.Width, picture.Height, picture.Channels, keepCs);
                }
            }

            if (scan != null && scanSize is { } size)
            {
                var scanRaster = raster.ResizeLanczos(size.Width, size.Height);
                var bilevel = EncodeBilevel(scanRaster, scan);
                if (bilevel != null && bilevel.Data.Length < best.Bytes)
                {
                    best = new BilevelDecision(bilevel);
                }
                else if (scan.Layers)
                {
                    // Мерило — JPEG той же плотности и качества, уменьшенный
                    // Lanczos: на нём подобраны допуски сравнения. Если слои
                    // не прошли, остаётся обычный JPEG, как и прежде.
                    var yardstick = MuPdfScanCodec.Instance.EncodeJpeg(
                        raster.ResizeLanczos(newW, newH), request.Quality);
                    var layers = ScanLayerEncoder.Encode(
                        scanRaster, scan.Dpi, scan.Budget, MuPdfScanCodec.Instance,
                        scan.BackgroundDpi, scan.BackgroundQuality, compareJpeg: yardstick);
                    if (layers != null && layers.TotalBytes < best.Bytes)
                        best = new LayersDecision(layers, keepCs);
                }
            }

            return best.Bytes < meta.Length * WorthwhileImageRatio ? best : null;
        }
        finally
        {
            foreach (var p in owned) p.Dispose();
        }
    }

    /// <summary>
    /// CCITT G4 чисто чёрно-белого скана текста: наибольшее из 300/240/200 DPI,
    /// что укладывается в бюджет страницы. null — на странице есть то, что 1-бит потеряет.
    /// </summary>
    private static G4Image? EncodeBilevel(ScanRaster scan, ScanJob job)
    {
        var threshold = BilevelClassifier.Threshold(scan);
        if (threshold == null) return null;
        var gray = scan.ToGray();
        G4Image? result = null;
        foreach (var (w, h) in MaskSizes(gray.Width, gray.Height, job.Dpi))
        {
            var scaled = gray.Width == w && gray.Height == h ? gray : gray.ResizeBox(w, h);
            var ink = BilevelClassifier.Cut(scaled, threshold.Value);
            result = new G4Image(CcittG4Encoder.Encode(ink.Pixels, w, h), w, h);
            if (result.Data.Length <= job.Budget) break;
        }
        return result;
    }

    private static List<(int Width, int Height)> MaskSizes(int width, int height, double dpi)
    {
        var sizes = new List<(int, int)>();
        foreach (var target in ScanLayerEncoder.MaskDpis)
        {
            if (target > dpi * 1.02 || target < BilevelMinDpi) continue;
            var f = target >= dpi * 0.98 ? 1.0 : target / dpi;
            sizes.Add((Math.Max(16, (int)Math.Round(width * f)), Math.Max(16, (int)Math.Round(height * f))));
        }
        if (sizes.Count == 0) sizes.Add((width, height));
        return sizes;
    }

    private static byte[] Deflate(byte[] samples)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
            z.Write(samples, 0, samples.Length);
        return output.ToArray();
    }

    // ----- Ключи изображения без декодирования -----

    private static ImageMeta? ReadMeta(Document doc, int xref)
    {
        (string Kind, string Value) Key(string name)
        {
            try
            {
                var (kind, value) = doc.XrefGetKey(xref, name);
                return (kind ?? "null", value ?? "null");
            }
            catch (Exception)
            {
                return ("null", "null");
            }
        }

        if (Key("Subtype").Value != "/Image") return null;

        // Прозрачность (мягкая маска, цветовой ключ, трафарет) JPEG испортит.
        var smask = Key("SMask");
        var opaqueMask = smask.Kind == "xref" && MaskIsOpaque(doc, smask.Value);
        if ((smask.Kind != "null" && !opaqueMask) || Key("Mask").Kind != "null") return null;
        if (Key("ImageMask").Value == "true") return null;

        var filter = Key("Filter").Value;
        // CCITT/JBIG2 плотнее любого JPEG, а JPX перекодировать — риск без выгоды.
        if (filter.Contains("CCITT", StringComparison.Ordinal) ||
            filter.Contains("JBIG2", StringComparison.Ordinal) ||
            filter.Contains("JPX", StringComparison.Ordinal))
            return null;

        var bpc = Key("BitsPerComponent");
        if (bpc.Kind == "int" && int.TryParse(bpc.Value, out var bits) && bits <= 1)
            return null; // 1-битные: уменьшение рассыпает буквы

        var cs = Key("ColorSpace");
        var csText = ObjectText(doc, cs.Value, 2);
        // Плашечные цвета, Lab и узоры: перевод в RGB меняет вид документа.
        if (csText.Contains("/Separation", StringComparison.Ordinal) ||
            csText.Contains("/DeviceN", StringComparison.Ordinal) ||
            csText.Contains("/Lab", StringComparison.Ordinal) ||
            csText.Contains("/Pattern", StringComparison.Ordinal))
            return null;

        var indexed = csText.Contains("/Indexed", StringComparison.Ordinal);
        var components = 0;
        if (!indexed)
        {
            if (csText.Contains("/DeviceGray", StringComparison.Ordinal) || csText.Contains("/CalGray", StringComparison.Ordinal))
                components = 1;
            else if (csText.Contains("/DeviceRGB", StringComparison.Ordinal) || csText.Contains("/CalRGB", StringComparison.Ordinal))
                components = 3;
            else if (csText.Contains("/DeviceCMYK", StringComparison.Ordinal))
                components = 4;
            var match = Regex.Match(csText, @"/N (\d)");
            if (csText.Contains("/ICCBased", StringComparison.Ordinal) && match.Success)
                components = match.Groups[1].Value[0] - '0';
        }

        if (!int.TryParse(Key("Width").Value, out var width) || !int.TryParse(Key("Height").Value, out var height))
            return null;

        return new ImageMeta(
            width, height,
            filter.Contains("DCT", StringComparison.Ordinal),
            cs.Kind is "xref" or "array" or "name" ? cs.Value : "",
            csText.Contains("/ICCBased", StringComparison.Ordinal) && !indexed,
            components,
            StreamLength(doc, xref),
            Key("OC").Kind != "null");
    }

    /// <summary>
    /// Отбросить можно только обычную, целиком белую 8-битную маску (старые
    /// версии NexusPDF писали такую даже к JPEG). Настоящая альфа — никогда.
    /// </summary>
    private static bool MaskIsOpaque(Document doc, string value)
    {
        try
        {
            var xref = int.Parse(value.Split(' ')[0], CultureInfo.InvariantCulture);
            if (doc.XrefGetKey(xref, "BitsPerComponent").Item2 != "8") return false;
            if (doc.XrefGetKey(xref, "ColorSpace").Item2 != "/DeviceGray") return false;
            foreach (var key in new[] { "Decode", "Mask", "SMask" })
                if (doc.XrefGetKey(xref, key).Item1 != "null") return false;
            var width = int.Parse(doc.XrefGetKey(xref, "Width").Item2, CultureInfo.InvariantCulture);
            var height = int.Parse(doc.XrefGetKey(xref, "Height").Item2, CultureInfo.InvariantCulture);
            if ((long)width * height is <= 0 or > 40_000_000) return false;
            var pixels = doc.XrefStream(xref);
            return pixels is { Length: > 0 } && pixels.Length == (long)width * height &&
                   Array.TrueForAll(pixels, p => p == 255);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static long StreamLength(Document doc, int xref)
    {
        try
        {
            var (kind, value) = doc.XrefGetKey(xref, "Length");
            if (kind == "int" && long.TryParse(value, out var length)) return length;
            if (kind == "xref")
            {
                var target = int.Parse(value.Split(' ')[0], CultureInfo.InvariantCulture);
                if (long.TryParse(doc.XrefObject(target, true).Trim(), out length)) return length;
            }
        }
        catch (Exception)
        {
            // ниже — по самим данным
        }
        try
        {
            return doc.XrefStreamRaw(xref)?.Length ?? 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>
    /// Текст значения и объектов, на которые оно ссылается: у ICCBased число
    /// компонентов лежит в словаре профиля, у Indexed база — отдельным объектом.
    /// </summary>
    private static string ObjectText(Document doc, string value, int depth)
    {
        var parts = new List<string> { value ?? "" };
        if (depth > 0 && !string.IsNullOrEmpty(value))
        {
            foreach (Match m in Regex.Matches(value, @"(\d+) \d+ R"))
            {
                try
                {
                    var target = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                    parts.Add(ObjectText(doc, doc.XrefObject(target, true) ?? "", depth - 1));
                }
                catch (Exception)
                {
                    // битая ссылка — оцениваем по тому, что есть
                }
            }
        }
        return string.Join(" ", parts);
    }

    // ----- Подмена на месте: все ссылки страниц и форм остаются -----

    private static void Apply(Document doc, int xref, Decision decision)
    {
        switch (decision)
        {
            case JpegDecision j:
                ReplaceImage(doc, xref,
                    $"<< /Type /XObject /Subtype /Image /Width {j.Width} /Height {j.Height} " +
                    $"/ColorSpace {(j.Channels == 1 ? "/DeviceGray" : "/DeviceRGB")} /BitsPerComponent 8 >>",
                    j.Data, "/DCTDecode", null, j.KeepColourSpace);
                break;
            case FlateDecision f:
                ReplaceImage(doc, xref,
                    $"<< /Type /XObject /Subtype /Image /Width {f.Width} /Height {f.Height} " +
                    $"/ColorSpace {(f.Channels == 1 ? "/DeviceGray" : "/DeviceRGB")} /BitsPerComponent 8 >>",
                    f.Data, "/FlateDecode", null, f.KeepColourSpace);
                break;
            case BilevelDecision b:
                ReplaceImage(doc, xref,
                    $"<< /Type /XObject /Subtype /Image /Width {b.Image.Width} /Height {b.Image.Height} " +
                    "/ColorSpace /DeviceGray /BitsPerComponent 1 >>",
                    b.Image.Data, "/CCITTFaxDecode", G4Parms(b.Image), "");
                break;
            case LayersDecision l:
                ApplyLayers(doc, xref, l.Layers, l.KeepColourSpace);
                break;
        }
    }

    /// <summary>
    /// Новый объект собирается отдельно и копируется поверх старого (Page.ReplaceImage
    /// вставляет временный рисунок и может стереть содержимое страницы).
    /// </summary>
    private static void ReplaceImage(Document doc, int xref, string dictionary, byte[] data,
        string filter, string? decodeParms, string keepColourSpace)
    {
        var replacement = doc.GetNewXref();
        doc.UpdateObject(replacement, dictionary);
        doc.UpdateStream(replacement, data, compress: false);
        doc.XrefSetKey(replacement, "Filter", filter);
        if (decodeParms != null) doc.XrefSetKey(replacement, "DecodeParms", decodeParms);
        if (!string.IsNullOrEmpty(keepColourSpace)) doc.XrefSetKey(replacement, "ColorSpace", keepColourSpace);
        doc.XrefCopy(replacement, xref, KeepOnReplace);
    }

    private static string G4Parms(G4Image image) =>
        $"<< /K -1 /Columns {image.Width} /Rows {image.Height} /BlackIs1 false >>";

    /// <summary>
    /// Объект картинки становится формой того же размера, которая рисует слой
    /// бумаги, цветные чернила через их маску и чёрный текст через свою. Это тот
    /// же объект, поэтому все страницы и формы, которые его показывают, работают
    /// как прежде. ICC-профиль скана переходит на слои бумаги и чернил.
    /// </summary>
    private static void ApplyLayers(Document doc, int xref, ScanLayers layers, string keepColourSpace)
    {
        int Image(byte[] data, int width, int height, int channels, string extra)
        {
            var created = doc.GetNewXref();
            doc.UpdateObject(created,
                $"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /BitsPerComponent 8 " +
                $"/ColorSpace {(channels == 1 ? "/DeviceGray" : "/DeviceRGB")} /Interpolate true{extra} >>");
            doc.UpdateStream(created, data, compress: false);
            doc.XrefSetKey(created, "Filter", "/DCTDecode");
            if (!string.IsNullOrEmpty(keepColourSpace)) doc.XrefSetKey(created, "ColorSpace", keepColourSpace);
            return created;
        }

        int Mask(G4Image image)
        {
            var created = doc.GetNewXref();
            doc.UpdateObject(created,
                $"<< /Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} " +
                "/ImageMask true /BitsPerComponent 1 >>");
            doc.UpdateStream(created, image.Data, compress: false);
            doc.XrefSetKey(created, "Filter", "/CCITTFaxDecode");
            doc.XrefSetKey(created, "DecodeParms", G4Parms(image));
            return created;
        }

        var paper = Image(layers.Background, layers.BackgroundWidth, layers.BackgroundHeight, layers.BackgroundChannels, "");
        var resources = $"/P {paper} 0 R";
        var content = "/P Do";
        if (layers.Tint != null)
        {
            var tintMask = Mask(layers.Tint);
            var ink = Image(layers.Foreground, layers.ForegroundWidth, layers.ForegroundHeight, 3, $" /Mask {tintMask} 0 R");
            resources += $" /I {ink} 0 R";
            content += " /I Do";
        }
        var text = Mask(layers.Text);
        resources += $" /T {text} 0 R";
        content += " q " + (layers.InkLevel / 255.0).ToString("0.000", CultureInfo.InvariantCulture) + " g /T Do Q";

        doc.UpdateObject(xref,
            $"<< /Type /XObject /Subtype /Form /BBox [0 0 1 1] /Resources << /XObject << {resources} >> >> >>");
        doc.UpdateStream(xref, System.Text.Encoding.ASCII.GetBytes(content), compress: false);
    }
}
