namespace NexusPdf.Pdf.Abstractions;

/// <summary>
/// Скрипты формы — то, что в бланке считается и проверяется само: формат
/// чисел и дат, проверка значений («объём не больше вместимости танка»),
/// расчёт итогов, перенос значения в другие поля, действия перед
/// сохранением. Они написаны на JavaScript Acrobat и хранятся в документе.
///
/// Выполняются в песочнице: у скрипта нет доступа ни к файлам, ни к сети,
/// ни к программе — только к полям этого документа; время и память
/// ограничены. Отправка формы, письмо и печать из скрипта не выполняются.
/// </summary>
public sealed record FormScriptDocument(
    IReadOnlyList<FormScriptObject> Objects,
    IReadOnlyList<string> CalculationOrder,
    IReadOnlyDictionary<string, IReadOnlyList<string>> DocumentActions,
    int PageCount,
    string? Title)
{
    /// <summary>Есть ли в документе хоть один скрипт: без них движок не нужен.</summary>
    public bool HasScripts =>
        DocumentActions.Count > 0 || Objects.Any(o => o.Actions.Count > 0);
}

/// <summary>
/// Виджет поля (или узел-контейнер с <see cref="KidIds"/>) в том виде, в каком
/// его ждёт библиотека скриптов. <see cref="Id"/> — «p{страница}a{номер в
/// /Annots}» для виджета: номер, по которому виджет находится на странице; контейнер — «c{объект}».
/// </summary>
public sealed record FormScriptObject(
    string Id,
    string Name,
    string Type,
    int Page,
    int AnnotIndex,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Actions)
{
    public string? Value { get; init; }
    public string? DefaultValue { get; init; }
    /// <summary>Для флажка и переключателя — имя «включённого» состояния виджета.</summary>
    public string? ExportValue { get; init; }
    public double[] Rect { get; init; } = [0, 0, 0, 0];
    public bool ReadOnly { get; init; }
    public bool Required { get; init; }
    public bool Hidden { get; init; }
    public bool Multiline { get; init; }
    public bool Password { get; init; }
    public bool Comb { get; init; }
    public int CharLimit { get; init; }
    /// <summary>Пункты списка: значение для данных и надпись.</summary>
    public IReadOnlyList<FormScriptItem>? Items { get; init; }
    public bool MultipleSelection { get; init; }
    public bool CommitOnSelChange { get; init; }
    /// <summary>Номера дочерних объектов контейнера (null — это виджет).</summary>
    public IReadOnlyList<string>? KidIds { get; init; }
}

public sealed record FormScriptItem(string ExportValue, string DisplayValue);

/// <summary>Событие формы, как его видит скрипт (event.* Acrobat).</summary>
public sealed record FormScriptEvent(string Id, string Name)
{
    public string? Value { get; init; }
    public string? Change { get; init; }
    public string? ChangeEx { get; init; }
    public int SelStart { get; init; } = -1;
    public int SelEnd { get; init; } = -1;
    public bool WillCommit { get; init; }
    public int CommitKey { get; init; }
    public bool Shift { get; init; }
    public bool Modifier { get; init; }
    /// <summary>Объекты, которых касается событие приложения (сброс формы).</summary>
    public IReadOnlyList<string>? Ids { get; init; }
}

/// <summary>Что скрипт поменял у виджета. null — свойство не менялось.</summary>
public sealed record FormScriptUpdate(string Id)
{
    /// <summary>Значение поля (у флажка — имя состояния или «Off»).</summary>
    public string? Value { get; init; }
    public bool HasValue { get; init; }
    /// <summary>Как значение показывается (результат скрипта формата); null — как есть.</summary>
    public string? FormattedValue { get; init; }
    public bool? Hidden { get; init; }
    /// <summary>display.* Acrobat: 0 видимо, 1 скрыто, 2 не печатается, 3 не на экране.</summary>
    public int? Display { get; init; }
    public bool? ReadOnly { get; init; }
    public bool? Required { get; init; }
    public int[]? SelRange { get; init; }
    public bool Focus { get; init; }
}

/// <summary>Итог события: изменения полей и сообщения для человека.</summary>
public sealed record FormScriptOutcome(
    IReadOnlyList<FormScriptUpdate> Updates,
    IReadOnlyList<string> Messages,
    string? Failure)
{
    public static readonly FormScriptOutcome Empty = new([], [], null);
}

/// <summary>Скрипты формы из файла (структура, действия, порядок расчёта).</summary>
public interface IFormScriptSource
{
    /// <summary>null — в документе нет полей формы или прочитать их не удалось.</summary>
    FormScriptDocument? Read(string path, string? password);
}

/// <summary>Песочница со скриптами одного документа. Не потокобезопасна: один поток.</summary>
public interface IFormScriptRuntime : IDisposable
{
    /// <summary>Скрипт превысил время или память — песочница остановлена до конца жизни документа.</summary>
    bool IsStopped { get; }

    FormScriptOutcome Dispatch(FormScriptEvent formEvent);
}

public interface IFormScriptRuntimeFactory
{
    /// <summary>null — выполнение скриптов выключено в настройках.</summary>
    IFormScriptRuntime? Create(FormScriptDocument document);
}
