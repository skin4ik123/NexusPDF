using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NexusPdf.App.Desktop.Views;
using ZoomFit = NexusPdf.App.Desktop.ViewModels.DocumentViewModel.ZoomFit;

internal static partial class Program
{
    private static async Task VerifyReaderZoomAsync()
    {
        var reader = Descendants(_main).OfType<ListBox>().Single(l => l.Name == "PagesList" && l.IsVisible);
        var box = (TextBox)_main.FindName("ZoomBox");
        var presets = (Button)_main.FindName("ZoomPresets");
        var fitMode = _document.FitMode;
        var initialPage = _document.CurrentPageNumber;
        var initialZoom = _document.Zoom;
        var initialDirty = _document.IsDirty;
        var initialUndo = _document.CanUndo;
        var source = PresentationSource.FromVisual(_main)!;
        static async Task Settle() =>
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);

        void Submit(string value, Key key = Key.Enter)
        {
            box.Focus();
            box.SetCurrentValue(TextBox.TextProperty, value);
            box.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
        }

        Require(box.IsVisible && presets.IsVisible && box.Text == _document.ZoomPercentText,
            "Zoom editor and preset list are visible at the initial fitted scale");
        Submit("90%", Key.Escape);
        await Settle();
        Require(_document.FitMode == fitMode && _document.Zoom == initialZoom &&
                box.Text == _document.ZoomPercentText, "Escape restores the automatic zoom without leaving fit mode");

        _document.SetZoom(0.97);
        _document.ZoomInCommand.Execute(null);
        Require(_document.Zoom == 1, "Zoom in stops exactly at 100%");
        _document.ZoomInCommand.Execute(null);
        Require(_document.Zoom > 1, "The next zoom step continues above 100%");
        _document.SetZoom(1.04);
        _document.ZoomOutCommand.Execute(null);
        Require(_document.Zoom == 1, "Zoom out stops exactly at 100%");
        _document.ZoomOutCommand.Execute(null);
        Require(_document.Zoom < 1, "The next zoom step continues below 100%");
        Submit("132,5%");
        await Settle();
        Require(Math.Abs(_document.Zoom - 1.325) < 1e-6, "Zoom field accepts a decimal comma and a percent sign");
        Submit("105.5");
        await Settle();
        Require(Math.Abs(_document.Zoom - 1.055) < 1e-6, "Zoom field accepts a decimal point");
        Submit("invalid");
        await Settle();
        Require(Math.Abs(_document.Zoom - 1.055) < 1e-6 && box.Text == _document.ZoomPercentText,
            "Invalid zoom reverts to the displayed value without rounding the underlying scale");

        box.Focus();
        box.SetCurrentValue(TextBox.TextProperty, "150");
        reader.Focus();
        await Settle();
        Require(_document.Zoom == 1.5, "Leaving the zoom editor commits a valid number");
        box.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
            { RoutedEvent = Control.PreviewMouseDoubleClickEvent });
        await Settle();
        Require(_document.Zoom == 1 && box.Text == "100%", "Double-click restores actual size");

        presets.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await Settle();
        var menu = presets.ContextMenu!;
        var items = menu.Items.OfType<MenuItem>().ToList();
        Require(menu.IsOpen && new[] { "25%", "100%", "125%", "200%", "400%", "800%" }
            .All(header => items.Any(item => Equals(item.Header, header))),
            "Zoom presets include actual size and the full 25–800% range");
        items.Single(item => Equals(item.Header, "800%")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.IsOpen = false;
        await Settle();
        Require(_document.Zoom == 8 && box.Text == "800%", "The highest preset sets the actual reader zoom to 800%");
        _document.GoToPage(initialPage);
        await AwaitCheck(() => Descendants(reader).OfType<VisiblePageLayer>().Any(layer =>
            layer.IsVisible && ReferenceEquals(layer.DataContext, _document.Pages[initialPage - 1]) &&
            VisualTreeHelper.GetDrawing(layer)?.Children.Count > 0), "Visible tiles render at 800%");
        _main.ViewModel.ZoomActualActiveCommand.Execute(null);
        await Settle();
        Require(_document.Zoom == 1 && box.Text == "100%", "Actual size command synchronizes the zoom editor");
        // FitMode alone only records the policy. Exercise the same commands as the toolbar.
        var page = _document.Pages[initialPage - 1];
        var wholePage = fitMode == ZoomFit.Page || (fitMode == ZoomFit.Auto &&
            NexusPdf.Ux.ZoomFitting.PrefersWholePage(page.SizePt.WidthPoints, page.SizePt.HeightPoints));
        if (fitMode == ZoomFit.Manual)
            _document.SetZoom(initialZoom);
        else if (wholePage)
            _document.FitPageCommand.Execute(null);
        else
            _document.FitWidthCommand.Execute(null);
        _document.FitMode = fitMode;
        await Settle();
        _document.GoToPage(initialPage);
        await Settle();
        Require(_document.IsDirty == initialDirty && _document.CanUndo == initialUndo &&
                Math.Abs(_document.Zoom - initialZoom) < 1e-5 && box.Text == _document.ZoomPercentText,
            $"Returning to fit restores zoom without any document or undo changes " +
            $"({fitMode}, {initialZoom} -> {_document.Zoom}, {box.Text})");
    }
}
