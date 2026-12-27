using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Application;
using NexusPdf.Ux;

internal static partial class Program
{
    private static async Task VerifyReaderRotationAsync()
    {
        var reader = Descendants(_main).OfType<ListBox>().Single(l => l.Name == "PagesList" && l.IsVisible);
        var page = _document.Pages[0];
        var source = _document.Document.Session.Model;
        var originals = source.Pages.ToArray();
        var mode = _document.FitMode;
        var angle = _document.ViewQuarterTurns;
        var originalPage = _document.CurrentPageNumber;

        static (NexusPdf.Printing.RectPt Source, int Rotation) PrintGeometry()
        {
            using var print = new PrintCenterViewModel(_document, _services);
            var placed = print.Plan!.Sheets[0].Pages[0];
            return (placed.SourceRectPt, placed.RotationDegrees);
        }
        static async Task Settle() =>
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);

        var printBefore = PrintGeometry();
        _main.ViewModel.RotateViewRightCommand.Execute(null);
        await Settle();
        var card = Descendants(reader).OfType<Grid>().First(g =>
            ViewBehaviors.GetRenderFullPage(g) && ReferenceEquals(g.DataContext, page));
        var bounds = card.TransformToAncestor(reader).TransformBounds(new Rect(card.RenderSize));
        var zoom = ZoomFitting.ByPage(_document.ViewportWidth, _document.ViewportHeight,
            page.SizePt.HeightPoints, page.SizePt.WidthPoints, 24);
        Require(_document.ViewQuarterTurns == 1 && _document.Pages.All(p => p.ViewRotationDegrees == 90) &&
                Math.Abs(_document.Zoom - zoom) < .01 && Math.Abs(bounds.Width - page.HeightDiu) <= 1 &&
                Math.Abs(bounds.Height - page.WidthDiu) <= 1,
            "Temporary rotation fits the turned card and its overlays on every page");
        Require(printBefore == PrintGeometry() && !_document.IsDirty && !_document.CanUndo &&
                ReferenceEquals(source, _document.Document.Session.Model) && originals.SequenceEqual(source.Pages),
            "Rotating the reader leaves the saved document, undo stack and print geometry unchanged");

