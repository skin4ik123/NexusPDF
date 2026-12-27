namespace NexusPdf.Ux;

/// <summary>All distances in DIPs. The last row can be incomplete.</summary>
public readonly record struct CardViewport(int Columns, int Start, int End, double Offset, double Extent)
{
    public static CardViewport Measure(int count, double width, double height, double cellWidth, double cellHeight, double offset)
    {
        int columns = Math.Max(1, (int)(width / cellWidth));
        double extent = Math.Ceiling(count / (double)columns) * cellHeight;
        offset = Math.Clamp(offset, 0, Math.Max(0, extent - height));
        int start = Math.Max(0, (int)(offset / cellHeight) - 1) * columns;
        int end = Math.Min(count, ((int)Math.Ceiling((offset + height) / cellHeight) + 1) * columns);
        return new(columns, Math.Min(start, end), end, offset, extent);
    }
}

public static class ViewportLayout
{
    public static int CurrentPage(double[] bottoms, double anchor)
    {
        int low = 0, high = bottoms.Length;
        while (low < high)
        {
            int mid = (low + high) >> 1;
            if (bottoms[mid] <= anchor) low = mid + 1;
            else high = mid;
        }
        return Math.Min(bottoms.Length, low + 1);
    }

    public static (int Width, int Height) PreviewSize(int width, int height)
    {
        if ((long)width * height <= 6_000_000 && Math.Max(width, height) <= 8192) return (width, height);
        var scale = Math.Min(3072d / Math.Max(width, height), Math.Sqrt(1_500_000d / width / height));
        return (Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }
}
