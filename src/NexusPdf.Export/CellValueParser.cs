using System.Globalization;

namespace NexusPdf.Export;

public enum CellKind { Text, Number, Percent, Currency, Date }

/// <summary>Разобранное значение ячейки. Text — всегда исходная строка.</summary>
public sealed record ParsedValue(CellKind Kind, string Text, double Number = 0, DateTime Date = default, string Currency = "")
{
    public static ParsedValue AsText(string text) => new(CellKind.Text, text);
}

/// <summary>
/// Строка ячейки → значение нужного типа.
///
/// Ради этого экспорт в Excel и делают: «1 234,50» должно стать числом, которое
/// суммируется, а не текстом, который только выглядит числом. Но осторожность
/// важнее: номер счёта, телефон и артикул с ведущим нулём обязаны остаться
/// текстом — иначе Excel их округлит или обрежет, и данные потеряются молча.
/// </summary>
public static class CellValueParser
{
    /// <summary>Больше 15 значащих цифр Excel уже не хранит точно — это не число, а номер.</summary>
    private const int MaxDigits = 15;

    private static readonly string[] DateFormats =
    {
        "dd.MM.yyyy", "d.M.yyyy", "dd.MM.yy", "dd/MM/yyyy", "d/M/yyyy",
        "yyyy-MM-dd", "dd-MM-yyyy", "M/d/yyyy",
    };

    private static readonly char[] GroupChars = { ' ', ' ', ' ', '\'' };

    private static readonly string[] CurrencySymbols =
    {
        "₽", "$", "€", "£", "¥", "₴", "₸", "zł", "руб.", "руб", "р.", "грн",
    };

    /// <summary>
    /// <paramref name="decimalIsComma"/> решает спор «1,234»: при выборе запятой
    /// это 1.234, при выборе точки — 1234. Однозначно из самой строки это не
    /// следует. Без явного выбора спорное значение остаётся исходным текстом.
    /// </summary>
    public static ParsedValue Parse(string? text, bool? decimalIsComma = null) =>
        Parse(text, decimalIsComma, out _);

    public static ParsedValue Parse(string? text, bool? decimalIsComma, out bool ambiguous)
    {
        ambiguous = false;
        var value = (text ?? string.Empty).Trim();
        if (value.Length == 0) return ParsedValue.AsText(value);

        if (TryParseDate(value, out var date))
            return new ParsedValue(CellKind.Date, value, date.ToOADate(), date);

        var body = value;
        var kind = CellKind.Number;
        var currency = string.Empty;

        if (body.EndsWith('%'))
        {
            body = body[..^1].Trim();
            kind = CellKind.Percent;
        }
        else
        {
            foreach (var symbol in CurrencySymbols)
            {
                if (body.EndsWith(symbol, StringComparison.OrdinalIgnoreCase) && body.Length > symbol.Length)
                {
                    body = body[..^symbol.Length].Trim();
                    kind = CellKind.Currency;
                    currency = symbol;
                    break;
                }
                if (body.StartsWith(symbol, StringComparison.OrdinalIgnoreCase) && body.Length > symbol.Length)
                {
                    body = body[symbol.Length..].Trim();
                    kind = CellKind.Currency;
                    currency = symbol;
                    break;
                }
            }
        }

        if (!TryParseNumber(body, decimalIsComma, out var number, out ambiguous))
            return ParsedValue.AsText(value);

        return kind switch
        {
            CellKind.Percent => new ParsedValue(CellKind.Percent, value, number / 100.0),
            CellKind.Currency => new ParsedValue(CellKind.Currency, value, number, Currency: currency),
            _ => new ParsedValue(CellKind.Number, value, number),
        };
    }

    private static bool TryParseNumber(string body, bool? decimalIsComma, out double number, out bool ambiguous)
    {
        ambiguous = false;
        number = 0;
        if (body.Length == 0) return false;

        var negative = false;
        // Бухгалтерская запись отрицательного числа — в скобках.
        if (body.Length > 2 && body[0] == '(' && body[^1] == ')')
        {
            negative = true;
            body = body[1..^1].Trim();
        }
        if (body.Length > 0 && (body[0] == '-' || body[0] == '−' || body[0] == '+'))
        {
            negative |= body[0] != '+';
            body = body[1..].Trim();
        }
        if (body.Length == 0) return false;

        // Проверяем группы до удаления пробелов. «12 34» и «1,2,3» не
        // должны тихо превратиться в 1234 и 123.
        var dot = body.LastIndexOf('.');
        var comma = body.LastIndexOf(',');
        var decimalAt = Math.Max(dot, comma);
        var candidate = false;
        if (decimalAt >= 0 && (dot < 0 || comma < 0))
        {
            var separator = body[decimalAt];
            if (body.IndexOf(separator) != decimalAt)
                decimalAt = -1;
            else if (decimalAt is >= 1 and <= 3 && body.Length - decimalAt == 4 &&
                     body[0] != '0' && body[..decimalAt].All(char.IsAsciiDigit))
            {
                candidate = true;
                if (decimalIsComma.HasValue && (separator == ',') != decimalIsComma.Value)
                    decimalAt = -1;
            }
        }

        var integer = decimalAt < 0 ? body : body[..decimalAt];
        var fraction = decimalAt < 0 ? "" : body[(decimalAt + 1)..];
        if (decimalAt >= 0 && (fraction.Length == 0 || !fraction.All(char.IsAsciiDigit))) return false;
        var digits = 0;
        var groupLength = 0;
        var group = '\0';
        foreach (var c in integer)
        {
            if (char.IsAsciiDigit(c))
            {
                digits++;
                groupLength++;
                continue;
            }
            if (c != ',' && c != '.' && !GroupChars.Contains(c)) return false;
            var separator = char.IsWhiteSpace(c) ? ' ' : c;
            if (group == '\0')
            {
                if (groupLength is < 1 or > 3) return false;
                group = separator;
            }
            else if (group != separator || groupLength != 3) return false;
            groupLength = 0;
        }
        if (group != '\0' && groupLength != 3) return false;
        if (digits + fraction.Length > MaxDigits || digits > 1 && integer[0] == '0') return false;
        ambiguous = candidate;
        if (candidate && !decimalIsComma.HasValue) return false;
        var normalized = digits == 0 ? "0" : group == '\0' ? integer
            : new string(integer.Where(char.IsAsciiDigit).ToArray());
        if (fraction.Length > 0) normalized += "." + fraction;

        if (!double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
            return false;
        if (negative) number = -number;
        return true;
    }

    private static bool TryParseDate(string value, out DateTime date)
    {
        date = default;
        if (value.Length is < 6 or > 10) return false;
        if (!value.Any(char.IsAsciiDigit)) return false;

        // Если и 3 апреля, и 4 марта допустимы, сохраняем исходную запись.
        // Excel трактует ранние даты особым образом, их тоже оставляем текстом.
        var found = false;
        foreach (var format in DateFormats)
        {
            if (!DateTime.TryParseExact(value, format, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var parsed)) continue;
            if (parsed < new DateTime(1900, 3, 1) || found && parsed != date) return false;
            date = parsed;
            found = true;
        }
        return found;
    }
}
