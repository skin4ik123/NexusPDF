using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Application;

/// <summary>OCR boxes use the displayed page's top-left origin. Text offsets belong to the current page revision.</summary>
public sealed record WorkspaceMatch(int Page, int Offset, string Snippet, IReadOnlyList<OcrWordBox>? ScanWords)
{
    public int SnippetOffset => Offset > SearchService.SnippetContext ? SearchService.SnippetContext + 1 : Offset;
}
public sealed record WorkspaceMatches(int Pages, int Errors, IReadOnlyList<WorkspaceMatch> Matches);

/// <summary>One-pass search. No disk index, OCR text layer or page bitmap retained between pages.</summary>
public static class WorkspaceSearch
{
    public const int ResultLimit = 2_000;
    public const int QueryLimit = 256;

    // PDF permission bit 5 controls text copying, including text obtained by OCR.
    internal static bool AllowsExtraction(uint primaryFlags, uint pageFlags) =>
        (primaryFlags & pageFlags & 16u) != 0;

    public static async Task<bool> CanReadPageAsync(OpenedDocument document, int page, CancellationToken ct)
    {
        var primary = document.PrimaryHandle;
        var source = document.Handles[document.Session.Model.Pages[page].SourceId];
        var flags = await primary.GetPermissionsAsync(ct).ConfigureAwait(false);
        return AllowsExtraction(flags, ReferenceEquals(primary, source)
            ? flags : await source.GetPermissionsAsync(ct).ConfigureAwait(false));
    }

    public static async IAsyncEnumerable<string> FilesAsync(string folder, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        ct.ThrowIfCancellationRequested();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            IgnoreInaccessible = true,
            MatchCasing = MatchCasing.CaseInsensitive,
        };
        foreach (var file in Directory.EnumerateFiles(folder, "*.pdf", options))
        {
            ct.ThrowIfCancellationRequested();
            yield return file;
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            ct.ThrowIfCancellationRequested();
        }
    }

    public static async IAsyncEnumerable<WorkspaceMatches> ScanAsync(
        OpenedDocument document, string query, OcrService? ocr, int remaining, [EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > QueryLimit || remaining <= 0) yield break;
        remaining = Math.Min(remaining, ResultLimit);
        var stamp = document.Session.ChangeStamp;
        var refs = document.Session.Model.Pages.ToArray();
        var pages = refs.Length;
        var primary = document.PrimaryHandle;
        var flags = await primary.GetPermissionsAsync(ct).ConfigureAwait(false);
        if (!AllowsExtraction(flags, flags)) throw new UnauthorizedAccessException();
        var allowed = new Dictionary<Guid, bool> { [document.PrimarySourceId] = true };
        var timer = Stopwatch.StartNew();
        var batch = new List<WorkspaceMatch>();
        int errors = 0;
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        for (int i = 0; i < pages; ++i)
        {
            ct.ThrowIfCancellationRequested();
            if (document.Session.ChangeStamp != stamp) throw new OperationCanceledException(ct);
            try
            {
                var id = refs[i].SourceId;
                if (!allowed.TryGetValue(id, out var canRead))
                {
                    var pageFlags = await document.Handles[id].GetPermissionsAsync(ct).ConfigureAwait(false);
                    allowed[id] = canRead = AllowsExtraction(flags, pageFlags);
                }
                if (!canRead) throw new UnauthorizedAccessException();
                if (stamp != document.Session.ChangeStamp) throw new OperationCanceledException(ct);
                string text;
                await using (var lease = await document.AcquireTextPageAsync(i, ct).ConfigureAwait(false))
                    text = await lease.Handle.GetPageTextAsync(lease.PageIndex, ct).ConfigureAwait(false);
                IReadOnlyList<OcrWordBox>? words = null;
                if (ocr != null && string.IsNullOrWhiteSpace(text))
                    words = await ocr.RecognizePageWordsAsync(document, i, ct).ConfigureAwait(false);
                batch.AddRange(MatchPage(i, text, words, query, remaining - batch.Count, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                errors++;
            }

            ct.ThrowIfCancellationRequested();
            if (document.Session.ChangeStamp != stamp) throw new OperationCanceledException(ct);
            if (batch.Count == remaining || batch.Count >= 64 || timer.ElapsedMilliseconds >= 100 || i + 1 == pages)
            {
                yield return new WorkspaceMatches(i + 1, errors, batch);
                remaining -= batch.Count;
                if (remaining <= 0 || i + 1 == pages) yield break;
                batch = [];
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                timer.Restart();
            }
        }
    }

    internal static IEnumerable<WorkspaceMatch> MatchPage(int page, string text, IReadOnlyList<OcrWordBox>? words,
        string query, int limit, CancellationToken ct)
    {
        if (query.Length == 0 || limit <= 0) yield break;
        List<(int Start, OcrWordBox Word)>? positions = null;
        if (words != null && string.IsNullOrWhiteSpace(text))
        {
            positions = [];
            var joined = new StringBuilder();
            foreach (var word in words)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(word.Text)) continue;
                if (joined.Length != 0) joined.Append(' ');
                positions.Add((joined.Length, word));
                joined.Append(word.Text);
            }
            text = joined.ToString();
        }

        int cursor = 0, wordIndex = 0;
        while (cursor < text.Length && limit-- > 0)
        {
            ct.ThrowIfCancellationRequested();
            int match = text.IndexOf(query, cursor, StringComparison.OrdinalIgnoreCase);
            if (match < 0) yield break;
            cursor = match + query.Length;
            List<OcrWordBox>? boxes = null;
            if (positions != null)
            {
                while (wordIndex + 1 < positions.Count && positions[wordIndex + 1].Start <= match) wordIndex++;
                boxes = [];
                for (int w = wordIndex; w < positions.Count && positions[w].Start < cursor; w++)
                    boxes.Add(positions[w].Word);
            }
            yield return new WorkspaceMatch(page, match, SearchService.BuildSnippet(text, match, query.Length), boxes);
        }
    }
}
