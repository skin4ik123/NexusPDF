namespace NexusPdf.Imaging;

/// <summary>Contrast and edge recovery on the original raster. Extra storage is
/// limited to three lines, independent of page height. No geometric resampling.</summary>
public static class ScanDetail
{
    public static bool Apply(byte[] pixels, int width, int height, int contrast, int sharpness, CancellationToken ct = default)
    {
        if (width < 1 || height < 1 || pixels.Length != checked(width * height * 4))
            throw new ArgumentException(nameof(pixels));
        contrast = Math.Clamp(contrast, 0, 100);
        sharpness = Math.Clamp(sharpness, 0, 100);
        if (contrast == 0 && sharpness == 0) return false;
        var prev = new int[width+2];
        var line = new int[width+2];
        var next = new int[width+2];
        void Read(int y, int[] dest)
        {
            int p = y*width*4;
            for (int x=1; x<=width; ++x, p+=4)
                dest[x] = (pixels[p]*29 + pixels[p+1]*150 + pixels[p+2]*77 + 128) >> 8;
            dest[0] = dest[1];
            dest[width+1] = dest[width];
        }
        bool changed = false;
        Read(0, line);
        Array.Copy(line,prev,line.Length);
        for (int y=0; y<height; y++)
        {
            ct.ThrowIfCancellationRequested();
            if (y+1 < height) Read(y+1, next);
            else Array.Copy(line,next,line.Length);
            for (int x=1, p=y*width*4; x<=width; ++x, p+=4)
            {
                int value = line[x];
                int mean = (prev[x-1] + prev[x]*2 + prev[x+1] +
                    2*(line[x-1] + value*2 + line[x+1]) +
                    next[x-1] + next[x]*2 + next[x+1]+8) >> 4;
                int edge = value-mean;
                // Suppress fine noise. A limited correction avoids bright halos.
                int boost = Math.Abs(edge) < 4 ? 0 : Math.Clamp(edge * sharpness / 70, -36, 24);
                int shift = boost + (value-174)*contrast/200;
                if (shift == 0 || pixels[p+3] == 0) continue;
                for (int k=p; k<=p+2; k++)
                {
                    byte corrected = (byte)Math.Clamp(pixels[k]+shift,0,255);
                    changed |= pixels[k] != corrected;
                    pixels[k] = corrected;
                }
            }
            (prev,line,next) = (line,next,prev);
        }
        return changed;
    }
}
