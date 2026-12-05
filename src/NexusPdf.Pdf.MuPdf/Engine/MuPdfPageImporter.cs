using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Перенос страниц из одного документа в другой — со всем, что страница
/// использует (содержимое, ресурсы, аннотации), но без того, что ей не
/// принадлежит.
///
/// Наивное копирование объектов по ссылкам утащило бы полдокумента: ссылка
/// аннотации на свою страницу (/P) ведёт к дереву страниц и через него — ко
/// всем остальным страницам источника, ссылка на другую страницу из
/// гиперссылки — туда же. Поэтому ссылки на страницы здесь подменяются:
/// на перенесённую страницу — её копией, на остальные — ничем (такая
/// гиперссылка удаляется). Аннотации каждой копии страницы — свои: у двух
/// копий одной страницы общего массива /Annots быть не может, иначе удаление
/// комментария с одной задело бы и вторую.
///
/// Ресурсы (шрифты, картинки) копируются один раз на источник: страница,
/// вставленная пять раз, не раздувает файл пятью копиями сканов.
/// </summary>
internal sealed class MuPdfPageImporter
{
    private readonly PdfDocument _target;
    // Ключ — (документ-источник, номер объекта в нём).
    private readonly Dictionary<(long Doc, int Num), PdfObj> _shared = new();
    private readonly Dictionary<long, Dictionary<int, int>> _sourcePages = new();
    // Копии полей с несколькими виджетами: (источник, поле) → копия в приёмнике.
    private readonly Dictionary<(long Doc, long Field), PdfObj> _fields = new();
    // Полные имена полей приёмника (заводится при первом новом поле).
    private HashSet<string>? _names;
    // Источники, чьё оформление полей по умолчанию уже перенесено в форму приёмника.
    private readonly HashSet<long> _formSources = new();
    private bool _formCreated;

    public MuPdfPageImporter(PdfDocument target)
    {
        _target = target;
    }

    // Ключи словаря страницы, которые не переносятся: место в чужом дереве,
    // цепочки статей и признак структуры, которой в новом документе нет.
    private static readonly HashSet<string> SkippedPageKeys = new(StringComparer.Ordinal)
    {
        "Parent", "B", "Annots", "Type", "StructParents", "PieceInfo", "Thumb",
    };

    // Наследуемые атрибуты страницы (могут жить у предков в дереве).
    private static readonly string[] InheritedPageKeys = ["Resources", "MediaBox", "CropBox", "Rotate"];

