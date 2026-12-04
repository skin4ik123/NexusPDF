using System.Text;
using mupdf;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Шрифты, которыми MuPDF пишет кириллицу и греческий, когда сам рисует вид
/// поля формы или надписи, — в файл вместе с самим шрифтом.
///
/// Для таких букв MuPDF заводит шрифт «Helvetica с другим набором букв» — и
/// только: самого шрифта в файле нет, а буквы названы именами, которых нет ни
/// в одном шрифте («Acyrillic», «Omegagreek»). MuPDF эти имена понимает и
/// рисует своим встроенным шрифтом; другая программа берёт шрифт свой и части
/// букв по таким именам в нём не находит: вместо «Привет» в поле « ривет».
///
/// Такому шрифту здесь прикладывается та самая программа, которой его рисует
/// MuPDF, а буквы получают имена, под которыми они в ней лежат. У MuPDF
/// картинка остаётся той же точка в точку, у остальных становится такой же.
///
/// Делается это в документе, уходящем в файл, перед самой записью, и только
/// с тем, что создано или изменено после его открытия: шрифты, пришедшие с
/// файлом и не тронутые, остаются какими были (просмотр всего документа при
/// каждой записи удваивал её время на больших формах).
/// </summary>
internal static class MuPdfLookFonts
{
    // Наборы букв простого шрифта у MuPDF (pdf_add_simple_font).
    private const int GreekSet = 1, CyrillicSet = 2;

    // Признаки шрифта в его описании (/Flags).
    private const int FixedPitch = 1, Serif = 2, Symbolic = 4, Nonsymbolic = 32;

    /// <summary>Встроенный шрифт MuPDF, приложенный к документу.</summary>
    /// <param name="Name">Имя шрифта, записанное в его программе.</param>
    private sealed record Program(FzFont Font, string Name, PdfObj Descriptor);

    /// <summary>
    /// Наборы букв, которые MuPDF даёт таким шрифтам, — как он их записывает
    /// (спрашиваются у него самого). По набору шрифт MuPDF отличается от
    /// любого другого шрифта без программы: чужие шрифты не трогаются.
    /// Сбой при вычислении не запоминается — следующая запись спросит заново.
    /// </summary>
    private static readonly Lazy<HashSet<string>> OwnLetterSets = new(() =>
    {
        using var scratch = mupdf.mupdf.pdf_create_document();
        using var font = mupdf.mupdf.fz_new_base14_font("Helvetica");
        return new[] { GreekSet, CyrillicSet }
            .Select(set => Written(mupdf.mupdf.pdf_dict_getp(
                mupdf.mupdf.pdf_add_simple_font(scratch, font, set), "Encoding/Differences")))
            .ToHashSet(StringComparer.Ordinal);
    }, LazyThreadSafetyMode.PublicationOnly);

    public static void Embed(PdfDocument doc)
    {
        // Документ, чинившийся при открытии, учёта своих изменений не ведёт
        // (его таблица объектов собрана заново): в нём просматривается всё.
        var everything = mupdf.mupdf.pdf_was_repaired(doc) != 0;
        if (!everything && mupdf.mupdf.pdf_count_unsaved_versions(doc) == 0)
            return;

        var seen = new HashSet<int>();
        var programs = new Dictionary<string, Program?>(StringComparer.Ordinal);
        try
        {
            // Шрифт ищется там, где им пишут, — в ресурсах страниц и рисунков:
            // заведённый, но оставшийся без текста шрифт в файл не тянется.
            var length = mupdf.mupdf.pdf_xref_len(doc);
            for (var num = 1; num < length; num++)
            {
                if (!IsOurs(num) || mupdf.mupdf.pdf_object_exists(doc, num) == 0)
                    continue;
                // Обёртки объектов освобождаются сразу: в новом документе объектов десятки тысяч.
                using var holder = Loaded(doc, num);
                using var fonts = mupdf.mupdf.pdf_dict_getp(holder, "Resources/Font");
                var count = mupdf.mupdf.pdf_is_dict(fonts) != 0 ? mupdf.mupdf.pdf_dict_len(fonts) : 0;
                for (var i = 0; i < count; i++)
                {
                    var font = mupdf.mupdf.pdf_dict_get_val(fonts, i);
                    if (mupdf.mupdf.pdf_is_indirect(font) == 0)
                        continue;
                    var fontNum = mupdf.mupdf.pdf_to_num(font);
                    if (seen.Add(fontNum) && IsOurs(fontNum))
                        Complete(doc, font, programs);
                }
            }

            bool IsOurs(int num) => everything || mupdf.mupdf.pdf_xref_is_incremental(doc, num) != 0;
        }
        finally
        {
            foreach (var program in programs.Values)
                program?.Font.Dispose();
        }
    }

