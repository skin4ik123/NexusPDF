using NexusPdf.Application;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.UnitTests;

public sealed class WorkspaceSearchTests
{
    [Theory]
    [InlineData(0xffffffffu, 0xffffffffu, true)]
    [InlineData(16u, 16u, true)]
    [InlineData(0u, 0xffffffffu, false)]
    [InlineData(0xffffffffu, 4u, false)]
    [InlineData(512u, 16u, false)]
    public void SourceAndDocumentMustBothPermitExtraction(uint primary, uint page, bool allowed) =>
        Assert.Equal(allowed, WorkspaceSearch.AllowsExtraction(primary, page));

    [Fact]
    public void RepeatedMatchesHaveExactOffsetsAndClippedContext()
    {
        const string text = "AAA, aaa, 1234567890123456789012345678901234567890, \r\nAaa, one more AAA";
        var matches = WorkspaceSearch.MatchPage(2, text, null, "aaa", 3, default).ToArray();
        Assert.Equal(3, matches.Length);
        Assert.Equal(0, matches[0].Offset);
        Assert.Equal(5, matches[1].Offset);
        Assert.StartsWith("…", matches[2].Snippet);
        foreach (var row in matches)
        {
            Assert.Equal(2, row.Page);
            Assert.Equal(text.Substring(row.Offset, 3), row.Snippet.Substring(row.SnippetOffset, 3));
            Assert.DoesNotContain('\n', row.Snippet);
            Assert.Null(row.ScanWords);
        }
    }

    [Fact]
    public void OnDemandOcrKeepsOnlyTheWordsOfTheMatchedPhrase()
    {
        OcrWordBox[] words = [
            new("№", 10, 3, 5, 10), new("Акт", 20, 3, 14, 10),
            new("о", 40, 3, 5, 10), new("приёмке", 50, 3, 30, 10)
        ];
        var hit = Assert.Single(WorkspaceSearch.MatchPage(0, "  ", words, "акт О", 10, default));
        Assert.Equal(new[] { words[1], words[2] }, hit.ScanWords);
        Assert.Empty(WorkspaceSearch.MatchPage(0, "existing text", words, "акт", 10, default));
        Assert.Empty(WorkspaceSearch.MatchPage(0, "", null, "акт", 10, default));
    }

    [Fact]
    public async Task FolderSearchIncludesNestedPdfsAndAcceptsCancellation()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var sub = dir.CreateSubdirectory("nested");
            var pdf = Path.Combine(sub.FullName, "document.PDF");
            File.WriteAllText(pdf, "");
            File.WriteAllText(Path.Combine(dir.FullName, "ignored.txt"), "");
            var found = new List<string>();
            await foreach (var path in WorkspaceSearch.FilesAsync(dir.FullName, default)) found.Add(path);
            Assert.Equal(pdf, Assert.Single(found));
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var ignored in WorkspaceSearch.FilesAsync(dir.FullName, cancel.Token)) { }
            });
        }
        finally { dir.Delete(true); }
    }
}
