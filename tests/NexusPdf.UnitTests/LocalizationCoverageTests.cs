using System.Text.Json;
using NexusPdf.Ux;
using System.Text.RegularExpressions;

namespace NexusPdf.UnitTests;

/// <summary>
/// Каждая строка, которую интерфейс просит у словаря, обязана в нём быть — и
/// в русском, и в английском. Пропущенный ключ выглядит как пустая надпись
/// или как латинское имя ключа посреди русского окна; глазами это ловится
/// только случайно, поэтому проверяется тестом.
/// </summary>
public sealed class LocalizationCoverageTests
{
    [Fact]
    public void Every_Ocr_Pack_Has_Localized_Title_And_Languages()
    {
        var root = RepoRoot();
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "tools", "ocrmodels.lock.json")));
        foreach (var language in new[] { "ru", "en", "uk" })
        {
            var pack = ReadValues(Path.Combine(root, "src", "NexusPdf.App.Desktop", "Resources", "i18n", language + ".json"));
            foreach (var item in manifest.RootElement.GetProperty("packs").EnumerateArray())
            {
                var id = item.GetProperty("id").GetString();
                Assert.False(string.IsNullOrWhiteSpace(pack["OcrPack_" + id]));
                Assert.False(string.IsNullOrWhiteSpace(pack["OcrLanguages_" + id]));
            }
            Assert.Contains("{n}", pack["HFDefaultTemplate"]);
            Assert.Contains("{N}", pack["HFDefaultTemplate"]);
        }
    }

    [Theory]
    [InlineData("ru", "печать", CommandIds.Print)]
    [InlineData("ru", "сжать", CommandIds.OptimizeDocument)]
    [InlineData("ru", "уменьшить размер", CommandIds.OptimizeDocument)]
    [InlineData("ru", "улучшить качество", CommandIds.ImproveScans)]
    [InlineData("ru", "подпись", CommandIds.InsertSignatureImage)]
    [InlineData("ru", "убрать фон", CommandIds.InsertSignatureImage)]
    [InlineData("ru", "распознать область", CommandIds.CaptureRegion)]
    [InlineData("ru", "печать области", CommandIds.CaptureRegion)]
    [InlineData("uk", "друк фрагмента", CommandIds.CaptureRegion)]
    [InlineData("en", "print selection", CommandIds.CaptureRegion)]
    [InlineData("ru", "закладки", CommandIds.ReadingMarks)]
    [InlineData("ru", "копии", CommandIds.Print)]
    [InlineData("ru", "удалить страницу", CommandIds.DeletePages)]
    [InlineData("ru", "сравнить", CommandIds.CompareDocuments)]
    [InlineData("en", "print", CommandIds.Print)]
    [InlineData("en", "compress", CommandIds.OptimizeDocument)]
    [InlineData("en", "reduce file size", CommandIds.OptimizeDocument)]
    [InlineData("en", "remove background", CommandIds.InsertSignatureImage)]
    [InlineData("en", "sign", CommandIds.InsertSignatureImage)]
    [InlineData("en", "deskew", CommandIds.OptimizeDocument)]
    [InlineData("en", "delete page", CommandIds.DeletePages)]
    [InlineData("en", "copy text", CommandIds.Copy)]
    [InlineData("en", "ocr", CommandIds.Ocr)]
    [InlineData("uk", "друк", CommandIds.Print)]
    [InlineData("uk", "роздрукувати", CommandIds.Print)]
    [InlineData("uk", "стиснути", CommandIds.OptimizeDocument)]
    [InlineData("uk", "підпис", CommandIds.InsertSignatureImage)]
    [InlineData("uk", "покращити", CommandIds.ImproveScans)]
    [InlineData("uk", "видалити сторінку", CommandIds.DeletePages)]
    [InlineData("uk", "кількість копій", CommandIds.Print)]
    [InlineData("en", "copies", CommandIds.Print)]
    [InlineData("en", "Ctrl+P", CommandIds.Print)]
    public void Common_Search_Phrases_Find_The_Intended_Command(string language, string query, string expected)
    {
        var pack = ReadValues(Path.Combine(RepoRoot(), "src", "NexusPdf.App.Desktop", "Resources", "i18n", language + ".json"));
        var registry = AppCommands.Build();
        var context = new SelectionContext { HasDocument = true, PageCount = 4, HasTextSelection = true };
        var results = registry.Search(query, context, key => pack.GetValueOrDefault(key, key));
        Assert.Contains(results.Take(3), item => item.Command.Id == expected);
        if (expected == CommandIds.Print || expected == CommandIds.InsertSignatureImage)
            Assert.Equal(expected, results[0].Command.Id);
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "NexusPdf.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    private static HashSet<string> ReadKeys(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateObject()
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Ключи, запрошенные из кода и разметки: Loc.Get("X"), Loc.F("X", …), {l:Loc X}.</summary>
    private static Dictionary<string, string> UsedKeys(string root)
    {
        var patterns = new[]
        {
            new Regex(@"Loc\.Get\(""([A-Za-z0-9_]+)""\)", RegexOptions.Compiled),
            new Regex(@"Loc\.F\(""([A-Za-z0-9_]+)""", RegexOptions.Compiled),
            new Regex(@"\{l:Loc\s+([A-Za-z0-9_]+)\s*\}", RegexOptions.Compiled),
        };

        var used = new Dictionary<string, string>(StringComparer.Ordinal);
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.*", options))
        {
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                !file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
                continue;
            // Сама реализация словаря содержит примеры вызовов — её пропускаем.
            if (Path.GetFileName(file).Equals("Loc.cs", StringComparison.OrdinalIgnoreCase))
                continue;

            var text = File.ReadAllText(file);
            foreach (var pattern in patterns)
            {
                foreach (Match match in pattern.Matches(text))
                    used[match.Groups[1].Value] = Path.GetRelativePath(root, file);
            }
        }
        return used;
    }

    [Fact]
    public void Every_Requested_String_Exists_In_Both_Languages()
    {
        var root = RepoRoot();
        var ru = ReadKeys(Path.Combine(root, "src", "NexusPdf.App.Desktop", "Resources", "i18n", "ru.json"));
        var en = ReadKeys(Path.Combine(root, "src", "NexusPdf.App.Desktop", "Resources", "i18n", "en.json"));

        var missing = UsedKeys(root)
            .Where(pair => !ru.Contains(pair.Key) || !en.Contains(pair.Key))
            .Select(pair => $"{pair.Key} ({pair.Value})" +
                (ru.Contains(pair.Key) ? " — нет в en" : en.Contains(pair.Key) ? " — нет в ru" : " — нет в обоих"))
            .OrderBy(s => s, StringComparer.Ordinal)
            .ToList();

        Assert.True(missing.Count == 0,
            "Интерфейс просит строки, которых нет в словаре:\n" + string.Join("\n", missing));
    }

    /// <summary>
    /// Все словари обязаны содержать ОДНИ И ТЕ ЖЕ ключи.
    ///
    /// Проверяется каждый файл каталога, а не пара ru/en: неполный словарь не
    /// падает, а молча подставляет русскую строку, и найти такую дыру можно
    /// только глазами по всему интерфейсу. Добавили язык — он сразу под
    /// проверкой, без правки этого теста.
    /// </summary>
    [Fact]
    public void All_Language_Packs_Have_The_Same_Keys()
    {
        var dir = Path.Combine(RepoRoot(), "src", "NexusPdf.App.Desktop", "Resources", "i18n");
        var packs = Directory.GetFiles(dir, "*.json")
            .ToDictionary(file => Path.GetFileNameWithoutExtension(file)!, ReadKeys, StringComparer.Ordinal);

        Assert.True(packs.Count >= 2, "Словарей меньше двух — проверять нечего.");
        var reference = packs["ru"];

        var problems = new List<string>();
        foreach (var (language, keys) in packs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (language == "ru") continue;
            var missing = reference.Except(keys, StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal).ToList();
            var extra = keys.Except(reference, StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
                problems.Add($"{language}: не хватает {missing.Count} — {string.Join(", ", missing.Take(15))}");
            if (extra.Count > 0)
                problems.Add($"{language}: лишние — {string.Join(", ", extra.Take(15))}");
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// Подстановки {0}, {1} обязаны совпадать во всех языках: строка с лишней
    /// подстановкой роняет форматирование прямо в лицо пользователю.
    /// </summary>
    [Fact]
    public void All_Language_Packs_Use_The_Same_Placeholders()
    {
        var dir = Path.Combine(RepoRoot(), "src", "NexusPdf.App.Desktop", "Resources", "i18n");
        var reference = ReadValues(Path.Combine(dir, "ru.json"));
        var problems = new List<string>();

        foreach (var file in Directory.GetFiles(dir, "*.json"))
        {
            var language = Path.GetFileNameWithoutExtension(file);
            if (language == "ru") continue;
            foreach (var (key, value) in ReadValues(file))
            {
                if (!reference.TryGetValue(key, out var original)) continue;
                var wanted = Placeholders(original);
                var actual = Placeholders(value);
                if (!wanted.SetEquals(actual))
                    problems.Add($"{language}/{key}: ожидались {{{string.Join(",", wanted.Order())}}}, " +
                                 $"а есть {{{string.Join(",", actual.Order())}}}");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>
    /// Ключи, которые собираются из имени значения перечисления:
    /// Loc.Get("PrinterState_" + state) и подобные.
    ///
    /// Поиск по строковым литералам такие обращения не видит, поэтому новое
    /// значение перечисления тихо превращается в латинское имя ключа посреди
    /// русского окна — ровно там, где пользователь ждёт состояние принтера.
    /// </summary>
    [Fact]
    public void Composed_Enum_Keys_Exist_In_Every_Language()
    {
        var dir = Path.Combine(RepoRoot(), "src", "NexusPdf.App.Desktop", "Resources", "i18n");
        var packs = Directory.GetFiles(dir, "*.json")
            .ToDictionary(file => Path.GetFileNameWithoutExtension(file)!, ReadKeys, StringComparer.Ordinal);

        var wanted = Enum.GetValues<NexusPdf.Printing.PrinterState>()
            .Select(state => "PrinterState_" + state)
            .Concat(Enum.GetValues<NexusPdf.Printing.PrintJobState>()
                .Select(NexusPdf.Printing.PrintJobStateMapper.TitleKey))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

        var problems = new List<string>();
        foreach (var (language, keys) in packs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var missing = wanted.Where(key => !keys.Contains(key)).ToList();
            if (missing.Count > 0)
                problems.Add($"{language}: нет строк — {string.Join(", ", missing)}");
        }

        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    private static Dictionary<string, string> ReadValues(string path)
    {
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal);
    }

    private static HashSet<int> Placeholders(string value)
    {
        var found = new HashSet<int>();
        foreach (Match match in Regex.Matches(value, @"\{(\d+)[^}]*\}"))
            found.Add(int.Parse(match.Groups[1].Value));
        return found;
    }
}