    /// <summary>Объект документа; нечитаемый — пустой: запись потом обойдётся с ним по-своему.</summary>
    private static PdfObj Loaded(PdfDocument doc, int num)
    {
        try
        {
            return mupdf.mupdf.pdf_load_object(doc, num);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new PdfObj();
        }
    }

    /// <summary>Шрифту MuPDF без программы — программа и имена букв из неё; любой другой шрифт остаётся как есть.</summary>
    private static void Complete(PdfDocument doc, PdfObj font, Dictionary<string, Program?> programs)
    {
        if (MuPdfInterop.NameOf(font, "Subtype") != "Type1" ||
            !MuPdfInterop.IsNull(MuPdfInterop.Get(font, "FontDescriptor")))
            return;
        var letters = mupdf.mupdf.pdf_dict_getp(font, "Encoding/Differences");
        if (mupdf.mupdf.pdf_is_array(letters) == 0 || !OwnLetterSets.Value.Contains(Written(letters)))
            return;

        var name = MuPdfInterop.NameOf(font, "BaseFont");
        if (!programs.TryGetValue(name, out var program))
            programs[name] = program = Attach(doc, name);
        if (program == null)
            return;

        // Буква ищется так же, как MuPDF искал её, считая ширины; та, которой
        // в шрифте нет, так и остаётся пустым местом.
        var count = mupdf.mupdf.pdf_array_len(letters);
        for (var i = 0; i < count; i++)
        {
            var letter = mupdf.mupdf.pdf_array_get(letters, i);
            if (mupdf.mupdf.pdf_is_name(letter) == 0)
                continue;
            var glyph = program.Font.fz_encode_character_by_glyph_name(mupdf.mupdf.pdf_to_name(letter));
            mupdf.mupdf.pdf_array_put(letters, i,
                mupdf.mupdf.pdf_new_name(glyph > 0 ? program.Font.fz_get_glyph_name2(glyph) : ".notdef"));
        }
        mupdf.mupdf.pdf_dict_puts(font, "BaseFont", mupdf.mupdf.pdf_new_name(program.Name));
        mupdf.mupdf.pdf_dict_puts(font, "FontDescriptor", program.Descriptor);
    }

