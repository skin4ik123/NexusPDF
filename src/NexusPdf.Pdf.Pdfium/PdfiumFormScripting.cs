using System.Runtime.InteropServices;
using NexusPdf.Pdf.Abstractions;
using PDFiumCore;

namespace NexusPdf.Pdf.Pdfium;

/// <summary>
/// Скрипты формы поверх окружения форм PDFium: события ввода уходят в
/// песочницу, её ответы — значения, вид, «только чтение», видимость —
/// ложатся на поля PDFium. Последовательность та же, что у Acrobat: символ
/// проверяется скриптом нажатия (Keystroke), уход из поля — фиксация
/// (Keystroke с willCommit), проверка (Validate), пересчёт полей по
/// /CO (Calculate) и формат показа (Format).
///
/// Отформатированное значение («05-Dec-2026», «$1,234.50») PDFium рисует по
/// своему значению поля, поэтому в PDFium лежит оно, а исходное
/// («5/12/2026», «1234.5») хранится здесь: его видит скрипт, его человек
/// правит в поле, и его же сохранение записывает в /V — как Acrobat.
/// Всё — на PDFium-потоке.
/// </summary>
internal sealed class PdfiumFormScripting : IDisposable
{
    private const int FieldTypeCheckBox = 2, FieldTypeRadio = 3, FieldTypeCombo = 4, FieldTypeList = 5, FieldTypeText = 6;
    private const int FlagReadOnly = 1, FlagRequired = 2;
    private const int AnnotHidden = 2, AnnotPrint = 4, AnnotNoView = 32;

    private readonly FpdfDocumentT _document;
    private readonly FpdfFormHandleT _form;
    private readonly Func<int, FpdfPageT?> _activePage;
    private readonly IFormScriptRuntime _runtime;
    private readonly Action<string> _notify;
    private readonly Dictionary<string, FormScriptObject> _byId;
    private readonly Dictionary<(int Page, int Annot), FormScriptObject> _byPlace;
    private readonly Dictionary<string, List<FormScriptObject>> _widgets;

    // Поле → (исходное значение, показанное). Только для полей, где они разные.
    private readonly Dictionary<string, (string Raw, string Shown)> _formatted = new(StringComparer.Ordinal);

    private FormScriptObject? _focused;
    private string? _focusValue;
    private bool _stoppedReported;

