namespace NexusPdf.Imaging;

/// <summary>Unassociated BGRA input and output. Estimate paper colour locally so a
/// phone photo with a shadow does not acquire a hard rectangular outline.</summary>
public static class InkOnPaper
{
    public sealed record Result(byte[] Pixels, int Width, int Height);
    private readonly record struct Paper(int Blue, int Green, int Red);

    public static Result Prepare(byte[] source, int width, int height, bool removePaper, int threshold,
        bool trim, uint? ink, CancellationToken ct = default)
    {
        if (width < 1 || height < 1 || source.Length != checked(width * height * 4))
            throw new ArgumentException(nameof(source));
        ct.ThrowIfCancellationRequested();
        if (!removePaper && !trim && ink == null) return new(source, width, height);
        int cell = Math.Max(48, Math.Max(width, height) / 18);
        int cols = (width + cell - 1) / cell, rows = (height + cell - 1) / cell;
        var paper = new Paper[cols * rows];
        if (removePaper)
        {
            // Use the bright part of a neighbourhood, ignoring transparent pixels.
            var hist = new int[768];
            for (int y = 0; y < rows; y++)
            for (int x = 0; x < cols; x++)
            {
                ct.ThrowIfCancellationRequested();
                Array.Clear(hist);
                int samples = 0;
                for (int j = Math.Max(0, y * cell - cell / 2); j < Math.Min(height, (y+1)*cell + cell/2); j += 2)
                for (int i = Math.Max(0, x * cell - cell / 2); i < Math.Min(width, (x+1)*cell + cell/2); i += 2)
                {
                    int k = (j*width + i)*4;
                    if (source[k+3] < 245) continue;
                    hist[source[k]]++;
                    hist[256 + source[k+1]]++;
                    hist[512 + source[k+2]]++;
                    samples++;
                }
                int Channel(int offset)
                {
                    if (samples < 4) return 255;
                    int left = samples / 6;
                    for (int i = 255; i >= 160; --i)
                        if ((left -= hist[offset+i]) < 0) return i;
                    return 255; // Dark ink covering an entire cell is not paper.
                }
                paper[y*cols+x] = new(Channel(0), Channel(256), Channel(512));
            }
        }
        var pixels = new byte[source.Length];
        int leftEdge = width, rightEdge = -1, top = height, bottom = -1;
        int floor = Math.Clamp(threshold, 0, 100);
        for (int y = 0; y < height; y++)
        {
            ct.ThrowIfCancellationRequested();
            for (int x = 0, p = y*width*4; x < width; x++, p+=4)
            {
                int a = source[p+3], b = source[p], g = source[p+1], r = source[p+2];
                if (a == 0) continue;
                if (removePaper)
                {
                    var white = paper[y / cell * cols + x / cell];
                    // Solve the white-matte equation for ink and coverage. Existing
                    // transparency multiplies coverage, never becomes opaque.
                    b = Math.Min(255, b*255 / white.Blue);
                    g = Math.Min(255, g*255 / white.Green);
                    r = Math.Min(255, r*255 / white.Red);
                    int density = 255 - Math.Min(b, Math.Min(g,r));
                    if (density <= floor) continue;
                    a = a * (density-floor) / (255-floor);
                    b = 255 - (255-b)*255 / density;
                    g = 255 - (255-g)*255 / density;
                    r = 255 - (255-r)*255 / density;
                }
                if (ink is { } colour)
                {
                    b = (byte)colour; g = (byte)(colour >> 8); r = (byte)(colour >> 16);
                }
                pixels[p] = (byte)b; pixels[p+1] = (byte)g; pixels[p+2] = (byte)r; pixels[p+3] = (byte)a;
                if (a < 2) continue;
                leftEdge = Math.Min(leftEdge,x); top = Math.Min(top,y);
                rightEdge = Math.Max(rightEdge,x); bottom = y;
            }
        }
        if (rightEdge < 0) return new([],0,0);
        if (!trim) return new(pixels,width,height);
        int pad = Math.Max(2, Math.Min(width,height)/100);
        leftEdge = Math.Max(0,leftEdge-pad); top = Math.Max(0,top-pad);
        int w = Math.Min(width,rightEdge+pad+1)-leftEdge, h = Math.Min(height,bottom+pad+1)-top;
        if (w == width && h == height) return new(pixels,width,height);
        var cropped = new byte[w*h*4];
        for (int y=0; y<h; y++)
            Buffer.BlockCopy(pixels, ((top+y)*width+leftEdge)*4, cropped, y*w*4, w*4);
        return new(cropped,w,h);
    }
}
