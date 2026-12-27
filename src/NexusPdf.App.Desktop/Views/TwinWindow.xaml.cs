using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Ux;

namespace NexusPdf.App.Desktop.Views;

/// <summary>Read-only viewport over a live tab. Owns neither the session nor its pages.</summary>
internal partial class TwinWindow : Window
{
    private readonly MainViewModel _main;
    public DocumentViewModel Document { get; }
    private readonly TwinNavigation _navigation = new();
    private readonly DispatcherTimer _delay = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(70) };
    private CancellationTokenSource? _render;
    private PageViewModel? _shown;
    private DocumentViewModel.ZoomFit _fit = DocumentViewModel.ZoomFit.Page;
    private double _zoom = 1;
    private bool _closed;

    public TwinWindow(MainViewModel main, DocumentViewModel document)
    {
        InitializeComponent();
        _main = main;
        Document = document;
        _delay.Tick += Render;
        _main.Documents.CollectionChanged += TabsChanged;
        document.PropertyChanged += DocumentChanged;
        document.PagesRebuilding += ClearBeforeChange;
        document.PagesRebuilt += Rebuilt;
        Loaded += (_, _) => RefreshView();
        Viewport.SizeChanged += (_, _) => Schedule();
        DpiChanged += (_, _) => Schedule();
    }

    private void TabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_main.Documents.Contains(Document)) Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _main.Documents.CollectionChanged -= TabsChanged;
        Document.PropertyChanged -= DocumentChanged;
        Document.PagesRebuilding -= ClearBeforeChange;
        Document.PagesRebuilt -= Rebuilt;
        ClearBeforeChange(null, EventArgs.Empty);
        _shown = null;
        base.OnClosed(e);
    }

    private void ClearBeforeChange(object? sender, EventArgs e)
    {
        _delay.Stop();
        _render?.Cancel();
        Details.DataContext = null;
        Picture.Source = null;
    }

    private void Rebuilt(object? sender, EventArgs e) => RefreshView();

    private void DocumentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentViewModel.Title)) SetTitle();
        if (e.PropertyName == nameof(DocumentViewModel.FormRenderVersion) ||
            e.PropertyName == nameof(DocumentViewModel.CurrentPageNumber) && _navigation.Linked)
            RefreshView();
    }

    private void SetTitle() => Title = $"{Loc.Get("V4CompareView")} · {Document.Title}";

    private void RefreshView()
    {
        var retained = _shown != null && _shown.IsLive ? _shown.PageNumber : (int?)null;
        _navigation.Refresh(Document.CurrentPageNumber, Document.PageCount, retained);
        Present();
    }

    private void Navigate(int page)
    {
        var target = _navigation.Navigate(page, Document.PageCount);
        Present();
        if (target is int number && _main.ActiveDocument == Document) Document.GoToPage(number);
    }

    private void Present()
    {
        if (_closed) return;
        ClearBeforeChange(null, EventArgs.Empty);
        SetTitle();
        int number = _navigation.Page;
        PageBox.Text = number.ToString();
        Count.Text = Loc.F("PageCountOf", Document.PageCount);
        Prev.IsEnabled = number > 1;
        Next.IsEnabled = number < Document.PageCount;
        var page = number > 0 ? Document.Pages[number - 1] : null;
        if (!ReferenceEquals(_shown, page)) Viewport.ScrollToHome();
        _shown = page;
        Notice.Visibility = Visibility.Visible;
        Status.Text = Loc.Get("PrintPreviewLoading");
        Schedule();
    }

    private void Schedule()
    {
        if (_closed || !IsLoaded || _shown == null) return;
        _render?.Cancel();
        _delay.Stop();
        _delay.Start();
    }

    private async void Render(object? sender, EventArgs args)
    {
        _delay.Stop();
        if (_closed || _shown is not { IsLive: true } page || Viewport.ActualWidth < 1 || Viewport.ActualHeight < 1) return;
        using var cts = new CancellationTokenSource();
        _render = cts;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            double width = page.SizePt.WidthPoints, height = page.SizePt.HeightPoints;
            _zoom = _fit switch
            {
                DocumentViewModel.ZoomFit.Width => ZoomFitting.ByWidth(Viewport.ActualWidth, width, 22),
                DocumentViewModel.ZoomFit.Page => ZoomFitting.ByPage(Viewport.ActualWidth, Viewport.ActualHeight, width, height, 14),
                _ => ZoomSteps.Clamp(_zoom),
            };
            ScaleLabel.Content = $"{Math.Round(_zoom * 100)}%";
            Sheet.Width = ZoomFitting.SnapToPixels(width * ZoomFitting.PtToDiu * _zoom, dpi);
            Sheet.Height = ZoomFitting.SnapToPixels(height * ZoomFitting.PtToDiu * _zoom, dpi);
            int w = Math.Max(1, (int)Math.Round(Sheet.Width * dpi));
            int h = Math.Max(1, (int)Math.Round(Sheet.Height * dpi));
            if (page.ScreenRenderer != null) (w, h) = ViewportLayout.PreviewSize(w, h);
            int version = Document.FormRenderVersion;
            var r = page.PageRef;
            var key = RenderCache.MakeKey(r.SourceId, r.SourcePageIndex, r.RotationOffset, w, h)
                + ":f" + version + ":o" + page.RenderRevision;
            var bitmap = Document.Cache.TryGet(key);
            if (bitmap == null)
            {
                var raw = await Document.Document.RenderLogicalPageAsync(page.LogicalIndex, w, h, cts.Token);
                bitmap = await BitmapFactory.PrepareAsync(raw, cts.Token);
                if (cts.IsCancellationRequested || !page.IsLive || version != Document.FormRenderVersion) return;
                Document.Cache.Store(key, bitmap);
            }
            Picture.Source = bitmap;
            Details.DataContext = page;
            Notice.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            Serilog.Log.Warning(ex, "Could not render second view");
            Status.Text = Loc.Get("PrintPreviewFailed");
            Notice.Visibility = Visibility.Visible;
        }
        finally { if (ReferenceEquals(_render, cts)) _render = null; }
    }

    private void OnLink(object sender, RoutedEventArgs e)
    {
        _navigation.SetLinked(Link.IsChecked == true, Document.CurrentPageNumber, Document.PageCount);
        Present();
    }
    private void OnPrev(object sender, RoutedEventArgs e) => Navigate(_navigation.Page - 1);
    private void OnNext(object sender, RoutedEventArgs e) => Navigate(_navigation.Page + 1);
    private void Zoom(double value) { _fit = DocumentViewModel.ZoomFit.Manual; _zoom = ZoomSteps.Clamp(value); Schedule(); }
    private void OnZoomIn(object sender, RoutedEventArgs e) => Zoom(ZoomSteps.Next(_zoom, increase: true));
    private void OnZoomOut(object sender, RoutedEventArgs e) => Zoom(ZoomSteps.Next(_zoom, increase: false));
    private void OnActual(object sender, RoutedEventArgs e) => Zoom(1);
    private void OnFitWidth(object sender, RoutedEventArgs e) { _fit = DocumentViewModel.ZoomFit.Width; Schedule(); }
    private void OnFitPage(object sender, RoutedEventArgs e) { _fit = DocumentViewModel.ZoomFit.Page; Schedule(); }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
        else if (e.Key == Key.PageUp) Navigate(_navigation.Page - 1);
        else if (e.Key == Key.PageDown) Navigate(_navigation.Page + 1);
        else if (e.Key == Key.Enter && PageBox.IsKeyboardFocusWithin)
            Navigate(int.TryParse(PageBox.Text, out int page) ? page : _navigation.Page);
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.D1 or Key.NumPad1) Zoom(1);
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Add or Key.OemPlus) OnZoomIn(sender, e);
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Subtract or Key.OemMinus) OnZoomOut(sender, e);
        else return;
        e.Handled = true;
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Delta != 0) Zoom(ZoomSteps.Next(_zoom, e.Delta > 0));
        else if (Viewport.ScrollableHeight < 1) Navigate(_navigation.Page - Math.Sign(e.Delta));
        else return;
        e.Handled = true;
    }
}
