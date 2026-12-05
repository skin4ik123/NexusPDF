using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Скрипты формы: события ввода уходят в песочницу, её ответы — значения,
/// вид, «только чтение», видимость — ложатся на поля документа.
/// Последовательность та же, что у Acrobat: символ проверяется скриптом
/// нажатия (Keystroke), уход из поля — фиксация (Keystroke с willCommit),
/// проверка (Validate), пересчёт полей по /CO (Calculate) и формат показа
/// (Format).
///
/// Отформатированное значение («05-Dec-2026», «$1,234.50») лежит в поле и
/// рисуется, а исходное («5/12/2026», «1234.5») хранится здесь: его видит
/// скрипт, его человек правит в поле, и его же сохранение записывает в /V —
/// как Acrobat. Всё — на потоке движка.
/// </summary>
internal sealed class MuPdfFormScripting : IDisposable
{
    private const int FlagReadOnly = 1, FlagRequired = 2;

    private readonly MuPdfFormSession _session;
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

    public MuPdfFormScripting(MuPdfFormSession session, FormScriptDocument data, IFormScriptRuntime runtime,
        Action<string> notify)
    {
        _session = session;
        _runtime = runtime;
        _notify = notify;
        _byId = data.Objects.ToDictionary(o => o.Id, StringComparer.Ordinal);
        _byPlace = data.Objects.Where(o => o.Page >= 0 && o.KidIds == null)
            .GroupBy(o => (o.Page, o.AnnotIndex)).ToDictionary(g => g.Key, g => g.First());
        _widgets = data.Objects.Where(o => o.KidIds == null && o.Page >= 0)
            .GroupBy(o => o.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
    }

    /// <summary>Исходные значения отформатированных полей: их сохранение пишет в /V.</summary>
    public IReadOnlyDictionary<string, string> RawValues =>
        _formatted.ToDictionary(p => p.Key, p => p.Value.Raw, StringComparer.Ordinal);

    /// <summary>
    /// Значения полей сейчас — из документа (он мог уже правиться), чтобы
    /// песочница начинала с того, что видно на экране.
    /// </summary>
    public static FormScriptDocument WithLiveValues(MuPdfFormSession session, FormScriptDocument data)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var checkedExports = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var o in data.Objects.Where(o => o.Page >= 0 && o.KidIds == null))
        {
            var widget = MuPdfFormFields.WidgetAt(session.Document, o.Page, o.AnnotIndex);
            if (widget == null) continue;
            if (o.Type is "checkbox" or "radiobutton")
            {
                if (MuPdfFormFields.IsChecked(widget.Obj) && o.ExportValue != null)
                    checkedExports.TryAdd(o.Name, o.ExportValue);
            }
            else if (o.Type is not ("button" or "signature"))
            {
                values.TryAdd(o.Name, MuPdfFormFields.Value(widget.Obj));
            }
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
    /// Знак в поле: скрипт нажатия может принять его, заменить (например,
    /// сделать заглавным) или отклонить.
    /// </summary>
    /// <returns>Текст поля после ввода; null — знак отклонён.</returns>
    public string? Keystroke(FormWidget widget, string text, int start, int end, string change)
    {
        var expected = text[..start] + change + text[end..];
        if (_runtime.IsStopped)
            return expected;
        var field = ObjectOf(widget);
        if (field == null || !field.Actions.ContainsKey("Keystroke") || field.Type is not ("text" or "combobox"))
            return expected;

        var outcome = Dispatch(new FormScriptEvent(field.Id, "Keystroke")
        {
            Value = text, Change = change, SelStart = start, SelEnd = end, WillCommit = false,
        });
        var mine = outcome.Updates.LastOrDefault(u => u.Id == field.Id && u.HasValue);
        Apply(outcome.Updates.Where(u => u.Id != field.Id), applyFormatted: true);
        Report(outcome);

        if (mine == null || mine.Value == expected)
            return expected;        // принят как есть
        if (mine.Value == text)
            return null;            // отклонён
        return mine.Value ?? "";    // заменён вариантом скрипта
    }

    /// <summary>Фокус пришёл в поле (щелчком, Tab или выбором пункта).</summary>
    public void FocusChanged(FormWidget widget)
    {
        var now = ObjectOf(widget);
        if (_focused != null && (now == null || now.Id != _focused.Id))
            CommitFocused();
        if (now != null && _focused == null)
            OnFocus(now);
    }

    /// <summary>Фокус уходит из поля (или уже ушёл): фиксация набранного.</summary>
    public void CommitFocused()
    {
        if (_focused == null)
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

    /// <summary>Выбор пункта списка — фиксация сразу.</summary>
    public void ChoiceSelected(FormWidget widget)
    {
        if (_runtime.IsStopped) return;
        var field = ObjectOf(widget);
        if (field == null) return;
        if (_focused?.Id != field.Id)
        {
            CommitFocused();
            OnFocus(field);
        }
        var before = _focusValue ?? "";
        var now = ReadValue(field) ?? before;
        if (now == before) return;
        _focusValue = now;
        Commit(field, now, before);
    }

    /// <summary>Щелчок по флажку, переключателю или кнопке — уже применён к полю.</summary>
    public void Clicked(FormWidget widget)
    {
        if (_runtime.IsStopped) return;
        var field = ObjectOf(widget);
        if (field == null) return;
        // У флажка и переключателя событие несёт признак «отмечен»: имя
        // состояния этого виджета или пусто (библиотека сама подставит Off).
        string? state = null;
        if (field.Type is "checkbox" or "radiobutton")
        {
            state = CheckedExport(field.Name) == field.ExportValue ? field.ExportValue ?? "" : "";
            Run(new FormScriptEvent(field.Id, "Validate") { Value = state }, applyFormatted: true);
            // Значение уже зафиксировано самим щелчком.
            if (_focused?.Id == field.Id)
                _focusValue = ReadValue(field);
        }
        if (field.Actions.ContainsKey("Mouse Up"))
            Run(new FormScriptEvent(field.Id, "Mouse Up") { Value = state }, applyFormatted: true);
        if (field.Actions.ContainsKey("Action"))
            Run(new FormScriptEvent(field.Id, "Action") { Value = state }, applyFormatted: true);
    }

    private void OnFocus(FormScriptObject field)
    {
        _focused = field;
        _focusValue = ReadValue(field) ?? "";
        if (field.Type == "text" && _formatted.TryGetValue(field.Name, out var shown))
        {
            // Править — исходное значение, как в Acrobat: «1234.5», а не «$1,234.50».
            SetValue(field, shown.Raw);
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

    /// <summary>
    /// Поля сброшены к значениям по умолчанию (кнопкой «Очистить форму» без
    /// скрипта): песочница узнаёт об этом так же, как от pdf.js, а исходные
    /// значения, запомненные для этих полей, больше не их.
    /// </summary>
    public void Reset(IReadOnlySet<string> names)
    {
        foreach (var name in names)
            _formatted.Remove(name);
        if (_focused != null && names.Contains(_focused.Name))
            _focusValue = ReadValue(_focused);
        if (_runtime.IsStopped)
            return;
        var ids = _byId.Values.Where(o => names.Contains(o.Name)).Select(o => o.Id).ToList();
        if (ids.Count > 0)
            Run(new FormScriptEvent("app", "ResetForm") { Ids = ids }, applyFormatted: true);
    }

    // ----- Применение ответов песочницы -----

    private void Apply(IEnumerable<FormScriptUpdate> updates, bool applyFormatted)
    {
        foreach (var update in updates)
        {
            if (!_byId.TryGetValue(update.Id, out var field) || field.KidIds != null || field.Page < 0)
                continue;
            if (update.HasValue)
                ApplyValue(field, update, applyFormatted);
            if (update.ReadOnly != null || update.Required != null)
                ApplyFlags(field, update);
            if (update.Hidden != null || update.Display != null)
                ApplyDisplay(field, update.Display ?? (update.Hidden == true ? 1 : 0));
        }
    }

    private void ApplyValue(FormScriptObject field, FormScriptUpdate update, bool applyFormatted)
    {
        var raw = update.Value ?? "";
        switch (field.Type)
        {
            case "text":
            {
                var shown = applyFormatted && update.FormattedValue != null ? update.FormattedValue : raw;
                if (shown != raw)
                    _formatted[field.Name] = (raw, shown);
                else
                    _formatted.Remove(field.Name);
                if (ReadValue(field) != shown)
                    SetValue(field, shown);
                break;
            }
            case "checkbox" or "radiobutton":
                SetChecked(field.Name, raw);
                break;
            case "combobox" or "listbox":
                if (ReadValue(field) != raw)
                    SetValue(field, raw);
                break;
        }
    }

    private void ApplyFlags(FormScriptObject field, FormScriptUpdate update)
    {
        var widget = WidgetOf(field);
        if (widget == null) return;
        var flags = widget.FieldFlags;
        if (update.ReadOnly != null)
            flags = update.ReadOnly.Value ? flags | FlagReadOnly : flags & ~FlagReadOnly;
        if (update.Required != null)
            flags = update.Required.Value ? flags | FlagRequired : flags & ~FlagRequired;
        _session.SetFieldFlags(widget, flags);
    }

    private void ApplyDisplay(FormScriptObject field, int display)
    {
        // Видимость — свойство поля целиком: все его виджеты.
        foreach (var w in _widgets.GetValueOrDefault(field.Name) ?? [field])
        {
            var widget = WidgetOf(w);
            if (widget == null) continue;
            var flags = widget.AnnotFlags & ~(MuPdfFormFields.AnnotHidden | MuPdfFormFields.AnnotNoView);
            flags = display switch
            {
                1 => flags | MuPdfFormFields.AnnotHidden,
                2 => flags & ~MuPdfFormFields.AnnotPrint,
                3 => flags | MuPdfFormFields.AnnotNoView | MuPdfFormFields.AnnotPrint,
                _ => flags | MuPdfFormFields.AnnotPrint,
            };
            _session.SetAnnotFlags(widget, flags);
        }
    }

    private void SetValue(FormScriptObject field, string value)
    {
        var widget = WidgetOf(field);
        if (widget == null) return;
        switch (widget.Kind)
        {
            case PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox:
            {
                var exports = MuPdfFormFields.OptionExports(widget.Obj);
                var labels = MuPdfFormFields.OptionLabels(widget.Obj);
                var index = exports.IndexOf(value);
                if (index < 0) index = labels.IndexOf(value);
                if (index >= 0)
                    _session.SetFieldValue(widget, exports[index]);
                else if (widget.Kind == PdfFormFieldKind.ComboBox)
                    _session.SetFieldValue(widget, value);
                break;
            }
            case PdfFormFieldKind.Text:
                _session.SetFieldValue(widget, value);
                break;
        }
    }

    /// <summary>Флажок или переключатель — нужным виджетом, как щелчком.</summary>
    private void SetChecked(string name, string export)
    {
        var widgets = _widgets.GetValueOrDefault(name) ?? [];
        var current = CheckedExport(name) ?? "Off";
        if (current == export) return;
        var target = export == "Off"
            ? widgets.FirstOrDefault(w => w.ExportValue == current)
            : widgets.FirstOrDefault(w => w.ExportValue == export);
        if (target == null || WidgetOf(target) is not { } widget) return;
        _session.SetChecked(widget, export != "Off");
    }

    private string? CheckedExport(string name)
    {
        foreach (var field in _widgets.GetValueOrDefault(name) ?? [])
        {
            if (WidgetOf(field) is { } widget && MuPdfFormFields.IsChecked(widget.Obj))
                return field.ExportValue;
        }
        return null;
    }

    private string? ReadValue(FormScriptObject field)
    {
        if (field.Type is "checkbox" or "radiobutton")
            return CheckedExport(field.Name) ?? "Off";
        return WidgetOf(field) is { } widget ? MuPdfFormFields.Value(widget.Obj) : null;
    }

    private FormScriptObject? ObjectOf(FormWidget widget) =>
        _byPlace.GetValueOrDefault((widget.Page, widget.AnnotIndex));

    private FormWidget? WidgetOf(FormScriptObject field) =>
        MuPdfFormFields.WidgetAt(_session.Document, field.Page, field.AnnotIndex);

    public void Dispose() => _runtime.Dispose();
}
