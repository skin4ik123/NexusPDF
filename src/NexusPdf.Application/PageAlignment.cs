using System.Security.Cryptography;
using System.Text;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Application;

internal readonly record struct PagePair(int Left, int Right, bool Moved = false);

/// <summary>Match occurrences, then use a longest increasing subsequence as stable anchors.
/// A shifted suffix after an insertion is not a set of moved pages.</summary>
internal static class PageAlignment
{
    internal static async Task<string[]> FingerprintAsync(IPdfDocumentHandle pdf, CancellationToken ct)
    {
        var keys = new string[pdf.Info.PageCount];
        for (int i = 0; i < keys.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            string text = (await pdf.GetPageTextAsync(i, ct).ConfigureAwait(false)).Trim();
            if (text.Length > 0)
                keys[i] = "T" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
            else
            {
                // The small raster is only a pairing hint. The full visual diff always runs.
                var size = pdf.Info.Pages[i];
                double scale = 128 / Math.Max(1, Math.Max(size.WidthPoints, size.HeightPoints));
                var thumb = await pdf.RenderPageAsync(i, Math.Max(1, (int)Math.Round(size.WidthPoints * scale)),
                    Math.Max(1, (int)Math.Round(size.HeightPoints * scale)), 0, ct).ConfigureAwait(false);
                keys[i] = "I" + Convert.ToHexString(SHA256.HashData(thumb.Bgra));
            }
        }
        return keys;
    }

    internal static PagePair[] Align(IReadOnlyList<string> first, IReadOnlyList<string> second)
    {
        var available = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
        for (int j = 0; j < second.Count; ++j)
        {
            if (!available.TryGetValue(second[j], out var q)) available[second[j]] = q = new();
            q.Enqueue(j);
        }
        var matches = Enumerable.Repeat(-1, first.Count).ToArray();
        var used = new bool[second.Count];
        var previous = new int[first.Count];
        var tails = new List<int>();
        for (int i = 0; i < first.Count; ++i)
        {
            if (!available.TryGetValue(first[i], out var q) || !q.TryDequeue(out var j)) continue;
            matches[i] = j;
            used[j] = true;
            int low = 0, high = tails.Count;
            while (low < high)
            {
                int mid = (low + high) / 2;
                if (matches[tails[mid]] < j) low = mid + 1;
                else high = mid;
            }
            previous[i] = low == 0 ? -1 : tails[low - 1];
            if (low == tails.Count) tails.Add(i);
            else tails[low] = i;
        }
        var anchors = new Stack<int>();
        anchors.Push(first.Count);
        for (int i = tails.Count == 0 ? -1 : tails[^1]; i >= 0; i = previous[i])
            anchors.Push(i);

        var rows = new List<PagePair>();
        int a = 0, b = 0;
        foreach (int anchor in anchors)
        {
            int end = anchor == first.Count ? second.Count : matches[anchor];
            while (a < anchor)
            {
                if (matches[a] >= 0) rows.Add(new(a, matches[a], true));
                else
                {
                    while (b < end && used[b]) b++;
                    rows.Add(new(a, b < end ? b++ : -1));
                }
                a++;
            }
            while (b < end)
            {
                if (!used[b]) rows.Add(new(-1, b));
                b++;
            }
            if (a < first.Count) rows.Add(new(a++, b++));
        }
        return rows.ToArray();
    }
}
