using System.Globalization;
using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Правки страницы (новый текст, картинки, пометки, замены) → объекты PDF.
///
/// Координаты правок — отображаемые пункты страницы в её итоговой ориентации
/// (с /Rotate): это пространство страницы MuPDF. В координаты PDF их переводит
/// рамка страницы (<see cref="MuPdfContent.Frame"/>), та же, по которой
/// страница рисуется и отдаёт текст, поэтому правка ложится ровно туда, где
/// её видел пользователь.
///
/// Новое содержимое дописывается одним потоком поверх старого (оно берётся в
/// q…Q). Пометки — настоящие аннотации со своим внешним видом.
/// </summary>
internal sealed partial class MuPdfOverlayWriter
{
    private readonly PdfDocument _doc;
    private readonly PdfObj _page;
    private readonly int _pageIndex;
    private readonly int _rotation;
    private readonly double _width;
    private readonly double _height;
    private readonly Affine _pageToUser;
    private readonly MuPdfOverlayFonts? _fonts;
    private readonly StringBuilder _content = new();
    private readonly Dictionary<int, string> _fontNames = [];
    private readonly Dictionary<(int Fill, int Stroke), string> _alphaStates = [];
    private PdfPage? _pdfPage;

    private MuPdfOverlayWriter(PdfDocument doc, int pageIndex, MuPdfOverlayFonts? fonts)
    {
        _doc = doc;
        _pageIndex = pageIndex;
        _page = mupdf.mupdf.pdf_lookup_page_obj(doc, pageIndex);
        _fonts = fonts;
        _rotation = MuPdfContent.Rotation(_page);
        (_width, _height, _pageToUser) = MuPdfContent.Frame(_page);
    }

    /// <param name="fonts">Шрифты документа; null — правки без текста (изображения), шрифт не понадобится.</param>
    /// <returns>Менялось ли содержимое страницы (а не только её аннотации).</returns>
    public static bool Apply(
        PdfDocument doc, int pageIndex, IReadOnlyList<PageOverlay> overlays, int extraQuarterTurns, MuPdfOverlayFonts? fonts)
    {
        if (overlays.Count == 0)
            return false;
        var writer = new MuPdfOverlayWriter(doc, pageIndex, fonts);
        writer.ApplyAll(overlays, ((extraQuarterTurns % 4) + 4) % 4);
        return overlays.Any(o => o is not (NoteAnnotationDraft or ShapeAnnotationDraft or TextMarkupDraft
            or InkAnnotationDraft or MeasurementDraft));
    }

    private MuPdfOverlayFonts Fonts =>
        _fonts ?? throw new PdfEngineException("Для этой правки нужны шрифты, а они не переданы.");

    private PdfPage PdfPage => _pdfPage ??= mupdf.mupdf.pdf_load_page(_doc, _pageIndex);

