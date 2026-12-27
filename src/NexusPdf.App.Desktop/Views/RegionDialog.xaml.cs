using System.IO;
using System.Text;
using System.Windows;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.Application;
using NexusPdf.Ocr;

namespace NexusPdf.App.Desktop.Views;

public partial class RegionDialog : Window
{
    private readonly RegionCapture _region;
    private readonly ITextRecognizer _ocr;
    private readonly CancellationTokenSource _life = new();

    public RegionDialog(RegionCapture region, ITextRecognizer ocr)
    {
        InitializeComponent();
        _region = region;
        _ocr = ocr;
        var image = region.Image;
        SizeInfo.Text = $"{image.PixelWidth} × {image.PixelHeight} px   ·   {region.Dpi:0.#} dpi";
        Picture.Source = BitmapFactory.ToBitmapSource(image);
        ReadButton.IsEnabled = ocr.IsAvailable;
        if (!ocr.IsAvailable) Message.Text = ocr.UnavailableReason;
        Closed += (_, _) => { _life.Cancel(); _life.Dispose(); };
    }

    private async void SavePng(object sender, RoutedEventArgs e)
    {
        var save = new SaveFileDialog { FileName = "NexusPDF.png", DefaultExt = ".png", Filter = "PNG|*.png" };
        if (save.ShowDialog(this) != true) return;
        using var output = Services.OutputReservation.TryAcquire(this, save.FileName);
        if (output == null) return;
        try
        {
            var i = _region.Image;
            var token = _life.Token;
            await NexusPdf.Infrastructure.SafeFileReplace.WriteAndReplaceAsync(save.FileName,
                async tmp =>
                {
                    var bytes = await Task.Run(() =>
                        ImageEncoder.EncodePng(i.Bgra, i.PixelWidth, i.PixelHeight, _region.Dpi), token);
                    await File.WriteAllBytesAsync(tmp, bytes, token);
                }, _ => Task.CompletedTask, keepBackup: false, token);
            Message.Text = save.FileName;
        }
        catch (Exception ex) { Message.Text = ex.Message; }
    }

    private void CopyBitmap(object sender, RoutedEventArgs e) =>
        Copy(() => Clipboard.SetImage((System.Windows.Media.Imaging.BitmapSource)Picture.Source));
    private void CopyRecognized(object sender, RoutedEventArgs e) => Copy(() => Clipboard.SetText(Recognized.Text));

    private void Copy(Action action)
    {
        try { action(); Message.Text = Loc.Get("IxCopied"); }
        catch (Exception ex) { Message.Text = ex.Message; }
    }

    private async void Read(object sender, RoutedEventArgs e)
    {
        ReadButton.IsEnabled = false;
        Message.Text = Loc.Get("IxReading");
        var ct = _life.Token;
        try
        {
            var result = await _ocr.RecognizeAsync(_region.Image, Math.Max(1, (int)Math.Round(_region.Dpi)), ct);
            if (ct.IsCancellationRequested) return;
            if (result.Words.Count == 0) { Message.Text = Loc.Get("IxNothing"); return; }
            var text = new StringBuilder();
            OcrWord? prev = null;
            foreach (var word in result.Words)
            {
                if (prev != null)
                {
                    if (_ocr.ReturnsWholeLines || word.X < prev.X ||
                        Math.Min(word.Y + word.Height, prev.Y + prev.Height) - Math.Max(word.Y, prev.Y)
                            < 0.2 * Math.Min(word.Height, prev.Height))
                        text.AppendLine();
                    else text.Append(' ');
                }
                text.Append(word.Text);
                prev = word;
            }
            Recognized.Text = text.ToString();
            Recognized.Visibility = CopyWords.Visibility = Visibility.Visible;
            Message.Text = _ocr.DisplayName;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Message.Text = ex.Message; }
        finally { if (!ct.IsCancellationRequested) ReadButton.IsEnabled = true; }
    }
}
