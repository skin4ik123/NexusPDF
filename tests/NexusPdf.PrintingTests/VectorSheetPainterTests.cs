using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Printing;
using NexusPdf.Printing.Windows;

namespace NexusPdf.PrintingTests;

/// <summary>
/// Векторный лист в WPF — то, что уходит на принтер XPS-ом. Здесь он
/// рисуется в растр 72 dpi (точка растра = пункт листа) и проверяется по
/// точкам: заливки, обводки, обрезки, прозрачность, маски, картинки.
/// </summary>
public sealed class VectorSheetPainterTests
{
    private const int W = 200, H = 100;

    private const uint Black = 0xFF000000, Red = 0xFFFF0000, Green = 0xFF00FF00, Blue = 0xFF0000FF;

    private static VectorPath Box(double x, double y, double w, double h) => new(
        [VectorVerb.Move, VectorVerb.Line, VectorVerb.Line, VectorVerb.Line, VectorVerb.Close],
        [(float)x, (float)y, (float)(x + w), (float)y, (float)(x + w), (float)(y + h), (float)x, (float)(y + h)]);

    private static VectorPath Join(VectorPath a, VectorPath b) =>
        new([.. a.Verbs, .. b.Verbs], [.. a.Coords, .. b.Coords]);

    private static VectorPath Line(double x0, double y0, double x1, double y1) =>
        new([VectorVerb.Move, VectorVerb.Line], [(float)x0, (float)y0, (float)x1, (float)y1]);

    private static VectorStrokeStyle Pen(float width, float[]? dashes = null) => new(
        width, VectorLineCap.Butt, VectorLineCap.Butt, VectorLineCap.Butt, VectorLineJoin.Miter, 10, dashes, 0);

    private static VectorDrawing Drawing(params VectorOp[] ops)
    {
        var drawing = new VectorDrawing();
        drawing.Ops.AddRange(ops);
        return drawing;
    }

