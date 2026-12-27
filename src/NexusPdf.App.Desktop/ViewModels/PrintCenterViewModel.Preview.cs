using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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

    // The shortcut changes the source selection only. It never submits a print
    // job, copies a blank back or mistakes one poster tile for a PDF page.
    private int[] _previewSourceIndices = [];
    private string? _previewRange;
    private bool _returnToAll;

    [ObservableProperty] private string _previewPages = "";
    [ObservableProperty] private string _previewAction = "";
    [ObservableProperty] private string _previewActionHint = "";

    private void UpdatePreviewSelection()
    {
        _previewSourceIndices = !OnExtraBack && DisplayedSheet is { } sheet
            ? sheet.Pages.Select(page => page.SourcePageIndex).ToArray() : [];
        var pages = PageRangeParser.Normalize(_previewSourceIndices);
        if (Scope != PageScope.Range || RangeText != _previewRange) _previewRange = null;
        _returnToAll = _layout != null && Scope != PageScope.All &&
            (Scope == PageScope.CurrentPage || _previewRange != null || _sourcePages == _previewSourceIndices.Length);

        PreviewPages = _layout == null ? "" : _previewSourceIndices.Length == 0
            ? Loc.Get("PrintEmptySide") : Loc.F("PrintPreviewPdfPages", pages, _document.PageCount);
        PreviewAction = _returnToAll ? Loc.Get("PrintAll") : _previewSourceIndices.Length switch
        {
            0 => Loc.Get("PrintOnlyThese"),
            1 => Loc.F("PrintOnlyPage", pages),
            _ => pages.Length <= 8 ? Loc.F("PrintOnlyPages", pages) : Loc.Get("PrintOnlyThese"),
        };
        PreviewActionHint = _returnToAll ? Loc.Get("PrintAll") : _previewSourceIndices.Length == 0
            ? Loc.Get("PrintEmptySide") : Loc.F(IsPoster ? "PrintOnlyPosterHint" : "PrintOnlyHint", pages);
        TogglePreviewPagesCommand.NotifyCanExecuteChanged();
    }

    private bool CanTogglePreviewPages => _returnToAll || _previewSourceIndices.Length > 0;

    [RelayCommand(CanExecute = nameof(CanTogglePreviewPages))]
    private void TogglePreviewPages()
    {
        if (_returnToAll)
        {
            Parity = PageParity.All;
            Scope = PageScope.All;
            return;
        }
        if (_previewSourceIndices.Length == 0) return;
        if (_previewSourceIndices.Length == 1)
        {
            SetPageText(PageText(_previewSourceIndices[0] + 1));
            Scope = PageScope.CurrentPage;
            return;
        }

        // The resolver will reverse the range once more, so first undo the
        // user's reverse-order setting. Keep parity, layout and duplex intact.
        var indices = ReversePages ? Enumerable.Reverse(_previewSourceIndices).ToArray() : _previewSourceIndices;
        _previewRange = PageRangeParser.Normalize(indices);
        RangeText = _previewRange;
        Scope = PageScope.Range;
    }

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