    /// <summary>
    /// Копия страницы <paramref name="sourceIndex"/> вставляется в конец
    /// документа-приёмника; возвращается её номер там.
    /// </summary>
    /// <param name="withheld">Поля-пароли, набранное в которых со страницей не уходит.</param>
    public int ImportPage(PdfDocument source, int sourceIndex, IReadOnlySet<string>? withheld = null)
    {
        var sourcePage = mupdf.mupdf.pdf_lookup_page_obj(source, sourceIndex);
        var pageDict = mupdf.mupdf.pdf_new_dict(_target, 16);
        mupdf.mupdf.pdf_dict_puts(pageDict, "Type", mupdf.mupdf.pdf_new_name("Page"));
        var pageRef = mupdf.mupdf.pdf_add_object(_target, pageDict);
        var pageNumberInSource = mupdf.mupdf.pdf_to_num(sourcePage);

        // Своя карта этой копии: страница-источник → её копия.
        var local = new Dictionary<int, PdfObj> { [pageNumberInSource] = pageRef };

        var count = mupdf.mupdf.pdf_dict_len(sourcePage);
        for (var i = 0; i < count; i++)
        {
            // Ключи — объектами-именами: имя в PDF — байты, а не текст, и
            // через строку имя не в UTF-8 не проходит.
            var key = mupdf.mupdf.pdf_dict_get_key(sourcePage, i);
            if (SkippedPageKeys.Contains(mupdf.mupdf.pdf_to_name(key)))
                continue;
            var value = mupdf.mupdf.pdf_dict_get_val(sourcePage, i);
            mupdf.mupdf.pdf_dict_put(pageDict, key, Copy(source, value, local, 0));
        }
        foreach (var key in InheritedPageKeys)
        {
            if (!MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(pageDict, key)))
                continue;
            var inherited = mupdf.mupdf.pdf_dict_get_inheritable(sourcePage, mupdf.mupdf.pdf_new_name(key));
            if (!MuPdfInterop.IsNull(inherited))
                mupdf.mupdf.pdf_dict_puts(pageDict, key, Copy(source, inherited, local, 0));
        }
        if (MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(pageDict, "MediaBox")))
            mupdf.mupdf.pdf_dict_puts(pageDict, "MediaBox", mupdf.mupdf.pdf_new_rect(_target, new FzRect(0, 0, 612, 792)));

        CopyAnnotations(source, sourcePage, pageDict, pageRef, local, withheld);

        var at = mupdf.mupdf.pdf_count_pages(_target);
        mupdf.mupdf.pdf_insert_page(_target, at, pageRef);
        return at;
    }

    /// <summary>
    /// Аннотации копируются набором: сначала каждой заводится новый объект,
    /// потом заполняются ключи — так ссылки между ними (заметка ↔ всплывающее
    /// окно, ответ → исходный комментарий) указывают на копии этой же страницы.
    /// </summary>
    private void CopyAnnotations(PdfDocument source, PdfObj sourcePage, PdfObj pageDict, PdfObj pageRef,
        Dictionary<int, PdfObj> local, IReadOnlySet<string>? withheld)
    {
        var annots = mupdf.mupdf.pdf_dict_gets(sourcePage, "Annots");
        if (mupdf.mupdf.pdf_is_array(annots) == 0)
            return;
        var n = mupdf.mupdf.pdf_array_len(annots);
        var pending = new List<(PdfObj Source, PdfObj Dict, PdfObj Ref)>();
        for (var i = 0; i < n; i++)
        {
            var annot = mupdf.mupdf.pdf_array_get(annots, i);
            if (mupdf.mupdf.pdf_is_dict(annot) == 0)
                continue;
            var dict = mupdf.mupdf.pdf_new_dict(_target, 16);
            var reference = mupdf.mupdf.pdf_add_object(_target, dict);
            var number = mupdf.mupdf.pdf_to_num(annot);
            if (number > 0)
                local[number] = reference;
            pending.Add((annot, dict, reference));
        }

        var array = mupdf.mupdf.pdf_new_array(_target, pending.Count);
        foreach (var (annot, dict, reference) in pending)
        {
            var isWidget = MuPdfInterop.NameOf(annot, "Subtype") == "Widget";
            // Пароль, набранный в открытом документе, в файл не идёт: поле
            // переносится пустым — без значения и без вида, нарисованного по
            // нему (звёздочки по числу знаков); вид пустого поля программа
            // просмотра рисует сама.
            var isSecret = isWidget && withheld is { Count: > 0 } && withheld.Contains(MuPdfFormFields.FullName(annot));
            var count = mupdf.mupdf.pdf_dict_len(annot);
            for (var i = 0; i < count; i++)
            {
                var key = mupdf.mupdf.pdf_dict_get_key(annot, i);
                var name = mupdf.mupdf.pdf_to_name(key);
                if (name == "P")
                {
                    mupdf.mupdf.pdf_dict_puts(dict, "P", pageRef);
                    continue;
                }
                if (isWidget && name == "Parent")
                    continue; // поле станет самостоятельным (см. ниже)
                if (isSecret && name is "V" or "AP")
                    continue;
                var value = mupdf.mupdf.pdf_dict_get_val(annot, i);
                mupdf.mupdf.pdf_dict_put(dict, key, Copy(source, value, local, 0));
            }
            if (isWidget)
                AttachField(source, annot, dict, reference, isSecret);
            if (IsDeadLink(dict))
                continue;
            mupdf.mupdf.pdf_array_push(array, reference);
        }
        mupdf.mupdf.pdf_dict_puts(pageDict, "Annots", array);
    }

    /// <summary>
    /// Виджет — в поле приёмника, иначе он нарисован, но не заполняется ни
    /// здесь, ни в других программах. Виджет со своим именем — самостоятельное
    /// поле. Виджет поля, у которого виджетов несколько (группа переключателей,
    /// поле на нескольких страницах), встаёт под общее поле: под копию этого
    /// поля — одну на источник, так что перенесённые вместе виджеты остаются
    /// одним полем, — а у повтора своей страницы — под само поле.
    /// </summary>
    private void AttachField(PdfDocument source, PdfObj annot, PdfObj dict, PdfObj reference, bool withoutValue)
    {
        var head = FieldOf(annot);
        if (head == null || Identity(head) == Identity(annot))
        {
            // Поле-родитель (а с ним все прочие виджеты того же поля на других
            // страницах) не переносится: тип, значение, оформление и полное
            // имя переписываются в сам виджет.
            Inherit(source, annot, dict, withoutValue);
            if (head != null)
                Register(source, reference, dict);
            return;
        }
        if (IsSelf(source))
        {
            mupdf.mupdf.pdf_dict_puts(dict, "Parent", head);
            AddKid(head, reference);
            return;
        }
        var key = (source.m_internal_value(), Identity(head));
        if (!_fields.TryGetValue(key, out var field))
        {
            var copy = mupdf.mupdf.pdf_new_dict(_target, 8);
            var count = mupdf.mupdf.pdf_dict_len(head);
            for (var i = 0; i < count; i++)
            {
                var name = mupdf.mupdf.pdf_to_name(mupdf.mupdf.pdf_dict_get_key(head, i));
                if (name is "Kids" or "Parent" or "T" || (withoutValue && name == "V"))
                    continue;
                mupdf.mupdf.pdf_dict_put(copy, mupdf.mupdf.pdf_dict_get_key(head, i),
                    Graft(source, mupdf.mupdf.pdf_dict_get_val(head, i)));
            }
            Inherit(source, head, copy, withoutValue);
            mupdf.mupdf.pdf_dict_puts(copy, "Kids", mupdf.mupdf.pdf_new_array(_target, 2));
            field = mupdf.mupdf.pdf_add_object(_target, copy);
            _fields[key] = field;
            Register(source, field, copy);
        }
        mupdf.mupdf.pdf_dict_puts(dict, "Parent", field);
        AddKid(field, reference);
    }

    /// <summary>Поле объекта: он сам или ближайший предок с именем (/T); null — безымянный.</summary>
    private static PdfObj? FieldOf(PdfObj obj)
    {
        var node = obj;
        for (var depth = 0; depth < 32 && mupdf.mupdf.pdf_is_dict(node) != 0; depth++)
        {
            if (!MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(node, "T")))
                return node;
            node = mupdf.mupdf.pdf_dict_gets(node, "Parent");
        }
        return null;
    }

    private static long Identity(PdfObj obj) =>
        mupdf.mupdf.pdf_is_indirect(obj) != 0 ? -mupdf.mupdf.pdf_to_num(obj) : obj.m_internal_value();

    private static void AddKid(PdfObj field, PdfObj kid)
    {
        var kids = mupdf.mupdf.pdf_dict_gets(field, "Kids");
        if (mupdf.mupdf.pdf_is_array(kids) == 0)
        {
            kids = mupdf.mupdf.pdf_new_array(mupdf.mupdf.pdf_get_bound_document(field), 2);
            mupdf.mupdf.pdf_dict_puts(field, "Kids", kids);
        }
        mupdf.mupdf.pdf_array_push(kids, kid);
    }

    /// <summary>
    /// Наследуемое от предков объекта <paramref name="node"/> в источнике — в
    /// его копию <paramref name="copy"/> (своё у копии не перекрывается), и
    /// полное имя — её именем. Оформление текста по умолчанию берётся и с
    /// уровня формы: у формы приёмника оно может быть другим.
    /// </summary>
    private void Inherit(PdfDocument source, PdfObj node, PdfObj copy, bool withoutValue)
    {
        string[] inheritable = withoutValue
            ? ["FT", "Ff", "DV", "DA", "Q", "Opt", "MaxLen", "TU"]
            : ["FT", "Ff", "V", "DV", "DA", "Q", "Opt", "MaxLen", "TU"];
        var names = new List<string>();
        var depth = 0;
        while (mupdf.mupdf.pdf_is_dict(node) != 0 && depth++ < 32)
        {
            var part = MuPdfInterop.TextOf(node, "T");
            if (part.Length > 0)
                names.Insert(0, part);
            if (depth > 1)
                Fill(source, copy, node, inheritable);
            node = mupdf.mupdf.pdf_dict_gets(node, "Parent");
        }
        if (names.Count > 0)
            mupdf.mupdf.pdf_dict_puts(copy, "T", mupdf.mupdf.pdf_new_text_string(string.Join('.', names)));
        if (!IsSelf(source) && MuPdfInterop.NameOf(copy, "FT") is "Tx" or "Ch")
            Fill(source, copy, SourceForm(source), ["DA", "Q"]);
    }

    /// <summary>Ключи <paramref name="keys"/> из <paramref name="from"/> — в <paramref name="copy"/>, где их нет.</summary>
    private void Fill(PdfDocument source, PdfObj copy, PdfObj from, string[] keys)
    {
        foreach (var key in keys)
        {
            if (!MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(copy, key)))
                continue;
            var value = mupdf.mupdf.pdf_dict_gets(from, key);
            if (!MuPdfInterop.IsNull(value))
                mupdf.mupdf.pdf_dict_puts(copy, key, Graft(source, value));
        }
    }

    private static PdfObj SourceForm(PdfDocument source) =>
        mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(source), "Root"), "AcroForm");

    /// <summary>
    /// Новое поле — в форму приёмника (форма заводится, если её нет). Имя,
    /// которое там уже занято, получает номер: два разных поля с одним
    /// именем стали бы одним полем с общим значением.
    /// </summary>
    private void Register(PdfDocument source, PdfObj field, PdfObj dict)
    {
        var form = TargetForm(source);
        _names ??= MuPdfFormFields.AllWidgets(_target).Select(w => w.Name).ToHashSet(StringComparer.Ordinal);
        var name = MuPdfInterop.TextOf(dict, "T");
        if (name.Length > 0 && _names.Contains(name))
        {
            var number = 2;
            while (_names.Contains($"{name}_{number}"))
                number++;
            name = $"{name}_{number}";
            mupdf.mupdf.pdf_dict_puts(dict, "T", mupdf.mupdf.pdf_new_text_string(name));
        }
        _names.Add(name);
        mupdf.mupdf.pdf_array_push(mupdf.mupdf.pdf_dict_gets(form, "Fields"), field);
    }

    /// <summary>
    /// Форма приёмника с перечнем полей и тем, на что опирается оформление
    /// полей источника: текст по умолчанию (/DA) и его шрифты (/DR).
    /// </summary>
    private PdfObj TargetForm(PdfDocument source)
    {
        var root = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(_target), "Root");
        var form = mupdf.mupdf.pdf_dict_gets(root, "AcroForm");
        if (mupdf.mupdf.pdf_is_dict(form) == 0)
        {
            form = mupdf.mupdf.pdf_add_object(_target, mupdf.mupdf.pdf_new_dict(_target, 4));
            mupdf.mupdf.pdf_dict_puts(root, "AcroForm", form);
            _formCreated = true;
        }
        if (mupdf.mupdf.pdf_is_array(mupdf.mupdf.pdf_dict_gets(form, "Fields")) == 0)
            mupdf.mupdf.pdf_dict_puts(form, "Fields", mupdf.mupdf.pdf_new_array(_target, 8));
        if (IsSelf(source) || !_formSources.Add(source.m_internal_value()))
            return form;

        var theirs = SourceForm(source);
        Fill(source, form, theirs, ["DA", "Q"]);
        var fonts = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(theirs, "DR"), "Font");
        if (mupdf.mupdf.pdf_is_dict(fonts) != 0)
        {
            var resources = mupdf.mupdf.pdf_dict_gets(form, "DR");
            if (mupdf.mupdf.pdf_is_dict(resources) == 0)
            {
                resources = mupdf.mupdf.pdf_new_dict(_target, 1);
                mupdf.mupdf.pdf_dict_puts(form, "DR", resources);
            }
            var own = mupdf.mupdf.pdf_dict_gets(resources, "Font");
            if (mupdf.mupdf.pdf_is_dict(own) == 0)
            {
                own = mupdf.mupdf.pdf_new_dict(_target, 4);
                mupdf.mupdf.pdf_dict_puts(resources, "Font", own);
            }
            // Шрифт с тем же именем у приёмника уже есть — остаётся его.
            for (var i = 0; i < mupdf.mupdf.pdf_dict_len(fonts); i++)
            {
                var key = mupdf.mupdf.pdf_dict_get_key(fonts, i);
                if (MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_get(own, key)))
                    mupdf.mupdf.pdf_dict_put(own, key, Graft(source, mupdf.mupdf.pdf_dict_get_val(fonts, i)));
            }
        }
        // Новая форма просит строить виды полей заново, если об этом просила форма источника.
        if (_formCreated && mupdf.mupdf.pdf_to_bool(mupdf.mupdf.pdf_dict_gets(theirs, "NeedAppearances")) != 0)
            form.pdf_dict_put_bool(MuPdfInterop.Name("NeedAppearances"), 1);
        return form;
    }

    /// <summary>Гиперссылка на страницу, которой в документе нет, — мёртвая: такая не переносится.</summary>
    private static bool IsDeadLink(PdfObj dict)
    {
        if (MuPdfInterop.NameOf(dict, "Subtype") != "Link")
            return false;
        var dest = mupdf.mupdf.pdf_dict_gets(dict, "Dest");
        if (mupdf.mupdf.pdf_is_array(dest) == 0)
        {
            var action = mupdf.mupdf.pdf_dict_gets(dict, "A");
            if (MuPdfInterop.NameOf(action, "S") != "GoTo")
                return false;
            dest = mupdf.mupdf.pdf_dict_gets(action, "D");
        }
        return mupdf.mupdf.pdf_is_array(dest) != 0 &&
               MuPdfInterop.IsNull(mupdf.mupdf.pdf_array_get(dest, 0));
    }

    private bool IsSelf(PdfDocument source) => source.m_internal_value() == _target.m_internal_value();

    private Dictionary<int, int> SourcePageNumbers(PdfDocument source)
    {
        var key = source.m_internal_value();
        if (_sourcePages.TryGetValue(key, out var pages))
            return pages;
        pages = new Dictionary<int, int>();
        var count = mupdf.mupdf.pdf_count_pages(source);
        for (var i = 0; i < count; i++)
        {
            var number = mupdf.mupdf.pdf_to_num(mupdf.mupdf.pdf_lookup_page_obj(source, i));
            if (number > 0)
                pages[number] = i;
        }
        _sourcePages[key] = pages;
        return pages;
    }

    /// <summary>
    /// Копия значения в документе-приёмнике. Косвенные объекты копируются один
    /// раз (общая карта источника), ссылки на страницы — по правилам выше.
    /// </summary>
    /// <summary>
    /// Объект источника, не принадлежащий странице (группа слоя), — в
    /// приёмник через ту же карту копий: если страница уже ссылается на него,
    /// возвращается та же копия, а не вторая.
    /// </summary>
    public PdfObj Graft(PdfDocument source, PdfObj value) => Copy(source, value, new Dictionary<int, PdfObj>(), 0);

    private PdfObj Copy(PdfDocument source, PdfObj value, Dictionary<int, PdfObj> local, int depth)
    {
        if (depth > 256)
            throw new PdfEngineException("Слишком глубокая вложенность объектов страницы.");

        if (mupdf.mupdf.pdf_is_indirect(value) != 0)
        {
            var number = mupdf.mupdf.pdf_to_num(value);
            if (local.TryGetValue(number, out var mapped))
                return mapped;
            if (SourcePageNumbers(source).ContainsKey(number))
            {
                // Своя страница этого же документа остаётся целью ссылки;
                // страница чужого документа здесь не существует.
                return IsSelf(source) ? value : new PdfObj();
            }
            if (IsSelf(source))
                return value; // повтор своей страницы: ресурсы общие, не копии
            var key = (source.m_internal_value(), number);
            if (_shared.TryGetValue(key, out var shared))
                return shared;

            var resolved = mupdf.mupdf.pdf_resolve_indirect(value);
            if (MuPdfInterop.IsNull(resolved))
                return new PdfObj();
            // Номер заводится ДО копирования содержимого: объекты ссылаются
            // друг на друга по кругу (шрифт ↔ его потомки, поля ↔ виджеты).
            var targetNumber = mupdf.mupdf.pdf_create_object(_target);
            var placeholder = mupdf.mupdf.pdf_new_indirect(_target, targetNumber, 0);
            _shared[key] = placeholder;
            var copy = CopyDirect(source, resolved, local, depth + 1);
            mupdf.mupdf.pdf_update_object(_target, targetNumber, copy);
            if (mupdf.mupdf.pdf_obj_num_is_stream(source, number) != 0)
            {
                using var raw = mupdf.mupdf.pdf_load_raw_stream_number(source, number);
                mupdf.mupdf.pdf_update_stream(_target, placeholder, raw, 1);
                // pdf_update_stream ставит /Length по данным; фильтры остаются из словаря.
            }
            return placeholder;
        }
        return CopyDirect(source, value, local, depth);
    }

    private PdfObj CopyDirect(PdfDocument source, PdfObj value, Dictionary<int, PdfObj> local, int depth)
    {
        if (mupdf.mupdf.pdf_is_dict(value) != 0)
        {
            var count = mupdf.mupdf.pdf_dict_len(value);
            var dict = mupdf.mupdf.pdf_new_dict(_target, count);
            for (var i = 0; i < count; i++)
            {
                var key = mupdf.mupdf.pdf_dict_get_key(value, i);
                if (mupdf.mupdf.pdf_to_name(key) == "Length")
                    continue; // длину потока пишет MuPDF по данным
                mupdf.mupdf.pdf_dict_put(dict, key, Copy(source, mupdf.mupdf.pdf_dict_get_val(value, i), local, depth + 1));
            }
            return dict;
        }
        if (mupdf.mupdf.pdf_is_array(value) != 0)
        {
            var count = mupdf.mupdf.pdf_array_len(value);
            var array = mupdf.mupdf.pdf_new_array(_target, count);
            for (var i = 0; i < count; i++)
                mupdf.mupdf.pdf_array_push(array, Copy(source, mupdf.mupdf.pdf_array_get(value, i), local, depth + 1));
            return array;
        }
        // Листья (числа, имена, строки — байт в байт, логические, null).
        return mupdf.mupdf.pdf_graft_object(_target, value);
    }
}
