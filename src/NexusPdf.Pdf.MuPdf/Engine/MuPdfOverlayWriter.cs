using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Правки страницы (новый текст, картинки, пометки, замены) → объекты PDF.
///
/// Координаты правок — отображаемые пункты страницы в её итоговой ориентации
/// (с /Rotate): это пространство страницы MuPDF. В координаты PDF их переводит
/// рамка страницы (<see cref="MuPdfContent.Frame"/>), та же, по которой
/// страница рисуется и отдаёт текст, поэтому правка ложится ровно туда, где
/// её видел пользователь.
/// </summary>
internal sealed class MuPdfOverlayWriter
{
    private readonly PdfDocument _doc;
    private readonly PdfObj _page;
    private readonly int _rotation;
    private readonly double _width;
    private readonly double _height;
    private readonly Affine _pageToUser;
    private readonly StringBuilder _content = new();

    private MuPdfOverlayWriter(PdfDocument doc, PdfObj page)
    {
        _doc = doc;
        _page = page;
        _rotation = MuPdfContent.Rotation(page);
        (_width, _height, _pageToUser) = MuPdfContent.Frame(page);
    }

    public static void Apply(PdfDocument doc, int pageIndex, IReadOnlyList<PageOverlay> overlays, int extraQuarterTurns)
    {
        if (overlays.Count == 0)
            return;
        var writer = new MuPdfOverlayWriter(doc, mupdf.mupdf.pdf_lookup_page_obj(doc, pageIndex));
        writer.ApplyAll(overlays, ((extraQuarterTurns % 4) + 4) % 4);
    }

    private void ApplyAll(IReadOnlyList<PageOverlay> overlays, int extraQuarterTurns)
    {
        foreach (var raw in overlays)
        {
            var (overlay, extraAngle) = OverlayDisplayMapper.ToFrame(raw, extraQuarterTurns, _width, _height);
            switch (overlay)
            {
                case ImageOverlay image:
                    AddImage(image, extraAngle);
                    break;
                default:
                    throw MuPdfRenderEngine.Pending("правка «" + overlay.GetType().Name + "»");
            }
        }
        MuPdfContent.Append(_doc, _page, _content.ToString());
    }

    /// <summary>
    /// Единичный квадрат изображения масштабируется до отображаемого
    /// прямоугольника, доворачивается на 90°·/Rotate (+ добавка, если страницу
    /// повернули после размещения) и центрируется в точке, соответствующей
    /// центру прямоугольника, — изображение стоит на экране прямо.
    /// </summary>
    private void AddImage(ImageOverlay image, double extraAngleDeg)
    {
        if (!double.IsFinite(image.XPt) || !double.IsFinite(image.YPt) ||
            !(image.WidthPt > 0) || !(image.HeightPt > 0))
            throw new PdfEngineException("Некорректное положение изображения.");

        var xobject = MuPdfImageWriter.Add(_doc, image.Bgra, image.PixelWidth, image.PixelHeight, image.EncodedJpeg);
        var name = MuPdfContent.AddResource(_doc, _page, "XObject", "NxIm", xobject);

        var (cx, cy) = _pageToUser.Apply(image.XPt + image.WidthPt / 2, image.YPt + image.HeightPt / 2);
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
        _content.Append("q ")
            .Append(MuPdfContent.Num(a)).Append(' ').Append(MuPdfContent.Num(b)).Append(' ')
            .Append(MuPdfContent.Num(c)).Append(' ').Append(MuPdfContent.Num(d)).Append(' ')
            .Append(MuPdfContent.Num(e)).Append(' ').Append(MuPdfContent.Num(f))
            .Append(" cm /").Append(name).Append(" Do Q\n");
    }
}