    /// <summary>
    /// Встроенный шрифт MuPDF — в документ: программа шрифта и его описание,
    /// общие для всех наборов букв этого шрифта.
    /// </summary>
    /// <returns>null — такого встроенного шрифта нет или его программа не в формате CFF.</returns>
    private static Program? Attach(PdfDocument doc, string baseName)
    {
        FzFont font;
        try
        {
            font = mupdf.mupdf.fz_new_base14_font(baseName);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }

        var held = font.m_internal.buffer;
        byte[] program;
        using (var copy = mupdf.mupdf.fz_new_buffer_from_copied_data(held.data, held.len))
            program = MuPdfInterop.Bytes(copy);
        if (CffName(program) is not { } name)
        {
            font.Dispose();
            return null;
        }

        var file = mupdf.mupdf.pdf_new_dict(doc, 3);
        mupdf.mupdf.pdf_dict_puts(file, "Subtype", mupdf.mupdf.pdf_new_name("Type1C"));

        var isSymbolic = baseName is "Symbol" or "ZapfDingbats";
        var flags = isSymbolic ? Symbolic : Nonsymbolic;
        if (font.fz_font_is_monospaced() != 0) flags |= FixedPitch;
        if (font.fz_font_is_serif() != 0) flags |= Serif;

        var box = font.fz_font_bbox();
        var bounds = mupdf.mupdf.pdf_new_array(doc, 4);
        foreach (var edge in new[] { box.x0, box.y0, box.x1, box.y1 })
            mupdf.mupdf.pdf_array_push(bounds, Thousandths(edge));

        // Высота прописных — по букве «H»; у шрифта значков её нет.
        var capital = font.fz_encode_character('H');
        var capitalHeight = capital > 0 && !isSymbolic
            ? font.fz_bound_glyph(capital, new FzMatrix()).y1
            : font.fz_font_ascender();

        var descriptor = mupdf.mupdf.pdf_new_dict(doc, 10);
        mupdf.mupdf.pdf_dict_puts(descriptor, "Type", mupdf.mupdf.pdf_new_name("FontDescriptor"));
        mupdf.mupdf.pdf_dict_puts(descriptor, "FontName", mupdf.mupdf.pdf_new_name(name));
        mupdf.mupdf.pdf_dict_puts(descriptor, "Flags", mupdf.mupdf.pdf_new_int(flags));
        mupdf.mupdf.pdf_dict_puts(descriptor, "FontBBox", bounds);
        mupdf.mupdf.pdf_dict_puts(descriptor, "ItalicAngle", mupdf.mupdf.pdf_new_int(0));
        mupdf.mupdf.pdf_dict_puts(descriptor, "Ascent", Thousandths(font.fz_font_ascender()));
        mupdf.mupdf.pdf_dict_puts(descriptor, "Descent", Thousandths(font.fz_font_descender()));
        mupdf.mupdf.pdf_dict_puts(descriptor, "CapHeight", Thousandths(capitalHeight));
        // Толщины штриха в самом шрифте нет под рукой: значение условное, как у MuPDF.
        mupdf.mupdf.pdf_dict_puts(descriptor, "StemV", mupdf.mupdf.pdf_new_int(80));
        mupdf.mupdf.pdf_dict_puts(descriptor, "FontFile3", MuPdfContent.AddFlateStream(doc, file, program));
        return new Program(font, name, mupdf.mupdf.pdf_add_object(doc, descriptor));

        static PdfObj Thousandths(float em) => mupdf.mupdf.pdf_new_int((long)Math.Round(em * 1000.0));
    }

    /// <summary>Имя шрифта из его программы в формате CFF; null — программа в другом формате.</summary>
    private static string? CffName(byte[] cff)
    {
        // Заголовок: версия 1.x, длина заголовка, размер смещений; сразу за
        // ним — список имён шрифтов программы (у простого шрифта оно одно).
        if (cff.Length < 4 || cff[0] != 1)
            return null;
        var index = cff[2];
        if (index + 3 > cff.Length)
            return null;
        var count = (cff[index] << 8) | cff[index + 1];
        var size = cff[index + 2];
        if (count < 1 || size is < 1 or > 4)
            return null;

        // Смещения считаются от байта перед первым именем.
        var offsets = index + 3;
        var origin = offsets + (count + 1) * size - 1;
        if (origin >= cff.Length)
            return null;
        int start = origin + Offset(0), end = origin + Offset(1);
        if (start <= origin || end <= start || end > cff.Length || end - start > 127)
            return null;
        var name = Encoding.ASCII.GetString(cff, start, end - start);
        return name.All(c => c is > ' ' and <= '~' && !"[](){}<>/%".Contains(c)) ? name : null;

        int Offset(int n)
        {
            var value = 0;
            for (var i = 0; i < size; i++)
                value = (value << 8) | cff[offsets + n * size + i];
            return value;
        }
    }

    /// <summary>Набор букв шрифта (/Differences) одной строкой: числа и имена подряд.</summary>
    private static string Written(PdfObj letters)
    {
        var text = new StringBuilder();
        var count = mupdf.mupdf.pdf_array_len(letters);
        for (var i = 0; i < count; i++)
        {
            var item = mupdf.mupdf.pdf_array_get(letters, i);
            if (mupdf.mupdf.pdf_is_name(item) != 0)
                text.Append('/').Append(mupdf.mupdf.pdf_to_name(item));
            else
                text.Append(' ').Append(mupdf.mupdf.pdf_to_int(item));
        }
        return text.ToString();
    }
}
