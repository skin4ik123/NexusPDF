using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Controls;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.Imaging;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.App.Desktop.Views;

public sealed record MarkOptions(LoadedImage Image, double WidthPercent, ImageLayer Layer, byte Opacity, int TrimX = 0, int TrimY = 0)
{
    public bool GuidePlacement { get; init; }
}

public partial class ImagePlaceDialog : Window
{
    private readonly LoadedImage _original;
    private bool _ready;
    private CancellationTokenSource? _cancel;
    private LoadedImage? _filtered;
    private MarkOptions? _result;
    private readonly List<List<InkOnPaper.Dab>> _strokes = [];
    private List<InkOnPaper.Dab>? _line;
    private bool _applyTrim;
    private int _trimX, _trimY;
    private void ResizePreview(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        bool one = Actual.IsChecked == true;
        Viewport.HorizontalScrollBarVisibility = Viewport.VerticalScrollBarVisibility =
            one ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        ImageEncoder.SizePreview(PreviewImage, one);
    }

    private void BeginStroke(object sender, MouseButtonEventArgs e)
    {
        if (_cancel != null || BrushMode.IsChecked != true || Original.IsChecked == true || !PreviewImage.CaptureMouse()) return;
        _line = [];
        DrawStroke(sender, e);
        e.Handled = true;
    }