    public PdfiumFormScripting(FpdfDocumentT document, FpdfFormHandleT form, Func<int, FpdfPageT?> activePage,
        FormScriptDocument data, IFormScriptRuntime runtime, Action<string> notify)
    {
        _document = document;
        _form = form;
        _activePage = activePage;
        _runtime = runtime;
        _notify = notify;
        _byId = data.Objects.ToDictionary(o => o.Id, StringComparer.Ordinal);
        _byPlace = data.Objects.Where(o => o.Page >= 0 && o.KidIds == null)
            .GroupBy(o => (o.Page, o.AnnotIndex)).ToDictionary(g => g.Key, g => g.First());
        _widgets = data.Objects.Where(o => o.KidIds == null && o.Page >= 0)
            .GroupBy(o => o.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    }

    /// <summary>Пока применяются ответы скрипта, собственные события полей не порождают новых.</summary>
    public bool IsApplying { get; private set; }

    /// <summary>Исходные значения отформатированных полей: их сохранение пишет в /V.</summary>
    public IReadOnlyDictionary<string, string> RawValues =>
        _formatted.ToDictionary(p => p.Key, p => p.Value.Raw, StringComparer.Ordinal);

    /// <summary>
    /// Значения полей сейчас — из PDFium (документ мог уже правиться), чтобы
    /// песочница начинала с того, что видно на экране.
    /// </summary>
    public static FormScriptDocument WithLiveValues(FpdfDocumentT document, FpdfFormHandleT form,
        Func<int, FpdfPageT?> activePage, FormScriptDocument data)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var checkedExports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pageGroup in data.Objects.Where(o => o.Page >= 0 && o.KidIds == null).GroupBy(o => o.Page))
        {
            OnPage(document, form, activePage, pageGroup.Key, page =>
            {
                foreach (var o in pageGroup)
                {
                    var annot = fpdf_annot.FPDFPageGetAnnot(page, o.AnnotIndex);
                    if (annot == null || annot.__Instance == IntPtr.Zero) continue;
                    try
                    {
                        if (o.Type is "checkbox" or "radiobutton")
                        {
                            if (fpdf_annot.FPDFAnnotIsChecked(form, annot) != 0 && o.ExportValue != null)
                                checkedExports.TryAdd(o.Name, o.ExportValue);
                        }
                        else if (o.Type is not ("button" or "signature"))
                        {
                            values.TryAdd(o.Name, FieldValue(form, annot));
                        }
                    }
                    finally
                    {
                        fpdf_annot.FPDFPageCloseAnnot(annot);
                    }
                }
            });
        }
        var objects = data.Objects.Select(o => o.KidIds != null ? o : o.Type switch
        {
            "checkbox" or "radiobutton" => o with { Value = checkedExports.GetValueOrDefault(o.Name, "Off") },
            _ when values.TryGetValue(o.Name, out var v) => o with { Value = v },
            _ => o,
        }).ToList();
        return data with { Objects = objects };
    }

    // ----- События документа -----

    public void Open() => Run(new FormScriptEvent("doc", "Open"), applyFormatted: false);

    public void WillSave()
    {
        CommitFocused();
        Run(new FormScriptEvent("doc", "WillSave"), applyFormatted: true);
    }

    // ----- Ввод -----

    /// <summary>
    /// Символ в поле со скриптом нажатия. true — символ обработан здесь
    /// (принят, заменён или отклонён скриптом); false — передать PDFium как есть.
    /// </summary>
    public bool Char(FpdfPageT page, char character)
    {
        if (IsApplying || _runtime.IsStopped || character < ' ')
            return false;
        var focused = Focused(page);
        if (focused == null || !focused.Actions.ContainsKey("Keystroke") ||
            focused.Type is not ("text" or "combobox"))
            return false;

        var text = FocusedText(page);
        var selection = SelectedText(page);
        // Позицию курсора PDFium не отдаёт: выделение ищется в тексте, без
        // выделения курсор считается в конце — так набирают почти всегда.
        var start = selection.Length > 0 ? Math.Max(0, text.IndexOf(selection, StringComparison.Ordinal)) : text.Length;
        var end = selection.Length > 0 ? start + selection.Length : start;
        var change = character.ToString();
        var outcome = Dispatch(new FormScriptEvent(focused.Id, "Keystroke")
        {
            Value = text, Change = change, SelStart = start, SelEnd = end, WillCommit = false,
        });
        var expected = text[..start] + change + text[end..];
        var mine = outcome.Updates.LastOrDefault(u => u.Id == focused.Id && u.HasValue);
        Apply(outcome.Updates.Where(u => u.Id != focused.Id), applyFormatted: true);
        Report(outcome);

        if (mine == null || mine.Value == expected)
            return false;                       // принят как есть
        if (mine.Value == text)
            return true;                        // отклонён: символ не попадает в поле
        // Скрипт заменил символ (например, сделал заглавным) — поле получает его вариант.
        fpdf_formfill.FORM_SelectAllText(_form, page);
        Replace(page, mine.Value ?? "");
        return true;
    }

    /// <summary>После щелчка, Tab, выбора — фокус мог уйти из поля или прийти в другое.</summary>
    public void TrackFocus(FpdfPageT? page)
    {
        if (IsApplying)
            return;
        var now = page != null ? Focused(page) : null;
        if (_focused != null && (now == null || now.Id != _focused.Id))
            CommitFocused();
        if (now != null && _focused == null)
            OnFocus(page!, now);
    }

    /// <summary>Фокус уходит из поля (или уже ушёл): фиксация набранного.</summary>
    public void CommitFocused()
    {
        if (_focused == null || IsApplying)
            return;
        var field = _focused;
        var before = _focusValue ?? "";
        _focused = null;
        _focusValue = null;
        if (_runtime.IsStopped)
            return;

        var now = ReadValue(field) ?? before;
        if (now == before)
        {
            // Ничего не меняли, но на время правки поле показывало исходное
            // значение — возвращается отформатированное.
            if (_formatted.TryGetValue(field.Name, out var shown))
                SetValue(field, shown.Shown);
            return;
        }
        Commit(field, now, before);
    }

    /// <summary>Выбор пункта списка: с CommitOnSelChange — фиксация сразу.</summary>
    public void ChoiceSelected(FpdfPageT page)
    {
        if (IsApplying || _runtime.IsStopped) return;
        var focused = Focused(page);
        if (focused == null) return;
        if (_focused?.Id != focused.Id)
            OnFocus(page, focused);
        var before = _focusValue ?? "";
        var now = ReadValue(focused) ?? before;
        if (now == before) return;
        _focusValue = now;
        Commit(focused, now, before);
    }

    /// <summary>Щелчок по флажку, переключателю или кнопке — уже обработан PDFium.</summary>
    public void Clicked(int pageIndex, int annotIndex)
    {
        if (IsApplying || _runtime.IsStopped) return;
        if (!_byPlace.TryGetValue((pageIndex, annotIndex), out var widget)) return;
        // У флажка и переключателя событие несёт признак «отмечен»: имя
        // состояния этого виджета или пусто (библиотека сама подставит Off).
        string? state = null;
        if (widget.Type is "checkbox" or "radiobutton")
        {
            state = CheckedExport(widget.Name) == widget.ExportValue ? widget.ExportValue ?? "" : "";
            Run(new FormScriptEvent(widget.Id, "Validate") { Value = state }, applyFormatted: true);
        }
        if (widget.Actions.ContainsKey("Mouse Up"))
            Run(new FormScriptEvent(widget.Id, "Mouse Up") { Value = state }, applyFormatted: true);
        if (widget.Actions.ContainsKey("Action"))
            Run(new FormScriptEvent(widget.Id, "Action") { Value = state }, applyFormatted: true);
    }

    private void OnFocus(FpdfPageT page, FormScriptObject field)
    {
        _focused = field;
        _focusValue = ReadValue(field) ?? "";
        if (field.Type == "text" && _formatted.TryGetValue(field.Name, out var shown))
        {
            // Править — исходное значение, как в Acrobat: «1234.5», а не «$1,234.50».
            fpdf_formfill.FORM_SelectAllText(_form, page);
            Replace(page, shown.Raw);
            _focusValue = shown.Raw;
        }
        if (field.Actions.ContainsKey("Focus"))
            Run(new FormScriptEvent(field.Id, "Focus") { Value = _focusValue }, applyFormatted: true);
    }

    private void Commit(FormScriptObject field, string now, string before)
    {
        var commit = new FormScriptEvent(field.Id, "Keystroke")
        {
            Value = now,
            ChangeEx = field.Type is "combobox" or "listbox" ? now : null,
            WillCommit = true,
            CommitKey = 2, // уход из поля
        };
        var outcome = Dispatch(commit);
        var mine = outcome.Updates.LastOrDefault(u => u.Id == field.Id);
        // Отказ скрипта (неверная дата, «должно быть числом») — у Acrobat
        // поле возвращается к прежнему значению; библиотека шлёт пустое
        // значение с курсором в начало.
        var rejected = mine is { HasValue: true, Value: "" } && (mine.SelRange is [0, 0] || mine.Focus) && now.Length > 0;
        if (rejected)
        {
            var restore = _formatted.TryGetValue(field.Name, out var shown) && shown.Raw == before ? shown.Shown : before;
            Apply(outcome.Updates.Where(u => u.Id != field.Id), applyFormatted: true);
            SetValue(field, restore);
        }
        else
        {
            if (mine == null)
                _formatted.Remove(field.Name);
            Apply(outcome.Updates, applyFormatted: true);
        }
        Report(outcome);
    }

    private void Run(FormScriptEvent formEvent, bool applyFormatted)
    {
        var outcome = Dispatch(formEvent);
        Apply(outcome.Updates, applyFormatted);
        Report(outcome);
    }

    private FormScriptOutcome Dispatch(FormScriptEvent formEvent)
    {
        try
        {
            return _runtime.Dispatch(formEvent);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Событие формы не обработано: " + ex.Message);
            return FormScriptOutcome.Empty;
        }
    }

    private void Report(FormScriptOutcome outcome)
    {
        foreach (var message in outcome.Messages)
            _notify(message);
        if (outcome.Failure != null && !_stoppedReported)
        {
            _stoppedReported = true;
            _notify("Скрипты формы остановлены: " + outcome.Failure +
                    ". Поля по-прежнему заполняются, но без проверок и расчётов.");
        }
    }

    // ----- Применение ответов песочницы -----

    private void Apply(IEnumerable<FormScriptUpdate> updates, bool applyFormatted)
    {
        var list = updates.ToList();
        if (list.Count == 0)
            return;
        IsApplying = true;
        var focus = FocusedPlace();
        try
        {
            foreach (var update in list)
            {
                if (!_byId.TryGetValue(update.Id, out var widget) || widget.KidIds != null || widget.Page < 0)
                    continue;
                if (update.HasValue)
                    ApplyValue(widget, update, applyFormatted);
                if (update.ReadOnly != null || update.Required != null)
                    ApplyFlags(widget, update);
                if (update.Hidden != null || update.Display != null)
                    ApplyDisplay(widget, update.Display ?? (update.Hidden == true ? 1 : 0));
            }
        }
        finally
        {
            Refocus(focus);
            IsApplying = false;
        }
    }

    private void ApplyValue(FormScriptObject widget, FormScriptUpdate update, bool applyFormatted)
    {
        var raw = update.Value ?? "";
        switch (widget.Type)
        {
            case "text":
            {
                var shown = applyFormatted && update.FormattedValue != null ? update.FormattedValue : raw;
                if (shown != raw)
                    _formatted[widget.Name] = (raw, shown);
                else
                    _formatted.Remove(widget.Name);
                if (ReadValue(widget) != shown)
                    SetValue(widget, shown);
                break;
            }
            case "checkbox" or "radiobutton":
                SetChecked(widget.Name, raw);
                break;
            case "combobox" or "listbox":
                if (ReadValue(widget) != raw)
                    SetValue(widget, raw);
                break;
        }
    }

    private void ApplyFlags(FormScriptObject widget, FormScriptUpdate update) =>
        OnWidget(widget, (_, annot) =>
        {
            var flags = fpdf_annot.FPDFAnnotGetFormFieldFlags(_form, annot);
            if (update.ReadOnly != null)
                flags = update.ReadOnly.Value ? flags | FlagReadOnly : flags & ~FlagReadOnly;
            if (update.Required != null)
                flags = update.Required.Value ? flags | FlagRequired : flags & ~FlagRequired;
            fpdf_annot.FPDFAnnotSetFormFieldFlags(_form, annot, flags);
        });

    private void ApplyDisplay(FormScriptObject widget, int display)
    {
        // Видимость — свойство поля целиком: все его виджеты.
        foreach (var w in _widgets.GetValueOrDefault(widget.Name) ?? [widget])
        {
            OnWidget(w, (_, annot) =>
            {
                var flags = fpdf_annot.FPDFAnnotGetFlags(annot) & ~(AnnotHidden | AnnotNoView);
                flags = display switch
                {
                    1 => flags | AnnotHidden,
                    2 => flags & ~AnnotPrint,
                    3 => flags | AnnotNoView | AnnotPrint,
                    _ => flags | AnnotPrint,
                };
                fpdf_annot.FPDFAnnotSetFlags(annot, flags);
            });
        }
    }

    private void SetValue(FormScriptObject widget, string value)
    {
        var wasApplying = IsApplying;
        IsApplying = true;
        try
        {
            OnWidget(widget, (page, annot) =>
            {
                var type = fpdf_annot.FPDFAnnotGetFormFieldType(_form, annot);
                if (type is FieldTypeCombo or FieldTypeList)
                {
                    var count = Math.Max(0, fpdf_annot.FPDFAnnotGetOptionCount(_form, annot));
                    var items = widget.Items ?? [];
                    var index = -1;
                    for (var i = 0; i < count && index < 0; i++)
                    {
                        var export = i < items.Count ? items[i].ExportValue : OptionLabel(annot, i);
                        if (export == value || OptionLabel(annot, i) == value) index = i;
                    }
                    if (fpdf_formfill.FORM_SetFocusedAnnot(_form, annot) == 0) return;
                    if (index >= 0)
                    {
                        fpdf_formfill.FORM_SetIndexSelected(_form, page, index, 1);
                    }
                    else if (type == FieldTypeCombo)
                    {
                        fpdf_formfill.FORM_SelectAllText(_form, page);
                        Replace(page, value);
                    }
                    fpdf_formfill.FORM_ForceToKillFocus(_form);
                    return;
                }
                if (type != FieldTypeText) return;
                if (fpdf_formfill.FORM_SetFocusedAnnot(_form, annot) == 0) return;
                fpdf_formfill.FORM_SelectAllText(_form, page);
                Replace(page, value);
                fpdf_formfill.FORM_ForceToKillFocus(_form);
            });
        }
        finally
        {
            IsApplying = wasApplying;
        }
    }

    /// <summary>Флажок или переключатель — щелчком по нужному виджету, как мышью.</summary>
    private void SetChecked(string name, string export)
    {
        var widgets = _widgets.GetValueOrDefault(name) ?? [];
        var current = CheckedExport(name) ?? "Off";
        if (current == export) return;
        var target = export == "Off"
            ? widgets.FirstOrDefault(w => w.ExportValue == current)
            : widgets.FirstOrDefault(w => w.ExportValue == export);
        if (target == null) return;
        OnWidget(target, (page, _) =>
        {
            var x = (target.Rect[0] + target.Rect[2]) / 2;
            var y = (target.Rect[1] + target.Rect[3]) / 2;
            fpdf_formfill.FORM_ForceToKillFocus(_form);
            fpdf_formfill.FORM_OnLButtonDown(_form, page, 0, x, y);
            fpdf_formfill.FORM_OnLButtonUp(_form, page, 0, x, y);
            fpdf_formfill.FORM_ForceToKillFocus(_form);
        });
    }

    private string? CheckedExport(string name)
    {
        foreach (var widget in _widgets.GetValueOrDefault(name) ?? [])
        {
            var on = false;
            OnWidget(widget, (_, annot) => on = fpdf_annot.FPDFAnnotIsChecked(_form, annot) != 0);
            if (on) return widget.ExportValue;
        }
        return null;
    }

    private string? ReadValue(FormScriptObject widget)
    {
        if (widget.Type is "checkbox" or "radiobutton")
            return CheckedExport(widget.Name) ?? "Off";
        string? value = null;
        OnWidget(widget, (_, annot) => value = FieldValue(_form, annot));
        return value;
    }

    // ----- PDFium -----

    private void Replace(FpdfPageT page, string text)
    {
        var buffer = (text + "\0").Select(c => (ushort)c).ToArray();
        fpdf_formfill.FORM_ReplaceSelection(_form, page, ref buffer[0]);
    }

    private FormScriptObject? Focused(FpdfPageT page)
    {
        var place = FocusedPlace();
        return place != null && _byPlace.TryGetValue(place.Value, out var widget) ? widget : null;
    }

    private (int Page, int Annot)? FocusedPlace()
    {
        if (GetFocusedAnnot(_form.__Instance, out var pageIndex, out var annot) == 0 || annot == IntPtr.Zero)
            return null;
        try
        {
            var page = _activePage(pageIndex);
            if (page == null) return null;
            var index = GetAnnotIndex(page.__Instance, annot);
            return index >= 0 ? (pageIndex, index) : null;
        }
        finally
        {
            CloseAnnot(annot);
        }
    }

    private void Refocus((int Page, int Annot)? place)
    {
        if (place == null) return;
        var page = _activePage(place.Value.Page);
        if (page == null) return;
        var annot = fpdf_annot.FPDFPageGetAnnot(page, place.Value.Annot);
        if (annot == null || annot.__Instance == IntPtr.Zero) return;
        try
        {
            fpdf_formfill.FORM_SetFocusedAnnot(_form, annot);
        }
        finally
        {
            fpdf_annot.FPDFPageCloseAnnot(annot);
        }
    }

    private void OnWidget(FormScriptObject widget, Action<FpdfPageT, FpdfAnnotationT> action) =>
        OnPage(_document, _form, _activePage, widget.Page, page =>
        {
            var annot = fpdf_annot.FPDFPageGetAnnot(page, widget.AnnotIndex);
            if (annot == null || annot.__Instance == IntPtr.Zero) return;
            try
            {
                action(page, annot);
            }
            finally
            {
                fpdf_annot.FPDFPageCloseAnnot(annot);
            }
        });

    /// <summary>Действие на странице: активная — как есть, остальные открываются на время.</summary>
    private static void OnPage(FpdfDocumentT document, FpdfFormHandleT form, Func<int, FpdfPageT?> activePage,
        int pageIndex, Action<FpdfPageT> action)
    {
        var active = activePage(pageIndex);
        var page = active ?? fpdfview.FPDF_LoadPage(document, pageIndex);
        if (page == null || page.__Instance == IntPtr.Zero) return;
        if (active == null) fpdf_formfill.FORM_OnAfterLoadPage(page, form);
        try
        {
            action(page);
        }
        finally
        {
            if (active == null)
            {
                fpdf_formfill.FORM_OnBeforeClosePage(page, form);
                fpdfview.FPDF_ClosePage(page);
            }
        }
    }

    private static string FieldValue(FpdfFormHandleT form, FpdfAnnotationT annot)
    {
        var probe = new ushort[1];
        var needed = fpdf_annot.FPDFAnnotGetFormFieldValue(form, annot, ref probe[0], 0);
        if (needed <= 2) return "";
        var buffer = new ushort[needed / 2];
        fpdf_annot.FPDFAnnotGetFormFieldValue(form, annot, ref buffer[0], needed);
        return Utf16(buffer);
    }

    private string OptionLabel(FpdfAnnotationT annot, int index)
    {
        var probe = new ushort[1];
        var needed = fpdf_annot.FPDFAnnotGetOptionLabel(_form, annot, index, ref probe[0], 0);
        if (needed <= 2) return "";
        var buffer = new ushort[needed / 2];
        fpdf_annot.FPDFAnnotGetOptionLabel(_form, annot, index, ref buffer[0], needed);
        return Utf16(buffer);
    }

    private string FocusedText(FpdfPageT page) => PageText(GetFocusedText, page);

    private string SelectedText(FpdfPageT page) => PageText(GetSelectedText, page);

    private unsafe string PageText(Func<IntPtr, IntPtr, IntPtr, ulong, ulong> call, FpdfPageT page)
    {
        var needed = call(_form.__Instance, page.__Instance, IntPtr.Zero, 0);
        if (needed <= 2) return "";
        var buffer = new ushort[needed / 2];
        fixed (ushort* p = buffer)
            call(_form.__Instance, page.__Instance, (IntPtr)p, needed);
        return Utf16(buffer);
    }

    private static string Utf16(ushort[] buffer)
    {
        var length = Array.IndexOf(buffer, (ushort)0);
        if (length < 0) length = buffer.Length;
        var chars = new char[length];
        for (var i = 0; i < length; i++) chars[i] = (char)buffer[i];
        return new string(chars);
    }

    // Обёртки PDFiumCore не возвращают аннотацию через указатель и берут
    // буфер текста как void* — эти вызовы идут напрямую.
    [DllImport("pdfium", EntryPoint = "FORM_GetFocusedAnnot", CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetFocusedAnnot(IntPtr form, out int pageIndex, out IntPtr annot);

    [DllImport("pdfium", EntryPoint = "FPDFPage_GetAnnotIndex", CallingConvention = CallingConvention.Cdecl)]
    private static extern int GetAnnotIndex(IntPtr page, IntPtr annot);

    [DllImport("pdfium", EntryPoint = "FPDFPage_CloseAnnot", CallingConvention = CallingConvention.Cdecl)]
    private static extern void CloseAnnot(IntPtr annot);

    [DllImport("pdfium", EntryPoint = "FORM_GetFocusedText", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong GetFocusedTextNative(IntPtr form, IntPtr page, IntPtr buffer, ulong length);

    [DllImport("pdfium", EntryPoint = "FORM_GetSelectedText", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong GetSelectedTextNative(IntPtr form, IntPtr page, IntPtr buffer, ulong length);

    private static readonly Func<IntPtr, IntPtr, IntPtr, ulong, ulong> GetFocusedText = GetFocusedTextNative;
    private static readonly Func<IntPtr, IntPtr, IntPtr, ulong, ulong> GetSelectedText = GetSelectedTextNative;

    public void Dispose() => _runtime.Dispose();
}
