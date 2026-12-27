using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace NexusPdf.Application;

public sealed record SearchMatch(int LogicalPageIndex, int CharIndex, int Length, string Snippet);

/// <summary>
/// Поиск по текстовому слою: текст страниц извлекается движком один раз и
/// кэшируется на время жизни источника, совпадения ищутся управляемым кодом.
/// </summary>
public sealed record SearchBatch(IReadOnlyList<SearchMatch> Matches, int CheckedPages, int TotalPages, int ReadErrors);

public sealed class SearchService
{
    // Shared by tabs. Keys contain no document, page, overlay or image references.
    private readonly record struct Key(Guid SourceId, int PageIndex, long Revision, long Fields);
    private sealed record Entry(Key Key, string Text);
    private static readonly object Gate = new();
    private static readonly Dictionary<Key, LinkedListNode<Entry>> Cache = new();
    private static readonly LinkedList<Entry> Lru = new();
    private const int MaxCharacters = 8 * 1024 * 1024;
    private const int MaxEntries = 8192;
    private static int _characters;

    private static string? Get(Key key)
    {
        lock (Gate)
        {
            if (!Cache.TryGetValue(key, out var node)) return null;
            Lru.Remove(node);
            Lru.AddFirst(node);
            return node.Value.Text;
        }
    }

    private static void Put(Key key, string text)
    {
        if (text.Length > MaxCharacters) return;
        lock (Gate)
        {
            if (Cache.ContainsKey(key)) return;
            Cache.Add(key, Lru.AddFirst(new Entry(key, text)));
            _characters += text.Length;
            while (_characters > MaxCharacters || Cache.Count > MaxEntries) Remove(Lru.Last!);
        }
    }

    private static void Remove(LinkedListNode<Entry> node)
    {
        Cache.Remove(node.Value.Key);
        Lru.Remove(node);
        _characters -= node.Value.Text.Length;
    }

    public void InvalidateSource(Guid sourceId) => ForgetSource(sourceId);

    internal static void ForgetSource(Guid sourceId)
    {
        lock (Gate)
            foreach (var node in Cache.Values.Where(v => v.Value.Key.SourceId == sourceId).ToArray()) Remove(node);
    }

    public async Task<IReadOnlyList<SearchMatch>> SearchAsync(
        OpenedDocument document, string query, bool caseSensitive, CancellationToken ct)
    {
        var matches = new List<SearchMatch>();
        await foreach (var batch in SearchBatchesAsync(document, query, caseSensitive, 0, ct).ConfigureAwait(false))
            matches.AddRange(batch.Matches);
        return matches;
    }

    public async IAsyncEnumerable<SearchBatch> SearchBatchesAsync(
        OpenedDocument document, string query, bool caseSensitive, int startPage,
        [EnumeratorCancellation] CancellationToken ct, bool continueOnError = false, bool snippets = true)
    {
        if (string.IsNullOrEmpty(query)) yield break;
        var comparison = caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var pages = document.Session.Model.Pages.ToArray();
        if (pages.Length == 0) yield break;
        var stamp = document.Session.ChangeStamp;
        startPage = Math.Clamp(startPage, 0, pages.Length - 1);
        var batch = new List<SearchMatch>();
        var errors = 0;
        var first = true;
        var elapsed = Stopwatch.StartNew();
        // Even on a warm cache, matching and snippet creation must stay off the UI thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        for (var i = 0; i < pages.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (document.Session.ChangeStamp != stamp) throw new OperationCanceledException(ct);
            int index = (i + startPage) % pages.Length;
            var page = pages[index];
            string text;
            try
            {
                var source = document.Handles[page.SourceId];
                var key = new Key(page.SourceId, page.SourcePageIndex,
                    OpenedDocument.RevisionOf(page), source.FormChangeStamp);
                var cached = Get(key);
                if (cached == null)
                {
                    await using var lease = await document.AcquireTextPageAsync(index, ct).ConfigureAwait(false);
                    cached = await lease.Handle.GetPageTextAsync(lease.PageIndex, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    if (stamp != document.Session.ChangeStamp || source.FormChangeStamp != key.Fields)
                        throw new OperationCanceledException(ct);
                    Put(key, cached);
                }
                text = cached;
            }
            catch (Exception ex) when (continueOnError && ex is not (OperationCanceledException or OutOfMemoryException))
            {
                errors++;
                text = "";
            }

            for (var start = 0; start < text.Length;)
            {
                int found = text.IndexOf(query, start, comparison);
                if (found < 0) break;
                batch.Add(new SearchMatch(index, found, query.Length,
                    snippets ? BuildSnippet(text, found, query.Length) : ""));
                start = found + query.Length;
                if (batch.Count < 512) continue;
                ct.ThrowIfCancellationRequested();
                yield return new SearchBatch(batch, i, pages.Length, errors);
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                batch = new();
                first = false;
                elapsed.Restart();
            }
            if (i + 1 < pages.Length && elapsed.ElapsedMilliseconds < 90 && (!first || batch.Count == 0))
                continue;
            ct.ThrowIfCancellationRequested();
            if (batch.Count > 0) first = false;
            yield return new SearchBatch(batch, i + 1, pages.Length, errors);
            if (i + 1 == pages.Length) yield break;
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            batch = new();
            elapsed.Restart();
        }
    }

    internal const int SnippetContext = 32;

    internal static string BuildSnippet(string text, int index, int length)
    {
        const int context = SnippetContext;
        var from = Math.Max(0, index - context);
        var to = Math.Min(text.Length, index + length + context);
        var snippet = text[from..to].Replace('\r', ' ').Replace('\n', ' ');
        return (from > 0 ? "…" : "") + snippet + (to < text.Length ? "…" : "");
    }
}
