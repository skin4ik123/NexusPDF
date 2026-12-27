using System.Globalization;
using System.Text.RegularExpressions;

namespace NexusPdf.Application;

public enum ComparedValueKind { Number, Date }
public sealed record ValueChange(ComparedValueKind Kind, string Label, string? Before, string? After);
public enum ValueScanStatus { Complete, MissingText, LimitExceeded, ReadFailed }

public sealed record PageValueChanges(IReadOnlyList<ValueChange> Changes, ValueScanStatus Status)
{
    internal static PageValueChanges Skipped(ValueScanStatus status) => new([], status);
}

/// <summary>
/// Сверка записей на двух уже сопоставленных страницах. Не переводим значения в
/// double и не угадываем формат сумм и дат. В отчёт попадают исходные строки.
/// </summary>
internal static partial class ValueComparison
{
    private const int MaxPageChars = 512_000;
    private const int MaxTokens = 10_000;
    private const string Currency = @"(?:[$€£₽₴¥]|USD|EUR|GBP|RUB|UAH|грн|руб\.?)";
    private const string Date = @"(?:[0-9]{4}[-./][0-9]{1,2}[-./][0-9]{1,2}|[0-9]{1,2}[-./][0-9]{1,2}[-./](?:[0-9]{4}|[0-9]{2}))";
    private const string Amount = @"(?:[+\-−]?[ \t]*" + Currency + @"[ \t]*)?[+\-−]?(?:[0-9]{1,3}(?:[ \u00a0\u202f'][0-9]{3})+|[0-9]+)(?:[.,][0-9]+)*(?:[ \t]*(?:%|" + Currency + @"))?";

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:(?<date>" + Date + @")|" + Amount + @")(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 300)]
    private static partial Regex Values();

    private static readonly string[] DateFormats =
    [
        "yyyy-M-d", "yyyy.M.d", "yyyy/M/d", "d.M.yyyy", "d-M-yyyy", "d/M/yyyy",
        "M/d/yyyy", "d.M.yy", "d-M-yy", "d/M/yy", "M/d/yy",
    ];

    private readonly record struct Slot(string Label, int Ordinal, ComparedValueKind Kind);

    // Язык программы не меняет смысл строки. Явный номер столбца позволяет
    // заметить обмен суммами между двумя столбцами одной строки.
    private static Dictionary<Slot, List<string>>? Read(string text, CancellationToken ct)
    {
        var groups = new Dictionary<Slot, List<string>>();
        using var reader = new StringReader(text);
        var count = 0;
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            var start = 0;
            var position = 0;
            string label = "";
            foreach (Match match in Values().Matches(line))
            {
                if (++count > MaxTokens || match.Length > 96) return null;
                var prefix = line.AsSpan(start, match.Index - start).Trim();
                if (!prefix.IsEmpty)
                {
                    label = prefix.Length > 72 ? prefix[^72..].ToString() : prefix.ToString();
                    position = 0;
                }
                var value = match.Value.Trim();
                var kind = match.Groups["date"].Success &&
                    DateOnly.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? ComparedValueKind.Date : ComparedValueKind.Number;
                var key = new Slot(label, position++, kind);
                if (!groups.TryGetValue(key, out var entries)) groups.Add(key, entries = []);
                entries.Add(value);
                start = match.Index + match.Length;
            }
        }
        return groups;
    }

    // null означает отсутствующую страницу. Пустая строка у существующей
    // страницы — нет текстового слоя, и выдавать это за удаление всех сумм нельзя.
    internal static PageValueChanges Compare(string? before, string? after, int limit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (before != null && string.IsNullOrWhiteSpace(before) ||
            after != null && string.IsNullOrWhiteSpace(after)) return PageValueChanges.Skipped(ValueScanStatus.MissingText);
        if (before == after) return new PageValueChanges([], ValueScanStatus.Complete);
        if (before?.Length > MaxPageChars || after?.Length > MaxPageChars)
            return PageValueChanges.Skipped(ValueScanStatus.LimitExceeded);

        var left = Read(before ?? "", ct);
        var right = Read(after ?? "", ct);
        if (left == null || right == null) return PageValueChanges.Skipped(ValueScanStatus.LimitExceeded);

        var results = new List<ValueChange>();
        foreach (var key in left.Keys.Union(right.Keys))
        {
            ct.ThrowIfCancellationRequested();
            var a = left.GetValueOrDefault(key);
            var b = right.GetValueOrDefault(key);
            var common = new Dictionary<string, int>(StringComparer.Ordinal);
            if (a != null && b != null)
            {
                // Сначала сопоставляем совпадающие записи. Дополнительная
                // строка с тем же заголовком не сдвигает все дальнейшие пары.
                foreach (var item in a) common[item] = common.GetValueOrDefault(item) + 1;
                var remaining = new List<string>();
                foreach (var item in b)
                {
                    if (common.GetValueOrDefault(item) > 0) common[item]--;
                    else remaining.Add(item);
                }
                b = remaining;
                a = a.Where(item => common[item]-- > 0).ToList();
            }
            for (var i = 0; i < Math.Max(a?.Count ?? 0, b?.Count ?? 0); i++)
            {
                if (results.Count >= limit) return new PageValueChanges(results, ValueScanStatus.LimitExceeded);
                results.Add(new ValueChange(key.Kind, key.Label, a?.ElementAtOrDefault(i), b?.ElementAtOrDefault(i)));
            }
        }
        return new PageValueChanges(results, ValueScanStatus.Complete);
    }
}
