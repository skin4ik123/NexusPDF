using System.Globalization;
using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Внешний вид полей, значение которых менялось в этой сессии. Рисует его
/// MuPDF — по значению поля, каким оно хранится, и не всё: в выпадающем
/// списке пишет код пункта, который уходит в данные, вместо его названия,
/// пароль пишет как он набран, а в обычном списке не отмечает выбранную
/// строку. Здесь это доделывается: такое поле MuPDF рисует по тексту,
/// подставленному на время рисования (значение поля остаётся прежним), а в
/// списке под выбранной строкой появляется отметка.
///
/// Строку текста со знаком вне латиницы, греческого и кириллицы («Ł», «№»)
/// MuPDF не пишет сам, а верстает абзацем: без подбора размера и ниже, чем
/// обычный текст. Такая строка ставится так же, как обычная. Абзацем
/// свёрстан и список с таким знаком: строки в нём стоят иначе, чем в
/// обычном, и отметка ставится по ним.
///
/// Вид доводится в самом документе, поэтому экран, файл и бумага показывают
/// одно и то же. Поля, значение которых не меняли, остаются с видом из
/// файла: просмотр документа его не трогает.
/// </summary>
internal sealed partial class MuPdfFormSession
{
    // Поля, значение которых менялось: их вид отныне рисует MuPDF, а не автор файла.
    private readonly HashSet<string> _touched = new(StringComparer.Ordinal);

    // Из них пароли: набранное в них в файл не записывается.
    private readonly HashSet<string> _typedPasswords = new(StringComparer.Ordinal);

    // Вид, доведённый здесь: что показано и каким потоком. Поток другой —
    // значит, MuPDF с тех пор перерисовал поле по-своему.
    private readonly Dictionary<long, (string Shown, byte[] Stream)> _looks = new();

    /// <summary>Поле, которое рисуется заново: что в нём показать и какие записи виджета подменены на время.</summary>
    private sealed class Redraw(PdfAnnot annot, PdfObj obj, bool isList, string? shown)
    {
        public PdfAnnot Annot { get; } = annot;
        public PdfObj Obj { get; } = obj;
        public bool IsList { get; } = isList;
        /// <summary>null — поле рисует MuPDF, без доводки.</summary>
        public string? Shown { get; } = shown;
        public List<(string Key, PdfObj? Own)> Lent { get; } = [];
        /// <summary>Значение поля пишется одной строкой текста.</summary>
        public bool IsLine { get; init; }
        /// <summary>Размер шрифта строки не задан: его подбирают по полю.</summary>
        public bool AnySize { get; init; }
        /// <summary>У поля свой стиль текста (/DS).</summary>
        public bool HasStyle { get; init; }
        /// <summary>Полю на время рисования выдан размер шрифта.</summary>
        public bool IsSized { get; set; }
    }

