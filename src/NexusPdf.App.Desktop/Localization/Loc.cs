using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows.Markup;

namespace NexusPdf.App.Desktop.Localization;

/// <summary>
/// Локализация на JSON-словарях (Resources/i18n/*.json, встроены в сборку).
/// Новый язык = один новый файл словаря; ключи, отсутствующие в выбранном
/// языке, берутся из русского словаря.
/// </summary>
public static class Loc
{
    private static Dictionary<string, string> _current = new();
    private static Dictionary<string, string> _fallback = new();

    public static string CurrentLanguage { get; private set; } = "ru";

    /// <summary>
    /// Языки интерфейса. Порядок — порядок в меню: сначала язык по умолчанию.
    /// Новый язык = один новый файл словаря плюс строка здесь.
    /// </summary>
    public static IReadOnlyList<string> AvailableLanguages { get; } = new[] { "en", "ru", "uk" };

    /// <summary>
    /// Язык системы, если перевод на него есть, иначе английский.
    ///
    /// Нужно для первого запуска: программа переведена на три языка, и
    /// открываться по-английски на русской или украинской Windows ей незачем.
    /// Английский остаётся запасным вариантом для всех остальных систем.
    /// </summary>
    public static string SystemDefault()
    {
        var code = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        return AvailableLanguages.Contains(code, StringComparer.OrdinalIgnoreCase) ? code : "en";
    }

    /// <param name="language">Пусто — взять язык системы.</param>
    public static void Load(string language)
    {
        if (string.IsNullOrWhiteSpace(language)) language = SystemDefault();
        _fallback = ReadDictionary("ru") ?? new Dictionary<string, string>();
        _current = ReadDictionary(language) ?? _fallback;
        CurrentLanguage = _current == _fallback ? "ru" : language;
    }

    public static string Get(string key)
    {
        if (_current.TryGetValue(key, out var value)) return value;
        if (_fallback.TryGetValue(key, out var fallback)) return fallback;
        return key;
    }

    // Язык содержимого документа выбирается независимо от языка интерфейса.
    internal static string GetInLanguage(string language, string key)
    {
        if (language == CurrentLanguage || !AvailableLanguages.Contains(language)) return Get(key);
        return ReadDictionary(language)?.GetValueOrDefault(key) ?? Get(key);
    }

    public static string F(string key, params object?[] args) =>
        string.Format(Get(key), args);

    private static Dictionary<string, string>? ReadDictionary(string language)
    {
        var name = $"NexusPdf.App.Desktop.Resources.i18n.{language}.json";
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream == null) return null;
        using var reader = new StreamReader(stream);
        return JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd());
    }
}

/// <summary>Расширение разметки: Text="{l:Loc Open}".</summary>
public sealed class LocExtension : MarkupExtension
{
    public LocExtension(string key) => Key = key;

    [ConstructorArgument("key")]
    public string Key { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.Get(Key);
}
