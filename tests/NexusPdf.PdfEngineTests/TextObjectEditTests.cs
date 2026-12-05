using NexusPdf.Application;
using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Правка СУЩЕСТВУЮЩЕГО текста страницы: клик находит строку, замена
/// сохраняет шрифт, кегль и место, а невозможность нарисовать новые буквы
/// обнаруживается ДО сохранения, а не после.
/// </summary>
public sealed class TextObjectEditTests : IAsyncLifetime
{
    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = TestEngine.Create();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    private static string WriteSource(string dir, string text = "ORIGINALTEXT")
    {
        var path = Path.Combine(dir, "src.pdf");
        File.WriteAllBytes(path, PdfFixture.Build(new PdfFixture.PageSpec(612, 792, Text: text)));
        return path;
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public async Task Click_Finds_The_Text_Object_With_Its_Font_And_Size()
    {
        var dir = NewDir();
        await using var doc = await _engine.OpenAsync(WriteSource(dir), null, CancellationToken.None);

        // Фикстура ставит текст 24 пт в точке (72, 72) снизу — сверху это ~700.
        var found = await doc.GetTextObjectAtAsync(0, 0, 110, 703, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal("ORIGINALTEXT", found!.Text);
        Assert.Equal(24, found.FontSizePt, 1);
        Assert.Contains("Helvetica", found.FontName);
        Assert.False(found.IsEmbeddedFont); // стандартный шрифт, не встроенный
        Assert.True(found.WidthPt > 50);

        // Мимо текста ничего не находится.
        Assert.Null(await doc.GetTextObjectAtAsync(0, 0, 500, 200, CancellationToken.None));
    }

    [Fact]
    public async Task Replacing_Text_Keeps_Font_Size_And_Position()
    {
        var dir = NewDir();
        var source = WriteSource(dir);
        var document = await OpenedDocument.OpenAsync(_engine, source, null, CancellationToken.None);
        PdfTextObject before;
        await using (document)
        {
            before = (await document.PrimaryHandle.GetTextObjectAtAsync(
                0, 0, 110, 703, CancellationToken.None))!;

            document.Session.Apply(new AddOverlayOperation(0,
                new TextObjectReplacement(before.ObjectPath, "REPLACEDWORD")));

            var saved = Path.Combine(dir, "edited.pdf");
            await new SaveService(_engine).SaveCopyAsync(document, saved, CancellationToken.None);

            await using var result = await _engine.OpenAsync(saved, null, CancellationToken.None);

            var text = await result.GetPageTextAsync(0, CancellationToken.None);
            Assert.Contains("REPLACEDWORD", text);
            Assert.DoesNotContain("ORIGINALTEXT", text);

            var after = await result.GetTextObjectAtAsync(0, 0, 110, 703, CancellationToken.None);
            Assert.NotNull(after);
            Assert.Equal("REPLACEDWORD", after!.Text);
            Assert.Equal(before.FontSizePt, after.FontSizePt, 1);
            Assert.Equal(before.FontName, after.FontName);
            // Строка осталась на прежнем месте. Рамка сравнивается с допуском
            // 2 пт: она описывает ЧЕРНИЛА, а у разных букв разные выносы, так
            // что при той же точке привязки края отличаются на доли кегля.
            Assert.True(Math.Abs(before.YPt - after.YPt) <= 2,
                $"строка уехала по вертикали: было {before.YPt}, стало {after.YPt}");
            Assert.True(Math.Abs(before.XPt - after.XPt) <= 2,
                $"строка уехала по горизонтали: было {before.XPt}, стало {after.XPt}");
        }
    }

    /// <summary>
    /// Строка внутри метки «настоящий текст» (/ActualText): так пишут буквы,
    /// которые глифами не выразить, — лигатуры, составные знаки. Программы
    /// читают такую строку по метке, а не по глифам; после правки метка
    /// говорила бы о прежних словах, и поиск с копированием находили бы их.
    /// Остальные свойства метки (номер в структуре документа) остаются.
    /// </summary>
    [Theory]
    [InlineData("/Span << /MCID 0 /ActualText (OLDWORDS) >> BDC", "", "/MCID 0")]
    [InlineData("/Span /MC0 BDC", "/Properties << /MC0 << /MCID 0 /ActualText (OLDWORDS) >> >>", "/MCID 0")]
    [InlineData("/Span << /ActualText <FEFF004F004C0044> /Lang (en) >> BDC", "", "/Lang")]
    public async Task An_Edited_Line_Is_Read_As_Its_New_Words_And_Not_By_Its_Old_Mark(
        string mark, string resources, string kept)
    {
        var dir = NewDir();
        var source = Path.Combine(dir, "src.pdf");
        File.WriteAllBytes(source, PdfFixture.Build(new PdfFixture.PageSpec(612, 792,
            RawContent: $"BT /F1 24 Tf 72 72 Td {mark} (ORIGINALTEXT) Tj EMC ET", ExtraResources: resources)));
        var saved = Path.Combine(dir, "edited.pdf");

        var document = await OpenedDocument.OpenAsync(_engine, source, null, CancellationToken.None);
        await using (document)
        {
            var line = await document.PrimaryHandle.GetTextObjectAtAsync(0, 0, 110, 703, CancellationToken.None);
            Assert.NotNull(line);
            document.Session.Apply(new AddOverlayOperation(0, new TextObjectReplacement(line.ObjectPath, "REPLACEDWORD")));
            await new SaveService(_engine).SaveCopyAsync(document, saved, CancellationToken.None);
        }

        await using var result = await _engine.OpenAsync(saved, null, CancellationToken.None);
        var text = await result.GetPageTextAsync(0, CancellationToken.None);
        Assert.Contains("REPLACEDWORD", text);
        Assert.DoesNotContain("OLD", text);
        Assert.Contains(kept, PageContentAndMarks(saved));
    }

    /// <summary>Поток содержимого первой страницы, распакованный, и свойства меток из её ресурсов.</summary>
    private static string PageContentAndMarks(string path)
    {
        using var doc = new mupdf.PdfDocument(path);
        var page = mupdf.mupdf.pdf_lookup_page_obj(doc, 0);
        using var content = mupdf.mupdf.pdf_load_stream(mupdf.mupdf.pdf_dict_gets(page, "Contents"));
        using var marks = new mupdf.FzBuffer(256);
        using (var output = new mupdf.FzOutput(marks))
        {
            mupdf.mupdf.pdf_print_obj(output,
                mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(page, "Resources"), "Properties"), 0, 1);
            output.fz_close_output();
        }
        return System.Text.Encoding.Latin1.GetString(MuPDF.NET.Utils.BinFromBuffer(content)) + "\n" +
               System.Text.Encoding.Latin1.GetString(MuPDF.NET.Utils.BinFromBuffer(marks));
    }

    [Fact]
    public async Task Font_Coverage_Is_Checked_By_Actually_Drawing_The_Text()
    {
        var dir = NewDir();
        await using var doc = await _engine.OpenAsync(WriteSource(dir), null, CancellationToken.None);
        var found = await doc.GetTextObjectAtAsync(0, 0, 110, 703, CancellationToken.None);

        // Латиница у Helvetica есть.
        Assert.True(await doc.CanFontRenderTextAsync(
            0, found!.ObjectPath, "NEW TEXT", CancellationToken.None));

        // Пробелы рисует любой шрифт.
        Assert.True(await doc.CanFontRenderTextAsync(
            0, found.ObjectPath, "   ", CancellationToken.None));
    }

    [Fact]
    public async Task Replacement_Of_A_Vanished_Object_Fails_Loudly()
    {
        var dir = NewDir();
        var document = await OpenedDocument.OpenAsync(
            _engine, WriteSource(dir), null, CancellationToken.None);
        await using (document)
        {
            document.Session.Apply(new AddOverlayOperation(0,
                new TextObjectReplacement([9999], "НЕВАЖНО")));

            var saved = Path.Combine(dir, "broken.pdf");
            var error = await Assert.ThrowsAsync<PdfEngineException>(() =>
                new SaveService(_engine).SaveCopyAsync(document, saved, CancellationToken.None));
            Assert.Contains("не найден", error.Message);
            // Битый результат не остаётся на диске.
            Assert.False(File.Exists(saved));
        }
    }
}
