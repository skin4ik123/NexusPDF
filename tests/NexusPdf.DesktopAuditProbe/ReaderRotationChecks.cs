using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.App.Desktop.Views;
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
