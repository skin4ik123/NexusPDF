using System.Globalization;
using NexusPdf.Ux;

namespace NexusPdf.UnitTests;

/// <summary>
/// Панель оформления строки: что считается правкой. От этого зависит, останется
/// ли строка при шрифте документа, — лишнее «изменение» подменяло бы его.
/// </summary>
public sealed class InlineTextStyleTests
{
    private static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    private static InlineStyleChoice Resolve(
        string picked = "", bool bold = true, bool italic = false, string size = "14", uint color = 0xFF000000,
        string font = "ABCDEF+Calibri-Bold") =>
        InlineTextStyle.Resolve(font, originalBold: true, originalItalic: false, 14.02, 0xFF000000,
            picked, bold, italic, size, color, Ru);

    [Fact]
    public void Untouched_Panel_Changes_Nothing()
    {
        var choice = Resolve();

        Assert.False(choice.Changed);
        Assert.Equal(InlineStyleChoice.Keep, choice);
    }

    [Fact]
    public void Colour_Alone_Keeps_Font_Weight_And_Size()
    {
        var choice = Resolve(color: 0xFFDC2626);

        Assert.Equal(new InlineStyleChoice("", null, null, 0, 0xFFDC2626), choice);
    }

    [Theory]
    [InlineData("21", 21)]
    [InlineData("10,5", 10.5)]
    [InlineData("10.5", 10.5)]
    [InlineData(" 3 ", 3)]
    public void Typed_Size_Is_Taken(string text, double expected)
    {
        var choice = Resolve(size: text);

        Assert.Equal(expected, choice.FontSizePt, 3);
        Assert.Equal("", choice.FontFamily);
        Assert.Null(choice.Bold);
    }

    [Theory]
    [InlineData("14")]      // то же число, что показано (14,02 → «14»)
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("5000")]
    public void Same_Or_Unusable_Size_Is_Not_A_Change(string text) =>
        Assert.Equal(0, Resolve(size: text).FontSizePt);

    [Fact]
    public void Toggling_Weight_Asks_For_Both_Face_Flags_But_No_Family()
    {
        var choice = Resolve(bold: false);

        Assert.Equal("", choice.FontFamily);
        Assert.False(choice.Bold);
        Assert.False(choice.Italic);
    }

    [Fact]
    public void Another_Family_Carries_The_Face_Shown_On_The_Buttons()
    {
        var choice = Resolve(picked: "Georgia", italic: true);

        Assert.Equal(new InlineStyleChoice("Georgia", true, true, 0, 0), choice);
    }

    [Theory]
    [InlineData("ABCDEF+Calibri-Bold", "Calibri")]
    [InlineData("ABCDEF+TimesNewRomanPS-BoldMT", "Times New Roman")]
    [InlineData("TimesNewRomanPSMT", "Times New Roman")]
    [InlineData("ArialMT", "Arial")]
    [InlineData("Arial-BoldItalicMT", "arial")]
    [InlineData("Helvetica-Oblique", "Helvetica")]
    public void Picking_The_Family_Of_The_Document_Font_Is_Not_A_Change(string font, string picked)
    {
        Assert.True(InlineTextStyle.SameFamily(font, picked));
        Assert.Equal("", Resolve(picked: picked, font: font).FontFamily);
    }

    [Theory]
    [InlineData("ArialNarrow", "Arial")]
    [InlineData("ABCDEF+ArialNarrow-Bold", "Arial")]
    [InlineData("Arial", "Arial Narrow")]
    [InlineData("Helvetica", "Georgia")]
    [InlineData("", "Georgia")]
    [InlineData("Helvetica", "")]
    public void A_Different_Family_Is_A_Change(string font, string picked) =>
        Assert.False(InlineTextStyle.SameFamily(font, picked));
}
