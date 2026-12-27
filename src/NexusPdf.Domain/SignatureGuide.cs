using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Domain;

/// <summary>All coordinates are in displayed PDF points, never in preview pixels or zoomed DIU.</summary>
public readonly record struct SignatureBox(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool Intersects(SignatureBox other) =>
        X < other.Right && Right > other.X && Y < other.Bottom && Bottom > other.Y;
}

public sealed record SignatureSpot(SignatureBox Box, bool IsField, bool Overlap);

/// <summary>
/// Suggestions for a graphic mark only. A horizontal rule, a printed box or an unsigned
/// form widget can be a hint. No position is applied until the user has reviewed it.
/// </summary>
public sealed class SignatureGuide
{
    private readonly PdfPageDescriptor _page;
    private readonly double _dx, _dy, _width, _height;
    private readonly int _columns, _rows;
    private readonly byte[] _ink;
    private readonly List<SignatureBox> _text = [];
    private readonly List<SignatureBox> _labels = [];
    private readonly List<SignatureBox> _widgets = [];
    public IReadOnlyList<SignatureSpot> Suggestions { get; }

    public SignatureGuide(PdfPageDescriptor page, RenderedPageImage raster, double widthPercent,
        double aspect, int turns, IReadOnlyList<PdfTextWord> words, IReadOnlyList<PdfFormFieldArea> fields,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!(page.WidthPoints > 0 && page.HeightPoints > 0 && aspect > 0 && widthPercent is > 0 and <= 100)
            || !double.IsFinite(page.WidthPoints + page.HeightPoints + aspect))
            throw new ArgumentException("Invalid page or signature size.");
        _page = page;
        _width = Math.Min(page.WidthPoints * widthPercent / 100, page.HeightPoints / aspect);
        _height = _width * aspect;
        _columns = raster.PixelWidth;
        _rows = raster.PixelHeight;
        if (_columns is <= 0 or > 2048 || _rows is <= 0 or > 2048 ||
            raster.Stride < 4 * _columns || raster.Bgra.LongLength < (long)raster.Stride * _rows)
            throw new ArgumentException("Invalid signature preview.", nameof(raster));
        _dx = page.WidthPoints / _columns;
        _dy = page.HeightPoints / _rows;
        _ink = new byte[_columns * _rows];
        for (int y = 0; y < _rows; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (int x = 0, i = y * raster.Stride; x < _columns; x++, i += 4)
            {
                var pixels = raster.Bgra;
                if (pixels[i + 3] > 100 && pixels[i] + 2 * pixels[i + 1] + pixels[i + 2] < 4 * 178)
                    _ink[y * _columns + x] = 1;
            }
        }

