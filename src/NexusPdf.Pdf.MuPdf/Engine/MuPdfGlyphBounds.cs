using mupdf;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Рамка чернил глифа — по его контуру. fz_bound_glyph в MuPDF 1.28 отдаёт
/// для шрифтов TrueType рамку ВСЕГО шрифта (одну на все буквы): по ней
/// пробел «имеет чернила», а подгонка строки в рамку распознавания ошибается
/// вдвое. Контур даёт настоящую рамку буквы.
/// </summary>
internal static class MuPdfGlyphBounds
{
    /// <summary>
    /// Рамка в пространстве глифа (кегль 1, ось y вверх, начало — точка
    /// привязки). null — у глифа нет чернил (пробел, выброшенный из
    /// урезанного шрифта глиф).
    /// </summary>
    public static (double X0, double Y0, double X1, double Y1)? Of(FzFont font, int gid) => Of(font.m_internal, gid);

    /// <summary>То же по низкоуровневому шрифту (например, из текстового слоя).</summary>
    public static (double X0, double Y0, double X1, double Y1)? Of(fz_font font, int gid)
    {
        var identity = new fz_matrix { a = 1, b = 0, c = 0, d = 1, e = 0, f = 0 };
        SWIGTYPE_p_fz_path? path = null;
        try
        {
            path = mupdf.mupdf.ll_fz_outline_glyph(font, gid, identity);
            if (path == null)
                return FontBox(font, gid); // не контурный шрифт — что скажет MuPDF
            var box = mupdf.mupdf.ll_fz_bound_path(path, null, identity);
            return box.x1 > box.x0 && box.y1 > box.y0 && float.IsFinite(box.x0) && float.IsFinite(box.y1)
                ? (box.x0, box.y0, box.x1, box.y1)
                : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return FontBox(font, gid);
        }
        finally
        {
            if (path != null)
                mupdf.mupdf.ll_fz_drop_path(path);
        }
    }

    private static (double, double, double, double)? FontBox(fz_font font, int gid)
    {
        var identity = new fz_matrix { a = 1, b = 0, c = 0, d = 1, e = 0, f = 0 };
        var box = mupdf.mupdf.ll_fz_bound_glyph(font, gid, identity);
        return box.x1 > box.x0 && box.y1 > box.y0 ? (box.x0, box.y0, box.x1, box.y1) : null;
    }
}
