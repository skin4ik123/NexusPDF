using NexusPdf.Infrastructure;
using NexusPdf.Printing;

namespace NexusPdf.UnitTests;

/// <summary>
/// Профили печати. Главное здесь не «сохранилось», а ЧТО именно сохраняется:
/// профиль не должен уносить с собой пароль, PIN или диапазон страниц.
/// </summary>
public sealed class PrintProfileTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));

    private PrintProfileStore NewStore()
    {
        Directory.CreateDirectory(_dir);
        return new PrintProfileStore(Path.Combine(_dir, "profiles.json"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public void Built_In_Profiles_Are_Available_Without_A_File()
    {
        var store = NewStore();
        var all = store.LoadAll();

        Assert.Equal(BuiltInPrintProfiles.All.Count, all.Count);
        Assert.All(all, p => Assert.True(p.IsBuiltIn));
        // Name у встроенных — неизменяемый опознаватель, а не надпись: на экран
        // идёт перевод по NameKey, и он обязан быть заполнен у каждого.
        Assert.Contains(all, p => p.Name == "Booklet" && p.Imposition == ImpositionMode.Booklet);
        Assert.Contains(all, p => p.Name == "FourUp" && p.NUpColumns == 2 && p.NUpRows == 2);
        Assert.All(BuiltInPrintProfiles.All, p => Assert.NotEmpty(p.NameKey));
    }

    [Fact]
    public void Saved_Profile_Survives_A_Reload()
    {
        var store = NewStore();
        var settings = new LayoutSettings
        {
            Imposition = ImpositionMode.NUp,
            NUp = new NUpSettings { Rows = 3, Columns = 2 },
            Size = SizeMode.CustomScale,
            CustomScale = 0.75,
            Duplex = DuplexMode.ShortEdge,
            Color = ColorMode.Grayscale,
            Marks = new MarkSettings { Marks = PrinterMarks.CropMarks, BleedPt = 9 },
        };
        store.Save(PrintProfile.FromSettings("Мой профиль", settings, "HP", "A4"));

        var loaded = NewStore().LoadAll().Single(p => p.Name == "Мой профиль");
        Assert.False(loaded.IsBuiltIn);
        Assert.Equal(ImpositionMode.NUp, loaded.Imposition);
        Assert.Equal(3, loaded.NUpRows);
        Assert.Equal(0.75, loaded.CustomScale, 3);
        Assert.Equal(DuplexMode.ShortEdge, loaded.Duplex);
        Assert.Equal(ColorMode.Grayscale, loaded.Color);
        Assert.Equal(PrinterMarks.CropMarks, loaded.Marks);
        Assert.Equal(9, loaded.BleedPt, 3);
        Assert.Equal("HP", loaded.PrinterName);
        Assert.Equal("A4", loaded.PaperName);
    }

    [Fact]
    public void Round_Trip_Through_Settings_Keeps_The_Layout()
    {
        var original = new LayoutSettings
        {
            Imposition = ImpositionMode.Booklet,
            Booklet = new BookletSettings { SignatureSize = 8, CompensateCreep = true },
            Orientation = OrientationMode.Landscape,
            Annotations = AnnotationPolicy.DocumentOnly,
            PrintAsImage = true,
            Borderless = true,
        };
        var restored = PrintProfile.FromSettings("x", original).ToSettings();

        Assert.Equal(original.Imposition, restored.Imposition);
        Assert.Equal(original.Booklet.SignatureSize, restored.Booklet.SignatureSize);
        Assert.Equal(original.Booklet.CompensateCreep, restored.Booklet.CompensateCreep);
        Assert.Equal(original.Orientation, restored.Orientation);
        Assert.Equal(original.Annotations, restored.Annotations);
        Assert.Equal(original.PrintAsImage, restored.PrintAsImage);
        Assert.True(restored.Borderless);
    }

    [Fact]
    public void Profile_Cannot_Carry_A_Page_Range()
    {
        // Профиль «Черновик», молча печатающий вчерашний диапазон вместо
        // всего документа, — ловушка. Поля для диапазона в записи нет вовсе.
        var properties = typeof(PrintProfile).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain("RangeText", properties);
        Assert.DoesNotContain("Scope", properties);
        Assert.DoesNotContain("Password", properties);
        Assert.DoesNotContain("Pin", properties);
    }

    [Fact]
    public void User_Profile_Overrides_A_Built_In_One_By_Name()
    {
        var store = NewStore();
        store.Save(PrintProfile.FromSettings("Booklet",
            new LayoutSettings { Imposition = ImpositionMode.Single }));

        var all = NewStore().LoadAll();
        var booklet = all.Single(p => p.Name == "Booklet");
        Assert.False(booklet.IsBuiltIn);
        Assert.Equal(ImpositionMode.Single, booklet.Imposition);

        // Количество не растёт: переопределение занимает место встроенного.
        Assert.Equal(BuiltInPrintProfiles.All.Count, all.Count);
    }

    [Fact]
    public void Deleting_An_Override_Restores_The_Built_In_Profile()
    {
        var store = NewStore();
        store.Save(PrintProfile.FromSettings("Booklet",
            new LayoutSettings { Imposition = ImpositionMode.Single }));
        store.Delete("Booklet");

        var booklet = NewStore().LoadAll().Single(p => p.Name == "Booklet");
        Assert.True(booklet.IsBuiltIn);
        Assert.Equal(ImpositionMode.Booklet, booklet.Imposition);
    }

    [Fact]
    public void Corrupted_File_Does_Not_Break_Printing()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "profiles.json");
        File.WriteAllText(path, "{ это не JSON");

        var all = new PrintProfileStore(path).LoadAll();
        Assert.Equal(BuiltInPrintProfiles.All.Count, all.Count);
    }

    [Fact]
    public void Zero_Valued_Settings_Survive_A_Reload()
    {
        // Прежнее хранилище не писало значения, равные нулю своего типа, а при
        // чтении подставляло инициализаторы записи: «Фактический размер»
        // возвращался «Уменьшать крупные», а «Только документ» — с аннотациями.
        var store = NewStore();
        var settings = new LayoutSettings
        {
            Size = SizeMode.ActualSize,
            Annotations = AnnotationPolicy.DocumentOnly,
            Poster = new PosterSettings { Scale = 1, OverlapPt = 0 },
        };
        store.Save(PrintProfile.FromSettings("Чертёж", settings) with { HighQuality = true });

        var loaded = NewStore().LoadAll().Single(p => p.Name == "Чертёж");
        Assert.Equal(SizeMode.ActualSize, loaded.Size);
        Assert.Equal(AnnotationPolicy.DocumentOnly, loaded.Annotations);
        Assert.Equal(0, loaded.PosterOverlapPt, 3);
        Assert.True(loaded.HighQuality);
    }

    [Fact]
    public void Old_Format_File_Reads_Omitted_Fields_As_Type_Defaults()
    {
        // Файл прежней версии: поля со значением по умолчанию своего типа в нём
        // просто отсутствуют — и значат именно это значение, а не инициализатор.
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "profiles.json");
        File.WriteAllText(path, """
            [
              {
                "Name": "Старый",
                "NameKey": "",
                "PrinterName": "",
                "PaperName": "",
                "Imposition": "NUp",
                "CustomScale": 1,
                "NUpRows": 2,
                "NUpColumns": 2,
                "PosterScale": 1
              }
            ]
            """);

        var loaded = new PrintProfileStore(path).LoadAll().Single(p => p.Name == "Старый");
        Assert.Equal(ImpositionMode.NUp, loaded.Imposition);
        Assert.Equal(SizeMode.ActualSize, loaded.Size);                 // было бы ShrinkOversized
        Assert.Equal(AnnotationPolicy.DocumentOnly, loaded.Annotations); // было бы PrintableAnnotations
        Assert.Equal(0, loaded.PosterOverlapPt, 3);                      // было бы 14,17
        Assert.Equal(DuplexMode.Simplex, loaded.Duplex);
    }

    [Fact]
    public void Built_In_Booklet_Flips_On_The_Short_Edge()
    {
        // Буклет — альбомный лист, сложенный пополам: с длинным краем все
        // обороты выходили вверх ногами.
        var booklet = BuiltInPrintProfiles.All.Single(p => p.Name == "Booklet");
        Assert.Equal(DuplexMode.ShortEdge, booklet.Duplex);
    }

    [Fact]
    public void Profile_Without_A_Name_Is_Rejected()
    {
        var store = NewStore();
        Assert.Throws<ArgumentException>(() =>
            store.Save(PrintProfile.FromSettings("   ", new LayoutSettings())));
    }
}
