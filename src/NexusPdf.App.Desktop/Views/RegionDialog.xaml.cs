using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Infrastructure;
using NexusPdf.Printing;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.Application;
using NexusPdf.Ocr;

namespace NexusPdf.App.Desktop.Views;

public partial class RegionDialog : Window
{
    private readonly RegionCapture _region;
    private readonly AppServices _services;
    private readonly ITextRecognizer _ocr;
    private readonly CancellationTokenSource _life = new();

    public RegionDialog(RegionCapture region, AppServices services)
    {
        InitializeComponent();
        _region = region;
        _services = services;
        _ocr = services.OcrEngine;
        var image = region.Image;
        SizeInfo.Text = Loc.F("IxRegionDimensions",
            Units.PointsToUnit(region.WidthPoints, LengthUnit.Millimeters),
            Units.PointsToUnit(region.HeightPoints, LengthUnit.Millimeters),
            image.PixelWidth, image.PixelHeight, region.Dpi);
        PrintButton.IsEnabled = FitRegion.IsEnabled = ActualRegion.IsEnabled = region.PrintRights.AllowPrint;
        PrintButton.ToolTip = region.PrintRights.AllowPrint ? Loc.Get("IxRegionPrintHint") : Loc.Get("UxPrintForbidden");
        if (!region.PrintRights.AllowPrint || !region.PrintRights.AllowHighQuality)
            SizeInfo.Text += "   ·   " + Loc.Get(region.PrintRights.AllowPrint ? "IxRegionLimited" : "UxPrintForbidden");
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.P || Keyboard.Modifiers != ModifierKeys.Control) return;
            e.Handled = true;
            if (PrintButton.IsEnabled) PrintRegion(this, e);
        };
        Picture.Source = BitmapFactory.ToBitmapSource(image);
        ReadButton.IsEnabled = _ocr.IsAvailable;
        if (!_ocr.IsAvailable) Message.Text = _ocr.UnavailableReason;
        Closed += (_, _) => { _life.Cancel(); _life.Dispose(); };
    }

    private async void PrintRegion(object sender, RoutedEventArgs e)
    {
        if (!PrintButton.IsEnabled || !_region.PrintRights.AllowPrint) return;
        var ct = _life.Token;
        var actual = ActualRegion.IsChecked == true;
        PrintButton.IsEnabled = FitRegion.IsEnabled = ActualRegion.IsEnabled = false;
        try
        {
            // Do not expose the source PDF to the print pipeline: even a
            // "save layout" request must contain just the selected pixels.
            var path = Path.Combine(Path.GetTempPath(), $"NexusPDF-area-{Guid.NewGuid():N}.pdf");
            using var lease = TemporaryFileLease.Own(path);
            var page = await Task.Run(() => _region.CreatePrintPage(ct), ct);
            await _services.Engine.CreateImageDocumentAsync([page], path, ct);
            ct.ThrowIfCancellationRequested();
            var opened = await OpenedDocument.OpenAsync(_services.Engine, path, null, ct);
            await using var document = new DocumentViewModel(opened, _services.Cache);
            if (IsLoaded && !ct.IsCancellationRequested)
                PrintCenterDialog.RunRegion(this, document, _services, actual);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (IsLoaded) ErrorDialog.Show(this, Loc.Get("IxPrintRegion"), ex.Message, ex.ToString());
        }
        finally
        {
            if (!ct.IsCancellationRequested)
                PrintButton.IsEnabled = FitRegion.IsEnabled = ActualRegion.IsEnabled = true;
        }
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
