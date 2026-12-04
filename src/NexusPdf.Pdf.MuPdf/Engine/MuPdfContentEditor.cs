using System.Globalization;
using System.Text;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Правка потока содержимого страницы по объектам модели: снятие, замена,
/// вставка — точечно, по байтовым границам. Всё остальное содержимое
/// остаётся байт в байт: цвета в любых пространствах, градиенты, обтравки,
/// помеченное содержимое — то, что теряла перезапись страницы генератором.
/// </summary>
internal sealed class MuPdfContentEditor(MuPdfContentModel model)
{
    private readonly List<Edit> _edits = [];
    private readonly HashSet<ContentObject> _removed = [];

    private readonly record struct Edit(int Start, int End, string Text, int Order);

    public MuPdfContentModel Model { get; } = model;

    public bool Changed => _edits.Count > 0;

    public bool IsRemoved(ContentObject obj) => _removed.Contains(obj);

    /// <summary>
    /// Снять объект. Соседи не сдвигаются: у текста вместо букв остаётся
    /// пустой сдвиг той же длины ([n] TJ), у пути — только обтравка, если он
    /// её задавал (n), изображение, форма и градиент просто вычёркиваются.
    /// </summary>
    public void Remove(ContentObject obj)
    {
        if (!obj.TopLevel)
            throw new PdfEngineException("Объект внутри формы править на месте нельзя: форма общая для страниц.");
        if (!_removed.Add(obj))
            return;
        switch (obj.Kind)
        {
            case ContentObjectKind.Text:
                Add(obj.Start, obj.End, Skip(obj));
                break;
            case ContentObjectKind.Path:
                Add(obj.End - obj.Operator.Length, obj.End, "n");
                break;
            default:
                Add(obj.Start, obj.End, "");
                break;
        }
    }

    /// <summary>Заменить байты [start, end) текстом (пустой диапазон — вставка).</summary>
    public void Replace(int start, int end, string text) => Add(start, end, text);

    /// <summary>Вставить операции сразу после объекта (после его уже назначенной замены).</summary>
    public void InsertAfter(ContentObject obj, string text) => Add(obj.End, obj.End, text);

    private void Add(int start, int end, string text)
    {
        if (start < 0 || end > Model.Data.Length || end < start)
            throw new PdfEngineException("Правка вышла за пределы содержимого страницы.");
        _edits.Add(new Edit(start, end, text, _edits.Count));
    }

    /// <summary>
    /// Пустой показ того же сдвига: текст после снятого объекта остаётся на
    /// своих местах. Для ' и " сохраняется их переход на новую строку.
    /// </summary>
    internal string Skip(ContentObject obj)
    {
        var text = obj.Text!;
        var data = Model.Data;
        var prefix = obj.Operator switch
        {
            "'" => "T* ",
            "\"" => Operand(data, obj, 0) + " Tw " + Operand(data, obj, 1) + " Tc T* ",
            _ => "",
        };
        var vertical = text.Font?.WMode == 1;
        var scale = vertical ? text.Size : text.Size * text.Th;
        var shift = vertical ? text.Displacement.Ty : text.Displacement.Tx;
        if (Math.Abs(scale) < 1e-9)
        {
            // Кегль 0: букв всё равно не видно, а сдвиг числом в TJ не выразить.
            return prefix + "3 Tr " + Slice(data, obj, obj.Operator is "'" or "\"" ? "Tj" : null) +
                   " " + text.RenderMode.ToString(CultureInfo.InvariantCulture) + " Tr";
        }
        var n = -shift * 1000 / scale;
        return prefix + "[" + MuPdfContent.Num(n) + "] TJ";
    }

    private static string Operand(byte[] data, ContentObject obj, int index)
    {
        var operation = PdfContentLexer.Operations(data[obj.Start..obj.End]).FirstOrDefault();
        var operands = operation.Operands ?? [];
        return index < operands.Length
            ? Encoding.Latin1.GetString(data, obj.Start + operands[index].Start, operands[index].Length)
            : "0";
    }

    /// <summary>Строка показа объекта с другим оператором (для ' и " — та же строка через Tj).</summary>
    private static string Slice(byte[] data, ContentObject obj, string? asOperator)
    {
        if (asOperator == null)
            return Encoding.Latin1.GetString(data, obj.Start, obj.End - obj.Start);
        var operation = PdfContentLexer.Operations(data[obj.Start..obj.End]).FirstOrDefault();
        var last = (operation.Operands ?? []).LastOrDefault();
        return Encoding.Latin1.GetString(data, obj.Start + last.Start, last.Length) + " " + asOperator;
    }

    /// <summary>
    /// Новое содержимое. Последовательности блоков, все объекты которых
    /// сняты, вырезаются целиком (иначе описание блока оставалось бы в файле
    /// после каждой правки), а если вырезать нельзя — с их метки снимается
    /// описание.
    /// </summary>
    public byte[] Build()
    {
        var edits = new List<Edit>(_edits);
        foreach (var sequence in Model.Sequences)
        {
            if (sequence.Tag != MuPdfTextBlockMarks.Tag || sequence.Objects.Count == 0 ||
                !sequence.Objects.All(_removed.Contains))
                continue;
            if (sequence.Removable)
            {
                edits.RemoveAll(e => e.Start >= sequence.Start && e.End <= sequence.End);
                edits.Add(new Edit(sequence.Start, sequence.End, "", -1));
            }
            else if (sequence.InlineProperties != null || sequence.NamedProperties != null)
            {
                edits.Add(new Edit(sequence.Start, sequence.HeaderEnd, "/" + MuPdfTextBlockMarks.Tag + " BMC", -1));
            }
        }

        edits.Sort((x, y) => x.Start != y.Start ? x.Start.CompareTo(y.Start)
            : x.End != y.End ? x.End.CompareTo(y.End) : x.Order.CompareTo(y.Order));
        var data = Model.Data;
        var output = new MemoryStream(data.Length + 1024);
        var position = 0;
        foreach (var edit in edits)
        {
            if (edit.Start < position)
                throw new PdfEngineException("Правки содержимого страницы пересеклись: сохранить их вместе нельзя.");
            output.Write(data, position, edit.Start - position);
            // Пробелы вокруг вставки: операции не слипаются с соседними лексемами.
            if (edit.Text.Length > 0)
            {
                var bytes = Encoding.Latin1.GetBytes(" " + edit.Text + " ");
                output.Write(bytes);
            }
            else if (edit.End > edit.Start)
            {
                output.WriteByte((byte)' ');
            }
            position = edit.End;
        }
        output.Write(data, position, data.Length - position);
        return output.ToArray();
    }
}
