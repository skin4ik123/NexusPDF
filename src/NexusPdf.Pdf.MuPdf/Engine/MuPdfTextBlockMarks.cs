namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Короткие параметры метки NexusTextBlock одного объекта страницы.</summary>
internal sealed record MuPdfTextBlockMark(string Id, string? Version, string? Ref, ContentMarkedSequence Sequence);

/// <summary>
/// Метки текстовых блоков (/NexusTextBlock &lt;&lt;/Id /V /R [/Data /Hash]&gt;&gt; BDC … EMC).
/// Значения меток пишет кто угодно, поэтому чтение ограничено по размеру,
/// общим бюджетом на страницу и ничего не бросает.
/// </summary>
internal sealed class MuPdfTextBlockMarks(byte[] data, long budgetBytes = 64L * 1024 * 1024)
{
    public const string Tag = "NexusTextBlock";

    // Пределы — те же, что были у чтения через PDFium (там — байты UTF-16 с
    // завершающим нулём): короткое значение до 127 знаков, описание — до 16 млн.
    private const int MaxShortValueBytes = 127;
    private const int MaxDataBytes = 16 * 1024 * 1024;
    private const int MaxMarksPerObject = 64;

    private long _budget = budgetBytes;

    public bool Exhausted => _budget <= 0;

    /// <summary>Метка блока на объекте верхнего уровня; null — объект не из блока, у метки нет Id или бюджет исчерпан.</summary>
    public MuPdfTextBlockMark? Read(ContentObject obj)
    {
        if (Exhausted || Find(obj) is not { } sequence)
            return null;
        var id = Value(sequence, "Id", MaxShortValueBytes);
        return string.IsNullOrEmpty(id)
            ? null
            : new MuPdfTextBlockMark(id, Value(sequence, "V", MaxShortValueBytes), Value(sequence, "R", MaxShortValueBytes), sequence);
    }

    /// <summary>Описание и отпечаток блока с этого объекта; Data == null — их здесь нет.</summary>
    public (string? Data, string? Hash) ReadPayload(ContentObject obj)
    {
        if (Exhausted || Find(obj) is not { } sequence)
            return (null, null);
        var payload = Value(sequence, "Data", MaxDataBytes);
        return payload == null ? (null, null) : (payload, Value(sequence, "Hash", MaxShortValueBytes));
    }

    private ContentMarkedSequence? Find(ContentObject obj)
    {
        var count = Math.Min(obj.Marks.Length, MaxMarksPerObject);
        for (var i = 0; i < count; i++)
        {
            var mark = obj.Marks[i];
            if (mark.Level == 0 && mark.Tag == Tag)
                return mark;
        }
        return null;
    }

    private string? Value(ContentMarkedSequence sequence, string key, int maxBytes)
    {
        // Считается каждый байт значения, даже не прочитанного из-за длины:
        // одно огромное значение могут разделять тысячи объектов.
        var value = sequence.Property(data, key, maxBytes, out var length);
        _budget -= 16 + length * 2L;
        return _budget >= 0 ? value : null;
    }
}
