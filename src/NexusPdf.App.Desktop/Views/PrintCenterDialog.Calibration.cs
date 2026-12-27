using System.Windows;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.Application;
using NexusPdf.Printing;

namespace NexusPdf.App.Desktop.Views;

public partial class PrintCenterDialog
{
    private void OnCalibration(object sender, RoutedEventArgs e)
    {
        if (_model.IsSubmitting || _model.SelectedPaper is not { } paper) return;
        var printer = _model.SelectedPrinter ?? PrinterCapabilities.Unknown();
        new PrintCalibrationDialog(_model, paper, printer, OutputTestPageAsync) { Owner = this }.ShowDialog();
    }

    private async Task<bool> OutputTestPageAsync(PrintCalibrationDialog owner, PrintJobPlan plan, bool export)
    {
        if (export)
        {
            var picker = new SaveFileDialog
            {
                Title = Loc.Get("CalibrationFile"), Filter = Loc.Get("PdfFilter"),
                FileName = "NexusPDF-100mm.pdf", OverwritePrompt = true,
            };
            if (picker.ShowDialog(owner) != true) return false;
            using var reservation = OutputReservation.TryAcquire(owner, picker.FileName);
            if (reservation == null) return false;
            await new PrintToFileService(_services.Engine)
                .SaveAsync(_document.Document, plan, picker.FileName, plan.OutputDpi, null, CancellationToken.None);
        }
        else
        {
            var job = await _services.PrintJobs.SubmitAsync(_document.Document, plan, null, CancellationToken.None);
            _services.PrintQueue.Track(job.PrinterName, job.JobIds, plan.JobName);
        }
        return true;
    }
}
