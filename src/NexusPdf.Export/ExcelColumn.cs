namespace NexusPdf.Export;

/// <summary>Индексы с нуля в том же порядке, что в записываемой книге.</summary>
public readonly record struct ExcelColumn(int Sheet, int Table, int Column);

public sealed record ExcelColumnReview(ExcelColumn Key, string Heading, string Example,
    double WithComma, double WithDot, int Count)
{
    // Один образец на столбец. Не храним все строки большой книги в памяти второй раз.
    public static IReadOnlyList<ExcelColumnReview> Collect(
        IReadOnlyList<ExportPage> pages, CancellationToken ct = default)
    {
        var reviews = new List<ExcelColumnReview>();
        for (var sheet = 0; sheet < pages.Count; sheet++)
        {
            var index = 0;
            foreach (var table in pages[sheet].Layout.Tables.OrderByDescending(t => t.Bounds.Top))
            {
                ct.ThrowIfCancellationRequested();
                var examples = new Dictionary<int, (string Text, int Count)>();
                var headings = new Dictionary<int, string>();
                foreach (var cell in table.Cells)
                {
                    ct.ThrowIfCancellationRequested();
                    if (cell.Row == 0) headings[cell.Column] = cell.Text;
                    // Без запятой и точки двух числовых трактовок не бывает.
                    if (!cell.Text.Contains(',') && !cell.Text.Contains('.')) continue;
                    CellValueParser.Parse(cell.Text, null, out var ambiguous);
                    if (!ambiguous) continue;
                    var previous = examples.GetValueOrDefault(cell.Column);
                    examples[cell.Column] = (previous.Text ?? cell.Text, previous.Count + 1);
                }
                foreach (var (column, sample) in examples.OrderBy(p => p.Key))
                {
                    reviews.Add(new ExcelColumnReview(new ExcelColumn(sheet, index, column),
                        headings.GetValueOrDefault(column, ""), sample.Text,
                        CellValueParser.Parse(sample.Text, true).Number,
                        CellValueParser.Parse(sample.Text, false).Number, sample.Count));
                }
                index++;
            }
        }
        return reviews;
    }
}
