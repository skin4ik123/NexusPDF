using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Domain;

/// <summary>One history entry. Repeated marks share the same immutable pixel array.</summary>
public sealed class RepeatImageOperation : DocumentOperationBase
{
    private readonly (int Page, ImageOverlay Mark, int Rotation)[] _copies;

    public RepeatImageOperation(IEnumerable<(int Page, ImageOverlay Mark, int Rotation)> copies) =>
        _copies = copies.ToArray();

    public override string Name => "Повтор изображения на страницах";
    // A rotated mark uses the coordinates it had before page rotation.
    // Store the inverse transform once so the writer rotates it exactly once.
    public static ImageOverlay ForTarget(ImageOverlay image, PdfPageDescriptor target,
        double relativeX, double relativeY, int rotation)
    {
        int inverse = ((rotation % 4) + 4) % 4;
        bool sideways = inverse % 2 != 0;
        double w = sideways ? image.HeightPt : image.WidthPt;
        double h = sideways ? image.WidthPt : image.HeightPt;
        double scale = Math.Min(1, Math.Min(target.WidthPoints / w, target.HeightPoints / h));
        double dx = w * scale / 2, dy = h * scale / 2;
        double cx = Math.Clamp(relativeX * target.WidthPoints, dx, Math.Max(dx, target.WidthPoints - dx));
        double cy = Math.Clamp(relativeY * target.HeightPoints, dy, Math.Max(dy, target.HeightPoints - dy));
        var (x, y) = OverlayDisplayMapper.RemapPoint(cx, cy, inverse,
            sideways ? target.HeightPoints : target.WidthPoints,
            sideways ? target.WidthPoints : target.HeightPoints);
        return image with
        {
            XPt = x - image.WidthPt * scale / 2, YPt = y - image.HeightPt * scale / 2,
            WidthPt = image.WidthPt * scale, HeightPt = image.HeightPt * scale
        };
    }

    protected override void ApplyCore(DocumentModel model)
    {
        ValidateIndices(model, _copies.Select(x => x.Page).ToArray());
        foreach (var (index, mark, rotation) in _copies)
        {
            var page = model.Pages[index];
            model.Pages[index] = page.WithOverlays([.. page.OverlayList, mark with
            {
                PlacedRotation = (page.RotationOffset + rotation + 4) % 4
            }]);
        }
    }
}