    /// <summary>Лист W×H пунктов → BGRA 72 dpi на белой бумаге.</summary>
    private static byte[] Paint(VectorDrawing drawing, ColorMode color = ColorMode.Color, RectPt? clip = null)
    {
        var plan = new SheetPlan
        {
            SheetIndex = 0,
            PaperSizePt = new SizePt(W, H),
            PrintableAreaPt = new RectPt(0, 0, W, H),
            HardMarginsPt = MarginsPt.Uniform(0),
            Pages = [],
            Color = color,
        };
        var sheet = new VectorSheet(plan, [new VectorSheetPage(clip ?? new RectPt(0, 0, W, H), drawing)]);
        var pixels = new byte[W * H * 4];
        OnSta(() =>
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, W * 96.0 / 72, H * 96.0 / 72));
                VectorSheetPainter.Paint(dc, sheet, hairlinePt: 1);
            }
            var bitmap = new RenderTargetBitmap(W, H, 72, 72, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            bitmap.CopyPixels(pixels, W * 4, 0);
        });
        return pixels;
    }

    private static void OnSta(Action action)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        error?.Throw();
    }

    /// <summary>Цвет точки (R, G, B).</summary>
    private static (int R, int G, int B) At(byte[] px, int x, int y)
    {
        var o = (y * W + x) * 4;
        return (px[o + 2], px[o + 1], px[o]);
    }

    private static void Near((int R, int G, int B) expected, (int R, int G, int B) actual, int tolerance = 8)
    {
        Assert.True(
            Math.Abs(expected.R - actual.R) <= tolerance &&
            Math.Abs(expected.G - actual.G) <= tolerance &&
            Math.Abs(expected.B - actual.B) <= tolerance,
            $"ожидалось {expected}, на листе {actual}");
    }

    private static readonly (int, int, int) White = (255, 255, 255);

    [Fact]
    public void Fills_Clips_And_Transparency_Land_Where_The_Record_Says()
    {
        var px = Paint(Drawing(
            new VectorFill(Box(10, 10, 30, 30), VectorMatrix.Identity, false, Red),
            // Квадрат с дыркой по правилу чёт-нечет.
            new VectorFill(Join(Box(110, 5, 40, 40), Box(120, 15, 20, 20)), VectorMatrix.Identity, true, Green),
            // Синяя заливка во всю нижнюю половину, но видна только в обрезке.
            new VectorClip(Box(10, 60, 30, 30), VectorMatrix.Identity, false),
            new VectorFill(Box(0, 50, 100, 50), VectorMatrix.Identity, false, Blue),
            VectorPop.Instance,
            // Чёрное с прозрачностью 0.5 — серое.
            new VectorOpacity(0.5f),
            new VectorFill(Box(150, 60, 40, 30), VectorMatrix.Identity, false, Black),
            VectorPop.Instance));

        Near((255, 0, 0), At(px, 25, 25));
        Near((0, 255, 0), At(px, 113, 25));
        Near(White, At(px, 130, 25));
        Near((0, 0, 255), At(px, 25, 75));
        Near(White, At(px, 60, 75));
        Near((128, 128, 128), At(px, 170, 75));
    }

    [Fact]
    public void Matrix_Places_The_Path_On_The_Sheet()
    {
        // Единичный квадрат, растянутый матрицей в 20×10 на (50, 40).
        var px = Paint(Drawing(new VectorFill(Box(0, 0, 1, 1), new VectorMatrix(20, 0, 0, 10, 50, 40), false, Black)));

        Near((0, 0, 0), At(px, 60, 45));
        Near(White, At(px, 45, 45));
        Near(White, At(px, 60, 55));
    }

    [Fact]
    public void Zero_Width_Stroke_Prints_As_A_Hairline()
    {
        // В PDF нулевая толщина — «самая тонкая линия устройства»; в WPF перо
        // нулевой толщины не рисует ничего, и линия бланка пропала бы с бумаги.
        var px = Paint(Drawing(new VectorStroke(Line(20, 50.5, 180, 50.5), VectorMatrix.Identity, Pen(0), Black)));

        Assert.True(At(px, 100, 50).R < 80, $"волосяной линии нет: {At(px, 100, 50)}");
    }

    [Fact]
    public void Dashes_Are_Measured_In_Path_Units_Not_Pen_Widths()
    {
        // Пунктир 6/3 пункта пером 2 пункта: штрих 10–16, пробел 16–19, штрих 19–25.
        var px = Paint(Drawing(new VectorStroke(Line(10, 90, 100, 90), VectorMatrix.Identity, Pen(2, [6, 3]), Black)));

        Near((0, 0, 0), At(px, 13, 90), 40);
        Near(White, At(px, 17, 90), 40);
        Near((0, 0, 0), At(px, 22, 90), 40);
    }

    [Fact]
    public void Page_Clip_Cuts_The_Page_To_Its_Cell()
    {
        var px = Paint(Drawing(new VectorFill(Box(0, 0, W, H), VectorMatrix.Identity, false, Black)),
            clip: new RectPt(50, 0, 100, H));

        Near(White, At(px, 25, 50));
        Near((0, 0, 0), At(px, 100, 50));
        Near(White, At(px, 175, 50));
    }

    [Fact]
    public void Grayscale_Sheet_Uses_The_Same_Luma_As_The_Raster()
    {
        var px = Paint(Drawing(new VectorFill(Box(10, 10, 30, 30), VectorMatrix.Identity, false, Red)), ColorMode.Grayscale);

        // 0.299 × 255 — как у растра листа в оттенках серого.
        Near((76, 76, 76), At(px, 25, 25), 2);
    }

    [Fact]
    public void Soft_Mask_Lets_Paint_Through_Only_Where_Opaque()
    {
        // Маска 4×1: левая половина непрозрачна, правая прозрачна.
        var px = Paint(Drawing(
            new VectorMask(4, 1, [255, 255, 0, 0], new VectorMatrix(40, 0, 0, 20, 120, 60)),
            new VectorFill(Box(120, 60, 40, 20), VectorMatrix.Identity, false, Black),
            VectorPop.Instance));

        Near((0, 0, 0), At(px, 132, 70));
        Near(White, At(px, 147, 70));
    }

    [Fact]
    public void Picture_Without_Interpolation_Is_Drawn_In_Steps()
    {
        // Две точки — чёрная и белая — на 40 пунктов: граница остаётся резкой,
        // как у штрихкода, а не расплывается полутоном на полкартинки.
        byte[] pixels = [0, 0, 0, 255, 255, 255, 255, 255];
        var px = Paint(Drawing(new VectorImage(2, 1, pixels, new VectorMatrix(40, 0, 0, 20, 20, 40), Interpolate: false)));

        Near((0, 0, 0), At(px, 37, 50), 4);
        Near(White, At(px, 42, 50), 4);
        Near(White, At(px, 10, 50), 0);
    }
}
