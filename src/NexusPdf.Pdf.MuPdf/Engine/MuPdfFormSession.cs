using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Заполнение формы одного документа: фокус, ввод с клавиатуры, флажки,
/// списки, Tab, подсветка полей и фиксация значений.
///
/// Значение поля меняется в документе сразу, с каждым знаком: внешний вид
/// поля перерисовывает сам MuPDF, а курсор ввода рисуется поверх по
/// раскладке этого внешнего вида — экран показывает ровно то, что попадёт в
/// файл и на печать. Проверки, расчёты и формат скриптов формы — при уходе
/// из поля, как в Acrobat. Всё — на потоке движка.
/// </summary>
internal sealed partial class MuPdfFormSession : IDisposable
{
    private const int VkTab = 0x09, VkEnd = 0x23, VkHome = 0x24, VkLeft = 0x25, VkRight = 0x27, VkDelete = 0x2E;

    // Флаги полей (таблицы 226, 228 и 230 спецификации).
    private const int FieldMultiline = 1 << 12;
    private const int ChoiceEdit = 1 << 18;
    private const int RadiosInUnison = 1 << 25;

    private readonly MuPdfDocumentHandle _handle;
    private readonly PdfDocument _doc;
    private readonly int _formType;
    private readonly HashSet<int> _dirtyPages = new();
    // Страницы, вид полей которых изменился, а окно об этом ещё не спросило.
    private readonly HashSet<int> _changedPages = new();
    // Виджеты по полному имени поля: в большой анкете общее поле (номер
    // документа внизу каждой страницы) — сотня виджетов, и полный перебор
    // документа на каждое из них превращал уход из поля в секунды ожидания.
    private Dictionary<string, List<FormWidget>>? _widgetsByName;
    private MuPdfXfaHybrid? _xfa;
    private MuPdfFormScripting? _scripts;
    private bool _scriptsTried;
    private long _willSaveStamp = -1;

    // Фокус и редактор текстового поля.
    private FormWidget? _focus;
    private bool _editing;
    private string _text = "";
    private int _caret;
    // Второй край выделения; совпадает с курсором — ничего не выделено.
    private int _anchor;
    // Прокрутка текста в поле с курсором (координаты поля): только для экрана.
    private (double X, double Y) _scroll;
    // Первая половина знака из двух половин (смайлик, редкий иероглиф): ждёт вторую.
    private char _half;
    // Поле гибридной формы, которое последним получило фокус: его значение
    // переносится на поля того же узла данных при уходе из него.
    private string? _lastField;

    private MuPdfFormSession(MuPdfDocumentHandle handle, int formType)
    {
        _handle = handle;
        _doc = handle.Pdf;
        _formType = formType;
        // Пароль из файла, вид которого строит MuPDF, он нарисовал бы буквами.
        foreach (var widget in ExposedPasswords(_doc))
            _touched.Add(widget.Name);
    }

