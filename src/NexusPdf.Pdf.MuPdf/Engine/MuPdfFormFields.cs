using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Виджет поля формы на странице: адрес (страница, номер в /Annots) и объект.</summary>
internal sealed record FormWidget(int Page, int AnnotIndex, PdfObj Obj)
{
    public PdfFormFieldKind Kind => MuPdfFormFields.Kind(Obj);

    public string Name => MuPdfFormFields.FullName(Obj);

    public int FieldFlags => mupdf.mupdf.pdf_field_flags(Obj);

    public int AnnotFlags => mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_dict_gets(Obj, "F"));

    public bool IsReadOnly => (FieldFlags & MuPdfFormFields.FieldReadOnly) != 0;

    /// <summary>Скрыт для экрана: Hidden или NoView.</summary>
    public bool IsHidden => (AnnotFlags & (MuPdfFormFields.AnnotHidden | MuPdfFormFields.AnnotNoView)) != 0;

    /// <summary>Рамка в координатах PDF.</summary>
    public (double X0, double Y0, double X1, double Y1) Rect =>
        MuPdfInterop.RectOf(Obj, "Rect") ?? (0, 0, 0, 0);

    public bool SameAs(FormWidget? other) =>
        other != null && other.Page == Page && other.AnnotIndex == AnnotIndex;
}

/// <summary>Поля AcroForm документа: чтение прямо из объектов PDF.</summary>
internal static class MuPdfFormFields
{
    public const int FieldReadOnly = 1;
    public const int FieldRequired = 2;
    public const int FieldPassword = 1 << 13;
    public const int AnnotHidden = 1 << 1;
    public const int AnnotPrint = 1 << 2;
    public const int AnnotNoView = 1 << 5;

