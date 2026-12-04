using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Загруженная страница и три её системы координат.
///
/// «Пространство страницы» — то, в котором MuPDF рисует и отдаёт текст: уже
/// повёрнутое /Rotate, ось Y вниз, начало в левом верхнем углу видимой
/// рамки. «Пространство пользователя» — исходные координаты PDF (Y вверх,
/// без поворота); в них хранятся рамки аннотаций и записываются правки.
/// «Отображаемые пункты» — пространство страницы с добавочным поворотом,
/// которым программа крутит страницу на экране.
/// </summary>
internal sealed class MuPdfPage : IDisposable
{
    private MuPdfPage(FzPage fz, PdfPage pdf, int index, double width, double height, Affine userToPage, int rotation)
    {
        Fz = fz;
        Pdf = pdf;
        Index = index;
        Width = width;
        Height = height;
        UserToPage = userToPage;
        PageToUser = userToPage.Invert();
        RotationQuarters = rotation;
    }

    public FzPage Fz { get; }
    public PdfPage Pdf { get; }
    public int Index { get; }

    /// <summary>Размер в пространстве страницы (уже с учётом /Rotate).</summary>
    public double Width { get; }
    public double Height { get; }

    public Affine UserToPage { get; }
    public Affine PageToUser { get; }

    /// <summary>/Rotate в четвертях по часовой.</summary>
    public int RotationQuarters { get; }

    public PdfObj Object => Pdf.obj();

    public static MuPdfPage Load(FzDocument document, int index)
    {
        var fz = mupdf.mupdf.fz_load_page(document, index);
        var pdf = mupdf.mupdf.pdf_page_from_fz_page(fz);
        if (pdf.m_internal == null)
        {
            fz.Dispose();
            throw new PdfEngineException($"Страница {index + 1} не является страницей PDF.");
        }
        var bounds = mupdf.mupdf.fz_bound_page(fz);
        var media = new FzRect();
        var ctm = new FzMatrix();
        mupdf.mupdf.pdf_page_transform(pdf, media, ctm);
        // Рамка страницы приводится к началу координат: так её отдают и
        // размеры документа, и растр.
        var userToPage = Affine.From(ctm).Then(Affine.Translate(-bounds.x0, -bounds.y0));
        var rotate = mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_dict_get_inheritable(pdf.obj(), new PdfObj("Rotate")));
        rotate = ((rotate % 360) + 360) % 360 / 90;
        return new MuPdfPage(fz, pdf, index, bounds.x1 - bounds.x0, bounds.y1 - bounds.y0, userToPage, rotate);
    }

    public (double Width, double Height) DisplayedSize(int quarters) =>
        ((quarters % 2) + 2) % 2 == 0 ? (Width, Height) : (Height, Width);

    public Affine PageToDisplayed(int quarters) => Affine.PageToDisplayed(quarters, Width, Height);

    public Affine DisplayedToPage(int quarters) => PageToDisplayed(quarters).Invert();

    public Affine UserToDisplayed(int quarters) => UserToPage.Then(PageToDisplayed(quarters));

    public Affine DisplayedToUser(int quarters) => UserToDisplayed(quarters).Invert();

    public void Dispose()
    {
        Pdf.Dispose();
        Fz.Dispose();
    }

    // ----- массив /Annots -----

    // Номера подтипов — как у FPDF_ANNOT_* PDFium: их хранит и показывает
    // остальная программа (панель комментариев, экспорт, удаление по номеру).
    public const int SubtypeUnknown = 0;
    public const int SubtypeText = 1;
    public const int SubtypeLink = 2;
    public const int SubtypeFreeText = 3;
    public const int SubtypePopup = 16;
    public const int SubtypeWidget = 20;

    private static readonly Dictionary<string, int> SubtypeCodes = new(StringComparer.Ordinal)
    {
        ["Text"] = 1, ["Link"] = 2, ["FreeText"] = 3, ["Line"] = 4, ["Square"] = 5, ["Circle"] = 6,
        ["Polygon"] = 7, ["PolyLine"] = 8, ["Highlight"] = 9, ["Underline"] = 10, ["Squiggly"] = 11,
        ["StrikeOut"] = 12, ["Stamp"] = 13, ["Caret"] = 14, ["Ink"] = 15, ["Popup"] = 16,
        ["FileAttachment"] = 17, ["Sound"] = 18, ["Movie"] = 19, ["Widget"] = 20, ["Screen"] = 21,
        ["PrinterMark"] = 22, ["TrapNet"] = 23, ["Watermark"] = 24, ["3D"] = 25, ["RichMedia"] = 26,
        ["XFAWidget"] = 27, ["Redact"] = 28,
    };

    public static int SubtypeCode(string name) => SubtypeCodes.GetValueOrDefault(name, SubtypeUnknown);

    public static PdfObj AnnotsArray(PdfPage page) => mupdf.mupdf.pdf_dict_gets(page.obj(), "Annots");

    /// <summary>
    /// Аннотации страницы с их номером В МАССИВЕ /Annots — тем же, под которым
    /// их знает остальная программа (удаление, правка). Элементы, которые не
    /// являются словарями, пропускаются, но номер за собой оставляют.
    /// </summary>
    public static IEnumerable<(int Index, PdfObj Dict)> Annotations(PdfPage page)
    {
        var array = AnnotsArray(page);
        if (mupdf.mupdf.pdf_is_array(array) == 0)
            yield break;
        var count = mupdf.mupdf.pdf_array_len(array);
        for (var i = 0; i < count; i++)
        {
            var dict = mupdf.mupdf.pdf_array_get(array, i);
            if (mupdf.mupdf.pdf_is_dict(dict) != 0)
                yield return (i, dict);
        }
    }

    /// <summary>Номер объекта в массиве /Annots или -1.</summary>
    public static int IndexInArray(PdfObj array, PdfObj obj)
    {
        if (mupdf.mupdf.pdf_is_array(array) == 0)
            return -1;
        var number = mupdf.mupdf.pdf_to_num(obj);
        var count = mupdf.mupdf.pdf_array_len(array);
        for (var i = 0; i < count; i++)
        {
            var item = mupdf.mupdf.pdf_array_get(array, i);
            if (number > 0 ? mupdf.mupdf.pdf_to_num(item) == number : mupdf.mupdf.pdf_objcmp(item, obj) == 0)
                return i;
        }
        return -1;
    }
}
