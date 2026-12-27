using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.Printing;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class PrintCenterViewModel
{
    private PrintPreviewDetails _previewDetails;
    [ObservableProperty] private bool _showPaperGuides = true;

    // A blank back is navigable but is not submitted to the driver or saved in the layout PDF.
    private bool OnExtraBack => _layout != null && _previewDetails.ExtraBack &&
        SelectedSheetIndex == _layout.Sheets.Count;
    private SheetPlan? DisplayedSheet => _layout is { Sheets.Count: > 0 } plan && SelectedSheetIndex >= 0
        ? plan.Sheets[Math.Min(SelectedSheetIndex, plan.Sheets.Count - 1)] : null;

    public string PaperPreviewNote
    {
        get
        {
            if (_layout == null) return "";
            if (_layout.Duplex == DuplexMode.Simplex) return Loc.Get("PrintDuplexSimplex");
            var parts = new List<string>();
            if (_previewDetails.Flip != PreviewFlip.None)
            {
                if (Duplex == DuplexMode.Manual) parts.Add(Loc.Get("PrintDuplexManual"));
                parts.Add(Loc.Get(_previewDetails.Flip == PreviewFlip.Short ? "PrintFlipShort" : "PrintFlipLong"));
            }
            if (_previewDetails.LastBackBlank) parts.Add(Loc.Get("PrintBlankReverse"));
            return string.Join("  ·  ", parts);
        }
    }

    public string DriverChoiceNote
    {
        get
        {
            if (_layout == null) return "";
            var notes = new List<string>();
            if (_wantedDuplex != DuplexMode.Manual && Duplex == DuplexMode.Manual)
                notes.Add(Loc.Get("PrintDriverManual"));
            else if (Imposition == ImpositionMode.Booklet && _wantedDuplex != Duplex)
                notes.Add(Loc.Get("PrintBookletDuplexHint"));
            if (_wantedColor == ColorMode.Color && Color == ColorMode.Grayscale)
                notes.Add(Loc.Get("PrintDriverGray"));
            if (!string.IsNullOrWhiteSpace(PaperNote)) notes.Add(PaperNote);
            if (!string.IsNullOrWhiteSpace(BorderlessNote)) notes.Add(BorderlessNote);
            return string.Join(" ", notes);
        }
    }

    public string MarginPreviewNote
    {
        get
        {
            if (DisplayedSheet is not { } side) return "";
            var m = PrintPreviewDetails.DisplayMargins(side, SelectedPaper);
            if (m.IsZero)
            {
                bool known = _layout?.Borderless == true || SelectedPaper != null &&
                    _layout?.Capabilities.HardMarginsByPaper.ContainsKey(SelectedPaper.Name) == true;
                return Loc.Get(known ? "PrintNoHardMargins" : "PrintHardMarginsUnknown");
            }
            static double Mm(double value) =>
                Math.Round(Units.PointsToUnit(Math.Max(0, value), LengthUnit.Millimeters), 1);
            return Loc.F("PrintHardMargins", Mm(m.LeftPt), Mm(m.TopPt), Mm(m.RightPt), Mm(m.BottomPt));
        }
    }

    public Thickness BindingGuide
    {
        get
        {
            if (!ShowPaperGuides || DisplayedSheet is not { } sheet || _previewDetails.Flip == PreviewFlip.None)
                return new Thickness();
            bool front = !OnExtraBack && sheet.IsFront;
            if (_previewDetails.FlipAtTopOrBottom(sheet.PaperSizePt))
                return front ? new Thickness(0, 3, 0, 0) : new Thickness(0, 0, 0, 3);
            return front ? new Thickness(3, 0, 0, 0) : new Thickness(0, 0, 3, 0);
        }
    }

    public Thickness HardMarginGuide(double width, double height)
    {
        if (!ShowPaperGuides || DisplayedSheet is not { } side || OnExtraBack) return new Thickness();
        var m = PrintPreviewDetails.DisplayMargins(side, SelectedPaper);
        var x = width / Math.Max(1, side.PaperSizePt.WidthPt);
        var y = height / Math.Max(1, side.PaperSizePt.HeightPt);
        return new Thickness(Math.Max(0, x * m.LeftPt), Math.Max(0, y * m.TopPt),
            Math.Max(0, x * m.RightPt), Math.Max(0, y * m.BottomPt));
    }

    private void DescribePreview()
    {
        OnPropertyChanged(nameof(PaperPreviewNote));
        OnPropertyChanged(nameof(DriverChoiceNote));
        OnPropertyChanged(nameof(MarginPreviewNote));
        OnPropertyChanged(nameof(BindingGuide));
    }

    partial void OnShowPaperGuidesChanged(bool value)
    {
        OnPropertyChanged(nameof(BindingGuide));
        _ = RefreshPreviewAsync();
    }

    private static DrawingImage MakeBlankReverse(SizePt paper)
    {
        var result = new DrawingImage(new GeometryDrawing(Brushes.White, null,
            new RectangleGeometry(new Rect(0, 0, paper.WidthPt, paper.HeightPt))));
        result.Freeze();
        return result;
    }
}
