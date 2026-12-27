using CommunityToolkit.Mvvm.Input;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class DocumentViewModel
{
    public bool ImageSelected => SelectedObject is { StoredId: null, Overlay: ImageOverlay };

    public bool ChangeImageLayer(ImageLayer layer)
    {
        if (IsBusy || SelectedObject is not { StoredId: null, Overlay: ImageOverlay image } s) return false;
        if (image.Layer == layer) return false;
        // Retain the original placement frame, including any later page rotation.
        Document.Session.Apply(new ReplaceOverlayOperation(s.Page.LogicalIndex, image, image with { Layer = layer }));
        ReselectAfterChange(s.Page, s.OverlayIndex);
        StatusText = Loc.Get(layer switch
        {
            ImageLayer.BehindPage => "IxBackHelp", ImageLayer.Multiply => "IxBlendHelp", _ => "IxTop"
        });
        return true;
    }

    [RelayCommand]
    private void AdjustImage()
    {
        if (IsBusy || SelectedObject is not { StoredId: null, Overlay: ImageOverlay image } s) return;
        var original = new LoadedImage(image.Bgra, image.PixelWidth, image.PixelHeight, image.EncodedJpeg);
        var pick = ImagePlaceDialog.Configure(WindowManager.ActiveOrFirst(), original, editing: image);
        if (pick == null || IsBusy || SelectedObject != s) return;
        double scaleX = image.WidthPt / image.PixelWidth, scaleY = image.HeightPt / image.PixelHeight;
        double w = pick.Image.PixelWidth * scaleX, h = pick.Image.PixelHeight * scaleY;
        var replacement = image with
        {
            Bgra = pick.Image.Bgra, PixelWidth = pick.Image.PixelWidth, PixelHeight = pick.Image.PixelHeight,
            EncodedJpeg = pick.Image.EncodedJpeg, Layer = pick.Layer, Opacity = pick.Opacity,
            // Keep ink anchored to the original placement frame. The display
            // mapper applies any later page rotation to this smaller frame.
            XPt = image.XPt + pick.TrimX * scaleX, YPt = image.YPt + pick.TrimY * scaleY,
            WidthPt = w, HeightPt = h
        };
        if (replacement == image) return;
        Document.Session.Apply(new ReplaceOverlayOperation(s.Page.LogicalIndex, image, replacement));
        ReselectAfterChange(s.Page, s.OverlayIndex);
    }

    [RelayCommand]
    private void RepeatImage()
    {
        if (!ImageSelected || IsBusy) return;
        string? input = TextPromptDialog.Ask(WindowManager.ActiveOrFirst(), Loc.Get("IxRepeat"),
            Loc.Get("IxRepeatHelp"), "1-" + PageCount);
        if (input == null) return;
        if (!PageRange.TryParse(input, PageCount, out var indices, out _))
        {
            System.Windows.MessageBox.Show(Loc.F("ExportRangeHint", PageCount), Loc.Get("IxRepeat"));
            return;
        }
        RepeatSelectedImage(indices);
    }

    public int RepeatSelectedImage(IReadOnlyList<int> indices)
    {
        if (IsBusy || SelectedObject is not { StoredId: null, Overlay: ImageOverlay raw } s) return 0;
        var image = (ImageOverlay)ToDisplayFrame(raw, s.Page);
        var size = s.Page.SizePt;
        double x = (image.XPt + image.WidthPt / 2) / size.WidthPoints;
        double y = (image.YPt + image.HeightPt / 2) / size.HeightPoints;
        int rotation = raw.PlacedRotation - s.Page.PageRef.RotationOffset;
        var copies = new List<(int, ImageOverlay, int)>();
        foreach (var page in indices.Distinct())
        {
            if (page == s.Page.LogicalIndex) continue;
            var to = Document.GetLogicalPageSize(page);
            copies.Add((page, RepeatImageOperation.ForTarget(image, to, x, y, rotation), rotation));
        }
        if (copies.Count > 0) Document.Session.Apply(new RepeatImageOperation(copies));
        StatusText = Loc.F("IxRepeated", copies.Count);
        return copies.Count;
    }
}
