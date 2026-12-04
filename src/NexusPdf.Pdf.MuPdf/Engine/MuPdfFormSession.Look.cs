using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Внешний вид списков и полей-паролей, значение которых менялось в этой
/// сессии. Рисует его MuPDF — по значению поля, каким оно хранится, и не
/// всё: в выпадающем списке пишет код пункта, который уходит в данные,
/// вместо его названия, пароль пишет как он набран, а в обычном списке не
/// отмечает выбранную строку. Здесь это доделывается: такое поле MuPDF
/// рисует по тексту, подставленному на время рисования (значение поля
/// остаётся прежним), а в списке под выбранной строкой появляется отметка.
///
/// Вид доводится в самом документе, поэтому экран, файл и бумага показывают
/// одно и то же. Поля, значение которых не меняли, остаются с видом из
/// файла: просмотр документа его не трогает.
/// </summary>
internal sealed partial class MuPdfFormSession
{
    // Списки и пароли, значение которых менялось: их вид отныне рисует MuPDF, а не автор файла.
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
            for (var annot = mupdf.mupdf.pdf_first_widget(page); annot.m_internal != null; annot = mupdf.mupdf.pdf_next_widget(annot))
            {
                var obj = mupdf.mupdf.pdf_annot_obj(annot);
                var kind = MuPdfFormFields.Kind(obj);
                var isSecret = IsPassword(obj);
                if ((kind is not (PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox) && !isSecret) ||
                    !_touched.Contains(MuPdfFormFields.FullName(obj)))
                    continue;

                var isList = kind == PdfFormFieldKind.ListBox;
                var wanted = isList ? ChosenLines(obj) : isSecret ? Masked(obj) : ShownText(obj);
                var id = Identity(obj);
                var mine = _looks.TryGetValue(id, out var look) && IsStillDrawn(annot, obj, look.Stream);
                if (wanted == null ? !mine : mine && look.Shown == wanted)
                {
                    if (wanted == null)
                        _looks.Remove(id);
                    continue;
                }

                var redraw = new Redraw(annot, obj, isList, wanted);
                redrawn.Add(redraw);
                if (wanted != null && !isList)
                    Lend(redraw, "V", mupdf.mupdf.pdf_new_text_string(wanted));
                else if (wanted != null)
                    LendOptions(redraw);
                mupdf.mupdf.pdf_annot_request_resynthesis(annot);
            }
            if (redrawn.Count > 0)
                mupdf.mupdf.pdf_update_page(page);

            // Выбранная строка списка — в его видимую часть: строки заново.
            var scrolled = false;
            foreach (var list in redrawn)
            {
                if (!list.IsList || list.Shown == null || !ScrollToChosen(list.Obj))
                    continue;
                mupdf.mupdf.pdf_annot_request_resynthesis(list.Annot);
                scrolled = true;
            }
            if (scrolled)
                mupdf.mupdf.pdf_update_page(page);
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
                MarkChosenLines(redraw.Obj);
            _looks[id] = (redraw.Shown, LookStream(redraw.Obj));
        }
    }

    /// <summary>
    /// Запись виджета — на время рисования. Собственную запись виджет потом
    /// получает обратно; унаследованную от поля она до тех пор заслоняет.
    /// </summary>
    private static void Lend(Redraw redraw, string key, PdfObj value)
    {
        var current = mupdf.mupdf.pdf_dict_gets(redraw.Obj, key);
        redraw.Lent.Add((key, MuPdfInterop.IsNull(current) ? null : current));
        mupdf.mupdf.pdf_dict_puts(redraw.Obj, key, value);
    }

    private static bool IsPassword(PdfObj obj) =>
        MuPdfFormFields.Kind(obj) == PdfFormFieldKind.Text && (mupdf.mupdf.pdf_field_flags(obj) & MuPdfFormFields.FieldPassword) != 0;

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
    private static bool ScrollToChosen(PdfObj obj)
    {
        var chosen = MuPdfFormFields.SelectedOptions(obj);
        if (chosen.Count == 0)
            return false;
        var top = TopLine(obj);
        var first = chosen[0];
        var newTop = first;
        if (first >= top)
        {
            var layout = ListLayout.Read(LookStream(obj));
            var lines = layout?.Split(MuPdfFormFields.OptionLabels(obj).Skip(top).ToList());
            if (layout == null || lines == null || first - top >= lines.Count)
                return false;
            var (from, to) = lines[first - top];
            if (layout.IsVisible(from, to))
                return false;
            // Выбранная строка — последней из тех, что видны целиком.
            newTop = first - layout.VisibleLines + 1;
            if (newTop <= top)
                return false;
        }
        mupdf.mupdf.pdf_dict_puts(obj, "TI", mupdf.mupdf.pdf_new_int(newTop));
        return true;
    }

    /// <summary>Отметка под выбранными строками — в только что нарисованный вид списка.</summary>
    private void MarkChosenLines(PdfObj obj)
    {
        var normal = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_dict_gets(obj, "AP"), "N");
        if (mupdf.mupdf.pdf_is_stream(normal) == 0)
            return;
        var stream = LookStream(obj);
        var top = TopLine(obj);
        // Вид, которого здесь не разобрать (текст со сложной вёрсткой), остаётся без отметки.
        var layout = ListLayout.Read(stream);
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
        mupdf.mupdf.pdf_dict_dels(normal, "Filter");
        mupdf.mupdf.pdf_dict_dels(normal, "DecodeParms");
        using var buffer = MuPdfInterop.Buffer(marked);
        mupdf.mupdf.pdf_update_stream(_doc, normal, buffer, 0);
    }

    /// <summary>
    /// Строки списка во внешнем виде, который нарисовал MuPDF: рамка
    /// отсечения, затем один текстовый объект, где каждая строка — сдвиг Td
    /// и её текст.
    /// </summary>
    /// <param name="TextStart">Место в потоке, где начинается текст (BT).</param>
    /// <param name="Lines">Строки сверху вниз: базовая линия, высота строки и число знаков.</param>
    private sealed record ListLayout(
        int TextStart, double ClipX, double ClipY, double ClipWidth, double ClipHeight,
        List<(double Baseline, double Height, int Glyphs)> Lines)
    {
        // Полоса строки: от нижних выносных элементов букв до просвета над прописными.
        private const double BelowBaseline = 0.22;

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
        /// Строки каждого пункта (длинный пункт MuPDF переносит на несколько
        /// строк): первая и последняя. null — строки не сошлись с пунктами.
        /// </summary>
        public List<(int From, int To)>? Split(IReadOnlyList<string> labels)
        {
            var result = new List<(int, int)>(labels.Count);
            var line = 0;
            foreach (var label in labels)
            {
                if (line >= Lines.Count)
                    return null;
                var expected = label.EnumerateRunes().Count();
                var from = line;
                var glyphs = Lines[line++].Glyphs;
                while (glyphs < expected && line < Lines.Count)
                    glyphs += Lines[line++].Glyphs;
                if (glyphs != expected)
                    return null;
                result.Add((from, line - 1));
            }
            return line == Lines.Count ? result : null;
        }

        /// <summary>Полоса под строками пункта: низ и высота.</summary>
        public (double Bottom, double Height) Band(int from, int to)
        {
            var bottom = Lines[to].Baseline - BelowBaseline * Lines[to].Height;
            var top = Lines[from].Baseline + (1 - BelowBaseline) * Lines[from].Height;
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
