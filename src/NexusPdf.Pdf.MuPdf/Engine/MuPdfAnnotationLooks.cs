using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Виды аннотаций и полей одной страницы — на устройство. Делает то же, что
/// pdf_run_annot, но оставляет выбор за программой:
/// <list type="bullet">
/// <item>назначение — «View» или «Print». У pdf_run_annot оно всегда «View»,
/// и помеченное «не показывать на экране» не попало бы и на бумагу;</item>
/// <item>вид — тот, что показывает MuPDF, или записанный в файле. Пустому
/// полю подписи MuPDF рисует флажок «SIGN» взамен вида из файла: на экране
/// это подсказка, на бумаге ей не место.</item>
/// </list>
/// Свой вид MuPDF держит в отдельной, «локальной» таблице объектов: пока она
/// не подключена, объект аннотации читается таким, каков он в файле.
/// </summary>
internal sealed class MuPdfAnnotationLooks : IDisposable
{
    private const int AnnotFlagInvisible = 1, AnnotFlagHidden = 1 << 1;

    private readonly PdfDocument _doc;
    private readonly MuPdfPage _page;
    private readonly FzDevice _device;
    private readonly FzMatrix _userToDevice;
    private readonly FzDefaultColorspaces _colorspaces;
    private readonly int _structParent;

    /// <param name="pageToDevice">Из пространства страницы MuPDF — в координаты устройства.</param>
    public MuPdfAnnotationLooks(MuPdfPage page, FzDevice device, FzMatrix pageToDevice)
    {
        _page = page;
        _device = device;
        _userToDevice = page.UserToPage.Then(Affine.From(pageToDevice)).ToFz();
        // Документ — тот, чья страница: страница правок, рисуемая поверх,
        // принадлежит другому документу, чем основная.
        _doc = mupdf.mupdf.pdf_get_bound_document(page.Object);
        _colorspaces = mupdf.mupdf.pdf_load_default_colorspaces(_doc, page.Pdf);
        mupdf.mupdf.fz_set_default_colorspaces(device, _colorspaces);
        var structParent = mupdf.mupdf.pdf_dict_gets(page.Object, "StructParent");
        _structParent = mupdf.mupdf.pdf_is_int(structParent) != 0 ? mupdf.mupdf.pdf_to_int(structParent) : -1;
    }

    public void Dispose()
    {
        _colorspaces.Dispose();
        _doc.Dispose();
    }

    /// <summary>Поле для подписи, ещё не подписанное.</summary>
    public bool IsEmptySignature(PdfAnnot annot)
    {
        var obj = mupdf.mupdf.pdf_annot_obj(annot);
        return MuPdfFormFields.Kind(obj) == PdfFormFieldKind.Signature &&
               mupdf.mupdf.pdf_signature_is_signed(_doc, obj) == 0;
    }

    /// <summary>Вид аннотации, каким его показывает MuPDF.</summary>
    public void Run(PdfAnnot annot, string usage) => Run(annot, usage, fromFile: false);

