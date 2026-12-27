using NexusPdf.App.Desktop.Localization;
using NexusPdf.Infrastructure;
using NexusPdf.Printing;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class PrintCenterViewModel
{
    private readonly CalibrationStore _calibrations;
    private (string Printer, string Paper, string Driver)? _lastCalibrationKey;
    private PrintCalibration? _calibration;
    private bool _calibrationEnabled;
    private bool _staleCalibration;

    public bool CanMeasurePrinter => SelectedPrinter != null && !AwaitingCapabilities && !IsSubmitting;
    public bool HasSavedCalibration => _calibration != null && !_staleCalibration;
    public bool CalibrationEnabled
    {
        get => _calibrationEnabled;
        set
        {
            if (value && !HasSavedCalibration || value == _calibrationEnabled) return;
            if (value)
            {
                var suspended = _suspendRecalc;
                _suspendRecalc = true;
                try
                {
                    Imposition = ImpositionMode.Single;
                    SizeMode = SizeMode.ActualSize;
                }
                finally { _suspendRecalc = suspended; }
            }
            _calibrationEnabled = value;
            OnPropertyChanged();
            Recalculate();
        }
    }

    public string CalibrationCaption => _staleCalibration ? Loc.Get("CalibrationStale") :
        _calibration is { } c ? Loc.F("CalibrationFactors", c.ScaleX * 100, c.ScaleY * 100) : "";

    private void RefreshCalibration()
    {
        var id = (SelectedPrinter?.PrinterName ?? "", SelectedPaper?.Name ?? "", SelectedPrinter?.DriverName ?? "");
        if (_lastCalibrationKey != id)
        {
            _lastCalibrationKey = id;
            _calibration = null;
            _staleCalibration = false;
            if (SelectedPrinter != null && SelectedPaper != null)
            {
                var (profile, stale) = _calibrations.Find(id.Item1, id.Item2, "", id.Item3);
                if (profile is { ScaleX: >= 0.9 and <= 1.1, ScaleY: >= 0.9 and <= 1.1 })
                {
                    _calibration = profile;
                    _staleCalibration = stale;
                }
            }
            _calibrationEnabled = false;
            OnPropertyChanged(nameof(CalibrationCaption));
            OnPropertyChanged(nameof(HasSavedCalibration));
            OnPropertyChanged(nameof(CalibrationEnabled));
        }
        if (_calibrationEnabled && (SizeMode != SizeMode.ActualSize || Imposition != ImpositionMode.Single))
        {
            _calibrationEnabled = false;
            OnPropertyChanged(nameof(CalibrationEnabled));
        }
    }

    internal void CalibrationChanged(bool enable)
    {
        _lastCalibrationKey = null;
        RefreshCalibration();
        if (enable && HasSavedCalibration) CalibrationEnabled = true;
        else Recalculate();
    }

    internal CalibrationStore Calibrations => _calibrations;
}