    private void DrawStroke(object sender, MouseEventArgs e)
    {
        if (_line == null || e.LeftButton != MouseButtonState.Pressed) return;
        Point pt = e.GetPosition(PreviewImage);
        var scale = PreviewImage.ActualWidth / _original.PixelWidth;
        if (scale < 0.00001 || pt.X < 0 || pt.Y < 0 || pt.X >= PreviewImage.ActualWidth || pt.Y >= PreviewImage.ActualHeight) return;
        int radius = Math.Clamp((int)Math.Round(Radius.Value / scale), 1, 1024);
        var dab = new InkOnPaper.Dab(Math.Min(_original.PixelWidth - 1, (int)(pt.X / scale)),
            Math.Min(_original.PixelHeight - 1, (int)(pt.Y / scale)), radius, ReturnInk.IsChecked == true);
        var prev = _line.Count > 0 ? _line[^1] : dab;
        if (_line.Count != 0 && prev == dab) return;
        double dx = dab.X - prev.X, dy = dab.Y - prev.Y;
        int steps = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(dx*dx + dy*dy) / Math.Max(1, radius * .6)));
        for (int i = 1; i <= steps; i++)
            _line.Add(dab with { X = prev.X + (int)Math.Round(dx*i/steps), Y = prev.Y + (int)Math.Round(dy*i/steps) });
        Trace.Children.Add(new System.Windows.Shapes.Line {
            X1 = prev.X * scale, Y1 = prev.Y * scale, X2 = pt.X, Y2 = pt.Y,
            StrokeThickness = 2 * radius * scale, Stroke = dab.Recover ? Brushes.DodgerBlue : Brushes.IndianRed,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, Opacity = .42 });
    }

    private void EndStroke(object sender, MouseButtonEventArgs e) => PreviewImage.ReleaseMouseCapture();
    private void LostStroke(object sender, MouseEventArgs e)
    {
        Trace.Children.Clear();
        var line = _line;
        _line = null;
        if (line is not { Count: > 0 }) return;
        _strokes.Add(line);
        StepBack.IsEnabled = true;
        Refresh();
    }

    private void UndoStroke(object sender, RoutedEventArgs e)
    {
        if (_strokes.Count > 0) _strokes.RemoveAt(_strokes.Count - 1);
        StepBack.IsEnabled = _strokes.Count > 0;
        Refresh();
    }

    public ImagePlaceDialog(LoadedImage image, bool signature, ImageOverlay? editing, double width)
    {
        _original = image;
        InitializeComponent();
        if (signature && editing == null) Guide.Visibility = Visibility.Visible;
        Cut.IsChecked = Trim.IsChecked = signature;
        Layer.SelectedIndex = editing != null ? (int)editing.Layer : signature ? 1 : 0;
        WidthSlider.Value = width;
        if (editing != null)
        {
            Alpha.Value = editing.Opacity * 100d / 255;
            WidthPanel.Visibility = Visibility.Collapsed;
            Next.Content = Loc.Get("IxApply");
        }
        DpiChanged += (_, _) => ImageEncoder.SizePreview(PreviewImage, Actual.IsChecked == true);
        Closed += (_, _) => _cancel?.Cancel();
        _ready = true;
        RefreshHint();
        PreviewImage.Opacity = Alpha.Value/100;
        Refresh();
    }

    public static MarkOptions? Configure(Window? owner, LoadedImage image, bool signature = false,
        ImageOverlay? editing = null, double width = 35)
    {
        var dialog = new ImagePlaceDialog(image, signature, editing, width) { Owner = owner };
        dialog.ShowDialog();
        return dialog._result;
    }

    private void LayerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) RefreshHint();
    }

    private void RefreshHint() => Hint.Text = Loc.Get(Layer.SelectedIndex switch
    {
        1 => "IxBlendHelp", 2 => "IxBackHelp", _ => "IxTopHelp"
    });

    private void Changed(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (sender == Ink && Ink.SelectedIndex > 0 && Cut.IsChecked != true) { Cut.IsChecked = true; return; }
        if (sender == Cut && Cut.IsChecked == false && Ink.SelectedIndex > 0) { Ink.SelectedIndex = 0; return; }
        Refresh();
    }
    private void SliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_ready) Refresh();
    }
    private void AlphaChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_ready && Original.IsChecked != true) PreviewImage.Opacity = Alpha.Value/100;
    }

    private async void Refresh()
    {
        if (_cancel != null) _applyTrim = false;
        _cancel?.Cancel();
        bool raw = Original.IsChecked == true, paint = BrushMode.IsChecked == true;
        PreviewImage.Cursor = paint && !raw ? Cursors.Cross : Cursors.Arrow;
        PreviewImage.Opacity = raw ? 1 : Alpha.Value / 100;
        if (raw)
        {
            _cancel = null;
            PreviewImage.Source = ImageLoader.Preview(_original);
            ImageEncoder.SizePreview(PreviewImage, Actual.IsChecked == true);
            EmptyInk.Visibility = Visibility.Collapsed;
            Next.IsEnabled = false;
            State.Text = Loc.Get("V4SourceHint");
            return;
        }
        using var source = _cancel = new CancellationTokenSource();
        var ct = source.Token;
        _filtered = null;
        Next.IsEnabled = false;
        EmptyInk.Visibility = Visibility.Collapsed;
        State.Text = Loc.Get("IxProcessing");
        try
        {
            bool cut = Cut.IsChecked == true, trim = !paint && Trim.IsChecked == true;
            var marks = _strokes.SelectMany(s => s).ToArray();
            int threshold = (int)Threshold.Value;
            uint? ink = Ink.SelectedIndex switch { 1 => 0x143C99u, 2 => 0x111827u, 3 => 0xAE1D35u, _ => null };
            await Task.Delay(85,ct);
            int offsetX = 0, offsetY = 0;
            var (filtered, preview) = await Task.Run<(LoadedImage?, System.Windows.Media.Imaging.BitmapSource?)>(() =>
            {
                var output = InkOnPaper.Prepare(_original.Bgra, _original.PixelWidth, _original.PixelHeight,
                    cut, threshold, trim, ink, ct, marks);
                if (output.Width == 0) return (null, null);
                (offsetX, offsetY) = (output.TrimX, output.TrimY);
                var result = output.Pixels == _original.Bgra ? _original :
                    new LoadedImage(output.Pixels, output.Width, output.Height);
                return (result, ImageLoader.Preview(result));
            }, ct);
            ct.ThrowIfCancellationRequested();
            (_trimX, _trimY) = (offsetX, offsetY);
            _filtered = filtered;
            PreviewImage.Source = preview ?? (paint ? ImageLoader.Preview(_original) : null);
            ImageEncoder.SizePreview(PreviewImage, Actual.IsChecked == true);
            Next.IsEnabled = filtered != null;
            EmptyInk.Visibility = filtered == null && !paint ? Visibility.Visible : Visibility.Collapsed;
            State.Text = paint ? Loc.Get(filtered == null ? "V4EmptyInk" : "V4PaintHint") :
                filtered == null ? "" : $"{filtered.PixelWidth} × {filtered.PixelHeight} px";
            if (_applyTrim && filtered != null && !paint) ApplyResult();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) State.Text = ex.Message; }
        finally { if (_cancel == source) { _cancel = null; _applyTrim = false; } }
    }

    private void GuideChanged(object sender, RoutedEventArgs e) =>
        Next.Content = Loc.Get(Guide.IsChecked == true ? "SigGuideNext" : "PlaceNext");

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (BrushMode.IsChecked == true && Trim.IsChecked == true)
        {
            _applyTrim = true;
            BrushMode.IsChecked = false;
            return;
        }
        ApplyResult();
    }

    private void ApplyResult()
    {
        if (_filtered == null) return;
        _result = new MarkOptions(_filtered, WidthSlider.Value, (ImageLayer)Layer.SelectedIndex,
            (byte)Math.Round(Alpha.Value*2.55, MidpointRounding.AwayFromZero), _trimX, _trimY)
            { GuidePlacement = Guide.IsChecked == true };
        DialogResult = true;
    }
}
