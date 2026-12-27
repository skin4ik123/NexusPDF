using System.Windows;
using System.Windows.Threading;
using NexusPdf.Application;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class DocumentViewModel
{
    private readonly CancellationTokenSource _workspaceLifetime = new();
    internal CancellationToken WorkspaceLifetime => _workspaceLifetime.Token;
    internal event Action<PageViewModel, Rect>? RevealMatch;

    internal async Task<bool> RevealWorkspaceMatchAsync(WorkspaceMatch hit, string query, CancellationToken ct)
    {
        if (IsBusy || hit.Page < 0 || hit.Page >= Pages.Count) return false;
        var page = Pages[hit.Page];
        var stamp = SnapshotRevision;
        if (!await WorkspaceSearch.CanReadPageAsync(Document, hit.Page, ct) ||
            !page.IsLive || stamp != SnapshotRevision) return false;
        List<Rect> rects;
        if (hit.ScanWords is { } words)
        {
            // On-demand OCR returns already rotated top-left page coordinates.
            rects = words.Select(w => new Rect(w.XPt, w.YPt, w.WidthPt, w.HeightPt)).ToList();
        }
        else
        {
            await using var lease = await Document.AcquireTextPageAsync(hit.Page, ct);
            var text = await lease.Handle.GetPageTextAsync(lease.PageIndex, ct);
            if (hit.Offset < 0 || hit.Offset + query.Length > text.Length ||
                string.Compare(text, hit.Offset, query, 0, query.Length, StringComparison.OrdinalIgnoreCase) != 0)
                return false;
            var boxes = await lease.Handle.GetTextRectsAsync(lease.PageIndex, hit.Offset, query.Length, ct);
            ct.ThrowIfCancellationRequested();
            if (!page.IsLive || stamp != SnapshotRevision) return false;
            rects = boxes.Select(x => TransformRectToDisplayPt(x, page)).ToList();
        }
        ct.ThrowIfCancellationRequested();
        if (!page.IsLive || stamp != SnapshotRevision) return false;
        _findDebounceCts?.Cancel();
        _searchCts?.Cancel();
        ClearHighlights();
        _highlightedPage = page;
        _highlightRectsPt = rects;
        page.Highlights = rects.Select(DisplayPointsToDiu).ToList();
        GoToPage(hit.Page + 1);

        // Wait until the virtualized page has been brought into view. The visual
        // transform includes both the document orientation and a temporary view turn.
        if (rects.Count > 0)
        {
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle, ct);
            if (page.IsLive && ReferenceEquals(_highlightedPage, page) && stamp == SnapshotRevision)
                RevealMatch?.Invoke(page, DisplayPointsToDiu(rects[0]));
        }
        return true;
    }
}
