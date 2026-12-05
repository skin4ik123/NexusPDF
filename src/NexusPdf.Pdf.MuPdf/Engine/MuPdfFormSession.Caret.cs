using System.Text;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Курсор текстового поля: где он нарисован и куда идёт по щелчку и стрелкам.
/// Места курсора — перед каждым знаком текста и за последним — берутся с
/// внешнего вида поля: MuPDF только что нарисовал его из того же текста.
/// Знаки текста и вида сопоставляются по порядку. Не всё из текста в виде
/// есть: перевод строки и пробел, на котором строка перенесена, не
/// нарисованы, а пустая строка не оставляет в виде ничего — её место
/// отсчитывается от соседних строк.
/// </summary>
internal sealed partial class MuPdfFormSession
{
    private const int VkUp = 0x26, VkDown = 0x28;

    // Шаг строк текста в размерах шрифта, каким его ставит MuPDF: обычный и у абзаца.
    private const double LinePitch = 1.116, ParagraphPitch = 1.2;

    // Рамка знака над базовой линией и под ней, в размерах шрифта, — для строки, где знаков нет.
    private const double Ascent = 0.9, Descent = 0.2;

    // Размер шрифта, который MuPDF берёт сам, если полю он не задан.
    private const double DefaultSize = 12;

    /// <summary>Место курсора в координатах PDF: черта от Bottom до Top у X.</summary>
    private readonly record struct CaretStop(double X, double Top, double Bottom)
    {
        private double Middle => (Top + Bottom) / 2;

        public bool IsOnLineOf(CaretStop other) => Math.Abs(Middle - other.Middle) < (Top - Bottom) / 2;

        /// <summary>На сколько это место выше другого.</summary>
        public double Above(CaretStop other) => Middle - other.Middle;
    }

    private static bool IsMultiline(FormWidget widget) =>
        widget.Kind == PdfFormFieldKind.Text && (widget.FieldFlags & FieldMultiline) != 0;

    // ----- Шаг по тексту -----

    /// <summary>Место перед знаком, стоящим до <paramref name="index"/>: знак из двух половин — целиком.</summary>
    private int Before(int index) =>
        index >= 2 && char.IsLowSurrogate(_text[index - 1]) && char.IsHighSurrogate(_text[index - 2])
            ? index - 2
            : Math.Max(0, index - 1);

    /// <summary>Место за знаком, стоящим от <paramref name="index"/>.</summary>
    private int After(int index) =>
        index + 1 < _text.Length && char.IsHighSurrogate(_text[index]) && char.IsLowSurrogate(_text[index + 1])
            ? index + 2
            : Math.Min(_text.Length, index + 1);

    /// <summary>Курсору здесь можно стоять: не между половинами одного знака.</summary>
    private bool IsBetweenChars(int index) =>
        index <= 0 || index >= _text.Length ||
        !(char.IsLowSurrogate(_text[index]) && char.IsHighSurrogate(_text[index - 1]));

    // ----- Места курсора -----

    /// <summary>Места курсора: по одному на каждое место в тексте, от нуля до его длины.</summary>
    private CaretStop[] CaretStops(FormWidget widget)
    {
        var chars = AppearanceChars(widget);
        return AlignedStops(widget, chars) ?? RoughStops(widget, chars);
    }

