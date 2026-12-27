using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Application;
using NexusPdf.Infrastructure;
using NexusPdf.Printing;

internal static partial class Program
{
    private static async Task VerifyRulersAsync()
    {
        var folder = Path.Combine(_output, "test-calibration");
        var store = new CalibrationStore(Path.Combine(folder, "calibration.json"));
        var paper = new PaperSizeOption("A4", new SizePt(595.28, 841.89));
        var printer = new PrinterCapabilities { PrinterName = "NexusPDF test queue", DriverName = "demo",
            PaperSizes = [paper] };
        var job = Calibration.BuildTestJob(paper, printer);
        var target = Path.Combine(_output, "rulers.pdf");
        var result = await new PrintToFileService(_services.Engine)
            .SaveAsync(_document.Document, job, target, 300, null, CancellationToken.None);
        Require(result.SheetsWritten == 1 && File.Exists(target) && job.Sheets.Single().Pages.Count == 0,
            "Calibration PDF contains just the test sheet without the active document");
        store.Save(Calibration.FromMeasurements(printer.PrinterName, paper.Name, "", 98, 102, driverName: "demo"));
        using var model = new PrintCenterViewModel(_document, _services, calibrations: store);
        model.SelectedPrinter = printer;
        model.SelectedPaper = paper;
        Require(model.HasSavedCalibration && !model.CalibrationEnabled,
            "A saved correction stays off until explicitly selected");
        model.Imposition = ImpositionMode.NUp;
        model.SizeMode = SizeMode.ShrinkOversized;
        model.CalibrationEnabled = true;
        Require(model.CalibrationEnabled && model.SizeMode == SizeMode.ActualSize &&
            model.Imposition == ImpositionMode.Single && model.Plan!.RequirePhysicalSize &&
            Math.Abs(model.Plan.Sheets[0].Pages[0].TargetRectPt.WidthPt - 45000d / 98) < .01 &&
            Math.Abs(model.Plan.Sheets[0].Pages[0].TargetRectPt.HeightPt - 60000d / 102) < .01,
            "The corrected physical width reaches the actual sheet plan");
        model.SizeMode = SizeMode.ShrinkOversized;
        Require(!model.CalibrationEnabled && !model.Plan!.RequirePhysicalSize,
            "Changing the scale stops applying the correction");
        model.SelectedPrinter = printer with { DriverName = "updated" };
        Require(!model.HasSavedCalibration && !string.IsNullOrEmpty(model.CalibrationCaption),
            "A driver change invalidates the saved calibration");
        var dialog = new PrintCalibrationDialog(model, paper, printer,
            (_, _, _) => throw new InvalidOperationException("Test should never access a physical queue.")) { Owner = _main };
        try
        {
            dialog.Show();
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
            var x = (TextBox)dialog.FindName("MeasuredX");
            var y = (TextBox)dialog.FindName("MeasuredY");
            x.Text = "85";
            y.Text = "100";
            Require(!((Button)dialog.FindName("Save")).IsEnabled, "Invalid ruler lengths cannot be saved");
            x.Text = "98,5";
            y.Text = "101.2";
            Require(((TextBlock)dialog.FindName("Result")).Text.Contains('%'),
                "Calibration accepts decimal points and commas");
            Capture(dialog, "calibration");
        }
        finally { dialog.Close(); }
    }
}