    /// <summary>
    /// Место для подписи, как его задал автор бланка: вид из файла, а если
    /// вида нет — фон и рамка по описанию поля.
    /// </summary>
    public void RunSignaturePlace(PdfAnnot annot, string usage)
    {
        if (MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_getp(mupdf.mupdf.pdf_annot_obj(annot), "AP/N")))
            RunDescribedFrame(annot, usage);
        else
            Run(annot, usage, fromFile: true);
    }

    private void Run(PdfAnnot annot, string usage, bool fromFile)
    {
        if (!fromFile)
            mupdf.mupdf.pdf_annot_push_local_xref(annot);
        try
        {
            var obj = mupdf.mupdf.pdf_annot_obj(annot);
            // Виджет без имени или без вида поля — не поле: такие не рисуются.
            if (MuPdfInterop.NameOf(obj, "Subtype") == "Widget" &&
                (MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_get_inheritable(obj, MuPdfInterop.Name("FT"))) ||
                 MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_get_inheritable(obj, MuPdfInterop.Name("T")))))
                return;
            // Значок вложения MuPDF не печатает ни при каком флаге
            // (pdf_should_print_annot), а по спецификации флаг «печатать»
            // относится к любой пометке.
            if (usage == "Print" && mupdf.mupdf.pdf_annot_type(annot) == pdf_annot_type.PDF_ANNOT_FILE_ATTACHMENT)
            {
                RunLook(annot, obj, usage);
                return;
            }

            using var cookie = new FzCookie();
            // Обёртка не принимает null вместо состояния графики: «нет состояния» — пустой объект.
            using var noState = new PdfGstate();
            using var noFill = new PdfGstate();
            using var noStroke = new PdfGstate();
            var processor = MuPdfInterop.NewRunProcessor(_doc, _device, _userToDevice, _structParent, usage,
                noState, _colorspaces, cookie, noFill, noStroke);
            try
            {
                // Вид без своих ресурсов берёт ресурсы страницы. Со стека их
                // снимает сам процессор, когда освобождается: у функции
                // снятия обёртка считает ссылки неверно и одну теряет.
                mupdf.mupdf.pdf_processor_push_resources(processor, mupdf.mupdf.pdf_page_resources(_page.Pdf));
                mupdf.mupdf.pdf_process_annot(processor, annot, cookie);
                mupdf.mupdf.pdf_close_processor(processor);
            }
            finally
            {
                processor.Dispose();
            }
        }
        finally
        {
            if (!fromFile)
                mupdf.mupdf.pdf_annot_pop_local_xref(annot);
        }
    }

    /// <summary>
    /// Вид поля с текстом, сдвинутым внутри рамки поля: прокрутка поля с
    /// курсором, только для экрана. Сдвиг вставляется сразу за обрезкой по
    /// рамке, которой вид начинается (… re W n), — фон и рамка остаются на
    /// месте. Вид без такой обрезки рисуется как есть.
    /// </summary>
    /// <param name="fieldToUser">Из координат поля, в которых задан сдвиг, — в координаты PDF.</param>
    public void RunScrolled(PdfAnnot annot, string usage, Affine fieldToUser, double dx, double dy)
    {
        if (!TryRunScrolled(annot, usage, fieldToUser, dx, dy))
            Run(annot, usage);
    }

    private static readonly System.Text.RegularExpressions.Regex ClipEnd =
        new(@"\bW\*?\s+n\b\s*", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private bool TryRunScrolled(PdfAnnot annot, string usage, Affine fieldToUser, double dx, double dy)
    {
        var obj = mupdf.mupdf.pdf_annot_obj(annot);
        if ((mupdf.mupdf.pdf_annot_flags(annot) & (AnnotFlagInvisible | AnnotFlagHidden)) != 0)
            return false;
        mupdf.mupdf.pdf_annot_push_local_xref(annot);
        try
        {
            var look = mupdf.mupdf.pdf_annot_ap(annot);
            if (MuPdfInterop.IsNull(look) || mupdf.mupdf.pdf_is_stream(look) == 0)
                return false;
            string content;
            using (var buffer = mupdf.mupdf.pdf_load_stream(look))
                content = Encoding.Latin1.GetString(MuPdfInterop.Bytes(buffer));
            var clip = ClipEnd.Match(content);
            if (!clip.Success)
                return false;
            var matrix = Affine.From(mupdf.mupdf.pdf_xobject_matrix(look));
            var transform = Affine.From(mupdf.mupdf.pdf_annot_transform(annot));
            // Сдвиг задан в координатах поля; в пространство потока вида — обратно.
            var back = matrix.Then(transform).Then(fieldToUser.Invert()).Invert();
            var (fx, fy) = (dx * back.A + dy * back.C, dx * back.B + dy * back.D);
            var bbox = mupdf.mupdf.pdf_xobject_bbox(look);
            var drawing = "q " + Nums(transform) + " cm " + Nums(matrix) + " cm " +
                          string.Join(' ', new double[] { bbox.x0, bbox.y0, bbox.x1 - bbox.x0, bbox.y1 - bbox.y0 }.Select(MuPdfContent.Num)) +
                          " re W n\n" +
                          content[..(clip.Index + clip.Length)] +
                          "\n1 0 0 1 " + MuPdfContent.Num(fx) + " " + MuPdfContent.Num(fy) + " cm\n" +
                          content[(clip.Index + clip.Length)..] + "\nQ";
            var resources = mupdf.mupdf.pdf_xobject_resources(look);
            if (MuPdfInterop.IsNull(resources))
                resources = mupdf.mupdf.pdf_page_resources(_page.Pdf);
            var layer = mupdf.mupdf.pdf_dict_gets(obj, "OC");
            if (!MuPdfInterop.IsNull(layer))
            {
                resources = mupdf.mupdf.pdf_copy_dict(resources);
                var properties = mupdf.mupdf.pdf_new_dict(_doc, 1);
                mupdf.mupdf.pdf_dict_puts(properties, "Layer", layer);
                mupdf.mupdf.pdf_dict_puts(resources, "Properties", properties);
                drawing = "/OC /Layer BDC " + drawing + " EMC";
            }
            using var cookie = new FzCookie();
            MuPdfContent.Run(_doc, resources, Encoding.Latin1.GetBytes(drawing), _device, _userToDevice, usage, cookie);
            return true;
        }
        finally
        {
            mupdf.mupdf.pdf_annot_pop_local_xref(annot);
        }
    }

    private static string Nums(Affine m) =>
        string.Join(' ', new[] { m.A, m.B, m.C, m.D, m.E, m.F }.Select(MuPdfContent.Num));

    /// <summary>
    /// Вид аннотации — так же, как его выводит pdf_process_annot: в рамку
    /// аннотации и в её слое (/OC), — но без отбора по типу.
    /// </summary>
    private void RunLook(PdfAnnot annot, PdfObj obj, string usage)
    {
        if ((mupdf.mupdf.pdf_annot_flags(annot) & (AnnotFlagInvisible | AnnotFlagHidden)) != 0)
            return;
        var look = mupdf.mupdf.pdf_annot_ap(annot);
        if (MuPdfInterop.IsNull(look))
            return;
        var m = mupdf.mupdf.pdf_annot_transform(annot);
        var resources = mupdf.mupdf.pdf_new_dict(_doc, 2);
        var xobjects = mupdf.mupdf.pdf_new_dict(_doc, 1);
        mupdf.mupdf.pdf_dict_puts(xobjects, "Look", look);
        mupdf.mupdf.pdf_dict_puts(resources, "XObject", xobjects);
        var drawing = "q " + string.Join(' ', new[] { m.a, m.b, m.c, m.d, m.e, m.f }.Select(v => MuPdfContent.Num(v))) +
                      " cm /Look Do Q";
        var layer = mupdf.mupdf.pdf_dict_gets(obj, "OC");
        if (!MuPdfInterop.IsNull(layer))
        {
            var properties = mupdf.mupdf.pdf_new_dict(_doc, 1);
            mupdf.mupdf.pdf_dict_puts(properties, "Layer", layer);
            mupdf.mupdf.pdf_dict_puts(resources, "Properties", properties);
            drawing = "/OC /Layer BDC " + drawing + " EMC";
        }
        using var cookie = new FzCookie();
        MuPdfContent.Run(_doc, resources, Encoding.ASCII.GetBytes(drawing), _device, _userToDevice, usage, cookie);
    }

    /// <summary>
    /// Фон и рамка по описанию поля (/MK) — так же, как MuPDF рисует их
    /// текстовому полю без вида. Иначе на бумаге не видно, где расписаться.
    /// </summary>
    private void RunDescribedFrame(PdfAnnot annot, string usage)
    {
        var obj = mupdf.mupdf.pdf_annot_obj(annot);
        if ((mupdf.mupdf.pdf_annot_flags(annot) & AnnotFlagInvisible) != 0 ||
            MuPdfInterop.RectOf(obj, "Rect") is not { } rect)
            return;
        double x = Math.Min(rect.X0, rect.X1), y = Math.Min(rect.Y0, rect.Y1);
        double width = Math.Abs(rect.X1 - rect.X0), height = Math.Abs(rect.Y1 - rect.Y0);
        if (width <= 0 || height <= 0)
            return;

        var described = mupdf.mupdf.pdf_dict_gets(obj, "MK");
        var fill = Colour(mupdf.mupdf.pdf_dict_gets(described, "BG"), "g", "rg", "k");
        var stroke = Colour(mupdf.mupdf.pdf_dict_gets(described, "BC"), "G", "RG", "K");
        var line = BorderWidth(obj);
        if (line <= 0 || line * 2 >= Math.Min(width, height))
            stroke = null;
        if (fill == null && stroke == null)
            return;

        var drawing = new StringBuilder("q\n");
        if (fill != null)
            drawing.Append(fill).Append('\n').Append(Box(x, y, width, height)).Append(" re\nf\n");
        if (stroke != null)
        {
            drawing.Append(stroke).Append('\n').Append(MuPdfContent.Num(line)).Append(" w\n")
                .Append(Box(x + line / 2, y + line / 2, width - line, height - line)).Append(" re\ns\n");
        }
        drawing.Append('Q');
        using var cookie = new FzCookie();
        MuPdfContent.Run(_doc, mupdf.mupdf.pdf_new_dict(_doc, 1), Encoding.ASCII.GetBytes(drawing.ToString()),
            _device, _userToDevice, usage, cookie);

        static string Box(double x, double y, double width, double height) =>
            string.Join(' ', MuPdfContent.Num(x), MuPdfContent.Num(y), MuPdfContent.Num(width), MuPdfContent.Num(height));
    }

    /// <summary>Цвет из массива PDF (серый, RGB или CMYK) с оператором заливки или обводки; null — цвета нет.</summary>
    private static string? Colour(PdfObj colour, string gray, string rgb, string cmyk)
    {
        if (mupdf.mupdf.pdf_is_array(colour) == 0)
            return null;
        var count = mupdf.mupdf.pdf_array_len(colour);
        var name = count switch { 1 => gray, 3 => rgb, 4 => cmyk, _ => null };
        if (name == null)
            return null;
        var parts = Enumerable.Range(0, count).Select(i =>
            MuPdfContent.Num(Math.Clamp(mupdf.mupdf.pdf_to_real(mupdf.mupdf.pdf_array_get(colour, i)), 0f, 1f)));
        return string.Join(' ', parts) + " " + name;
    }

    /// <summary>Толщина рамки аннотации: /BS /W, иначе третье число /Border, иначе 1.</summary>
    internal static double BorderWidth(PdfObj obj)
    {
        var width = mupdf.mupdf.pdf_dict_getp(obj, "BS/W");
        if (mupdf.mupdf.pdf_is_number(width) == 0)
            width = mupdf.mupdf.pdf_array_get(mupdf.mupdf.pdf_dict_gets(obj, "Border"), 2);
        return mupdf.mupdf.pdf_is_number(width) != 0 ? mupdf.mupdf.pdf_to_real(width) : 1;
    }
}
