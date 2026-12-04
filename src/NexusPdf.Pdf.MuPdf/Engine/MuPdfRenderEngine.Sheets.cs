using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

public sealed partial class MuPdfRenderEngine
{
    public Task<IReadOnlyDictionary<int, string>> CreateSheetDocumentAsync(
        IReadOnlyList<SheetSpec> sheets, string targetPath, CancellationToken ct) =>
        _thread.InvokeAsync(() => CreateSheetDocumentCore(sheets, targetPath, ct), ct);

    /// <summary>
    /// Листы раскладки в новый PDF через PDF-устройство MuPDF: страница
    /// проигрывается тем же <c>RunPage</c>, что и для печати и экрана, но вместо
    /// растра команды пишутся в содержимое новой страницы — текст остаётся
    /// текстом со своими шрифтами, картинки и пути — своими.
    /// </summary>
    private IReadOnlyDictionary<int, string> CreateSheetDocumentCore(IReadOnlyList<SheetSpec> sheets, string targetPath, CancellationToken ct)
    {
        if (sheets.Count == 0)
            throw new PdfEngineException("Нет листов для сборки PDF.");

        using var doc = mupdf.mupdf.pdf_create_document();
        var failed = new Dictionary<int, string>();
        for (var i = 0; i < sheets.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var sheet = sheets[i];
            if (!(sheet.WidthPt > 1) || !(sheet.HeightPt > 1))
                throw new PdfEngineException($"Некорректный размер листа {i + 1}.");

            var mediabox = new FzRect(0, 0, (float)sheet.WidthPt, (float)sheet.HeightPt);
            var resources = mupdf.mupdf.pdf_new_dict(doc, 4);
            var contents = mupdf.mupdf.fz_new_buffer(4096);
            // Координаты раскладки — от верхнего левого угла листа, ось Y вниз.
            var device = mupdf.mupdf.pdf_new_pdf_device(doc,
                new FzMatrix(1, 0, 0, -1, 0, (float)sheet.HeightPt), resources, contents);
            try
            {
                foreach (var page in sheet.Pages)
                    Own(page.Source).DrawPageOnSheet(device, page);
                if (sheet.Overlay != null)
                    MuPdfVectorPlayer.Play(device, sheet.Overlay);
                device.fz_close_device();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Лист, который PDF-устройство не записало, подменяется растром;
                // в файле на его месте остаётся пустая страница того же размера.
                failed[i] = ex.Message;
                resources = mupdf.mupdf.pdf_new_dict(doc, 1);
                contents = mupdf.mupdf.fz_new_buffer(1);
            }
            finally
            {
                device.Dispose();
            }
            var pageObj = mupdf.mupdf.pdf_add_page(doc, mediabox, 0, resources, contents);
            mupdf.mupdf.pdf_insert_page(doc, -1, pageObj);
        }
        MuPdfWriter.Save(doc, targetPath, MuPdfSaveMode.Full, null);
        return failed;
    }
}

/// <summary>Заливки и обводки записи — на устройство MuPDF (метки листа в файле раскладки).</summary>
internal static class MuPdfVectorPlayer
{
    public static void Play(FzDevice device, VectorDrawing drawing)
    {
        var rgb = mupdf.mupdf.fz_device_rgb();
        var cp = new FzColorParams();
        foreach (var op in drawing.Ops)
        {
            switch (op)
            {
                case VectorFill fill:
                {
                    using var path = Path(fill.Path);
                    device.fz_fill_path(path, fill.EvenOdd ? 1 : 0, Fz(fill.Matrix), rgb, Colour(fill.Argb),
                        (fill.Argb >> 24) / 255f, cp);
                    break;
                }
                case VectorStroke stroke:
                {
                    using var path = Path(stroke.Path);
                    using var state = Stroke(stroke.Style);
                    device.fz_stroke_path(path, state, Fz(stroke.Matrix), rgb, Colour(stroke.Argb),
                        (stroke.Argb >> 24) / 255f, cp);
                    break;
                }
                default:
                    throw new NotSupportedException($"{op.GetType().Name}: поверх листа рисуются только заливки и обводки.");
            }
        }
    }

    private static FzMatrix Fz(VectorMatrix m) =>
        new((float)m.A, (float)m.B, (float)m.C, (float)m.D, (float)m.E, (float)m.F);

    private static SWIGTYPE_p_float Colour(uint argb) =>
        MuPdfVectorRecorder.Native.Floats(3)
            .Set(((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f)
            .Pointer;

    private static FzPath Path(VectorPath source)
    {
        var path = mupdf.mupdf.fz_new_path();
        var c = source.Coords;
        var i = 0;
        foreach (var verb in source.Verbs)
        {
            switch (verb)
            {
                case VectorVerb.Move: path.fz_moveto(c[i], c[i + 1]); i += 2; break;
                case VectorVerb.Line: path.fz_lineto(c[i], c[i + 1]); i += 2; break;
                case VectorVerb.Cubic: path.fz_curveto(c[i], c[i + 1], c[i + 2], c[i + 3], c[i + 4], c[i + 5]); i += 6; break;
                case VectorVerb.Close: path.fz_closepath(); break;
            }
        }
        return path;
    }

    /// <summary>Сплошная обводка (пунктир меткам листа не нужен).</summary>
    private static FzStrokeState Stroke(VectorStrokeStyle style)
    {
        var state = mupdf.mupdf.fz_new_stroke_state();
        var s = state.m_internal;
        s.linewidth = style.Width;
        s.miterlimit = style.MiterLimit;
        s.start_cap = Cap(style.StartCap);
        s.end_cap = Cap(style.EndCap);
        s.dash_cap = Cap(style.DashCap);
        s.linejoin = style.Join switch
        {
            VectorLineJoin.Round => fz_linejoin.FZ_LINEJOIN_ROUND,
            VectorLineJoin.Bevel => fz_linejoin.FZ_LINEJOIN_BEVEL,
            _ => fz_linejoin.FZ_LINEJOIN_MITER,
        };
        return state;

        static fz_linecap Cap(VectorLineCap cap) => cap switch
        {
            VectorLineCap.Round => fz_linecap.FZ_LINECAP_ROUND,
            VectorLineCap.Square => fz_linecap.FZ_LINECAP_SQUARE,
            _ => fz_linecap.FZ_LINECAP_BUTT,
        };
    }
}