    /// <summary>
    /// Внешний вид полей страницы — по их текущим значениям. Зовётся везде,
    /// где страницу рисуют или читают её поля, вместо pdf_update_page.
    /// </summary>
    internal void UpdateLooks(PdfPage page)
    {
        mupdf.mupdf.pdf_update_page(page);
        if (_touched.Count == 0)
            return;

        // Все поля страницы, которым нужен другой вид, рисуются одним проходом
        // MuPDF: каждый его проход — это все открытые страницы документа.
        var redrawn = new List<Redraw>();
        try
        {
            var asked = false;
            for (var annot = mupdf.mupdf.pdf_first_widget(page); annot.m_internal != null; annot = mupdf.mupdf.pdf_next_widget(annot))
            {
                var obj = mupdf.mupdf.pdf_annot_obj(annot);
                var kind = MuPdfFormFields.Kind(obj);
                var isSecret = IsPassword(obj);
                var isList = kind == PdfFormFieldKind.ListBox;
                var isLine = IsOneLine(obj, kind);
                if ((!isList && !isSecret && !isLine) || !_touched.Contains(MuPdfFormFields.FullName(obj)))
                    continue;

                var shown = isList ? ChosenLines(obj)
                    : isSecret ? Masked(obj)
                    : kind == PdfFormFieldKind.ComboBox ? ShownText(obj)
                    : null;
                // Строка текста проверяется всегда — и та, что показывает само значение поля.
                var wanted = shown ?? (isLine ? MuPdfFormFields.Value(obj) : null);
                var id = Identity(obj);
                var mine = _looks.TryGetValue(id, out var look) && IsStillDrawn(annot, obj, look.Stream);
                if (wanted == null ? !mine : mine && look.Shown == wanted)
                {
                    if (wanted == null)
                        _looks.Remove(id);
                    continue;
                }

                var redraw = new Redraw(annot, obj, isList, wanted)
                {
                    IsLine = isLine,
                    AnySize = isLine && IsAnySize(obj),
                    HasStyle = mupdf.mupdf.pdf_is_string(mupdf.mupdf.pdf_dict_gets(obj, "DS")) != 0,
                };
                redrawn.Add(redraw);
                if (shown != null && !isList)
                    Lend(redraw, "V", mupdf.mupdf.pdf_new_text_string(shown));
                else if (shown != null)
                    LendOptions(redraw);
                // Строку, которую MuPDF только что нарисовал сам по значению поля, заново не рисуют.
                if (shown == null && isLine && !mine && mupdf.mupdf.pdf_annot_needs_resynthesis(annot) == 0)
                    continue;
                mupdf.mupdf.pdf_annot_request_resynthesis(annot);
                asked = true;
            }
            if (asked)
                mupdf.mupdf.pdf_update_page(page);

            // Выбранная строка списка — в его видимую часть: строки заново.
            var scrolled = false;
            foreach (var list in redrawn)
            {
                if (!list.IsList || list.Shown == null || !ScrollToChosen(list.Annot, list.Obj))
                    continue;
                mupdf.mupdf.pdf_annot_request_resynthesis(list.Annot);
                scrolled = true;
            }
            if (scrolled)
                mupdf.mupdf.pdf_update_page(page);

            // Строке, свёрстанной абзацем, — размер шрифта. Перенесённую на
            // несколько строк точно не измерить: размер уточняется по ней же,
            // уже вставшей в одну.
            for (var round = 0; round < 3; round++)
            {
                var sized = false;
                foreach (var line in redrawn)
                {
                    if (SizeFor(line) is not { } size || !LendSize(line, size))
                        continue;
                    mupdf.mupdf.pdf_annot_request_resynthesis(line.Annot);
                    sized = true;
                }
                if (!sized)
                    break;
                mupdf.mupdf.pdf_update_page(page);
            }
        }
        finally
        {
            foreach (var redraw in redrawn)
            {
                foreach (var (key, own) in redraw.Lent)
                {
                    if (own != null)
                        mupdf.mupdf.pdf_dict_puts(redraw.Obj, key, own);
                    else
                        mupdf.mupdf.pdf_dict_dels(redraw.Obj, key);
                }
            }
        }

        foreach (var redraw in redrawn)
        {
            var id = Identity(redraw.Obj);
            if (redraw.Shown == null)
            {
                _looks.Remove(id);
                continue;
            }
            if (redraw.IsList)
                MarkChosenLines(redraw.Annot, redraw.Obj);
            else if (redraw.IsLine && !redraw.HasStyle)
                RaiseParagraph(redraw.Obj);
            _looks[id] = (redraw.Shown, LookStream(redraw.Obj));
        }
    }

    /// <summary>
    /// Запись виджета — на время рисования. Собственную запись виджет потом
    /// получает обратно; унаследованную от поля она до тех пор заслоняет.
    /// </summary>
    private static void Lend(Redraw redraw, string key, PdfObj value)
    {
        // Выданное повторно заменяет выданное раньше: вернуть надо то, что было до первого раза.
        if (redraw.Lent.All(lent => lent.Key != key))
        {
            var current = mupdf.mupdf.pdf_dict_gets(redraw.Obj, key);
            redraw.Lent.Add((key, MuPdfInterop.IsNull(current) ? null : current));
        }
        mupdf.mupdf.pdf_dict_puts(redraw.Obj, key, value);
    }

    private static bool IsPassword(PdfObj obj) => MuPdfFormFields.IsPassword(obj);

    /// <summary>Пароль звёздочками, по одной на знак; null — поле пусто.</summary>
    private static string? Masked(PdfObj obj)
    {
        var length = MuPdfFormFields.Value(obj).Length;
        return length == 0 ? null : new string('*', length);
    }

    /// <summary>
    /// Что должно быть написано в выпадающем списке, если не его значение;
    /// null — значение и есть то, что видит человек.
    /// </summary>
    private string? ShownText(PdfObj obj)
    {
        var value = MuPdfFormFields.Value(obj);
        // Пока поле правят, в нём набранное: название пункта хранится его кодом.
        var shown = _editing && _focus != null && _focus.Name == MuPdfFormFields.FullName(obj)
            ? _text
            : MuPdfFormFields.ChoiceLabel(obj, value);
        return shown == value ? null : shown;
    }

    /// <summary>Поле всё ещё нарисовано этим потоком (MuPDF его с тех пор не перерисовывал).</summary>
    private static bool IsStillDrawn(PdfAnnot annot, PdfObj obj, byte[] stream) =>
        // Форма с /NeedAppearances: при каждой загрузке страницы MuPDF рисует
        // поле заново, для показа, — поверх вида, записанного в документ.
        mupdf.mupdf.pdf_annot_needs_resynthesis(annot) == 0 && LookStream(obj).AsSpan().SequenceEqual(stream);