    /// <summary>
    /// Места курсора по знакам вида; null — вид с текстом не сошёлся: поле
    /// показывает значение по-своему (число по формату, пароль звёздочками).
    /// </summary>
    private CaretStop[]? AlignedStops(FormWidget widget, List<AppearanceChar> chars)
    {
        var stops = new CaretStop[_text.Length + 1];
        var pitch = Pitch(widget, chars);
        var startX = LineStartX(widget);
        // Последний сопоставленный знак и номер его строки текста; первый такой же.
        (AppearanceChar Box, int Line)? last = null, first = null;
        // Место за последним знаком строки; null — в строке ещё ничего не нарисовано.
        CaretStop? pen = null;
        // Места в начале строки, которые ждут её первого знака, и места в
        // пустых строках до первого знака текста: им пока не от чего отсчитать.
        var waiting = new List<int>();
        var early = new List<(int Index, int Line)>();
        var line = 0;
        var k = 0;
        for (var i = 0; i < _text.Length;)
        {
            var units = Rune.TryGetRuneAt(_text, i, out var rune) ? rune.Utf16SequenceLength : 1;
            var isBreak = rune.Value == '\n' || (rune.Value == '\r' && !(i + 1 < _text.Length && _text[i + 1] == '\n'));
            var match = -1;
            var weight = 0;
            if (isBreak)
            {
                // Перевод строки стоит за её последним знаком, а в пустой строке — в её начале.
                if (pen != null)
                    stops[i] = pen.Value;
                else
                    waiting.Add(i);
                PlaceEmpty();
                pen = null;
                line++;
                i += units;
                continue;
            }
            if (Rune.IsWhiteSpace(rune))
            {
                // Пробел, на котором строка перенесена, не нарисован.
                if (k < chars.Count && IsSpace(chars[k].Code))
                {
                    match = k;
                    weight = 1;
                }
            }
            else if ((weight = Weight(rune)) > 0)
            {
                // Пробелы, которых в тексте нет, MuPDF вставляет в прочитанное сам.
                while (k < chars.Count && !IsLetter(chars[k].Code))
                    k++;
                if (k + weight > chars.Count)
                    return null;
                for (var j = 1; j < weight; j++)
                {
                    if (!IsLetter(chars[k + j].Code))
                        return null;
                }
                match = k;
            }

            if (match >= 0)
            {
                k = match + weight;
                var (box, end) = (chars[match], chars[match + weight - 1]);
                stops[i] = new CaretStop(box.Left, box.Top, box.Bottom);
                foreach (var index in waiting)
                    stops[index] = stops[i];
                waiting.Clear();
                pen = new CaretStop(end.Right, end.Top, end.Bottom);
                last = (end, line);
                first ??= (box, line);
            }
            else if (pen != null)
                stops[i] = pen.Value;
            else
                waiting.Add(i);
            i += units;
        }
        for (; k < chars.Count; k++)
        {
            if (IsLetter(chars[k].Code))
                return null;
        }

        if (pen != null)
            stops[_text.Length] = pen.Value;
        else
        {
            waiting.Add(_text.Length);
            PlaceEmpty();
        }
        // Пустые строки над первым знаком отсчитываются от него вверх, а в
        // тексте без единого знака — от места первой строки поля вниз.
        var top = FirstLineStop(widget, chars);
        foreach (var (index, emptyLine) in early)
        {
            var up = first is { } anchor ? (anchor.Line - emptyLine) * pitch : -emptyLine * pitch;
            stops[index] = first is { } known
                ? new CaretStop(startX, known.Box.Top + up, known.Box.Bottom + up)
                : new CaretStop(top.X, top.Top + up, top.Bottom + up);
        }
        // Между половинами знака курсор не встаёт; место там — то же, что перед знаком.
        for (var i = 1; i < _text.Length; i++)
        {
            if (!IsBetweenChars(i))
                stops[i] = stops[i - 1];
        }
        return stops;

        // Строка, где ничего не нарисовано: её место — под строкой последнего знака.
        void PlaceEmpty()
        {
            foreach (var index in waiting)
            {
                if (last is { } anchor)
                {
                    var down = (line - anchor.Line) * pitch;
                    stops[index] = new CaretStop(startX, anchor.Box.Top - down, anchor.Box.Bottom - down);
                }
                else
                    early.Add((index, line));
            }
            waiting.Clear();
        }
    }

