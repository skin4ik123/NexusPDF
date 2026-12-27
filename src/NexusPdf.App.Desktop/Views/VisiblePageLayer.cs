using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Ux;

namespace NexusPdf.App.Desktop.Views;

/// <summary>Pixel-aligned visible tiles over a bounded page preview. WPF composes
/// frozen bitmap sources on its normal hardware/software rendering path.</summary>
public sealed class VisiblePageLayer : FrameworkElement
{
    private const int Tile = 1024;
    private readonly record struct Key(int X, int Y, int Width, int Height, int Form, double Dpi);
    private readonly Dictionary<Key, BitmapSource> _visible = new();
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(48) };
    private ScrollViewer? _scroll;
    private PageViewModel? _page;
    private CancellationTokenSource? _work;

    public VisiblePageLayer()
    {
        _timer.Tick += DrawTiles;
        Loaded += (_, _) => Connect();
        Unloaded += (_, _) => Disconnect();
        DataContextChanged += (_, _) => { if (IsLoaded) Connect(); };
        SizeChanged += (_, _) => Reset();
        IsVisibleChanged += (_, _) => Reset();
    }
    private void Connect()
    {
        Disconnect();
        if (DataContext is not PageViewModel page) return;
        _page = page;
        _page.PropertyChanged += PageChanged;
        for (var p = VisualTreeHelper.GetParent(this); p != null; p = VisualTreeHelper.GetParent(p))
        {
            if (p is not ScrollViewer viewer) continue;
            _scroll = viewer;
            viewer.ScrollChanged += Scrolled;
            break;
        }
        Schedule();
    }
    private void Disconnect()
    {
        if (_scroll != null) _scroll.ScrollChanged -= Scrolled;
        if (_page != null) _page.PropertyChanged -= PageChanged;
        _page = null;
        _scroll = null;
        Reset();
    }
    private void PageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PageViewModel.Image) or nameof(PageViewModel.WidthDiu)
            or nameof(PageViewModel.HeightDiu) or nameof(PageViewModel.LogicalIndex)
            or nameof(PageViewModel.ViewRotationDegrees)) Reset();
        else if (e.PropertyName == nameof(PageViewModel.IsRendering) && _page?.IsRendering == true) Reset();
    }
    private void Reset()
    {
        _work?.Cancel();
        _timer.Stop();
        if (_visible.Count > 0) { _visible.Clear(); InvalidateVisual(); }
        Schedule();
    }
    private void Scrolled(object sender, ScrollChangedEventArgs args) => Schedule();
    private void Schedule()
    {
        if (!IsVisible || _page == null || _scroll == null) return;
        double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int w = (int)Math.Round(ActualWidth * dpi), h = (int)Math.Round(ActualHeight * dpi);
        if (w > 0 && h > 0 && ViewportLayout.PreviewSize(w, h) != (w, h))
            _timer.Start();
    }
    private async void DrawTiles(object? sender, EventArgs args)
    {
        _timer.Stop();
        if (_page is not { } page || _scroll is not { } scroll || !IsVisible ||
            !page.IsLive || page.ScreenRenderer is not { } renderer || !scroll.IsAncestorOf(this)) return;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        int w = (int)Math.Round(ActualWidth * dpi), h = (int)Math.Round(ActualHeight * dpi);
        if (w <= 0 || h <= 0 || ViewportLayout.PreviewSize(w, h) == (w, h)) return;
        // Convert the entire viewport back to unrotated page coordinates. An
        // origin alone would select the wrong tiles after a quarter/half turn.
        var toPage = TransformToAncestor(scroll).Inverse;
        if (toPage == null) return;
        var area = Rect.Intersect(toPage.TransformBounds(new Rect(scroll.RenderSize)), new Rect(RenderSize));
        var keys = new HashSet<Key>();
        if (!area.IsEmpty)
            for (int y = (int)(area.Top * dpi) / Tile * Tile; y < Math.Min(h, area.Bottom * dpi); y += Tile)
            for (int x = (int)(area.Left * dpi) / Tile * Tile; x < Math.Min(w, area.Right * dpi); x += Tile)
                keys.Add(new(x, y, w, h, page.Owner.FormRenderVersion, dpi));
        foreach (var k in _visible.Keys.Where(k => !keys.Contains(k)).ToArray()) _visible.Remove(k);
        InvalidateVisual();
        _work?.Cancel();
        using var cts = new CancellationTokenSource();
        _work = cts;
        try
        {
            foreach (var k in keys)
            {
                if (_visible.ContainsKey(k)) continue;
                int width = Math.Min(Tile, w - k.X), height = Math.Min(Tile, h - k.Y);
                var cache = page.Owner.Cache;
                var r = page.PageRef;
                var id = RenderCache.MakeKey(r.SourceId, r.SourcePageIndex, r.RotationOffset, w, h)
                    + $":tile:{page.RenderRevision}:{k.Form}:{k.X}:{k.Y}";
                var bitmap = cache.TryGet(id);
                if (bitmap == null)
                {
                    var pixels = new RenderedPageImage(width, height, width * 4, new byte[width * height * 4]);
                    var region = new PrintRasterRegion(k.X, k.Y, width, height, pixels, 0, 0);
                    await renderer.RenderScreenRegionAsync(r.SourcePageIndex, w, h, r.RotationOffset, region, cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    bitmap = await BitmapFactory.PrepareAsync(pixels, cts.Token);
                    cts.Token.ThrowIfCancellationRequested();
                    if (!page.IsLive || k.Form != page.Owner.FormRenderVersion || !ReferenceEquals(_page, page)) return;
                    cache.Store(id, bitmap);
                }
                _visible[k] = bitmap;
                InvalidateVisual();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Serilog.Log.Warning(ex, "Page tile render failed at {Page}", page.PageNumber); }
        finally { if (_work == cts) _work = null; }
    }
    protected override void OnRender(DrawingContext context)
    {
        foreach (var (key, image) in _visible)
            context.DrawImage(image, new Rect(key.X / key.Dpi, key.Y / key.Dpi,
                image.PixelWidth / key.Dpi, image.PixelHeight / key.Dpi));
    }
}
