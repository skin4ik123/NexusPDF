using System.Windows;
using System.Windows.Controls;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.Imaging;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.App.Desktop.Views;

public sealed record MarkOptions(LoadedImage Image, double WidthPercent, ImageLayer Layer, byte Opacity);

public partial class ImagePlaceDialog : Window
{
    private readonly LoadedImage _original;
    private bool _ready;
    private CancellationTokenSource? _cancel;
    private LoadedImage? _filtered;
    private MarkOptions? _result;

    public ImagePlaceDialog(LoadedImage image, bool signature, ImageOverlay? editing, double width)
    {
        _original = image;
        InitializeComponent();
        Cut.IsChecked = Trim.IsChecked = signature;
        Layer.SelectedIndex = editing != null ? (int)editing.Layer : signature ? 1 : 0;
        WidthSlider.Value = width;
        if (editing != null)
        {
            Alpha.Value = editing.Opacity * 100d / 255;
            WidthPanel.Visibility = Visibility.Collapsed;
            Next.Content = Loc.Get("IxApply");
        }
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
        if (_ready) PreviewImage.Opacity = Alpha.Value/100;
    }

    private async void Refresh()
    {
        _cancel?.Cancel();
        using var source = _cancel = new CancellationTokenSource();
        var ct = source.Token;
        _filtered = null;
        Next.IsEnabled = false;
        EmptyInk.Visibility = Visibility.Collapsed;
        State.Text = Loc.Get("IxProcessing");
        try
        {
            bool cut = Cut.IsChecked == true, trim = Trim.IsChecked == true;
            int threshold = (int)Threshold.Value;
            uint? ink = Ink.SelectedIndex switch { 1 => 0x143C99u, 2 => 0x111827u, 3 => 0xAE1D35u, _ => null };
            await Task.Delay(85,ct);
            var (filtered, preview) = await Task.Run<(LoadedImage?, System.Windows.Media.Imaging.BitmapSource?)>(() =>
            {
                var output = InkOnPaper.Prepare(_original.Bgra, _original.PixelWidth, _original.PixelHeight,
                    cut, threshold, trim, ink, ct);
                if (output.Width == 0) return (null, null);
                var result = output.Pixels == _original.Bgra ? _original :
                    new LoadedImage(output.Pixels, output.Width, output.Height);
                return (result, ImageLoader.Preview(result));
            }, ct);
            ct.ThrowIfCancellationRequested();
            _filtered = filtered;
            PreviewImage.Source = preview;
            Next.IsEnabled = filtered != null;
            EmptyInk.Visibility = filtered == null ? Visibility.Visible : Visibility.Collapsed;
            State.Text = filtered == null ? "" : $"{filtered.PixelWidth} × {filtered.PixelHeight} px";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { if (!ct.IsCancellationRequested) State.Text = ex.Message; }
        finally { if (_cancel == source) _cancel = null; }
    }

    private void OnNext(object sender, RoutedEventArgs e)
    {
        if (_filtered == null) return;
        _result = new MarkOptions(_filtered, WidthSlider.Value, (ImageLayer)Layer.SelectedIndex,
            (byte)Math.Round(Alpha.Value*2.55, MidpointRounding.AwayFromZero));
        DialogResult = true;
    }
}
