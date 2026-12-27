namespace NexusPdf.Domain;

/// <summary>A physical page plus occurrence for repeated imports of the same source.</summary>
public sealed record ReadingAnchor(string Source, int Index, int Occurrence = 0);

public sealed class ReadingAnchorMap
{
    private readonly List<ReadingAnchor> _anchors = new();
    private readonly Dictionary<ReadingAnchor, int> _numbers = new();

    public ReadingAnchorMap(DocumentModel model, Func<string, string> sourceKey)
    {
        var sources = model.Sources.ToDictionary(pair => pair.Key, pair => sourceKey(pair.Value));
        var counts = new Dictionary<(string, int), int>();
        foreach (var page in model.Pages)
        {
            var key = (sources[page.SourceId], page.SourcePageIndex);
            counts.TryGetValue(key, out int occurrence);
            counts[key] = occurrence + 1;
            var anchor = new ReadingAnchor(key.Item1, key.Item2, occurrence);
            _anchors.Add(anchor);
            _numbers.Add(anchor, _anchors.Count);
        }
    }

    public ReadingAnchor At(int pageNumber) => _anchors[pageNumber - 1];

    public int Find(ReadingAnchor anchor) => _numbers.GetValueOrDefault(anchor);
}
