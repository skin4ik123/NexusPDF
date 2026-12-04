using System.Buffers.Binary;
using System.Reflection;
using NexusPdf.Ux;

namespace NexusPdf.UnitTests;

/// <summary>
/// Шрифт значков вшит в программу и собирается вместе с <see cref="Icons"/>
/// из tools/icons/icons.tsv. Если их рассинхронизировать (поправить таблицу и
/// не пересобрать шрифт), кнопки молча останутся с пустыми квадратами —
/// поэтому знак для каждой константы ищется прямо в файле шрифта.
/// </summary>
public sealed class IconFontTests
{
    public static Dictionary<string, string> Constants() =>
        typeof(Icons).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name != nameof(Icons.FontFamilyName))
            .ToDictionary(f => f.Name, f => (string)f.GetRawConstantValue()!);

    private static string FontPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "NexusPdf.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "src", "NexusPdf.App.Desktop", "Assets", "Fonts", "NexusPdfIcons.ttf");
    }

    /// <summary>Коды знаков из таблицы cmap (формат 4 — всё, что нужно для BMP).</summary>
    private static HashSet<int> FontCodes()
    {
        var font = File.ReadAllBytes(FontPath());
        var tables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        var cmap = -1;
        for (var i = 0; i < tables; i++)
        {
            var record = 12 + i * 16;
            if (font.AsSpan(record, 4).SequenceEqual("cmap"u8))
                cmap = (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(record + 8));
        }
        Assert.True(cmap >= 0, "В шрифте значков нет таблицы cmap.");

        var codes = new HashSet<int>();
        var subtables = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(cmap + 2));
        for (var i = 0; i < subtables; i++)
        {
            var offset = cmap + (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(cmap + 4 + i * 8 + 4));
            if (BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(offset)) != 4) continue;
            var segments = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(offset + 6)) / 2;
            var ends = offset + 14;
            var starts = ends + segments * 2 + 2;
            var deltas = starts + segments * 2;
            var ranges = deltas + segments * 2;
            for (var s = 0; s < segments; s++)
            {
                int end = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(ends + s * 2));
                int start = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(starts + s * 2));
                int delta = BinaryPrimitives.ReadInt16BigEndian(font.AsSpan(deltas + s * 2));
                int rangeOffset = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(ranges + s * 2));
                for (var code = start; code <= end && code != 0xFFFF; code++)
                {
                    int glyph;
                    if (rangeOffset == 0)
                        glyph = (code + delta) & 0xFFFF;
                    else
                    {
                        var at = ranges + s * 2 + rangeOffset + (code - start) * 2;
                        glyph = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(at));
                        if (glyph != 0) glyph = (glyph + delta) & 0xFFFF;
                    }
                    if (glyph != 0) codes.Add(code);
                }
            }
        }
        return codes;
    }

    [Fact]
    public void Every_Icon_Has_A_Glyph_In_The_Bundled_Font()
    {
        var codes = FontCodes();
        var missing = Constants()
            .Where(c => c.Value.Length != 1 || !codes.Contains(c.Value[0]))
            .Select(c => c.Key)
            .ToList();
        Assert.True(missing.Count == 0, "Нет знака в NexusPdfIcons.ttf: " + string.Join(", ", missing));
    }

    [Fact]
    public void Icons_Use_Distinct_Codes()
    {
        var clashes = Constants().GroupBy(c => c.Value).Where(g => g.Count() > 1)
            .Select(g => string.Join(" = ", g.Select(c => c.Key))).ToList();
        Assert.True(clashes.Count == 0, "Один код у разных значков: " + string.Join("; ", clashes));
    }

    [Fact]
    public void Selected_Variant_Exists_For_Every_Rail_Group()
    {
        foreach (var (name, code) in Constants().Where(c => c.Key.StartsWith("Rail") && !c.Key.EndsWith("On")))
            Assert.NotEqual(code, Icons.Selected(code));
        Assert.Equal(Icons.Open, Icons.Selected(Icons.Open));
    }
}

/// <summary>
/// Быстрые действия стартового экрана: каждое существует, имеет пояснение для
/// плитки и доступно БЕЗ открытого документа — иначе плитка на экране, где
/// документа нет по определению, была бы всегда выключена.
/// </summary>
public sealed class StartScreenLayoutTests
{
    private static readonly CommandRegistry Registry = AppCommands.Build();

    [Fact]
    public void Start_Actions_Work_Without_A_Document()
    {
        var context = new SelectionContext();
        foreach (var id in StartScreenLayout.Actions)
        {
            var command = Registry.Find(id);
            Assert.True(command != null, $"Нет команды {id}");
            Assert.True(command!.Evaluate(context).IsAvailable, $"{id} недоступна без документа");
            Assert.False(string.IsNullOrEmpty(command.DescriptionKey), $"{id}: у плитки нет пояснения");
        }
    }

    [Fact]
    public void Start_Actions_Are_Distinct()
    {
        Assert.Equal(StartScreenLayout.Actions.Count, StartScreenLayout.Actions.Distinct().Count());
    }
}