    /// <summary>
    /// Места курсора, когда вид с текстом не сошёлся: знак на знак, если их
    /// поровну, иначе — пропорционально месту в тексте.
    /// </summary>
    private CaretStop[] RoughStops(FormWidget widget, List<AppearanceChar> chars)
    {
        var stops = new CaretStop[_text.Length + 1];
        if (chars.Count == 0)
        {
            Array.Fill(stops, FirstLineStop(widget, chars));
            return stops;
        }
        for (var i = 0; i <= _text.Length; i++)
        {
            var index = chars.Count == _text.Length
                ? i
                : (int)Math.Round((double)i * chars.Count / Math.Max(1, _text.Length));
            index = Math.Clamp(index, 0, chars.Count);
            var c = index == 0 ? chars[0] : chars[index - 1];
            stops[i] = new CaretStop(index == 0 ? c.Left : c.Right, c.Top, c.Bottom);
        }
        return stops;
    }

    /// <summary>
    /// Сколько знаков вида приходится на знак текста. Буква — один. Слитные
    /// «fi», «ffl» и им подобные MuPDF отдаёт по буквам. Знак над буквой или
    /// под ней и служебный знак — ни одного: с буквой они могут быть слиты.
    /// </summary>
    private static int Weight(Rune rune)
    {
        if (Rune.GetUnicodeCategory(rune) is
                System.Globalization.UnicodeCategory.NonSpacingMark or System.Globalization.UnicodeCategory.SpacingCombiningMark or
                System.Globalization.UnicodeCategory.EnclosingMark or System.Globalization.UnicodeCategory.Format or
                System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Surrogate)
            return 0;
        return rune.Value switch
        {
            0xFB03 or 0xFB04 => 3,
            >= 0xFB00 and <= 0xFB06 => 2,
            _ => 1,
        };
    }

    private static bool IsSpace(int code) => Rune.TryCreate(code, out var rune) && Rune.IsWhiteSpace(rune);

    private static bool IsLetter(int code) =>
        Rune.TryCreate(code, out var rune) && !Rune.IsWhiteSpace(rune) && Weight(rune) > 0;

    /// <summary>Шаг строк: по двум соседним строкам вида, а если строка одна — по размеру шрифта.</summary>
    private double Pitch(FormWidget widget, List<AppearanceChar> chars)
    {
        var size = chars.Count > 0 ? chars.Max(c => c.Size) : FieldSize(widget);
        var step = double.MaxValue;
        for (var i = 1; i < chars.Count; i++)
        {
            // Следующая строка начинается ниже предыдущей не меньше чем на полразмера.
            var down = chars[i - 1].Top - chars[i].Top;
            if (down > size / 2)
                step = Math.Min(step, down);
        }
        var isParagraph = ParagraphLook.Read(LookStream(widget.Obj)) != null;
        var usual = size * (isParagraph ? ParagraphPitch : LinePitch);
        // Между двумя строками со знаками могут лежать пустые: тогда шаг кратен обычному.
        return step < double.MaxValue ? step / Math.Max(1, Math.Round(step / usual)) : usual;
    }

    /// <summary>Размер шрифта поля по его описанию; не задан — тот, что MuPDF берёт сам.</summary>
    private double FieldSize(FormWidget widget)
    {
        var size = Appearance(widget.Obj) is { } appearance ? PdfContentValues.Number(appearance.Text, appearance.Size) : 0;
        return size > 0 ? size : DefaultSize;
    }