    /// <summary>Поток обычного внешнего вида поля (/AP /N).</summary>
    private static byte[] LookStream(PdfObj obj)
    {
        var normal = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(obj, "AP"), "N");
        if (mupdf.mupdf.pdf_is_stream(normal) == 0)
            return [];
        using var buffer = mupdf.mupdf.pdf_load_stream(normal);
        return MuPdfInterop.Bytes(buffer);
    }

    // ----- Строка текста, свёрстанная абзацем -----

    // Доля ширины, которую занимает подогнанная строка: запас, чтобы последнее слово не ушло на вторую строку.
    private const double LineShare = 0.99;

    // Пробел, на котором строка перенесена, не рисуется: его ширина в долях размера шрифта, с запасом.
    private const double SpaceAtBreak = 0.6;

    // На столько размеров шрифта строка абзаца стоит ниже обычной: половина просвета при интервале 1,2.
    private const double ParagraphDrop = 0.1;

    /// <summary>
    /// Поле, значение которого MuPDF пишет одной строкой: текстовое без
    /// переноса строк или выпадающий список. Поле с клетками — тоже: абзац
    /// MuPDF по клеткам не расставляет, он встаёт в такое поле строкой.
    /// </summary>
    private static bool IsOneLine(PdfObj obj, PdfFormFieldKind kind) =>
        kind == PdfFormFieldKind.ComboBox ||
        (kind == PdfFormFieldKind.Text && (mupdf.mupdf.pdf_field_flags(obj) & FieldMultiline) == 0);

    /// <summary>
    /// Строка оформления поля (/DA) — своя, унаследованная или общая для
    /// формы — и место размера шрифта в ней; null — размер в ней не указан.
    /// </summary>
    private (byte[] Text, ContentToken Size)? Appearance(PdfObj obj)
    {
        var entry = mupdf.mupdf.pdf_dict_get_inheritable(obj, MuPdfInterop.Name("DA"));
        if (mupdf.mupdf.pdf_is_string(entry) == 0)
            entry = mupdf.mupdf.pdf_dict_getp(mupdf.mupdf.pdf_trailer(_doc), "Root/AcroForm/DA");
        if (mupdf.mupdf.pdf_is_string(entry) == 0)
            return null;
        var text = mupdf.mupdf.pdf_to_text_string(entry) ?? "";
        if (text.Any(c => c > '~'))
            return null;
        var bytes = Encoding.ASCII.GetBytes(text);
        ContentToken? size = null;
        foreach (var op in PdfContentLexer.Operations(bytes))
        {
            if (op.Operator == "Tf" && op.Operands.Length > 0 && op.Operands[^1].Kind == ContentTokenKind.Number)
                size = op.Operands[^1];
        }
        return size is { } found ? (bytes, found) : null;
    }

    /// <summary>Размер шрифта поля не задан (0): его подбирают по полю.</summary>
    private bool IsAnySize(PdfObj obj) =>
        Appearance(obj) is { } appearance && PdfContentValues.Number(appearance.Text, appearance.Size) == 0;

    /// <summary>Размер шрифта — в строку оформления виджета, на время рисования.</summary>
    private bool LendSize(Redraw line, double size)
    {
        if (Appearance(line.Obj) is not { } appearance)
            return false;
        var (text, at) = appearance;
        var sized = Encoding.ASCII.GetString(text, 0, at.Start) + MuPdfContent.Num(size) +
                    Encoding.ASCII.GetString(text, at.End, text.Length - at.End);
        Lend(line, "DA", mupdf.mupdf.pdf_new_text_string(sized));
        line.IsSized = true;
        return true;
    }

    /// <summary>
    /// Размер шрифта, который нужно выдать полю, чтобы строка, свёрстанная
    /// абзацем, встала в него как обычная; null — выдавать нечего. Обычной
    /// строке без заданного размера MuPDF подбирает его сам: по ширине поля,
    /// но не выше поля. Абзацу — нет: размер по высоте поля, а не вошедшее в
    /// строку уходит на следующую, под рамку.
    /// </summary>
    private static double? SizeFor(Redraw line)
    {
        if (!line.AnySize || ParagraphLook.Read(LookStream(line.Obj)) is not { } paragraph)
            return null;
        // Свой стиль поля задаёт размер сам. MuPDF остаётся его назвать:
        // по нему он ставит строку посередине поля, а не знает размера —
        // ставит её у нижнего края.
        if (line.HasStyle)
            return !line.IsSized && paragraph.Size > 0 ? paragraph.Size : null;
        if (LineExtent(line.Annot) is not { } text)
            return null;
        // Поля MuPDF те же, что у обычной строки, но переносит абзац на рамку раньше.
        var border = mupdf.mupdf.pdf_annot_border_width(line.Annot);
        var fitted = Math.Min((text.Along - 6 * border) * LineShare * text.Size / text.Length, text.Across - 4 * border);
        return fitted > 0 && Math.Abs(fitted - text.Size) > Math.Max(0.02, text.Size * 0.005) ? fitted : null;
    }

    /// <summary>
    /// Текст вида, вытянутый в одну строку: его длина и размер шрифта, а ещё
    /// размеры поля вдоль строки и поперёк. Всё — в пространстве страницы
    /// MuPDF: повёрнуто может быть и поле, и страница.
    /// </summary>
    private static (double Length, double Size, double Along, double Across)? LineExtent(PdfAnnot annot)
    {
        if (LookLines(annot) is not { } look)
            return null;
        var (dx, dy, size, lines) = look;
        var length = (lines.Count - 1) * size * SpaceAtBreak;
        foreach (var line in lines)
        {
            double from = double.MaxValue, to = double.MinValue;
            foreach (var c in line)
            {
                double start = c.LlX * dx + c.LlY * dy, end = c.LrX * dx + c.LrY * dy;
                (from, to) = (Math.Min(from, Math.Min(start, end)), Math.Max(to, Math.Max(start, end)));
            }
            length += to - from;
        }
        if (length <= 0)
            return null;
        using var box = mupdf.mupdf.pdf_bound_annot(annot);
        double w = box.x1 - box.x0, h = box.y1 - box.y0;
        return (length, size, Math.Abs(dx) * w + Math.Abs(dy) * h, Math.Abs(dy) * w + Math.Abs(dx) * h);
    }

    /// <summary>
    /// Знаки вида по строкам, как они нарисованы: направление строки,
    /// наибольший размер шрифта и строки по порядку. Строки абзаца идут одна
    /// под другой: новая начинается там, где знак встал на другую высоту.
    /// </summary>
    private static (double Dx, double Dy, double Size, List<List<LookChar>> Lines)? LookLines(PdfAnnot annot)
    {
        var chars = LookChars(annot);
        // Направление строки — по первому знаку, у которого есть ширина.
        double dx = 0, dy = 0;
        foreach (var c in chars)
        {
            var width = Math.Sqrt((c.LrX - c.LlX) * (c.LrX - c.LlX) + (c.LrY - c.LlY) * (c.LrY - c.LlY));
            if (width < 0.01)
                continue;
            (dx, dy) = ((c.LrX - c.LlX) / width, (c.LrY - c.LlY) / width);
            break;
        }
        if (dx == 0 && dy == 0)
            return null;
        var size = chars.Max(c => c.Size);
        if (size <= 0)
            return null;

        var lines = new List<List<LookChar>>();
        double level = 0;
        foreach (var c in chars)
        {
            var height = c.LlY * dx - c.LlX * dy;
            if (lines.Count == 0 || Math.Abs(height - level) > size / 2)
            {
                lines.Add([]);
                level = height;
            }
            lines[^1].Add(c);
        }
        return (dx, dy, size, lines);
    }

    // Знак, которого MuPDF не опознал: так он отдаёт слитные знаки письма, где буквы соединяются.
    private const int UnknownChar = 0xFFFD;

    /// <summary>
    /// Число букв в каждой нарисованной строке, сверху вниз; null — среди
    /// знаков есть неопознанный, и по буквам строки не сосчитать.
    /// </summary>
    private static List<int>? LineLetters(PdfAnnot annot)
    {
        if (LookLines(annot) is not { } look)
            return null;
        var result = new List<int>(look.Lines.Count);
        var runes = new List<Rune>();
        foreach (var line in look.Lines)
        {
            runes.Clear();
            foreach (var c in line)
            {
                if (c.Code == UnknownChar || !Rune.TryCreate(c.Code, out var rune))
                    return null;
                runes.Add(rune);
            }
            result.Add(Letters(runes));
        }
        return result;
    }

    /// <summary>
    /// Число букв текста — мера, одна и та же для названия пункта и для того,
    /// что по нему нарисовано. Пробелы не в счёт: на переносе строки пробел не
    /// рисуется. Не в счёт и знаки над буквой и под ней: с буквой они могут
    /// быть слиты в один знак, а могут стоять отдельно. Слитные «fi», «fl» и
    /// им подобные MuPDF рисует одним знаком, а отдаёт по буквам.
    /// </summary>
    private static int Letters(IEnumerable<Rune> text)
    {
        var count = 0;
        foreach (var rune in text)
        {
            if (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is
                    UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or
                    UnicodeCategory.EnclosingMark or UnicodeCategory.Format or UnicodeCategory.Control)
                continue;
            count += rune.Value switch
            {
                0xFB03 or 0xFB04 => 3,
                >= 0xFB00 and <= 0xFB06 => 2,
                _ => 1,
            };
        }
        return count;
    }

    /// <summary>Матрица с перевёрнутой осью y и без поворота: 1 0 0 −1 и сдвиг.</summary>
    private static bool IsFlip(byte[] stream, ContentOperation op)
    {
        return op.Operands.Length == 6 && Is(0, 1) && Is(1, 0) && Is(2, 0) && Is(3, -1);

        bool Is(int operand, double value) =>
            Math.Abs(PdfContentValues.Number(stream, op.Operands[operand]) - value) < 1e-6;
    }

    /// <summary>
    /// Строку абзаца MuPDF ставит ниже обычной строки того же размера: у
    /// абзаца над строкой просвет. Буквы с хвостами при подобранном размере
    /// уходили бы под рамку, а текст прыгал бы вниз, стоит набрать в нём
    /// «№». Строка поднимается на место обычной.
    /// </summary>
    private void RaiseParagraph(PdfObj obj)
    {
        var normal = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(obj, "AP"), "N");
        if (mupdf.mupdf.pdf_is_stream(normal) == 0)
            return;
        var stream = LookStream(obj);
        if (ParagraphLook.Read(stream) is not { Size: > 0 } paragraph)
            return;
        // Ось y абзаца смотрит вниз: вверх — в минус.
        var shift = Encoding.ASCII.GetBytes($"\n1 0 0 1 0 {MuPdfContent.Num(-paragraph.Size * ParagraphDrop)} cm");
        var raised = new byte[stream.Length + shift.Length];
        stream.AsSpan(0, paragraph.After).CopyTo(raised);
        shift.CopyTo(raised.AsSpan(paragraph.After));
        stream.AsSpan(paragraph.After).CopyTo(raised.AsSpan(paragraph.After + shift.Length));
        WriteLook(normal, raised);
    }

    /// <summary>Новое содержимое — в поток внешнего вида.</summary>
    private void WriteLook(PdfObj normal, byte[] stream)
    {
        mupdf.mupdf.pdf_dict_dels(normal, "Filter");
        mupdf.mupdf.pdf_dict_dels(normal, "DecodeParms");
        using var buffer = MuPdfInterop.Buffer(stream);
        mupdf.mupdf.pdf_update_stream(_doc, normal, buffer, 0);
    }

    /// <summary>
    /// Вид поля, текст которого MuPDF сверстал абзацем, а не написал строкой
    /// сам: так он поступает с текстом, где есть знак вне латиницы,
    /// греческого и кириллицы, и с полем со своим стилем. Такой вид
    /// начинается переворотом оси y, за ним — отсечение и текст.
    /// </summary>
    /// <param name="After">Место в потоке сразу за переворотом.</param>
    /// <param name="Size">Размер шрифта, которым текст начинается.</param>
    private readonly record struct ParagraphLook(int After, double Size)
    {
        public static ParagraphLook? Read(byte[] stream)
        {
            var after = -1;
            foreach (var op in PdfContentLexer.Operations(stream))
            {
                if (after >= 0)
                {
                    if (op.Operator == "Tf" && op.Operands.Length == 2)
                        return new ParagraphLook(after, PdfContentValues.Number(stream, op.Operands[1]));
                    continue;
                }
                // Обычная строка — текст без переворота.
                if (op.Operator == "BT")
                    return null;
                if (op.Operator == "cm" && IsFlip(stream, op))
                    after = op.End;
            }
            return null;
        }
    }

    // ----- Список: отметка выбранных строк -----

    // Цвет отметки выбранной строки — тот же, что у Acrobat.
    private const string ChosenLineColour = "0.6 0.757 0.855 rg";

    /// <summary>Выбранные строки списка одной строкой; null — ничего не выбрано.</summary>
    private static string? ChosenLines(PdfObj obj)
    {
        var chosen = MuPdfFormFields.SelectedOptions(obj);
        return chosen.Count == 0 ? null : string.Join(",", chosen);
    }

    /// <summary>
    /// MuPDF берёт пункты списка только из самого виджета: у поля из
    /// нескольких виджетов они записаны у родителя, и список вышел бы пустым.
    /// </summary>
    private static void LendOptions(Redraw redraw)
    {
        if (!MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(redraw.Obj, "Opt")))
            return;
        var inherited = mupdf.mupdf.pdf_dict_get_inheritable(redraw.Obj, mupdf.mupdf.pdf_new_name("Opt"));
        if (mupdf.mupdf.pdf_is_array(inherited) != 0)
            Lend(redraw, "Opt", inherited);
    }

    /// <summary>Номер верхней показанной строки списка (/TI).</summary>
    private static int TopLine(PdfObj obj) =>
        Math.Max(0, mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_dict_gets(obj, "TI")));

    /// <summary>
    /// Первая выбранная строка — в видимую часть списка, если она вне её.
    /// </summary>
    /// <returns>true — верхняя строка списка сменилась, его нужно нарисовать заново.</returns>
    private static bool ScrollToChosen(PdfAnnot annot, PdfObj obj)
    {
        var chosen = MuPdfFormFields.SelectedOptions(obj);
        if (chosen.Count == 0)
            return false;
        var top = TopLine(obj);
        var first = chosen[0];
        var newTop = first;
        if (first >= top)
        {
            var layout = ReadList(annot, obj);
            var lines = layout?.Split(MuPdfFormFields.OptionLabels(obj).Skip(top).ToList());
            if (layout == null || lines == null)
                return false;
            // Пункт, до которого MuPDF список не дорисовал, заведомо не виден.
            if (first - top < lines.Count)
            {
                var (from, to) = lines[first - top];
                if (layout.IsVisible(from, to))
                    return false;
            }
            // Выбранная строка — последней из тех, что видны целиком.
            newTop = first - layout.VisibleLines + 1;
            if (newTop <= top)
                return false;
        }
        mupdf.mupdf.pdf_dict_puts(obj, "TI", mupdf.mupdf.pdf_new_int(newTop));
        return true;
    }

    /// <summary>Отметка под выбранными строками — в только что нарисованный вид списка.</summary>
    private void MarkChosenLines(PdfAnnot annot, PdfObj obj)
    {
        var normal = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(obj, "AP"), "N");
        if (mupdf.mupdf.pdf_is_stream(normal) == 0)
            return;
        var stream = LookStream(obj);
        var top = TopLine(obj);
        // Вид, которого здесь не разобрать (письмо, где буквы соединяются), остаётся без отметки.
        var layout = ReadList(annot, obj);
        var lines = layout?.Split(MuPdfFormFields.OptionLabels(obj).Skip(top).ToList());
        if (layout == null || lines == null)
            return;

        var marks = new StringBuilder();
        foreach (var option in MuPdfFormFields.SelectedOptions(obj))
        {
            if (option < top || option - top >= lines.Count)
                continue;
            var (from, to) = lines[option - top];
            var (bottom, height) = layout.Band(from, to);
            marks.Append("q ").Append(ChosenLineColour).Append(' ')
                .Append(MuPdfContent.Num(layout.ClipX)).Append(' ').Append(MuPdfContent.Num(bottom)).Append(' ')
                .Append(MuPdfContent.Num(layout.ClipWidth)).Append(' ').Append(MuPdfContent.Num(height))
                .Append(" re f Q\n");
        }
        if (marks.Length == 0)
            return;

        var marked = new byte[stream.Length + marks.Length];
        stream.AsSpan(0, layout.TextStart).CopyTo(marked);
        Encoding.ASCII.GetBytes(marks.ToString(), marked.AsSpan(layout.TextStart));
        stream.AsSpan(layout.TextStart).CopyTo(marked.AsSpan(layout.TextStart + marks.Length));
        WriteLook(normal, marked);
    }

    /// <summary>Строки нарисованного списка; null — такого вида здесь не разобрать.</summary>
    private static ListLayout? ReadList(PdfAnnot annot, PdfObj obj)
    {
        var stream = LookStream(obj);
        if (ListLayout.Read(stream) is { } layout)
            return layout;
        // Абзац: где стоят строки, говорит поток, а сколько в них букв — текст,
        // каким его отдаёт MuPDF (в потоке буквы записаны номерами знаков шрифта).
        return ParagraphLook.Read(stream) != null && LineLetters(annot) is { } letters
            ? ListLayout.ReadParagraph(stream, letters)
            : null;
    }

    /// <summary>
    /// Строки списка во внешнем виде, который нарисовал MuPDF: рамка
    /// отсечения, затем один текстовый объект, где каждая строка — сдвиг Td
    /// и её текст.
    /// </summary>
    /// <param name="TextStart">Место в потоке, куда встают отметки: перед текстом.</param>
    /// <param name="Lines">
    /// Строки сверху вниз: базовая линия, высота строки и число знаков (у
    /// абзаца — букв, см. <see cref="Letters"/>).
    /// </param>
    /// <param name="IsParagraph">Список свёрстан абзацем.</param>
    /// <param name="IsCut">Строки дошли до края абзаца: пункты дальше MuPDF не нарисовал.</param>
    private sealed record ListLayout(
        int TextStart, double ClipX, double ClipY, double ClipWidth, double ClipHeight,
        List<(double Baseline, double Height, int Glyphs)> Lines, bool IsParagraph = false, bool IsCut = false)
    {
        // Полоса строки: от нижних выносных элементов букв до просвета над прописными.
        private const double BelowBaseline = 0.22;

        // Абзац: строки идут через 1,2 размера шрифта, базовая линия — на 0,9
        // размера ниже верха строки, то есть на четверть строки выше её низа.
        private const double ParagraphLine = 1.2;
        private const double ParagraphBaseline = 0.9;
        private const double BelowParagraphBaseline = 0.25;

        public static ListLayout? Read(byte[] stream)
        {
            var textStart = -1;
            var inText = false;
            var placed = false;
            double y = 0;
            (double X, double Y, double W, double H)? clip = null;
            ContentOperation? previous = null;
            var lines = new List<(double Baseline, double Height, int Glyphs)>();
            foreach (var op in PdfContentLexer.Operations(stream))
            {
                if (!inText)
                {
                    if (op.Operator == "W" && previous is { Operator: "re", Operands.Length: 4 } box)
                    {
                        clip = (PdfContentValues.Number(stream, box.Operands[0]), PdfContentValues.Number(stream, box.Operands[1]),
                            PdfContentValues.Number(stream, box.Operands[2]), PdfContentValues.Number(stream, box.Operands[3]));
                    }
                    else if (op.Operator == "BT")
                    {
                        if (textStart >= 0)
                            return null;
                        textStart = op.Start;
                        inText = true;
                    }
                    previous = op;
                    continue;
                }
                switch (op.Operator)
                {
                    case "Td" when op.Operands.Length == 2:
                        var dy = PdfContentValues.Number(stream, op.Operands[1]);
                        if (!placed)
                        {
                            y = dy;
                            placed = true;
                        }
                        else
                        {
                            y += dy;
                            lines.Add((y, -dy, 0));
                        }
                        break;
                    case "Tj" when op.Operands.Length == 1 && lines.Count > 0:
                        var text = op.Operands[0];
                        var bytes = PdfContentValues.StringBytes(stream, text).Length;
                        // Шрифты для иероглифов пишутся кодами по два байта.
                        var glyphs = text.Kind == ContentTokenKind.HexString ? bytes / 2 : bytes;
                        lines[^1] = (lines[^1].Baseline, lines[^1].Height, lines[^1].Glyphs + glyphs);
                        break;
                    case "Tf" or "g" or "rg" or "k":
                        break;
                    case "ET":
                        inText = false;
                        break;
                    default:
                        return null;
                }
            }
            if (textStart < 0 || inText || clip is not { } c || lines.Any(l => l.Height <= 0))
                return null;
            return new ListLayout(textStart, c.X, c.Y, c.W, c.H, lines);
        }

        /// <summary>
        /// Список, свёрстанный абзацем: рамка отсечения, переворот оси y,
        /// рамка самого абзаца и текст, где строка начинается с Tm или со
        /// сдвига Td. Пустой пункт — строка, в которой ничего не нарисовано.
        /// </summary>
        /// <param name="letters">Число букв в каждой нарисованной строке, сверху вниз.</param>
        public static ListLayout? ReadParagraph(byte[] stream, IReadOnlyList<int> letters)
        {
            var flipStart = -1;
            double flipHeight = 0, size = 0, y = double.NaN;
            bool inText = false, hadText = false;
            (double X, double Y, double W, double H)? clip = null, paragraph = null;
            ContentOperation? previous = null;
            // Базовые линии нарисованных строк от верха вида: ось y абзаца смотрит вниз.
            var drawn = new List<double>();
            foreach (var op in PdfContentLexer.Operations(stream))
            {
                if (!inText)
                {
                    if (op.Operator == "W" && previous is { Operator: "re", Operands.Length: 4 } box)
                    {
                        var rect = (PdfContentValues.Number(stream, box.Operands[0]), PdfContentValues.Number(stream, box.Operands[1]),
                            PdfContentValues.Number(stream, box.Operands[2]), PdfContentValues.Number(stream, box.Operands[3]));
                        if (flipStart < 0)
                            clip ??= rect;
                        else
                            paragraph ??= rect;
                    }
                    else if (op.Operator == "cm")
                    {
                        if (flipStart >= 0 || !IsFlip(stream, op))
                            return null;
                        flipStart = op.Start;
                        flipHeight = PdfContentValues.Number(stream, op.Operands[5]);
                    }
                    else if (op.Operator == "BT")
                    {
                        if (hadText || flipStart < 0)
                            return null;
                        hadText = inText = true;
                    }
                    previous = op;
                    continue;
                }
                switch (op.Operator)
                {
                    case "Tf" when op.Operands.Length == 2:
                        if (size == 0)
                            size = PdfContentValues.Number(stream, op.Operands[1]);
                        break;
                    case "Tm" when IsFlip(stream, op):
                        y = PdfContentValues.Number(stream, op.Operands[5]);
                        break;
                    case "Td" when op.Operands.Length == 2:
                        y -= PdfContentValues.Number(stream, op.Operands[1]);
                        break;
                    case "TJ" or "Tj":
                        if (double.IsNaN(y) || (drawn.Count > 0 && y < drawn[^1] - 0.01))
                            return null;
                        // Другой шрифт посреди строки — тот же текст на той же высоте.
                        if (drawn.Count == 0 || y > drawn[^1] + 0.01)
                            drawn.Add(y);
                        break;
                    case "g" or "rg" or "k" or "Tr":
                        break;
                    case "ET":
                        inText = false;
                        break;
                    default:
                        return null;
                }
            }
            if (!hadText || inText || clip is not { } c || paragraph is not { } p || size <= 0 ||
                drawn.Count == 0 || drawn.Count != letters.Count)
                return null;

            var height = size * ParagraphLine;
            var first = p.Y + size * ParagraphBaseline;
            var lines = new List<(double Baseline, double Height, int Glyphs)>();
            for (var i = 0; i < drawn.Count; i++)
            {
                var place = (drawn[i] - first) / height;
                var index = (int)Math.Round(place);
                // Строка стоит не там, где ей быть при обычном шаге строк: у абзаца свой шаг.
                if (Math.Abs(place - index) > 0.02 || index < lines.Count || index > lines.Count + 1000)
                    return null;
                while (lines.Count < index)
                    lines.Add((flipHeight - (first + lines.Count * height), height, 0));
                lines.Add((flipHeight - drawn[i], height, letters[i]));
            }
            // Ещё одна строка в абзац уже не встала бы (с запасом на округление).
            var isCut = (lines.Count + 1.05) * height > p.H;
            return new ListLayout(flipStart, c.X, c.Y, c.W, c.H, lines, IsParagraph: true, IsCut: isCut);
        }

        /// <summary>
        /// Строки каждого пункта (длинный пункт MuPDF переносит на несколько
        /// строк): первая и последняя. null — строки не сошлись с пунктами.
        /// Пунктов в ответе меньше, чем названий, если список нарисован не весь.
        /// </summary>
        public List<(int From, int To)>? Split(IReadOnlyList<string> labels)
        {
            var result = new List<(int, int)>(labels.Count);
            var line = 0;
            foreach (var label in labels)
            {
                var expected = IsParagraph ? Letters(label.EnumerateRunes()) : label.EnumerateRunes().Count();
                if (line >= Lines.Count)
                {
                    // Абзац MuPDF обрывает немного ниже рамки поля. Не рисует он
                    // и пустую строку в самом конце.
                    if (IsCut || (IsParagraph && expected == 0))
                        continue;
                    return null;
                }
                var from = line;
                var glyphs = Lines[line++].Glyphs;
                while (glyphs < expected && line < Lines.Count)
                {
                    // Перенесённый пункт абзаца пустых строк не содержит.
                    if (IsParagraph && Lines[line].Glyphs == 0)
                        return null;
                    glyphs += Lines[line++].Glyphs;
                }
                // Последний из нарисованных пунктов абзаца может быть оборван.
                if (glyphs != expected && !(IsCut && glyphs < expected && line == Lines.Count))
                    return null;
                result.Add((from, line - 1));
            }
            return line == Lines.Count ? result : null;
        }

        /// <summary>Полоса под строками пункта: низ и высота.</summary>
        public (double Bottom, double Height) Band(int from, int to)
        {
            var below = IsParagraph ? BelowParagraphBaseline : BelowBaseline;
            var bottom = Lines[to].Baseline - below * Lines[to].Height;
            var top = Lines[from].Baseline + (1 - below) * Lines[from].Height;
            return (bottom, top - bottom);
        }

        /// <summary>Строки пункта видны целиком.</summary>
        public bool IsVisible(int from, int to)
        {
            var (bottom, height) = Band(from, to);
            return bottom >= ClipY - 0.5 && bottom + height <= ClipY + ClipHeight + 0.5;
        }

        /// <summary>Сколько строк сверху видны целиком.</summary>
        public int VisibleLines
        {
            get
            {
                var count = 0;
                while (count < Lines.Count && IsVisible(count, count))
                    count++;
                return Math.Max(1, count);
            }
        }
    }
}