    private void ApplyAll(IReadOnlyList<PageOverlay> overlays, int extraQuarterTurns)
    {
        try
        {
            // Порядок — как у прежней записи: сначала замена страницы растром,
            // затем снятие и правка существующих объектов (по номерам, какими их
            // видел пользователь), потом всё новое поверх в порядке правок.
            var rasterReplaced = ApplyRasterReplacement(overlays);
            ApplyContentEdits(overlays, rasterReplaced);
            foreach (var raw in overlays)
            {
                if (raw is PageRasterReplacement or TextObjectReplacement or ImageObjectReplacement)
                    continue; // уже применены
                var (overlay, extraAngle) = OverlayDisplayMapper.ToFrame(raw, extraQuarterTurns, _width, _height);
                switch (overlay)
                {
                    case TextBlockReplacement replacement:
                        if (replacement.NewBlock is { } newBlock)
                            AddTextBlock(newBlock with { BlockId = replacement.BlockId });
                        break;
                    case TextParagraphReplacement paragraph:
                        // Абзац становится нашим блоком: после сохранения он правится как свой.
                        if (paragraph.NewBlock is { } paragraphBlock)
                            AddTextBlock(paragraphBlock.BlockId == Guid.Empty
                                ? paragraphBlock with { BlockId = Guid.NewGuid() }
                                : paragraphBlock);
                        break;
                    case TextBlockOverlay block:
                        AddTextBlock(block);
                        break;
                    case ImageOverlay image:
                        AddImage(image, extraAngle);
                        break;
                    case TextOverlay text:
                        AddText(text);
                        break;
                    case NoteAnnotationDraft note:
                        AddNote(note);
                        break;
                    case ShapeAnnotationDraft shape:
                        AddShape(shape);
                        break;
                    case TextMarkupDraft markup:
                        AddTextMarkup(markup);
                        break;
                    case InkAnnotationDraft ink:
                        AddInk(ink);
                        break;
                    case MeasurementDraft measurement:
                        AddMeasurement(measurement);
                        break;
                    case RegionEraseDraft erase:
                        // Заплатка цветом бумаги. Настоящее стирание делает
                        // растеризация при сохранении; здесь — чтобы предпросмотр
                        // и промежуточные проходы показывали будущий результат.
                        AddFilledRect(erase.XPt, erase.YPt, erase.WidthPt, erase.HeightPt, erase.FillArgb);
                        break;
                    case OcrTextLayerOverlay layer:
                        AddOcrLayer(layer, extraAngle);
                        break;
                    case OcrEditableTextOverlay editable:
                        AddOcrEditableLayer(editable, extraAngle);
                        break;
                    case RedactionDraft:
                        // Вымарка применяется растеризацией при сохранении
                        // (RedactionBaker); на экране её показывает ForDisplay.
                        break;
                    default:
                        throw new PdfEngineException("Неизвестный вид правки: «" + overlay.GetType().Name + "».");
                }
            }
            MuPdfContent.Append(_doc, _page, _content.ToString(), _underlay.ToString());
        }
        finally
        {
            _pdfPage?.Dispose();
        }
    }

    // ----- Геометрия -----

    /// <summary>Точка страницы (отображаемые пункты) → координаты PDF.</summary>
    private (double X, double Y) ToUser(double x, double y) => _pageToUser.Apply(x, y);

    /// <summary>Прямоугольник страницы → прямоугольник PDF (повороты кратны 90°, углы остаются углами).</summary>
    private (double X0, double Y0, double X1, double Y1) ToUserRect(double x, double y, double width, double height) =>
        _pageToUser.ApplyRect(x, y, x + width, y + height);

    /// <summary>
    /// Пространство глифов (начало — точка базовой линии, ось y вверх) →
    /// координаты PDF. Текст повёрнут на экране на <paramref name="ccwDegrees"/>
    /// против часовой стрелки вокруг (x, y).
    /// </summary>
    private Affine GlyphToUser(double x, double y, double ccwDegrees)
    {
        var angle = ccwDegrees * Math.PI / 180.0;
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        return new Affine(cos, -sin, -sin, -cos, x, y).Then(_pageToUser);
    }

    // ----- Запись содержимого -----

    private static string Num(double value) => MuPdfContent.Num(value);

    private static string Matrix(Affine m) =>
        $"{Num(m.A)} {Num(m.B)} {Num(m.C)} {Num(m.D)} {Num(m.E)} {Num(m.F)}";

    /// <summary>Компоненты RGB цвета ARGB для операторов rg/RG.</summary>
    private static string Rgb(uint argb) =>
        $"{Num(((argb >> 16) & 0xFF) / 255.0)} {Num(((argb >> 8) & 0xFF) / 255.0)} {Num((argb & 0xFF) / 255.0)}";

    /// <summary>Шрифт в ресурсах страницы (одно имя на шрифт).</summary>
    private string FontResource(MuPdfEmbeddedFont font) =>
        FontResource(_doc, _page, _fontNames, font);

    private static string FontResource(PdfDocument doc, PdfObj owner, Dictionary<int, string> names, MuPdfEmbeddedFont font)
    {
        var num = mupdf.mupdf.pdf_to_num(font.Dict);
        if (!names.TryGetValue(num, out var name))
            names[num] = name = MuPdfContent.AddResource(doc, owner, "Font", "NxF", font.Dict);
        return name;
    }

    /// <summary>
    /// «/GSn gs » для непрозрачности заливки и обводки (0–255); пусто, если
    /// обе непрозрачны.
    /// </summary>
    private string Alpha(int fill, int stroke = 255)
    {
        if (fill >= 255 && stroke >= 255)
            return "";
        if (!_alphaStates.TryGetValue((fill, stroke), out var name))
            _alphaStates[(fill, stroke)] = name =
                MuPdfContent.AddResource(_doc, _page, "ExtGState", "NxGS", AlphaState(_doc, fill, stroke));
        return "/" + name + " gs ";
    }