    /// <summary>Где начинается пустая строка: у края поля по его выравниванию.</summary>
    private static double LineStartX(FormWidget widget)
    {
        var (x0, _, x1, _) = widget.Rect;
        var inset = 2 * MuPdfAnnotationLooks.BorderWidth(widget.Obj);
        var align = mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_dict_get_inheritable(widget.Obj, mupdf.mupdf.pdf_new_name("Q")));
        return align switch
        {
            1 => (x0 + x1) / 2,
            2 => x1 - inset,
            _ => x0 + inset,
        };
    }

    /// <summary>
    /// Место курсора в поле без текста: в поле из одной строки — посередине
    /// его высоты, в поле из нескольких — у первой строки, сверху.
    /// </summary>
    private CaretStop FirstLineStop(FormWidget widget, List<AppearanceChar> chars)
    {
        var (_, y0, _, y1) = widget.Rect;
        var x = LineStartX(widget);
        if (!IsMultiline(widget))
        {
            var height = Math.Min(y1 - y0 - 4, DefaultSize);
            var middle = (y0 + y1) / 2;
            return new CaretStop(x, middle + height / 2, middle - height / 2);
        }
        var size = chars.Count > 0 ? chars.Max(c => c.Size) : FieldSize(widget);
        var baseline = y1 - 2 * MuPdfAnnotationLooks.BorderWidth(widget.Obj) - LinePitch * size;
        return new CaretStop(x, baseline + Ascent * size, baseline - Descent * size);
    }

    // ----- Курсор: рисование, щелчок, стрелки -----

    /// <summary>
    /// Положение курсора в координатах PDF; null — курсор стоит в строке,
    /// которая в поле не поместилась: вне поля его не рисуют.
    /// </summary>
    private (double X, double Top, double Bottom)? CaretGeometry(FormWidget widget)
    {
        var stop = CaretStops(widget)[Math.Clamp(_caret, 0, _text.Length)];
        var (x0, y0, x1, y1) = widget.Rect;
        var (top, bottom) = (Math.Min(stop.Top, y1), Math.Max(stop.Bottom, y0));
        return top - bottom < 1 ? null : (Math.Clamp(stop.X, x0 + 1, x1 - 1), top, bottom);
    }

    /// <summary>Место курсора, ближайшее к точке (координаты PDF).</summary>
    private int CaretAt(FormWidget widget, double x, double y)
    {
        var stops = CaretStops(widget);
        var best = _text.Length;
        var bestDistance = double.MaxValue;
        for (var i = 0; i <= _text.Length; i++)
        {
            if (!IsBetweenChars(i))
                continue;
            var stop = stops[i];
            var dy = y > stop.Top ? y - stop.Top : y < stop.Bottom ? stop.Bottom - y : 0;
            var distance = dy * 1000 + Math.Abs(x - stop.X);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }
        return best;
    }

    /// <summary>
    /// Место курсора строкой выше (<paramref name="up"/>) или ниже — ближайшее
    /// по горизонтали. На крайней строке курсор остаётся где был.
    /// </summary>
    private int CaretOnNextLine(FormWidget widget, bool up)
    {
        var stops = CaretStops(widget);
        var from = stops[_caret];
        // Соседняя строка — ближайшая из тех, что лежат в нужной стороне.
        CaretStop? next = null;
        for (var i = 0; i <= _text.Length; i++)
        {
            var stop = stops[i];
            if (!IsBetweenChars(i) || stop.IsOnLineOf(from) || stop.Above(from) > 0 != up)
                continue;
            if (next == null || Math.Abs(stop.Above(from)) < Math.Abs(next.Value.Above(from)))
                next = stop;
        }
        if (next == null)
            return _caret;

        var best = _caret;
        var bestDistance = double.MaxValue;
        for (var i = 0; i <= _text.Length; i++)
        {
            if (!IsBetweenChars(i) || !stops[i].IsOnLineOf(next.Value))
                continue;
            var distance = Math.Abs(stops[i].X - from.X);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = i;
            }
        }
        return best;
    }

    /// <summary>Начало или конец строки, в которой стоит курсор.</summary>
    private int CaretAtLineEnd(FormWidget widget, bool atStart)
    {
        var stops = CaretStops(widget);
        var from = stops[_caret];
        var result = _caret;
        for (var i = atStart ? _caret - 1 : _caret + 1; i >= 0 && i <= _text.Length; i += atStart ? -1 : 1)
        {
            if (!IsBetweenChars(i))
                continue;
            if (!stops[i].IsOnLineOf(from))
                break;
            result = i;
        }
        return result;
    }
}