        // The engine supplies words in native PDF coordinates (Y up), unlike
        // fields and the rendered page, which already include pending rotations.
        turns = (turns % 4 + 4) % 4;
        double originalH = turns % 2 == 0 ? page.HeightPoints : page.WidthPoints;
        (double X, double Y) Map(double x, double y) =>
            OverlayDisplayMapper.RemapPoint(x, originalH - y, turns, page.WidthPoints, page.HeightPoints);
        foreach (var word in words)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(word.Text) || word.Text.All(c => c == '_')) continue;
            var a = Map(word.RectPt.Left, word.RectPt.Top);
            var b = Map(word.RectPt.Right, word.RectPt.Bottom);
            var box = new SignatureBox(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y),
                Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
            _text.Add(box);
            if (word.Text.Contains("signature", StringComparison.OrdinalIgnoreCase) ||
                word.Text.Contains("подпис", StringComparison.OrdinalIgnoreCase) ||
                word.Text.Contains("підпис", StringComparison.OrdinalIgnoreCase))
                _labels.Add(box);
        }

        var hints = new List<(SignatureBox Box, bool Field)>();
        foreach (var field in fields)
        {
            var region = new SignatureBox(field.XPt, field.YPt, field.WidthPt, field.HeightPt);
            _widgets.Add(region);
            if (!field.IsReadOnly && field.Kind == PdfFormFieldKind.Signature &&
                region.Width > _width * .65 && region.Height > _height * .5)
                hints.Add((FitInside(region), true));
        }
        DetectRules(hints, ct);
        // Bound both the number of alternatives and the cost of reviewing noisy scans.
        var candidates = new List<(SignatureSpot Spot, double Score)>();
        foreach (var (box, field) in hints)
        {
            ct.ThrowIfCancellationRequested();
            if (candidates.Any(c => Math.Abs(c.Spot.Box.X - box.X) < 3 && Math.Abs(c.Spot.Box.Y - box.Y) < 4))
                continue;
            bool overlap = OverlapsInk(box);
            bool labelled = _labels.Any(label => label.Right >= box.X - _width && label.X <= box.Right + 12 &&
                label.Bottom >= box.Y && label.Y <= box.Bottom + 32);
            var score = (overlap ? -8 : 0) + (labelled ? 4 : 0) + (field ? 2 : 0) + box.Bottom / page.HeightPoints;
            candidates.Add((new SignatureSpot(box, field, overlap), score));
        }
        Suggestions = candidates.OrderByDescending(c => c.Score).Take(24).Select(c => c.Spot).ToArray();
    }

    public SignatureBox At(double x, double y, SignatureBox? from = null)
    {
        var w = from?.Width ?? _width;
        var h = from?.Height ?? _height;
        return new SignatureBox(Math.Clamp(x - w / 2, 0, Math.Max(0, _page.WidthPoints - w)),
            Math.Clamp(y - h / 2, 0, Math.Max(0, _page.HeightPoints - h)), w, h);
    }

    private SignatureBox FitInside(SignatureBox region)
    {
        var scale = Math.Min(1, Math.Min(region.Width / _width, region.Height / _height) * .92);
        return At(region.X + region.Width / 2, region.Y + region.Height / 2,
            new SignatureBox(0, 0, _width * scale, _height * scale));
    }

    public bool OverlapsWidget(SignatureBox box) => _widgets.Any(box.Intersects);

    public bool OverlapsInk(SignatureBox box)
    {
        if (_text.Any(box.Intersects)) return true;
        int left = Math.Clamp((int)(box.X / _dx), 0, _columns);
        int right = Math.Clamp((int)Math.Ceiling(box.Right / _dx), left, _columns);
        int top = Math.Clamp((int)(box.Y / _dy), 0, _rows);
        int bottom = Math.Clamp((int)Math.Ceiling(box.Bottom / _dy), top, _rows);
        int count = 0;
        for (int y = top; y < bottom; y++)
            for (int x = left; x < right; x++)
                if (_ink[y * _columns + x] != 0 && ++count >= 5) return true;
        return false;
    }

    private void DetectRules(List<(SignatureBox Box, bool Field)> hints, CancellationToken ct)
    {
        var rules = new List<(int Left, int Right, int Y)>();
        int min = Math.Max(16, (int)(_width * .72 / _dx));
        for (int y = 0; y < _rows; y++)
        {
            ct.ThrowIfCancellationRequested();
            int start = -1, end = -1, count = 0;
            for (int x = 0; x <= _columns; x++)
            {
                if (x < _columns && _ink[y * _columns + x] != 0)
                {
                    if (start < 0) start = x;
                    end = x;
                    count++;
                    continue;
                }
                if (start < 0 || (x < _columns && x - end <= 2)) continue;
                int length = end - start + 1;
                if (length >= min && length < _columns * .92 && count >= length * .87 &&
                    !rules.TakeLast(10).Any(r => y - r.Y <= 3 && Math.Abs(r.Left - start) < 4 && Math.Abs(r.Right - end) < 4))
                {
                    rules.Add((start, end, y));
                    if (rules.Count >= 256) break;
                }
                start = -1;
                count = 0;
            }
            if (rules.Count >= 256) break;
        }

        foreach (var r in rules)
        {
            ct.ThrowIfCancellationRequested();
            double width = (r.Right - r.Left + 1) * _dx;
            var scale = Math.Min(1, width / _width * .95);
            double y = (r.Y - 2) * _dy - _height * scale;
            var upper = rules.LastOrDefault(a => a.Y < r.Y && Math.Abs(a.Left - r.Left) < 5 &&
                Math.Abs(a.Right - r.Right) < 5 && (r.Y - a.Y) * _dy >= _height * .5 &&
                (r.Y - a.Y) * _dy < _height * 3);
            if (upper.Right > 0 && Side(r.Left, upper.Y, r.Y) && Side(r.Right, upper.Y, r.Y))
            {
                hints.Add((FitInside(new SignatureBox(r.Left * _dx, upper.Y * _dy, width, (r.Y - upper.Y) * _dy)), true));
            }
            else if (y >= 0 && RoomAbove(r.Left, r.Right, r.Y))
            {
                hints.Add((new SignatureBox(r.Left * _dx + (width - _width * scale) / 2,
                    y, _width * scale, _height * scale), false));
            }
        }
    }

    private bool RoomAbove(int left, int right, int y)
    {
        if (y < 4) return false;
        int count = 0;
        for (int x = left; x <= right; x++) count += _ink[(y - 4) * _columns + x];
        return count < (right - left + 1) / 2;
    }

    private bool Side(int x, int top, int bottom)
    {
        int dark = 0;
        for (int y = top; y <= bottom; y++)
            for (int i = Math.Max(0, x - 2); i <= Math.Min(x + 2, _columns - 1); i++)
                if (_ink[y * _columns + i] != 0) { dark++; break; }
        return dark >= (bottom - top + 1) * .8;
    }
}