    /// <summary>
    /// Поля-пароли со значением, вид которых строит сам MuPDF — а он пишет
    /// значение буквами: в файле вида нет или форма просит строить виды
    /// заново (/NeedAppearances). Такие поля рисуются звёздочками.
    /// </summary>
    internal static IEnumerable<FormWidget> ExposedPasswords(PdfDocument doc)
    {
        var form = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(doc), "Root"), "AcroForm");
        var rebuilt = mupdf.mupdf.pdf_to_bool(mupdf.mupdf.pdf_dict_gets(form, "NeedAppearances")) != 0;
        foreach (var widget in MuPdfFormFields.AllWidgets(doc))
        {
            if (!MuPdfFormFields.IsPassword(widget.Obj) || MuPdfFormFields.Value(widget.Obj).Length == 0)
                continue;
            var look = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(widget.Obj, "AP"), "N");
            if (rebuilt || mupdf.mupdf.pdf_is_stream(look) == 0)
                yield return widget;
        }
    }

    /// <summary>null — в документе нет AcroForm-полей, которые можно заполнять.</summary>
    public static MuPdfFormSession? Create(MuPdfDocumentHandle handle)
    {
        var type = MuPdfFormFields.FormType(handle.Pdf);
        return type is 1 or 3 ? new MuPdfFormSession(handle, type) : null;
    }

    internal PdfDocument Document => _doc;

    /// <summary>Гибридная форма (AcroForm + XFA) принимает ввод после разбора её XFA-части.</summary>
    public bool AllowsInput => _formType == 1 || _xfa != null;

    public bool IsXfaHybrid => _formType == 3;

    public bool IsHighlightOn { get; private set; }

    /// <summary>Значение хотя бы одного поля изменилось с момента открытия документа.</summary>
    public bool IsModified { get; private set; }

    /// <summary>Растёт при каждом изменении значения поля.</summary>
    public long ChangeStamp { get; private set; }

    /// <param name="xfa">XFA-часть, разобранная заранее; null — разобрать сейчас.</param>
    public bool EnableInput(MuPdfXfaHybrid.Parsed? xfa, out string? failure)
    {
        failure = null;
        if (AllowsInput) return true;
        if (_formType != 3) return false;
        _xfa = MuPdfXfaHybrid.TryCreate(this, xfa, out failure);
        return _xfa != null;
    }

    /// <summary>
    /// Скрипты формы в песочнице — один раз за жизнь документа. Скриптов нет,
    /// они выключены или не прочитались — форма заполняется без них.
    /// <paramref name="prepared"/> — скрипты, заранее подготовленные из файла:
    /// годятся, если значения полей в документе всё ещё те же, что в файле.
    /// </summary>
    public void EnableScripts(PreparedFormScripts? prepared, Func<FormScriptDocument?> read,
        IFormScriptRuntimeFactory factory, Action<string> notify)
    {
        if (_scriptsTried)
        {
            prepared?.Runtime?.Dispose();
            return;
        }
        _scriptsTried = true;
        FormScriptDocument data;
        if (prepared != null)
        {
            if (prepared.Data == null || prepared.Runtime == null)
                return;
            data = MuPdfFormScripting.WithLiveValues(this, prepared.Data);
            if (SameValues(prepared.Data, data))
            {
                Attach(data, prepared.Runtime, notify);
                return;
            }
            // Значения в документе уже не те, что в файле: песочница заново.
            prepared.Runtime.Dispose();
        }
        else
        {
            if (read() is not { HasScripts: true } read1) return;
            data = MuPdfFormScripting.WithLiveValues(this, read1);
        }
        IFormScriptRuntime? runtime;
        try
        {
            runtime = factory.Create(data);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Песочница скриптов формы не создана: " + ex.Message);
            return;
        }
        if (runtime == null) return;
        Attach(data, runtime, notify);
    }

    private void Attach(FormScriptDocument data, IFormScriptRuntime runtime, Action<string> notify)
    {
        _scripts = new MuPdfFormScripting(this, data, runtime, notify);
        _scripts.Open();
    }

    private static bool SameValues(FormScriptDocument file, FormScriptDocument live)
    {
        for (var i = 0; i < file.Objects.Count; i++)
        {
            if (!string.Equals(file.Objects[i].Value, live.Objects[i].Value, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    public void SetHighlight(bool on) => IsHighlightOn = on;

    /// <summary>Выход из режима заполнения: набранное фиксируется, подсветка гаснет.</summary>
    public void CommitAndIdle()
    {
        KillFocus();
        SetHighlight(false);
    }

    // ----- Значения полей: общие примитивы для ввода, скриптов и XFA -----

    internal FormWidget? Focused => _focus;

    /// <summary>Текст поля (текстового или списка) — сразу в документ.</summary>
    /// <param name="option">Номер выбранного пункта списка, если значение взято из него; -1 — найти по значению.</param>
    internal void SetFieldValue(FormWidget widget, string value, int option = -1)
    {
        var before = MuPdfFormFields.Value(widget.Obj);
        if (widget.Kind is PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox)
        {
            var exports = MuPdfFormFields.OptionExports(widget.Obj);
            if (option < 0 || option >= exports.Count || exports[option] != value)
                option = exports.IndexOf(value);
            // Тот же выбор — поле не трогается. MuPDF перерисовал бы его и
            // при прежнем значении, а вид поля до первой настоящей правки —
            // тот, каким его сделал автор файла.
            var chosen = option < 0 ? "" : option.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (ChoiceState(widget.Obj) == value + "\n" + chosen)
                return;
            _touched.Add(widget.Name);
            WithAnnot(widget, annot =>
            {
                mupdf.mupdf.pdf_set_choice_field_value(annot, value);
                MarkChosenOption(widget.Obj, value, option);
            });
        }
        else
            mupdf.mupdf.pdf_set_field_value(_doc, widget.Obj, value, 1);
        var isNew = before != MuPdfFormFields.Value(widget.Obj);
        if (isNew)
        {
            _touched.Add(widget.Name);
            if (IsPassword(widget.Obj))
                _typedPasswords.Add(widget.Name);
        }
        Changed(widget, isNew);
        if (_focus != null && _editing && widget.Name == _focus.Name)
        {
            _text = EditText(_focus);
            _caret = Math.Min(_caret, _text.Length);
            _anchor = _caret;
        }
    }

    /// <summary>Значение списка и номера выбранных пунктов — одной строкой, для сравнения.</summary>
    private static string ChoiceState(PdfObj obj) =>
        MuPdfFormFields.Value(obj) + "\n" + string.Join(",", MuPdfFormFields.SelectedOptions(obj));

    /// <summary>
    /// Номера выбранных пунктов (/I) — вслед за значением. Acrobat и poppler
    /// верят номерам больше, чем значению: со старыми номерами они показали
    /// бы прежний выбор. Там, где номеров не было, они появляются, только
    /// если без них выбор не восстановить: выбран не первый из пунктов с
    /// одним и тем же значением.
    /// </summary>
    private void MarkChosenOption(PdfObj obj, string value, int option)
    {
        var head = FieldHead(obj);
        if (Identity(head) != Identity(obj))
            mupdf.mupdf.pdf_dict_dels(obj, "I");
        var first = MuPdfFormFields.OptionExports(obj).IndexOf(value);
        var had = !MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(head, "I"));
        if (option < 0 || (!had && option == first))
        {
            if (had)
                mupdf.mupdf.pdf_dict_dels(head, "I");
            return;
        }
        var chosen = mupdf.mupdf.pdf_new_array(_doc, 1);
        mupdf.mupdf.pdf_array_push(chosen, mupdf.mupdf.pdf_new_int(option));
        mupdf.mupdf.pdf_dict_puts(head, "I", chosen);
    }

    /// <summary>Отметка флажка или переключателя этим виджетом (как щелчком мыши).</summary>
    internal void SetChecked(FormWidget widget, bool on)
    {
        if (MuPdfFormFields.IsChecked(widget.Obj) == on)
            return;
        Toggle(widget);
        Changed(widget);
    }

    /// <summary>
    /// Флажок или переключатель — как щелчком по этому виджету. Кнопки группы
    /// с тем же «включённым» состоянием MuPDF включает вместе; по спецификации
    /// так только с флагом RadiosInUnison, а без него включается одна нажатая.
    /// </summary>
    private void Toggle(FormWidget widget)
    {
        WithAnnot(widget, annot => mupdf.mupdf.pdf_toggle_widget(annot));
        if (widget.Kind != PdfFormFieldKind.RadioButton || (widget.FieldFlags & RadiosInUnison) != 0)
            return;
        var on = MuPdfInterop.NameOf(widget.Obj, "AS");
        if (on is "" or "Off")
            return;
        foreach (var other in WidgetsOf(widget.Name))
        {
            if (!other.SameAs(widget) && MuPdfInterop.NameOf(other.Obj, "AS") == on)
                WithAnnot(other, _ => mupdf.mupdf.pdf_dict_puts(other.Obj, "AS", MuPdfInterop.Name("Off")));
        }
    }

    internal void SetFieldFlags(FormWidget widget, int flags)
    {
        var head = FieldHead(widget.Obj);
        mupdf.mupdf.pdf_dict_puts(head, "Ff", mupdf.mupdf.pdf_new_int(flags));
        MarkPages(widget.Name);
    }

    internal void SetAnnotFlags(FormWidget widget, int flags)
    {
        mupdf.mupdf.pdf_dict_puts(widget.Obj, "F", mupdf.mupdf.pdf_new_int(flags));
        Touch(widget.Page);
    }

    /// <summary>Объект поля, которому принадлежат /V и /Ff (первый предок с /T).</summary>
    private static PdfObj FieldHead(PdfObj obj)
    {
        var node = obj;
        for (var depth = 0; depth < 32 && mupdf.mupdf.pdf_is_dict(node) != 0; depth++)
        {
            if (!MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(node, "T")))
                return node;
            var parent = mupdf.mupdf.pdf_dict_gets(node, "Parent");
            if (mupdf.mupdf.pdf_is_dict(parent) == 0)
                break;
            node = parent;
        }
        return obj;
    }

    /// <param name="isNewValue">У поля другое значение, а не только отметка или выбор.</param>
    private void Changed(FormWidget widget, bool isNewValue = false)
    {
        IsModified = true;
        ChangeStamp++;
        // Вписанное в поле — часть текста страницы (поиск, копирование).
        _handle.InvalidateTextCache();
        foreach (var w in WidgetsOf(widget.Name))
        {
            Touch(w.Page);
            if (isNewValue)
                DropFormatting(w.Obj);
        }
        if (isNewValue)
            DropFormatting(FieldHead(widget.Obj));
    }

    /// <summary>
    /// Разметка прежнего значения (/RV) — долой. Поле с форматированным
    /// текстом хранит его дважды, значением и разметкой, и показывают его по
    /// разметке — и MuPDF, и Acrobat: оставшаяся от прежнего значения, она
    /// заслонила бы новое.
    /// </summary>
    private static void DropFormatting(PdfObj obj)
    {
        if (!MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(obj, "RV")))
            mupdf.mupdf.pdf_dict_dels(obj, "RV");
    }

    /// <summary>Вид полей страницы изменился: его пересобрать, а окну — перерисовать страницу.</summary>
    private void Touch(int page)
    {
        _dirtyPages.Add(page);
        _changedPages.Add(page);
    }

    /// <summary>Страницы, вид полей которых изменился с прошлого такого вопроса, по возрастанию.</summary>
    public IReadOnlyList<int> TakeChangedPages()
    {
        var pages = _changedPages.Order().ToList();
        _changedPages.Clear();
        return pages;
    }

    private void MarkPages(string fieldName)
    {
        foreach (var w in WidgetsOf(fieldName))
            Touch(w.Page);
    }

    /// <summary>Все виджеты поля (поле может стоять на нескольких страницах).</summary>
    internal List<FormWidget> WidgetsOf(string fieldName)
    {
        if (fieldName.Length == 0)
            return [];
        if (_widgetsByName == null || !StillInPlace(fieldName))
            _widgetsByName = IndexWidgets();
        return _widgetsByName.TryGetValue(fieldName, out var widgets) ? [.. widgets] : [];
    }

    private Dictionary<string, List<FormWidget>> IndexWidgets()
    {
        var index = new Dictionary<string, List<FormWidget>>(StringComparer.Ordinal);
        foreach (var widget in MuPdfFormFields.AllWidgets(_doc))
        {
            var name = widget.Name;
            if (name.Length == 0) continue;
            if (!index.TryGetValue(name, out var list))
                index[name] = list = [];
            list.Add(widget);
        }
        return index;
    }

    /// <summary>Запомненные виджеты поля стоят там же, где были (страницы и /Annots не менялись).</summary>
    private bool StillInPlace(string fieldName)
    {
        if (!_widgetsByName!.TryGetValue(fieldName, out var widgets))
            return true;
        foreach (var widget in widgets)
        {
            if (widget.Page >= mupdf.mupdf.pdf_count_pages(_doc) ||
                MuPdfFormFields.WidgetAt(_doc, widget.Page, widget.AnnotIndex) is not { } now ||
                Identity(now.Obj) != Identity(widget.Obj))
                return false;
        }
        return true;
    }

    /// <summary>Действие над загруженным виджетом (API MuPDF, которому нужна аннотация страницы).</summary>
    internal void WithAnnot(FormWidget widget, Action<PdfAnnot> action)
    {
        using var page = mupdf.mupdf.pdf_load_page(_doc, widget.Page);
        var target = Identity(widget.Obj);
        for (var annot = mupdf.mupdf.pdf_first_widget(page); annot.m_internal != null; annot = mupdf.mupdf.pdf_next_widget(annot))
        {
            if (Identity(mupdf.mupdf.pdf_annot_obj(annot)) != target)
                continue;
            action(annot);
            UpdateLooks(page);
            return;
        }
    }

    internal static long Identity(PdfObj obj) =>
        mupdf.mupdf.pdf_is_indirect(obj) != 0 ? -mupdf.mupdf.pdf_to_num(obj) : obj.m_internal_value();

    /// <summary>
    /// Внешний вид изменённых полей — в документ. Нужно перед записью: на
    /// экране страницы перерисовываются сами, а страница, которую после
    /// правки не показывали, ушла бы в файл со старой картинкой поля.
    /// </summary>
    public void UpdateAppearances()
    {
        foreach (var pageIndex in _dirtyPages.Order().ToList())
        {
            using var page = mupdf.mupdf.pdf_load_page(_doc, pageIndex);
            UpdateLooks(page);
        }
        _dirtyPages.Clear();
    }

    // ----- Щелчок и фокус -----

    /// <returns>Вид поля под точкой; Unknown — щелчок мимо полей.</returns>
    public PdfFormFieldKind Click(int pageIndex, int extraQuarterTurns, double xPt, double yPt)
    {
        if (!AllowsInput) return PdfFormFieldKind.Unknown;
        var (x, y) = ToUser(pageIndex, extraQuarterTurns, xPt, yPt);
        var widget = MuPdfFormFields.HitTest(_doc, pageIndex, x, y);
        if (widget == null)
        {
            KillFocus();
            return PdfFormFieldKind.Unknown;
        }
        if (IsLocked(widget))
        {
            // Поле без места в данных XFA ведёт себя как «только чтение».
            KillFocus();
            return PdfFormFieldKind.Unknown;
        }

        var kind = widget.Kind;
        // Щелчок в то же поле читается по тексту, каким он показан: с прокруткой.
        var scroll = _focus != null && _focus.SameAs(widget) ? _scroll : default;
        // Набранное в прежнем поле фиксируется ДО перехода: щелчок попадает
        // туда, куда указывает мышь, а прежнее поле получает проверку и формат.
        KillFocus();
        if (kind == PdfFormFieldKind.Signature)
            return kind;

        // Поле «только чтение» по спецификации не отвечает на щелчки: фокус
        // получает (Tab идёт дальше от него), но не меняется и скриптов не зовёт.
        var toggles = kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton;
        if (toggles && !widget.IsReadOnly)
        {
            Toggle(widget);
            Changed(widget);
        }
        Focus(widget, (x, y), scroll);
        if (widget.IsReadOnly)
            return kind;
        if (toggles || kind == PdfFormFieldKind.PushButton)
        {
            _scripts?.Clicked(widget);
            RunActions(widget);
        }
        // Флажок меняется самим щелчком — его пару согласуем сразу.
        if (toggles)
            SyncPeers(widget.Name);
        return kind;
    }

    /// <summary>Фокус в виджет; в текстовом поле — курсор у точки щелчка (null — в конец).</summary>
    private void Focus(FormWidget widget, (double X, double Y)? at, (double X, double Y) scroll = default)
    {
        _focus = widget;
        _half = '\0';
        _scroll = scroll;
        _editing = IsTextEditable(widget);
        if (_xfa != null) _lastField = widget.Name;
        if (_editing)
        {
            _text = EditText(widget);
            _caret = _text.Length;
        }
        _scripts?.FocusChanged(widget);
        if (_editing)
        {
            // Скрипт мог показать исходное значение вместо отформатированного.
            _text = EditText(widget);
            _caret = at != null ? CaretAt(widget, at.Value.X, at.Value.Y) : _text.Length;
            _anchor = _caret;
        }
    }

    /// <summary>Текст поля для правки: у выпадающего списка — название выбранного пункта, как на странице.</summary>
    private static string EditText(FormWidget widget)
    {
        var value = MuPdfFormFields.Value(widget.Obj);
        return widget.Kind == PdfFormFieldKind.ComboBox ? MuPdfFormFields.ChoiceLabel(widget.Obj, value) : value;
    }

    /// <summary>Что записать в поле за набранный текст: название пункта списка — значением этого пункта.</summary>
    private static string StoredValue(FormWidget widget, string text)
    {
        if (widget.Kind != PdfFormFieldKind.ComboBox)
            return text;
        var index = MuPdfFormFields.OptionLabels(widget.Obj).IndexOf(text);
        return index < 0 ? text : MuPdfFormFields.OptionExports(widget.Obj)[index];
    }

    private static bool IsTextEditable(FormWidget widget) =>
        widget.Kind == PdfFormFieldKind.Text ||
        (widget.Kind == PdfFormFieldKind.ComboBox && (widget.FieldFlags & ChoiceEdit) != 0);

    public void KillFocus()
    {
        if (_focus == null) return;
        var field = _focus;
        _focus = null;
        _editing = false;
        _scroll = default;
        _scripts?.CommitFocused();
        SyncPeers(field.Name);
    }

    // ----- Клавиатура -----

    public void Char(char character)
    {
        if (!AllowsInput || _focus is not { } widget || widget.IsReadOnly || IsLocked(widget))
            return;
        if (!_editing)
        {
            // Пробел на флажке, переключателе или кнопке — то же, что щелчок по ним.
            if (character == ' ')
                Press(widget);
            return;
        }
        // Знак из двух половин приходит по половине, а в текст идёт целиком:
        // половина в значении поля — это испорченный знак.
        var half = _half;
        _half = '\0';
        if (char.IsHighSurrogate(character))
        {
            _half = character;
            return;
        }
        if (character == '\b')
        {
            if (HasSelection)
                ReplaceText(SelectionStart, SelectionEnd, "");
            else if (_caret > 0)
                ReplaceText(Before(_caret), _caret, "");
            return;
        }
        string change;
        if (char.IsLowSurrogate(character))
        {
            if (!char.IsHighSurrogate(half)) return;
            change = new string([half, character]);
        }
        else if (character is '\r' or '\n')
        {
            // Enter начинает новую строку там, где строк может быть несколько.
            if (!IsMultiline(widget)) return;
            change = "\n";
        }
        else if (character < ' ')
            return;
        else
            change = character.ToString();
        Insert(widget, change);
    }

    /// <summary>
    /// Текст из буфера обмена — на место курсора или выделенного. В поле из одной строки
    /// переводы строк становятся пробелами; что не влезает в ограничение
    /// длины поля, отбрасывается.
    /// </summary>
    public void Paste(string text)
    {
        if (!AllowsInput || _focus is not { } widget || !_editing || widget.IsReadOnly || IsLocked(widget))
            return;
        _half = '\0';
        var isMultiline = IsMultiline(widget);
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        // Скопированная строка таблицы или абзац кончаются переводом строки.
        if (!isMultiline)
            text = text.Trim('\n');
        var maxLen = MaxLength(widget);
        var room = maxLen > 0 ? Math.Max(0, maxLen - (_text.Length - (SelectionEnd - SelectionStart))) : int.MaxValue;
        var change = new StringBuilder(Math.Min(text.Length, 4096));
        foreach (var rune in text.EnumerateRunes())
        {
            // Табуляцию и перевод строки, которому в поле нет места, заменяет
            // пробел; прочие управляющие знаки и обломки знаков не вставляются.
            var c = rune.Value == '\t' || (rune.Value == '\n' && !isMultiline) ? new Rune(' ') : rune;
            if (c == Rune.ReplacementChar || (Rune.IsControl(c) && c.Value != '\n'))
                continue;
            if (change.Length + c.Utf16SequenceLength > room)
                break;
            change.Append(c.ToString());
        }
        if (change.Length > 0)
            Insert(widget, change.ToString());
    }

    /// <summary>Набранное или вставленное — на место курсора; выделенное оно заменяет.</summary>
    private void Insert(FormWidget widget, string change)
    {
        var (start, end) = (SelectionStart, SelectionEnd);
        var expected = _text[..start] + change + _text[end..];
        var caret = start + change.Length;
        // Скрипт нажатия (только цифры, формат даты, заглавные) решает первым.
        if (_scripts != null)
        {
            var verdict = _scripts.Keystroke(widget, _text, start, end, change);
            if (verdict == null) return;          // отклонён
            if (verdict != expected)
            {
                expected = verdict;               // заменён вариантом скрипта
                caret = verdict.Length;
            }
        }
        SetText(expected, caret);
    }

    private void ReplaceText(int start, int end, string change) =>
        SetText(_text[..start] + change + _text[end..], start + change.Length);

    private void SetText(string text, int caret)
    {
        var widget = _focus!;
        var maxLen = MaxLength(widget);
        if (maxLen > 0 && text.Length > maxLen && text.Length > _text.Length)
            return; // поле заполнено до предела
        if ((widget.FieldFlags & FieldMultiline) == 0)
            text = text.Replace("\r", "").Replace("\n", "");
        SetFieldValue(widget, StoredValue(widget, text));
        _text = text;
        _caret = Math.Clamp(caret, 0, _text.Length);
        _anchor = _caret;
    }

    private static int MaxLength(FormWidget widget)
    {
        var value = mupdf.mupdf.pdf_dict_get_inheritable(widget.Obj, mupdf.mupdf.pdf_new_name("MaxLen"));
        return mupdf.mupdf.pdf_is_int(value) != 0 ? Math.Max(0, mupdf.mupdf.pdf_to_int(value)) : 0;
    }

    public void KeyDown(int virtualKeyCode, bool shift)
    {
        if (!AllowsInput || _focus is not { } widget) return;
        _half = '\0';
        if (virtualKeyCode == VkTab)
        {
            MoveFocus(widget, shift ? -1 : 1);
            return;
        }
        if (virtualKeyCode is VkUp or VkDown && widget.Kind is PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox)
        {
            StepChoice(widget, virtualKeyCode == VkUp ? -1 : 1);
            return;
        }
        if (!_editing) return;
        // С Shift курсор тянет за собой выделение; стрелка без Shift снимает
        // его, оставляя курсор у того края, куда она указывает.
        switch (virtualKeyCode)
        {
            case VkLeft: MoveCaret(!shift && HasSelection ? SelectionStart : Before(_caret), shift); break;
            case VkRight: MoveCaret(!shift && HasSelection ? SelectionEnd : After(_caret), shift); break;
            // В поле из нескольких строк Home и End ходят по строке с курсором,
            // а стрелки вверх и вниз — между строками.
            case VkHome: MoveCaret(IsMultiline(widget) ? CaretAtLineEnd(widget, atStart: true) : 0, shift); break;
            case VkEnd: MoveCaret(IsMultiline(widget) ? CaretAtLineEnd(widget, atStart: false) : _text.Length, shift); break;
            case VkUp when IsMultiline(widget): MoveCaret(CaretOnNextLine(widget, up: true), shift); break;
            case VkDown when IsMultiline(widget): MoveCaret(CaretOnNextLine(widget, up: false), shift); break;
            case VkDelete:
                if (widget.IsReadOnly || IsLocked(widget))
                    break;
                if (HasSelection)
                    ReplaceText(SelectionStart, SelectionEnd, "");
                else if (_caret < _text.Length)
                    ReplaceText(_caret, After(_caret), "");
                break;
        }
    }

    /// <summary>
    /// Tab — к следующему полю, Shift+Tab — к предыдущему. За последним полем
    /// страницы идёт первое поле следующей страницы с полями, за последним
    /// полем документа — снова первое: анкету в несколько страниц проходят
    /// без мыши.
    /// </summary>
    private void MoveFocus(FormWidget from, int step)
    {
        var order = MuPdfFormFields.TabOrder(_doc, from.Page);
        var index = order.FindIndex(w => w.SameAs(from));
        var next = (index < 0 ? (step > 0 ? -1 : 0) : index) + step;
        var target = next >= 0 && next < order.Count ? order[next] : OnNextPage(from.Page, step);
        if (target == null) return;
        KillFocus();
        Focus(target, at: null);
    }

    /// <summary>Ближайшее по ходу поле другой страницы; страниц с полями больше нет — крайнее поле этой же.</summary>
    private FormWidget? OnNextPage(int page, int step)
    {
        var pages = mupdf.mupdf.pdf_count_pages(_doc);
        for (var i = 1; i <= pages; i++)
        {
            var order = MuPdfFormFields.TabOrder(_doc, ((page + step * i) % pages + pages) % pages);
            if (order.Count > 0)
                return step > 0 ? order[0] : order[^1];
        }
        return null;
    }

    /// <summary>Пробел на флажке, переключателе или кнопке с фокусом — то же, что щелчок по ним.</summary>
    private void Press(FormWidget widget)
    {
        var toggles = widget.Kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton;
        if (!toggles && widget.Kind != PdfFormFieldKind.PushButton)
            return;
        if (toggles)
        {
            Toggle(widget);
            Changed(widget);
        }
        _scripts?.Clicked(widget);
        RunActions(widget);
        if (toggles)
            SyncPeers(widget.Name);
    }

    // ----- Действия кнопок -----

    /// <summary>
    /// Действия щелчка, которые не скрипты (скрипты — у песочницы): «Очистить
    /// форму» (/ResetForm). Как у MuPDF и Acrobat: сначала действие отпускания
    /// кнопки (/AA /U), затем основное (/A), каждое со своей цепочкой /Next.
    /// </summary>
    private void RunActions(FormWidget widget)
    {
        var (seen, visits) = (new HashSet<long>(), 0);
        RunAction(mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(widget.Obj, "AA"), "U"), seen, ref visits);
        RunAction(mupdf.mupdf.pdf_dict_gets(widget.Obj, "A"), seen, ref visits);
    }

    private void RunAction(PdfObj action, HashSet<long> seen, ref int visits)
    {
        // Действия из файла: каждое — не больше раза (цепочка может замыкаться,
        // а массивы — ссылаться друг на друга) и не больше 64 шагов всего.
        if (MuPdfInterop.IsNull(action) || ++visits > 64 ||
            (mupdf.mupdf.pdf_is_indirect(action) != 0 && !seen.Add(Identity(action))))
            return;
        if (mupdf.mupdf.pdf_is_array(action) != 0)
        {
            for (var i = 0; i < mupdf.mupdf.pdf_array_len(action); i++)
                RunAction(mupdf.mupdf.pdf_array_get(action, i), seen, ref visits);
            return;
        }
        if (mupdf.mupdf.pdf_is_dict(action) == 0)
            return;
        if (MuPdfInterop.NameOf(action, "S") == "ResetForm")
            ResetFields(mupdf.mupdf.pdf_dict_gets(action, "Fields"),
                (mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_dict_gets(action, "Flags")) & 1) != 0);
        RunAction(mupdf.mupdf.pdf_dict_gets(action, "Next"), seen, ref visits);
    }

    /// <summary>
    /// Поля — к значениям по умолчанию (/DV); у которых их нет — пустеют.
    /// <paramref name="listed"/> — какие поля (полные имена или сами объекты
    /// полей, вместе с их потомками); нет списка — все.
    /// <paramref name="exclude"/> — наоборот, все, кроме перечисленных.
    /// Поля выбираются здесь: MuPDF при «все, кроме» не сбрасывает ничего.
    /// </summary>
    private void ResetFields(PdfObj listed, bool exclude)
    {
        var names = new List<string>();
        var count = mupdf.mupdf.pdf_is_array(listed) != 0 ? mupdf.mupdf.pdf_array_len(listed) : 0;
        for (var i = 0; i < count; i++)
        {
            var entry = mupdf.mupdf.pdf_array_get(listed, i);
            var name = mupdf.mupdf.pdf_is_string(entry) != 0 ? mupdf.mupdf.pdf_to_text_string(entry)
                : mupdf.mupdf.pdf_is_dict(entry) != 0 ? MuPdfFormFields.FullName(entry)
                : "";
            if (name.Length > 0)
                names.Add(name);
        }
        bool IsListed(string field) =>
            names.Any(n => field == n || field.StartsWith(n + ".", StringComparison.Ordinal));

        var reset = new HashSet<string>(StringComparer.Ordinal);
        foreach (var widget in MuPdfFormFields.AllWidgets(_doc).ToList())
        {
            var name = widget.Name;
            if (name.Length == 0 || reset.Contains(name) ||
                widget.Kind is PdfFormFieldKind.PushButton or PdfFormFieldKind.Signature or PdfFormFieldKind.Unknown ||
                (mupdf.mupdf.pdf_is_array(listed) != 0 && IsListed(name) == exclude))
                continue;
            reset.Add(name);
            var before = MuPdfFormFields.Value(widget.Obj);
            mupdf.mupdf.pdf_field_reset(_doc, FieldHead(widget.Obj));
            var value = MuPdfFormFields.Value(widget.Obj);
            // Выбранные пункты списка (/I) — вслед за значением.
            if (widget.Kind is PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox)
                MarkChosenOption(widget.Obj, value, -1);
            // Вид поля теперь рисует MuPDF; набранного пароля в поле больше нет.
            _touched.Add(name);
            _typedPasswords.Remove(name);
            Changed(widget, before != value);
            SyncPeers(name);
        }
        if (reset.Count > 0)
            _scripts?.Reset(reset);
    }

    /// <summary>Стрелка вверх или вниз в списке с фокусом: выбор — на соседний пункт.</summary>
    private void StepChoice(FormWidget widget, int step)
    {
        if (widget.IsReadOnly || IsLocked(widget))
            return;
        var exports = MuPdfFormFields.OptionExports(widget.Obj);
        if (exports.Count == 0)
            return;
        var value = MuPdfFormFields.Value(widget.Obj);
        var chosen = MuPdfFormFields.SelectedOption(widget.Obj, value);
        if (chosen < 0)
            chosen = MuPdfFormFields.OptionLabels(widget.Obj).IndexOf(value);
        // Ничего не выбрано — стрелка вниз выбирает первый пункт, вверх — последний.
        var next = chosen < 0 ? (step > 0 ? 0 : exports.Count - 1) : Math.Clamp(chosen + step, 0, exports.Count - 1);
        if (next == chosen)
            return;
        SetFieldValue(widget, exports[next], next);
        _scripts?.ChoiceSelected(widget);
        SyncPeers(widget.Name);
        if (_editing)
        {
            _text = EditText(widget);
            _caret = _anchor = _text.Length;
        }
    }

    /// <summary>Страница поля с фокусом; null — фокуса нет.</summary>
    public int? FocusPage => _focus?.Page;

    /// <summary>Поле с фокусом: рамка на его странице в отображаемых пунктах; null — фокуса нет.</summary>
    public PdfFormFieldArea? FocusArea(int extraQuarterTurns)
    {
        if (_focus is not { } widget)
            return null;
        var (left, top, width, height) = Displayed(widget.Page, extraQuarterTurns, widget.Rect);
        return new PdfFormFieldArea(left, top, width, height, widget.Kind, widget.IsReadOnly || IsLocked(widget));
    }

    // ----- Списки -----

    public PdfComboInfo? GetComboAt(int pageIndex, int extraQuarterTurns, double xPt, double yPt)
    {
        if (!AllowsInput) return null;
        var (x, y) = ToUser(pageIndex, extraQuarterTurns, xPt, yPt);
        var widget = MuPdfFormFields.HitTest(_doc, pageIndex, x, y);
        if (widget == null || IsLocked(widget) ||
            widget.Kind is not (PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox))
            return null;
        var labels = MuPdfFormFields.OptionLabels(widget.Obj);
        if (labels.Count == 0)
            return null;
        var exports = MuPdfFormFields.OptionExports(widget.Obj);
        var value = MuPdfFormFields.Value(widget.Obj);
        var selected = MuPdfFormFields.SelectedOption(widget.Obj, value);
        if (selected < 0)
            selected = labels.IndexOf(value);
        var (left, top, width, height) = Displayed(pageIndex, extraQuarterTurns, widget.Rect);
        // В список с флагом Edit можно вписать своё: щелчок ставит в него
        // курсор, а пункты остаются подсказкой.
        return new PdfComboInfo(labels, selected, left, top, width, height,
            widget.Kind == PdfFormFieldKind.ListBox,
            IsEditable: !widget.IsReadOnly && IsTextEditable(widget));
    }

    public void SetComboSelection(int pageIndex, int extraQuarterTurns, double xPt, double yPt, int optionIndex)
    {
        if (!AllowsInput) return;
        var (x, y) = ToUser(pageIndex, extraQuarterTurns, xPt, yPt);
        var widget = MuPdfFormFields.HitTest(_doc, pageIndex, x, y);
        if (widget == null || IsLocked(widget) ||
            widget.Kind is not (PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox))
            return;
        KillFocus();
        Focus(widget, at: null);
        var exports = MuPdfFormFields.OptionExports(widget.Obj);
        if (widget.IsReadOnly || optionIndex < 0 || optionIndex >= exports.Count)
            return;
        SetFieldValue(widget, exports[optionIndex], optionIndex);
        _scripts?.ChoiceSelected(widget);
        SyncPeers(widget.Name);
    }

    // ----- Поля страницы для интерфейса -----

    // The ordinary form editor must never hit-test or modify signature widgets.
    // Return only positions. A populated or malformed /V is never a blank slot.
    public IReadOnlyList<PdfFormFieldArea> GetUnsignedSignatureAreas(int pageIndex, int extraQuarterTurns)
    {
        var result = new List<PdfFormFieldArea>();
        foreach (var widget in MuPdfFormFields.PageWidgets(_doc, pageIndex))
        {
            if (widget.Kind != PdfFormFieldKind.Signature || widget.IsHidden ||
                widget.IsReadOnly || IsLocked(widget)) continue;
            var value = mupdf.mupdf.pdf_dict_get_inheritable(widget.Obj, mupdf.mupdf.pdf_new_name("V"));
            if (!MuPdfInterop.IsNull(value) || mupdf.mupdf.pdf_signature_is_signed(_doc, widget.Obj) != 0) continue;
            var (x, y, w, h) = Displayed(pageIndex, extraQuarterTurns, widget.Rect);
            if (w > 0 && h > 0 && double.IsFinite(x + y + w + h))
                result.Add(new PdfFormFieldArea(x, y, w, h, PdfFormFieldKind.Signature, false));
        }
        return result;
    }

    public IReadOnlyList<PdfFormFieldArea> GetFieldAreas(int pageIndex, int extraQuarterTurns)
    {
        var result = new List<PdfFormFieldArea>();
        foreach (var widget in MuPdfFormFields.PageWidgets(_doc, pageIndex))
        {
            // Поля «не показывать» на экране нет: щелчок по его месту — мимо.
            if (widget.IsHidden)
                continue;
            var kind = widget.Kind;
            if (kind is PdfFormFieldKind.Unknown or PdfFormFieldKind.Signature)
                continue;
            var (left, top, width, height) = Displayed(pageIndex, extraQuarterTurns, widget.Rect);
            result.Add(new PdfFormFieldArea(left, top, width, height, kind, widget.IsReadOnly || IsLocked(widget)));
        }
        return result;
    }

    private bool IsLocked(FormWidget widget) => _xfa is { LockedFields.Count: > 0 } && _xfa.IsLocked(widget.Name);

    private (double X, double Y) ToUser(int pageIndex, int quarters, double xPt, double yPt)
    {
        using var page = _handle.LoadPage(pageIndex);
        return page.DisplayedToUser(quarters).Apply(xPt, yPt);
    }

    private (double Left, double Top, double Width, double Height) Displayed(
        int pageIndex, int quarters, (double X0, double Y0, double X1, double Y1) rect)
    {
        using var page = _handle.LoadPage(pageIndex);
        var (l, t, r, b) = page.UserToDisplayed(quarters).ApplyRect(rect.X0, rect.Y0, rect.X1, rect.Y1);
        return (l, t, r - l, b - t);
    }

    // ----- Перед сохранением -----

    /// <summary>
    /// Действие формы «перед сохранением» (/AA /WS) — только если поля
    /// менялись и с прошлого раза были новые правки: сохранение без правок не
    /// должно менять документ.
    /// </summary>
    public void RunWillSave()
    {
        if (_scripts == null || !IsModified || ChangeStamp == _willSaveStamp) return;
        _scripts.WillSave();
        _willSaveStamp = ChangeStamp;
    }

    /// <summary>
    /// В копию, которая уйдёт в файл: исходные значения полей, показанных
    /// скриптом формата иначе («1234.5» в /V при «$1,234.50» на экране), и
    /// данные гибридной формы в пакет XFA datasets.
    /// </summary>
    public void WriteSaveState(PdfDocument copy)
    {
        if (_scripts?.RawValues is { Count: > 0 } raw)
        {
            var copyWidgets = MuPdfFormFields.AllWidgets(copy).ToList();
            foreach (var (name, value) in raw)
            {
                var widget = copyWidgets.FirstOrDefault(w => w.Name == name);
                if (widget != null)
                    mupdf.mupdf.pdf_dict_puts(FieldHead(widget.Obj), "V", mupdf.mupdf.pdf_new_text_string(value));
            }
        }
        WithholdPasswords(copy);
        _xfa?.WriteUpdate(copy);
    }

    /// <summary>
    /// Пароль, набранный в этой сессии, в файл не идёт: по спецификации
    /// значение поля-пароля в документе не хранится. В копии для записи такое
    /// поле пусто — и значением, и видом; в открытом документе оно остаётся.
    /// </summary>
    private void WithholdPasswords(PdfDocument copy)
    {
        if (_typedPasswords.Count == 0)
            return;
        var emptied = new HashSet<long>();
        var pages = new SortedSet<int>();
        foreach (var widget in MuPdfFormFields.AllWidgets(copy))
        {
            if (!IsPassword(widget.Obj) || !_typedPasswords.Contains(widget.Name))
                continue;
            mupdf.mupdf.pdf_dict_dels(FieldHead(widget.Obj), "V");
            emptied.Add(Identity(widget.Obj));
            pages.Add(widget.Page);
        }
        foreach (var pageIndex in pages)
        {
            using var page = mupdf.mupdf.pdf_load_page(copy, pageIndex);
            for (var annot = mupdf.mupdf.pdf_first_widget(page); annot.m_internal != null; annot = mupdf.mupdf.pdf_next_widget(annot))
            {
                if (emptied.Contains(Identity(mupdf.mupdf.pdf_annot_obj(annot))))
                    mupdf.mupdf.pdf_annot_request_resynthesis(annot);
            }
            mupdf.mupdf.pdf_update_page(page);
        }
    }

    /// <summary>Поля-пароли, значение которых набрано в этой сессии.</summary>
    internal IReadOnlySet<string> TypedPasswords => _typedPasswords;

    // ----- Синхронизация гибридной формы -----

    private void SyncPeers(string? candidate) => _xfa?.SyncPeers(candidate);

    /// <summary>Все общие поля гибридной формы — к одному значению (перед записью).</summary>
    public void SyncAllPeers() => _xfa?.SyncPeers(candidate: null);

    // ----- Рисование: подсветка и курсор -----

    /// <summary>Цвет подсветки полей в режиме заполнения (#B5D0FF, прозрачность 90/255).</summary>
    private const uint HighlightRgb = 0xB5D0FF;
    private const int HighlightAlpha = 90;

    /// <summary>
    /// Подсветка полей, которые можно заполнять, — под их внешним видом
    /// (вызывается после содержимого страницы, до рисования полей).
    /// </summary>
    public void DrawHighlights(MuPdfPage page, FzPixmap pixmap, Affine pageToPixels)
    {
        if (!IsHighlightOn || !AllowsInput) return;
        foreach (var widget in MuPdfFormFields.PageWidgets(_doc, page.Index))
        {
            if (widget.IsHidden || widget.IsReadOnly || IsLocked(widget) ||
                widget.Kind is PdfFormFieldKind.Unknown or PdfFormFieldKind.Signature or PdfFormFieldKind.PushButton)
                continue;
            var (x0, y0, x1, y1) = widget.Rect;
            var (l, t, r, b) = page.UserToPage.Then(pageToPixels).ApplyRect(x0, y0, x1, y1);
            Blend(pixmap, l, t, r, b, HighlightRgb, HighlightAlpha);
        }
    }

    /// <summary>Цвет рамки вокруг поля с фокусом, в котором нет курсора.</summary>
    private const uint FocusRgb = 0x2B6CD9;

    /// <summary>Подсветка выделенного текста: светлая, чтобы буквы под ней читались.</summary>
    private const uint SelectionRgb = 0x3399FF;
    private const int SelectionAlpha = 96;

    /// <summary>
    /// Курсор ввода и выделенный текст в поле с фокусом (только экран). Там,
    /// где курсора нет — на флажке, переключателе, кнопке, в списке, в поле
    /// «только чтение», — поле обводится рамкой: иначе после Tab не видно, где фокус.
    /// </summary>
    public void DrawCaret(MuPdfPage page, FzPixmap pixmap, Affine pageToPixels)
    {
        if (_focus is not { } widget || widget.Page != page.Index)
            return;
        var userToPixels = page.UserToPage.Then(pageToPixels);
        var scale = Math.Sqrt(Math.Abs(userToPixels.A * userToPixels.D - userToPixels.B * userToPixels.C));
        if (!_editing || widget.IsReadOnly || IsLocked(widget))
        {
            var (fx0, fy0, fx1, fy1) = widget.Rect;
            var (fl, ft, fr, fb) = userToPixels.ApplyRect(fx0, fy0, fx1, fy1);
            // Линия в пункт толщиной, но не тоньше пикселя.
            var line = Math.Max(0.5, scale * 0.5);
            Blend(pixmap, fl - line, ft - line, fr + line, ft + line, FocusRgb, 255);
            Blend(pixmap, fl - line, fb - line, fr + line, fb + line, FocusRgb, 255);
            Blend(pixmap, fl - line, ft + line, fl + line, fb - line, FocusRgb, 255);
            Blend(pixmap, fr - line, ft + line, fr + line, fb - line, FocusRgb, 255);
            return;
        }
        var toPixels = FieldToUser(widget).Then(userToPixels);
        var stops = CaretStops(widget, out var pitch);
        if (HasSelection)
        {
            // Видимая часть выделения — внутри рамки поля, с прокруткой.
            var (x0, y0, x1, y1) = FieldBox(widget);
            var border = MuPdfAnnotationLooks.BorderWidth(widget.Obj);
            foreach (var box in SelectionBoxes(stops, pitch, IsMultiline(widget)))
            {
                var (left, right) = (Math.Max(box.Left + _scroll.X, x0 + border), Math.Min(box.Right + _scroll.X, x1 - border));
                var (lower, upper) = (Math.Max(box.Bottom + _scroll.Y, y0 + border), Math.Min(box.Top + _scroll.Y, y1 - border));
                if (right <= left || upper <= lower)
                    continue;
                // Края — по целым точкам: полосы соседних строк смыкаются без
                // светлой или тёмной щели между ними.
                var (pl, pt, pr, pb) = toPixels.ApplyRect(left, lower, right, upper);
                Blend(pixmap, Math.Round(pl), Math.Round(pt), Math.Round(pr), Math.Round(pb), SelectionRgb, SelectionAlpha);
            }
        }
        if (CaretGeometry(widget, stops) is not var (x, top, bottom))
            return;
        var (ax, ay) = toPixels.Apply(x, top);
        var (bx, by) = toPixels.Apply(x, bottom);
        var half = Math.Max(0.5, scale * 0.35);
        // Четверть оборота страницы делает линию горизонтальной — рамка по обеим осям.
        var (l, t, r, b) = (Math.Min(ax, bx) - half, Math.Min(ay, by) - half, Math.Max(ax, bx) + half, Math.Max(ay, by) + half);
        if (Math.Abs(ax - bx) > Math.Abs(ay - by))
            (t, b) = (Math.Min(ay, by) - half, Math.Max(ay, by) + half);
        else
            (l, r) = (Math.Min(ax, bx) - half, Math.Max(ax, bx) + half);
        Blend(pixmap, l, t, r, b, 0x000000, 255);
    }

    /// <summary>Знак внешнего вида поля: рамка в координатах поля, код знака и размер шрифта.</summary>
    private readonly record struct AppearanceChar(double Left, double Right, double Top, double Bottom, int Code, double Size);

    /// <summary>Знаки внешнего вида поля по порядку — рамки в координатах поля (<see cref="FieldToUser"/>).</summary>
    private List<AppearanceChar> AppearanceChars(FormWidget widget)
    {
        var result = new List<AppearanceChar>();
        using var page = _handle.LoadPage(widget.Page);
        UpdateLooks(page.Pdf);
        var toField = page.PageToUser.Then(FieldToUser(widget).Invert());
        var target = Identity(widget.Obj);
        for (var annot = mupdf.mupdf.pdf_first_widget(page.Pdf); annot.m_internal != null; annot = mupdf.mupdf.pdf_next_widget(annot))
        {
            if (Identity(mupdf.mupdf.pdf_annot_obj(annot)) != target)
                continue;
            foreach (var c in LookChars(annot))
            {
                Span<(double X, double Y)> corners =
                [
                    toField.Apply(c.UlX, c.UlY), toField.Apply(c.UrX, c.UrY),
                    toField.Apply(c.LlX, c.LlY), toField.Apply(c.LrX, c.LrY),
                ];
                var (l, b, r, t) = (double.MaxValue, double.MaxValue, double.MinValue, double.MinValue);
                foreach (var (px, py) in corners)
                    (l, b, r, t) = (Math.Min(l, px), Math.Min(b, py), Math.Max(r, px), Math.Max(t, py));
                result.Add(new AppearanceChar(l, r, t, b, c.Code, c.Size));
            }
            break;
        }
        return result;
    }

    /// <summary>Знак внешнего вида в пространстве страницы MuPDF: углы его рамки, размер шрифта и код знака.</summary>
    private readonly record struct LookChar(
        double UlX, double UlY, double UrX, double UrY, double LlX, double LlY, double LrX, double LrY, double Size, int Code);

    /// <summary>Знаки внешнего вида поля по порядку.</summary>
    private static List<LookChar> LookChars(PdfAnnot annot)
    {
        var result = new List<LookChar>();
        using var options = new FzStextOptions(0);
        using var stext = new FzStextPage(annot, options);
        for (var block = stext.m_internal.first_block; block != null; block = block.next)
        {
            if (block.type != 0) continue;
            using var wrapper = new FzStextBlock(block);
            for (var line = wrapper.begin().__deref__().m_internal; line != null; line = line.next)
            {
                for (var ch = line.first_char; ch != null; ch = ch.next)
                {
                    var q = ch.quad;
                    result.Add(new LookChar(q.ul.x, q.ul.y, q.ur.x, q.ur.y, q.ll.x, q.ll.y, q.lr.x, q.lr.y, ch.size, ch.c));
                }
            }
        }
        return result;
    }

    /// <summary>Смешивание цвета с растром BGRA в прямоугольнике (пиксели).</summary>
    private static unsafe void Blend(FzPixmap pixmap, double left, double top, double right, double bottom, uint rgb, int alpha)
    {
        var width = pixmap.w();
        var height = pixmap.h();
        var x0 = Math.Clamp((int)Math.Floor(left), 0, width);
        var x1 = Math.Clamp((int)Math.Ceiling(right), 0, width);
        var y0 = Math.Clamp((int)Math.Floor(top), 0, height);
        var y1 = Math.Clamp((int)Math.Ceiling(bottom), 0, height);
        if (x1 <= x0 || y1 <= y0) return;
        var stride = (int)pixmap.fz_pixmap_stride();
        var samples = (byte*)pixmap.fz_pixmap_samples_int();
        var red = (int)(rgb >> 16) & 0xFF;
        var green = (int)(rgb >> 8) & 0xFF;
        var blue = (int)rgb & 0xFF;
        var keep = 255 - alpha;
        for (var y = y0; y < y1; y++)
        {
            var row = samples + (long)y * stride;
            for (var x = x0; x < x1; x++)
            {
                var p = row + x * 4;
                p[0] = (byte)((p[0] * keep + blue * alpha) / 255);
                p[1] = (byte)((p[1] * keep + green * alpha) / 255);
                p[2] = (byte)((p[2] * keep + red * alpha) / 255);
            }
        }
    }

    public void Dispose()
    {
        _scripts?.Dispose();
        _scripts = null;
    }
}