    /// <summary>
    /// Тип формы так же, как его считает PDFium (FPDF_GetFormType): 0 — нет
    /// AcroForm, 1 — AcroForm, 2 — целиком динамическая XFA (/NeedsRendering),
    /// 3 — гибрид AcroForm + XFA.
    /// </summary>
    public static int FormType(PdfDocument doc)
    {
        var root = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(doc), "Root");
        var acroForm = mupdf.mupdf.pdf_dict_gets(root, "AcroForm");
        if (mupdf.mupdf.pdf_is_dict(acroForm) == 0)
            return 0;
        if (MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(acroForm, "XFA")))
            return 1;
        return mupdf.mupdf.pdf_to_bool(mupdf.mupdf.pdf_dict_gets(root, "NeedsRendering")) != 0 ? 2 : 3;
    }

    public static PdfFormFieldKind Kind(PdfObj obj) =>
        (pdf_widget_type)mupdf.mupdf.pdf_field_type(obj) switch
        {
            pdf_widget_type.PDF_WIDGET_TYPE_BUTTON => PdfFormFieldKind.PushButton,
            pdf_widget_type.PDF_WIDGET_TYPE_CHECKBOX => PdfFormFieldKind.CheckBox,
            pdf_widget_type.PDF_WIDGET_TYPE_RADIOBUTTON => PdfFormFieldKind.RadioButton,
            pdf_widget_type.PDF_WIDGET_TYPE_COMBOBOX => PdfFormFieldKind.ComboBox,
            pdf_widget_type.PDF_WIDGET_TYPE_LISTBOX => PdfFormFieldKind.ListBox,
            pdf_widget_type.PDF_WIDGET_TYPE_TEXT => PdfFormFieldKind.Text,
            pdf_widget_type.PDF_WIDGET_TYPE_SIGNATURE => PdfFormFieldKind.Signature,
            _ => PdfFormFieldKind.Unknown,
        };

    /// <summary>Полное имя поля («форма.раздел.поле»).</summary>
    public static string FullName(PdfObj obj)
    {
        try
        {
            return mupdf.mupdf.pdf_load_field_name(obj) ?? "";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return ""; // дерево полей с циклом
        }
    }

    /// <summary>Виджеты страницы в порядке массива /Annots.</summary>
    public static List<FormWidget> PageWidgets(PdfDocument doc, int pageIndex)
    {
        var result = new List<FormWidget>();
        var page = mupdf.mupdf.pdf_lookup_page_obj(doc, pageIndex);
        var annots = mupdf.mupdf.pdf_dict_gets(page, "Annots");
        if (mupdf.mupdf.pdf_is_array(annots) == 0)
            return result;
        var count = mupdf.mupdf.pdf_array_len(annots);
        for (var i = 0; i < count; i++)
        {
            var annot = mupdf.mupdf.pdf_array_get(annots, i);
            if (MuPdfInterop.NameOf(annot, "Subtype") == "Widget")
                result.Add(new FormWidget(pageIndex, i, annot));
        }
        return result;
    }

    public static FormWidget? WidgetAt(PdfDocument doc, int pageIndex, int annotIndex)
    {
        var page = mupdf.mupdf.pdf_lookup_page_obj(doc, pageIndex);
        var annots = mupdf.mupdf.pdf_dict_gets(page, "Annots");
        if (mupdf.mupdf.pdf_is_array(annots) == 0 || annotIndex < 0 || annotIndex >= mupdf.mupdf.pdf_array_len(annots))
            return null;
        var annot = mupdf.mupdf.pdf_array_get(annots, annotIndex);
        return MuPdfInterop.NameOf(annot, "Subtype") == "Widget" ? new FormWidget(pageIndex, annotIndex, annot) : null;
    }

    /// <summary>Все виджеты документа.</summary>
    public static IEnumerable<FormWidget> AllWidgets(PdfDocument doc)
    {
        var pages = mupdf.mupdf.pdf_count_pages(doc);
        for (var p = 0; p < pages; p++)
            foreach (var widget in PageWidgets(doc, p))
                yield return widget;
    }

    /// <summary>
    /// Верхний виджет под точкой (координаты PDF): последний в /Annots рисуется
    /// поверх остальных. Скрытые не ловят щелчков.
    /// </summary>
    public static FormWidget? HitTest(PdfDocument doc, int pageIndex, double x, double y)
    {
        var widgets = PageWidgets(doc, pageIndex);
        for (var i = widgets.Count - 1; i >= 0; i--)
        {
            var widget = widgets[i];
            if (widget.IsHidden || widget.Kind == PdfFormFieldKind.Unknown)
                continue;
            var (x0, y0, x1, y1) = widget.Rect;
            if (x >= x0 && x <= x1 && y >= y0 && y <= y1)
                return widget;
        }
        return null;
    }

    /// <summary>
    /// Порядок обхода Tab на странице — как у PDFium: /Tabs /R — по строкам,
    /// /C — по столбцам, иначе порядок массива /Annots.
    /// </summary>
    public static List<FormWidget> TabOrder(PdfDocument doc, int pageIndex)
    {
        var widgets = PageWidgets(doc, pageIndex)
            .Where(w => !w.IsHidden && w.Kind is not (PdfFormFieldKind.Unknown or PdfFormFieldKind.Signature))
            .ToList();
        var tabs = MuPdfInterop.NameOf(mupdf.mupdf.pdf_lookup_page_obj(doc, pageIndex), "Tabs");
        if (tabs == "R")
            return widgets.OrderByDescending(w => Math.Round(w.Rect.Y1)).ThenBy(w => w.Rect.X0).ToList();
        if (tabs == "C")
            return widgets.OrderBy(w => Math.Round(w.Rect.X0)).ThenByDescending(w => w.Rect.Y1).ToList();
        return widgets;
    }

    /// <summary>Значение поля (наследуемое /V; у флажка — имя состояния или Off).</summary>
    public static string Value(PdfObj obj) => mupdf.mupdf.pdf_field_value(obj) ?? "";

    /// <summary>Поле-пароль: набранное в нём видно звёздочками и в файл не записывается.</summary>
    public static bool IsPassword(PdfObj obj) =>
        Kind(obj) == PdfFormFieldKind.Text && (mupdf.mupdf.pdf_field_flags(obj) & FieldPassword) != 0;

    /// <summary>Имя «включённого» состояния флажка или переключателя.</summary>
    public static string OnState(PdfObj obj)
    {
        var normal = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(obj, "AP"), "N");
        if (mupdf.mupdf.pdf_is_dict(normal) != 0)
        {
            var count = mupdf.mupdf.pdf_dict_len(normal);
            for (var i = 0; i < count; i++)
            {
                var name = mupdf.mupdf.pdf_to_name(mupdf.mupdf.pdf_dict_get_key(normal, i));
                if (name != "Off")
                    return name;
            }
        }
        return "Yes";
    }

    /// <summary>Отмечен ли этот виджет флажка или переключателя.</summary>
    public static bool IsChecked(PdfObj obj)
    {
        var state = MuPdfInterop.NameOf(obj, "AS");
        return state.Length > 0 && state != "Off";
    }

    /// <summary>Надписи пунктов списка (то, что видит человек).</summary>
    public static List<string> OptionLabels(PdfObj obj)
    {
        var count = mupdf.mupdf.pdf_choice_field_option_count(obj);
        var result = new List<string>(Math.Max(0, count));
        for (var i = 0; i < count; i++)
            result.Add(mupdf.mupdf.pdf_choice_field_option(obj, 0, i) ?? "");
        return result;
    }

    /// <summary>Значения пунктов списка для данных (/Opt: [значение надпись] или просто надпись).</summary>
    public static List<string> OptionExports(PdfObj obj)
    {
        var count = mupdf.mupdf.pdf_choice_field_option_count(obj);
        var result = new List<string>(Math.Max(0, count));
        for (var i = 0; i < count; i++)
            result.Add(mupdf.mupdf.pdf_choice_field_option(obj, 1, i) ?? "");
        return result;
    }

    /// <summary>
    /// Номер пункта списка с этим значением; -1 — такого пункта нет (в список
    /// вписан свой текст). Пункты с одинаковым значением различает /I.
    /// </summary>
    public static int SelectedOption(PdfObj obj, string value)
    {
        var exports = OptionExports(obj);
        var marked = mupdf.mupdf.pdf_dict_get_inheritable(obj, mupdf.mupdf.pdf_new_name("I"));
        if (mupdf.mupdf.pdf_is_array(marked) != 0 && mupdf.mupdf.pdf_array_len(marked) == 1)
        {
            var index = mupdf.mupdf.pdf_array_get(marked, 0);
            if (mupdf.mupdf.pdf_is_int(index) != 0 && mupdf.mupdf.pdf_to_int(index) is var i &&
                i >= 0 && i < exports.Count && exports[i] == value)
                return i;
        }
        return exports.IndexOf(value);
    }

    /// <summary>
    /// Номера выбранных пунктов списка по возрастанию (в списке с выбором
    /// нескольких строк значение — массив).
    /// </summary>
    public static List<int> SelectedOptions(PdfObj obj)
    {
        var exports = OptionExports(obj);
        var value = mupdf.mupdf.pdf_dict_get_inheritable(obj, mupdf.mupdf.pdf_new_name("V"));
        var values = new List<string>();
        if (mupdf.mupdf.pdf_is_array(value) != 0)
        {
            for (var i = 0; i < mupdf.mupdf.pdf_array_len(value); i++)
                values.Add(mupdf.mupdf.pdf_to_text_string(mupdf.mupdf.pdf_array_get(value, i)) ?? "");
        }
        else if (!MuPdfInterop.IsNull(value))
        {
            values.Add(Value(obj));
        }

        // Номера (/I) различают пункты с одинаковым значением — если сходятся со значениями.
        var marked = mupdf.mupdf.pdf_dict_get_inheritable(obj, mupdf.mupdf.pdf_new_name("I"));
        if (values.Count > 0 && mupdf.mupdf.pdf_is_array(marked) != 0 && mupdf.mupdf.pdf_array_len(marked) == values.Count)
        {
            var numbers = Enumerable.Range(0, values.Count)
                .Select(i => mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_array_get(marked, i)))
                .ToList();
            if (numbers.All(n => n >= 0 && n < exports.Count) &&
                numbers.Select(n => exports[n]).Order(StringComparer.Ordinal)
                    .SequenceEqual(values.Order(StringComparer.Ordinal)))
                return [.. numbers.Distinct().Order()];
        }

        var chosen = new SortedSet<int>();
        foreach (var v in values)
        {
            var index = exports.IndexOf(v);
            if (index >= 0)
                chosen.Add(index);
        }
        return [.. chosen];
    }

    /// <summary>То, что человек видит в списке при этом значении: название пункта либо само значение.</summary>
    public static string ChoiceLabel(PdfObj obj, string value)
    {
        var index = SelectedOption(obj, value);
        return index < 0 ? value : OptionLabels(obj)[index];
    }
}
