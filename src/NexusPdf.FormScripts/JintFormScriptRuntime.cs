using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Jint;
using Jint.Native;
using Jint.Runtime;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.FormScripts;

/// <summary>
/// Скрипты одной формы в песочнице.
///
/// Код — библиотека форм pdf.js (как в Firefox) и скрипты документа — идёт
/// в интерпретаторе Jint: без JIT, без доступа к .NET, файлам и сети. Наружу
/// у песочницы одна функция, <c>callExternalFunction</c>: через неё
/// приходят изменения полей и сообщения <c>app.alert</c>. Каждое событие
/// ограничено по времени, числу шагов, памяти и глубине вызовов; превысивший
/// скрипт останавливает песочницу до закрытия документа — форма остаётся
/// заполняемой, но уже без расчётов.
/// </summary>
public sealed class JintFormScriptRuntime : IFormScriptRuntime
{
    /// <summary>Ограничения на одно событие (и на загрузку скриптов документа).</summary>
    public sealed record Limits(TimeSpan Time, int Statements, long MemoryBytes, int CallDepth)
    {
        public static readonly Limits Default = new(TimeSpan.FromSeconds(3), 20_000_000, 256L * 1024 * 1024, 400);
    }

    private static readonly Lazy<Prepared<Acornima.Ast.Script>> Library = new(() =>
    {
        using var stream = typeof(JintFormScriptRuntime).Assembly.GetManifestResourceStream("pdf.scripting.js")
                           ?? throw new InvalidOperationException("В сборке нет библиотеки скриптов форм.");
        using var reader = new StreamReader(stream);
        return Engine.PrepareScript(reader.ReadToEnd());
    }, LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Не больше стольких сообщений человеку на одно событие — защита от потока окон.</summary>
    private const int MessagesPerEvent = 1;

    /// <summary>Длиннее сообщение скрипта обрезается.</summary>
    private const int MaxMessageLength = 2000;

    private readonly Engine _engine;
    // Диспетчер событий песочницы живёт только здесь: из скриптов документа
    // до него не дотянуться — иначе скрипт порождал бы «действия
    // пользователя» сам и мог бы засыпать человека сообщениями.
    private JsValue _dispatcher = JsValue.Undefined;
    // Пересчёт полей по /CO (метод документа calculateNow) — взят до первого
    // скрипта документа: тот мог бы подменить глобальное имя.
    private JsValue _calculateNow = JsValue.Undefined;
    private readonly List<FormScriptUpdate> _updates = new();
    private readonly List<string> _messages = new();
    private bool _disposed;

    public JintFormScriptRuntime(FormScriptDocument document) : this(document, Limits.Default) { }

    public JintFormScriptRuntime(FormScriptDocument document, Limits limits)
    {
        _engine = new Engine(options => options
            .TimeoutInterval(limits.Time)
            .MaxStatements(limits.Statements)
            .LimitMemory(limits.MemoryBytes)
            .LimitRecursion(limits.CallDepth));
        _engine.SetValue("callExternalFunction", new Func<string, JsValue, JsValue>(External));
        try
        {
            _engine.Execute(Library.Value);
            // Данные — аргументом, диспетчер — значением на стороне C#: глобальных
            // имён песочницы у скриптов документа нет (initSandbox удаляет и
            // pdfjsScripting, и callExternalFunction).
            var init = _engine.Evaluate("(function (data) { return pdfjsScripting.initSandbox({ data: data }); })");
            _dispatcher = _engine.Invoke(init, new Jint.Native.Json.JsonParser(_engine).Parse(DocumentJson(document)));
            _calculateNow = _engine.GetValue("calculateNow");
        }
        catch (Exception ex) when (IsScriptFailure(ex))
        {
            Stop(ex);
        }
    }

    public bool IsStopped { get; private set; }

    /// <summary>Почему песочница остановлена (для сообщения человеку).</summary>
    public string? StopReason { get; private set; }

    public FormScriptOutcome Dispatch(FormScriptEvent formEvent)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsStopped)
            return FormScriptOutcome.Empty;
        _updates.Clear();
        _messages.Clear();
        try
        {
            _engine.Invoke(_dispatcher, "dispatchEvent", new Jint.Native.Json.JsonParser(_engine).Parse(EventJson(formEvent)));
            // Сброс формы меняет слагаемые — итоги считаются заново, как у
            // Acrobat и как после сброса из скрипта (this.resetForm). Событие
            // песочницы pdf.js этого не делает: в Firefox пересчёт зовёт окно.
            if (formEvent is { Id: "app", Name: "ResetForm" } && _calculateNow.IsObject())
                _engine.Invoke(_calculateNow);
        }
        catch (Exception ex) when (IsScriptFailure(ex))
        {
            Stop(ex);
            return new FormScriptOutcome(_updates.ToList(), _messages.ToList(), StopReason);
        }
        return new FormScriptOutcome(_updates.ToList(), _messages.ToList(), null);
    }

    private void Stop(Exception ex)
    {
        IsStopped = true;
        StopReason = ex switch
        {
            TimeoutException => "скрипт формы выполнялся слишком долго",
            StatementsCountOverflowException => "скрипт формы выполнялся слишком долго",
            MemoryLimitExceededException => "скрипт формы занял слишком много памяти",
            RecursionDepthOverflowException => "скрипт формы зациклился",
            _ => "ошибка в скриптах формы: " + ex.Message,
        };
        System.Diagnostics.Trace.TraceWarning("Скрипты формы остановлены: " + ex);
    }

    private static bool IsScriptFailure(Exception ex) =>
        ex is JintException or JavaScriptException or TimeoutException or InvalidOperationException;

    /// <summary>Единственный выход из песочницы.</summary>
    private JsValue External(string name, JsValue arguments)
    {
        var args = arguments.IsArray() ? arguments.AsArray() : null;
        var first = args is { Length: > 0 } ? args[0] : JsValue.Undefined;
        switch (name)
        {
            case "send":
                Receive(first);
                break;
            case "alert":
                if (_messages.Count < MessagesPerEvent)
                {
                    var text = first.IsString() ? first.AsString() : first.ToString();
                    _messages.Add(text.Length > MaxMessageLength ? text[..MaxMessageLength] + "…" : text);
                }
                break;
            // Вопросы «да/нет» и ввод текста из скрипта задавать некому
            // посреди ввода: ответ — «нет» и «ничего», как при отмене.
            case "confirm":
                return JsBoolean.False;
            case "prompt":
                return JsValue.Null;
            // Таймеры (setTimeout/setInterval) не нужны полям: библиотека ими
            // лишь отмеряет «действие пользователя».
        }
        return JsValue.Undefined;
    }

    private void Receive(JsValue data)
    {
        if (!data.IsObject())
            return;
        var json = new Jint.Native.Json.JsonSerializer(_engine).Serialize(data).ToString();
        using var parsed = JsonDocument.Parse(json);
        var root = parsed.RootElement;
        if (root.TryGetProperty("command", out var command))
        {
            if (command.GetString() == "error" && root.TryGetProperty("value", out var error))
                System.Diagnostics.Trace.TraceWarning("Ошибка скрипта формы: " + error);
            return;
        }
        if (!root.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
            return;

        var update = new FormScriptUpdate(idElement.GetString()!);
        if (root.TryGetProperty("value", out var value))
            update = update with { Value = Text(value), HasValue = true };
        if (root.TryGetProperty("formattedValue", out var formatted) && formatted.ValueKind != JsonValueKind.Null)
            update = update with { FormattedValue = Text(formatted) };
        if (root.TryGetProperty("hidden", out var hidden) && hidden.ValueKind is JsonValueKind.True or JsonValueKind.False)
            update = update with { Hidden = hidden.GetBoolean() };
        if (root.TryGetProperty("display", out var display) && display.ValueKind == JsonValueKind.Number)
            update = update with { Display = display.GetInt32() };
        if (root.TryGetProperty("readonly", out var readOnly) && readOnly.ValueKind is JsonValueKind.True or JsonValueKind.False)
            update = update with { ReadOnly = readOnly.GetBoolean() };
        if (root.TryGetProperty("required", out var required) && required.ValueKind is JsonValueKind.True or JsonValueKind.False)
            update = update with { Required = required.GetBoolean() };
        if (root.TryGetProperty("focus", out var focus) && focus.ValueKind == JsonValueKind.True)
            update = update with { Focus = true };
        if (root.TryGetProperty("selRange", out var range) && range.ValueKind == JsonValueKind.Array && range.GetArrayLength() == 2)
            update = update with { SelRange = [range[0].GetInt32(), range[1].GetInt32()] };
        // Свойство, которое здесь не применяется (цвета, пункты списка), — не повод
        // для пустого изменения.
        if (update.HasValue || update.Hidden != null || update.Display != null ||
            update.ReadOnly != null || update.Required != null || update.SelRange != null || update.Focus)
            _updates.Add(update);
    }

    /// <summary>Значение как строка — так, как его напечатал бы JavaScript (числа без хвостов JSON).</summary>
    private static string Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Array => value.GetArrayLength() > 0 ? Text(value[0]) : "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => value.GetRawText(),
    };

    // ----- Данные для песочницы (формат pdf.js: getFieldObject и docInfo) -----

    private static string DocumentJson(FormScriptDocument document)
    {
        var objects = new Dictionary<string, List<Dictionary<string, object?>>>(StringComparer.Ordinal);
        foreach (var o in document.Objects)
        {
            if (!objects.TryGetValue(o.Name, out var list))
                objects[o.Name] = list = new List<Dictionary<string, object?>>();
            list.Add(ObjectData(o));
        }

        var data = new Dictionary<string, object?>
        {
            ["objects"] = objects,
            ["calculationOrder"] = document.CalculationOrder,
            ["appInfo"] = new Dictionary<string, object?>
            {
                ["platform"] = OperatingSystem.IsWindows() ? "WIN" : "UNIX",
                ["language"] = CultureInfo.CurrentUICulture.Name,
            },
            ["docInfo"] = new Dictionary<string, object?>
            {
                ["numPages"] = document.PageCount,
                ["title"] = document.Title ?? "",
                ["actions"] = document.DocumentActions,
            },
        };
        return JsonSerializer.Serialize(data);
    }

    private static Dictionary<string, object?> ObjectData(FormScriptObject o)
    {
        var data = new Dictionary<string, object?>
        {
            ["id"] = o.Id,
            ["name"] = o.Name,
            ["type"] = o.Type,
            ["page"] = Math.Max(o.Page, 0),
            ["actions"] = o.Actions,
        };
        if (o.KidIds != null)
        {
            data["kidIds"] = o.KidIds;
            return data;
        }
        data["value"] = o.Value ?? "";
        data["defaultValue"] = o.DefaultValue ?? "";
        data["rect"] = o.Rect;
        data["hidden"] = o.Hidden;
        data["readonly"] = o.ReadOnly;
        data["required"] = o.Required;
        data["editable"] = !o.ReadOnly;
        switch (o.Type)
        {
            case "text":
                data["multiline"] = o.Multiline;
                data["password"] = o.Password;
                data["charLimit"] = o.CharLimit;
                data["comb"] = o.Comb;
                break;
            case "checkbox" or "radiobutton":
                data["exportValues"] = o.ExportValue ?? "Yes";
                break;
            case "combobox" or "listbox":
                var items = o.Items ?? [];
                data["items"] = items.Select(i => new Dictionary<string, string>
                {
                    ["exportValue"] = i.ExportValue,
                    ["displayValue"] = i.DisplayValue,
                }).ToList();
                data["numItems"] = items.Count;
                data["multipleSelection"] = o.MultipleSelection;
                data["commitOnSelChange"] = o.CommitOnSelChange;
                break;
        }
        return data;
    }

    private static string EventJson(FormScriptEvent e)
    {
        var data = new Dictionary<string, object?>
        {
            ["id"] = e.Id,
            ["name"] = e.Name,
            ["willCommit"] = e.WillCommit,
            ["commitKey"] = e.CommitKey,
            ["shift"] = e.Shift,
            ["modifier"] = e.Modifier,
        };
        if (e.Value != null) data["value"] = e.Value;
        if (e.Change != null) data["change"] = e.Change;
        if (e.ChangeEx != null) data["changeEx"] = e.ChangeEx;
        if (e.SelStart >= 0) data["selStart"] = e.SelStart;
        if (e.SelEnd >= 0) data["selEnd"] = e.SelEnd;
        if (e.Ids != null) data["ids"] = e.Ids;
        return JsonSerializer.Serialize(data);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _engine.Dispose();
    }
}

/// <summary>
/// Песочницы скриптов форм. Выключатель читается при каждом открытии формы:
/// настройка действует на следующие открытые документы.
/// </summary>
public sealed class JintFormScriptRuntimeFactory(Func<bool> enabled) : IFormScriptRuntimeFactory
{
    public JintFormScriptRuntimeFactory() : this(() => true) { }

    public IFormScriptRuntime? Create(FormScriptDocument document) =>
        enabled() && document.HasScripts ? new JintFormScriptRuntime(document) : null;
}
