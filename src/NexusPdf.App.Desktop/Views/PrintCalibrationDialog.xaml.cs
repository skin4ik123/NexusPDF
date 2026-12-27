using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Printing;

namespace NexusPdf.App.Desktop.Views;

public partial class PrintCalibrationDialog : Window
{
    private readonly PrintCenterViewModel _model;
    private readonly PaperSizeOption _paper;
    private readonly PrinterCapabilities _printer;
    private readonly Func<PrintCalibrationDialog, PrintJobPlan, bool, Task<bool>> _output;
    private PrintCalibration? _candidate;
    private bool _busy;

    public PrintCalibrationDialog(PrintCenterViewModel model, PaperSizeOption paper, PrinterCapabilities printer,
        Func<PrintCalibrationDialog, PrintJobPlan, bool, Task<bool>> output)
    {
        _model = model;
        _paper = paper;
        _printer = printer;
        _output = output;
        InitializeComponent();
        Target.Text = $"{(model.HasPrinter ? printer.PrinterName : Loc.Get("CalibrationFile"))} · {paper.Name}";
        var fits = Calibration.FitsTestSheet(paper, printer);
        PrintTest.IsEnabled = fits && model.CanMeasurePrinter;
        ExportTest.IsEnabled = fits;
        if (!fits) TestStatus.Text = Loc.Get("CalibrationSmall");
        if (!model.CanMeasurePrinter) Notice.Text = Loc.Get("CalibrationChoose");
        else
        {
            Notice.Text = model.CalibrationCaption;
            if (Notice.Text.Length != 0) Reset.Visibility = Visibility.Visible;
        }
        Closing += (_, e) => e.Cancel = _busy;
    }

    private void OnMeasurement(object sender, TextChangedEventArgs e)
    {
        if (Save == null) return;
        Save.IsEnabled = false;
        _candidate = null;
        Result.Text = "";
        if (string.IsNullOrWhiteSpace(MeasuredX.Text) || string.IsNullOrWhiteSpace(MeasuredY.Text)) return;

        static bool TryValue(string text, out double value) =>
            double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

        if (TryValue(MeasuredX.Text, out var x) && TryValue(MeasuredY.Text, out var y))
        {
            try
            {
                _candidate = Calibration.FromMeasurements(_printer.PrinterName, _paper.Name, "", x, y,
                    driverName: _printer.DriverName ?? "", createdOn: DateTime.UtcNow.ToString("O"));
                Result.Text = Loc.F("CalibrationFactors", _candidate.ScaleX * 100, _candidate.ScaleY * 100);
                Save.IsEnabled = PrintTest.IsEnabled;
                return;
            }
            catch (ArgumentOutOfRangeException) { }
        }
        Result.Text = Loc.Get("CalibrationInvalid");
    }

    private bool StillCurrent() => _model.SelectedPaper?.Name == _paper.Name &&
        _model.SelectedPrinter?.PrinterName == _printer.PrinterName &&
        _model.SelectedPrinter.DriverName == _printer.DriverName && _model.CanMeasurePrinter;

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var export = sender == ExportTest;
        if (!export && !StillCurrent()) { Notice.Text = Loc.Get("CalibrationReopen"); return; }
        _busy = true;
        Steps.IsEnabled = Cancel.IsEnabled = Save.IsEnabled = false;
        TestStatus.Text = Loc.Get("CalibrationWorking");
        try
        {
            // The reference sheet is always uncorrected, even when re-calibrating.
            bool done = await _output(this, Calibration.BuildTestJob(_paper, _printer), export);
            TestStatus.Text = done ? Loc.Get(export ? "CalibrationExported" : "CalibrationPrinted") : "";
        }
        catch (OperationCanceledException) { TestStatus.Text = ""; }
        catch (Exception ex)
        {
            TestStatus.Text = PrintCenterViewModel.DescribeSubmitFailure(ex);
        }
        finally
        {
            _busy = false;
            Steps.IsEnabled = Cancel.IsEnabled = true;
            Save.IsEnabled = _candidate != null && PrintTest.IsEnabled;
        }
    }

    private void OnReset(object sender, RoutedEventArgs e) => Commit(null);

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_candidate != null) Commit(_candidate);
    }

    private void Commit(PrintCalibration? value)
    {
        if (!StillCurrent()) { Notice.Text = Loc.Get("CalibrationReopen"); return; }
        var store = _model.Calibrations;
        if (value == null) store.Delete(_printer.PrinterName, _paper.Name, "");
        else store.Save(value);
        var stored = store.Find(_printer.PrinterName, _paper.Name, "", _printer.DriverName ?? "");
        if (stored.Calibration != value)
        {
            Notice.Text = Loc.Get("CalibrationWriteError");
            return;
        }
        _model.CalibrationChanged(value != null);
        DialogResult = true;
    }
}
