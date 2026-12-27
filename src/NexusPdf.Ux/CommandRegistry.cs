namespace NexusPdf.Ux;

/// <summary>Найденная команда с оценкой соответствия запросу.</summary>
public sealed record CommandMatch(CommandDescriptor Command, int Score, CommandAvailability Availability);

/// <summary>
/// Реестр команд. Единственный источник сведений о командах для всех точек
/// интерфейса. Поиск понимает русские синонимы и опечатки: пользователь ищет
/// «перевернуть», а команда называется «Повернуть», и не найти её — значит
/// заставить его лезть в меню.
/// </summary>
public sealed class CommandRegistry
{
    private readonly Dictionary<string, CommandDescriptor> _byId = new(StringComparer.Ordinal);

    public CommandRegistry(IEnumerable<CommandDescriptor> commands)
    {
        foreach (var command in commands)
        {
            if (_byId.ContainsKey(command.Id))
                throw new InvalidOperationException(
                    $"Команда «{command.Id}» зарегистрирована дважды. " +
                    "Одно действие — одна запись, иначе точки интерфейса разойдутся.");
            _byId[command.Id] = command;
        }
    }

    public IReadOnlyCollection<CommandDescriptor> All => _byId.Values;

    public CommandDescriptor? Find(string id) => _byId.GetValueOrDefault(id);

    public CommandDescriptor Require(string id) =>
        _byId.TryGetValue(id, out var command)
            ? command
            : throw new KeyNotFoundException($"Команда «{id}» не зарегистрирована.");

    /// <summary>
    /// Поиск для командной палитры. Сортировка: сначала подходящие текущему
    /// выделению, потом остальные; недоступные не выбрасываются, а показываются
    /// с причиной — так пользователь понимает, что нужно сделать сначала.
    /// </summary>
    /// <param name="titleResolver">Перевод ключа названия — реестр не знает про локализацию.</param>
    public IReadOnlyList<CommandMatch> Search(
        string query, SelectionContext context, Func<string, string> titleResolver, int limit = int.MaxValue)
    {
        var normalized = Normalize(query);
        var results = new List<CommandMatch>();

        foreach (var command in _byId.Values)
        {
            var availability = command.Evaluate(context);
            var title = titleResolver(command.TitleKey);

            var score = normalized.Length == 0
                ? 1
                : ScoreOf(command, title, normalized);
            if (score <= 0) continue;
            // Запрос об удалении фона относится прежде всего к уже выбранной
            // подписи. При отсутствии выбора предлагаем вставить изображение.
            if (score >= 700 && command.Id == CommandIds.AdjustImage &&
                (context.HasSelectedImage || context.Kind == SelectionKind.Image)) score += 100;

            results.Add(new CommandMatch(command, score, availability));
        }

        // Явные названия и синонимы важнее случайного совпадения даже без
        // открытого файла. Внутри группы предпочитаем доступные действия.
        return results
            .OrderByDescending(r => r.Score >= 700)
            .ThenByDescending(r => r.Availability.IsAvailable)
            .ThenByDescending(r => r.Score)
            .ThenBy(r => titleResolver(r.Command.TitleKey), StringComparer.CurrentCulture)
            .Take(limit)
            .ToList();
    }

    private static int ScoreOf(CommandDescriptor command, string title, string query)
    {
        var name = Normalize(title);
        if (name == query || Normalize(command.Shortcut) == query) return 1000;
        var best = name.StartsWith(query, StringComparison.Ordinal) ? 800
            : name.Contains(query, StringComparison.Ordinal) ? 500
            : IsSubsequence(query, name) ? 150 : 0;

        // Нельзя выходить на первом частичном совпадении. У этой же команды
        // может быть точный синоним дальше в списке.
        foreach (var keyword in command.Keywords)
        {
            var word = Normalize(keyword);
            if (word == query) return 950;
            if (best >= 400) continue;
            if (word.StartsWith(query, StringComparison.Ordinal)) best = 400;
            else if (word.Contains(query, StringComparison.Ordinal)) best = 300;
            else if (best == 0 && IsSubsequence(query, word)) best = 100;
        }
        return best;
    }

    /// <summary>
    /// Приведение к сравнимому виду. «ё» и «е» смешиваются намеренно: их
    /// путают при вводе постоянно, и «поворот» не должен теряться из-за буквы.
    /// </summary>
    public static string Normalize(string text) =>
        text.ToLowerInvariant()
            .Replace('ё', 'е')
            .Replace("…", "")
            .Replace("...", "")
            .Replace("&", "")
            .Trim();

    private static bool IsSubsequence(string needle, string haystack)
    {
        if (needle.Length == 0) return true;
        var index = 0;
        foreach (var c in haystack)
        {
            if (c == needle[index] && ++index == needle.Length) return true;
        }
        return false;
    }
}