    private static PdfObj AlphaState(PdfDocument doc, int fill, int stroke)
    {
        var state = mupdf.mupdf.pdf_add_new_dict(doc, 3);
        mupdf.mupdf.pdf_dict_puts(state, "Type", mupdf.mupdf.pdf_new_name("ExtGState"));
        mupdf.mupdf.pdf_dict_puts(state, "ca", mupdf.mupdf.pdf_new_real(Math.Clamp(fill, 0, 255) / 255f));
        mupdf.mupdf.pdf_dict_puts(state, "CA", mupdf.mupdf.pdf_new_real(Math.Clamp(stroke, 0, 255) / 255f));
        return state;
    }

    /// <summary>Закрашенный прямоугольник страницы — объект содержимого, а не аннотация.</summary>
    private void AddFilledRect(double x, double y, double width, double height, uint argb)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !(width > 0) || !(height > 0))
            return;
        var (x0, y0, x1, y1) = ToUserRect(x, y, width, height);
        _content.Append("q ").Append(Alpha((int)(argb >> 24)))
            .Append(Rgb(argb)).Append(" rg ")
            .Append(Num(x0)).Append(' ').Append(Num(y0)).Append(' ')
            .Append(Num(x1 - x0)).Append(' ').Append(Num(y1 - y0)).Append(" re f Q\n");
    }

    /// <summary>
    /// Единичный квадрат изображения масштабируется до отображаемого
    /// прямоугольника, доворачивается на 90°·/Rotate (+ добавка, если страницу
    /// повернули после размещения) и центрируется в точке, соответствующей
    /// центру прямоугольника, — изображение стоит на экране прямо.
    /// </summary>
    private readonly StringBuilder _underlay = new();

    private void AddImage(ImageOverlay image, double extraAngleDeg)
    {
        if (!double.IsFinite(image.XPt) || !double.IsFinite(image.YPt) ||
            !(image.WidthPt > 0) || !(image.HeightPt > 0))
            throw new PdfEngineException("Некорректное положение изображения.");

        var xobject = MuPdfImageWriter.Add(_doc, image.Bgra, image.PixelWidth, image.PixelHeight, image.EncodedJpeg);
        var name = MuPdfContent.AddResource(_doc, _page, "XObject", "NxIm", xobject);

        var (cx, cy) = ToUser(image.XPt + image.WidthPt / 2, image.YPt + image.HeightPt / 2);
        var angle = (90.0 * _rotation + extraAngleDeg) * Math.PI / 180.0;
        var cos = Math.Cos(angle);
        var sin = Math.Sin(angle);
        // Пункты страницы → единицы PDF (отличаются только при /UserUnit).
        var unit = Math.Sqrt(Math.Abs(_pageToUser.A * _pageToUser.D - _pageToUser.B * _pageToUser.C));
        var a = cos * image.WidthPt * unit;
        var b = sin * image.WidthPt * unit;
        var c = -sin * image.HeightPt * unit;
        var d = cos * image.HeightPt * unit;
        var e = cx - 0.5 * (a + c);
        var f = cy - 0.5 * (b + d);
        var output = image.Layer == ImageLayer.BehindPage ? _underlay : _content;
        output.Append("q ");
        if (image.Layer == ImageLayer.Multiply)
        {
            // Black text remains black under a blue stamp, even on an opaque scan.
            var state = AlphaState(_doc, image.Opacity, 255);
            mupdf.mupdf.pdf_dict_puts(state, "BM", mupdf.mupdf.pdf_new_name("Multiply"));
            var blend = MuPdfContent.AddResource(_doc, _page, "ExtGState", "NxBlend", state);
            output.Append('/').Append(blend).Append(" gs ");
        }
        else output.Append(Alpha(image.Opacity));
        output.Append(Matrix(new Affine(a, b, c, d, e, f)))
            .Append(" cm /").Append(name).Append(" Do Q\n");
    }

    private static string Int(int value) => value.ToString(CultureInfo.InvariantCulture);
}