        _document.SetZoom(4);
        await Settle();
        _document.GoToPage(2);
        await AwaitCheck(() => _document.CurrentPageNumber == 2, "Navigation finds page two in the rotated view");
        await AwaitCheck(() => Descendants(reader).OfType<VisiblePageLayer>().Any(layer =>
            layer.IsVisible && ReferenceEquals(layer.DataContext, _document.Pages[1]) &&
            VisualTreeHelper.GetDrawing(layer)?.Children.Count > 0), "Rotated viewport renders visible tiles at 400%");
        _main.ViewModel.RotateViewLeftCommand.Execute(null);
        await Settle();
        Require(_document.ViewQuarterTurns == angle && _document.CurrentPageNumber == 2 && _document.Zoom == 4,
            "Counter-rotation retains the current page and manual zoom");
        // Exercise the real window bindings, including their registry parameters.
        static void Turn(Key key)
        {
            var binding = _main.InputBindings.OfType<KeyBinding>().Single(b =>
                b.Key == key && b.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift));
            var command = binding.Command ?? throw new InvalidOperationException("Missing rotation command");
            command.Execute(binding.CommandParameter);
        }
        static bool Angles(params int[] expected) =>
            _document.Pages.Select(p => p.RotationDegrees).SequenceEqual(expected);

        var session = _document.Document.Session;
        _document.SelectOrganizePages([0, 2]); // stale organizer selection, hidden in reading mode
        Turn(Key.OemPlus);
        await Settle();
        Require(Angles(0, 90, 0) && _document.CurrentPageNumber == 2 && _document.IsDirty &&
                _document.CanUndo && _document.Zoom == 4 && _document.ViewQuarterTurns == 0,
            "Ctrl+Shift+Plus edits only the current page and keeps the reader on it at 400%");
        using (var print = new PrintCenterViewModel(_document, _services, new[] { 1 }))
        {
            print.Scope = NexusPdf.Printing.PageScope.CurrentPage;
            var second = print.Plan!.Sheets[0].Pages[0];
            Require(second.SourcePageIndex == 1 && second.SourceRectPt.WidthPt > second.SourceRectPt.HeightPt,
                "Print preview uses the new landscape orientation of page two");
        }

        var path = Path.Combine(_output, "rotation-page-two.pdf");
        await _services.SaveService.SaveCopyAsync(_document.Document, path, CancellationToken.None);
        await using (var reopened = await OpenedDocument.OpenAsync(_services.Engine, path, null, CancellationToken.None))
        {
            Require(reopened.Session.Model.Pages.Count == 3 &&
                    Enumerable.Range(0, 3).All(i =>
                    {
                        var saved = reopened.GetLogicalPageSize(i);
                        var displayed = _document.Pages[i].SizePt;
                        return Math.Abs(saved.WidthPoints - displayed.WidthPoints) < .1 &&
                               Math.Abs(saved.HeightPoints - displayed.HeightPoints) < .1 &&
                               (saved.WidthPoints > saved.HeightPoints) == (i == 1);
                    }), "Saved PDF reopens as portrait, landscape, portrait with the displayed page sizes");
        }

        session.Undo();
        await Settle();
        Require(Angles(0, 0, 0) && !_document.IsDirty && _document.CurrentPageNumber == 2,
            "Undoing a saved page turn returns to page two in portrait");
        session.Redo();
        await Settle();
        Require(Angles(0, 90, 0) && _document.CurrentPageNumber == 2, "Redo repeats the page turn");
        session.Undo();
        await Settle();

        _document.RotateView(1);
        await Settle();
        Turn(Key.Subtract);
        await Settle();
        Require(_document.ViewQuarterTurns == 0 && Angles(0, 270, 0) && _document.CurrentPageNumber == 2,
            "A permanent numpad turn discards the temporary view angle before editing the PDF");
        session.Undo();
        await Settle();
        var selectionBefore = _document.OrganizeSelectedPages.Select(p => p.LogicalIndex).ToArray();
        _main.ViewModel.RunUxCommand.Execute(CommandIds.RotateAllRight);
        await Settle();
        var selectionAfter = _document.OrganizeSelectedPages.Select(p => p.LogicalIndex).ToArray();
        Require(Angles(90, 90, 90) && _document.CurrentPageNumber == 2 &&
                selectionBefore.SequenceEqual(new[] { 0, 2 }) && selectionBefore.SequenceEqual(selectionAfter),
            $"Turning all pages keeps the reading anchor and does not select the whole document " +
            $"(page {_document.CurrentPageNumber}, angles {string.Join(",", _document.Pages.Select(p => p.RotationDegrees))}, " +
            $"selection [{string.Join(",", selectionBefore)}] -> [{string.Join(",", selectionAfter)}])");
        session.Undo();
        await Settle();
        Require(Angles(0, 0, 0) && !_document.IsDirty, "A whole-document turn undoes in one action");

        _document.IsOrganizeMode = true;
        await Settle();
        _document.SelectOrganizePages([0, 2]);
        Turn(Key.OemMinus);
        await Settle();
        Require(Angles(270, 0, 270) && _document.IsOrganizeMode &&
                _document.OrganizeSelectedPages.Select(p => p.LogicalIndex).SequenceEqual(new[] { 0, 2 }),
            "Ctrl+Shift+Minus rotates exactly the selected organizer pages");
        Turn(Key.Add);
        await Settle();
        Require(Angles(0, 0, 0), "Numpad Ctrl+Shift+Plus rotates the same selection back");
        session.Undo();
        session.Undo();
        _document.SelectOrganizePages([]);
        _document.IsOrganizeMode = false;
        await Settle();

        _document.FitMode = mode;
        _document.RotateView(-1);
        _document.RotateView(1);
        await Settle();
        _document.GoToPage(originalPage);
        await Settle();
        Require(_document.ViewQuarterTurns == angle && _document.CurrentPageNumber == originalPage &&
                !_document.IsDirty, "Rapid view rotations restore the original document state");
    }
}
