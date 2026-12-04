namespace NexusPdf.Imaging.Scans;

/// <summary>
/// An 8-bit raster with one (grey) or three (RGB) interleaved channels, and
/// the few operations the scan encoders need. Plain loops over arrays: a
/// 300 dpi A4 page is 8.7 million pixels. Every output pixel depends only on
/// the input, so big passes run rows in parallel with the same result.
/// Masks are grey rasters holding 0 or 255.
/// </summary>
public sealed class ScanRaster
{
    public ScanRaster(int width, int height, int channels, byte[]? pixels = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (channels is not (1 or 3))
            throw new ArgumentOutOfRangeException(nameof(channels), "Grey or RGB only.");
        Width = width;
        Height = height;
        Channels = channels;
        Pixels = pixels ?? new byte[checked(width * height * channels)];
        if (Pixels.Length < width * height * channels)
            throw new ArgumentException("Too few pixels for the raster size.", nameof(pixels));
    }

    public int Width { get; }
    public int Height { get; }
    public int Channels { get; }
    public byte[] Pixels { get; }
    public int PixelCount => Width * Height;

    /// <summary>Below this many samples a pass is faster on one thread.</summary>
    private const int ParallelSamples = 1 << 18;

    /// <summary>Runs body(i) for every line; in parallel when the pass is big.</summary>
    internal static void Lines(int count, long samples, Action<int> body)
    {
        if (samples < ParallelSamples || count < 2)
        {
            for (var i = 0; i < count; i++) body(i);
            return;
        }
        Parallel.For(0, count, body);
    }

    public static ScanRaster Filled(int width, int height, byte value)
    {
        var r = new ScanRaster(width, height, 1);
        Array.Fill(r.Pixels, value);
        return r;
    }

    /// <summary>Luminance as Pillow computes it (ITU-R 601).</summary>
    public ScanRaster ToGray()
    {
        if (Channels == 1) return this;
        var g = new ScanRaster(Width, Height, 1);
        var src = Pixels;
        var dst = g.Pixels;
        var w = Width;
        Lines(Height, dst.Length, y =>
        {
            for (int i = y * w, j = i * 3, end = i + w; i < end; i++, j += 3)
                dst[i] = (byte)((src[j] * 19595 + src[j + 1] * 38470 + src[j + 2] * 7471 + 0x8000) >> 16);
        });
        return g;
    }

    /// <summary>Per pixel max(R,G,B) − min(R,G,B); zero for grey.</summary>
    public ScanRaster Chroma()
    {
        var c = new ScanRaster(Width, Height, 1);
        if (Channels == 1) return c;
        var src = Pixels;
        var dst = c.Pixels;
        var w = Width;
        Lines(Height, dst.Length, y =>
        {
            for (int i = y * w, j = i * 3, end = i + w; i < end; i++, j += 3)
            {
                int r = src[j], g = src[j + 1], b = src[j + 2];
                dst[i] = (byte)(Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)));
            }
        });
        return c;
    }

    /// <summary>Mean of every factor × factor block (the last blocks may be partial).</summary>
    public ScanRaster Reduce(int factor)
    {
        if (factor <= 1) return this;
        var w = (Width + factor - 1) / factor;
        var h = (Height + factor - 1) / factor;
        var n = Channels;
        var result = new ScanRaster(w, h, n);
        Lines(h, (long)Width * Height * n, by =>
        {
            var sums = new long[w * n];
            var counts = new int[w];
            var y1 = Math.Min(Height, (by + 1) * factor);
            for (var y = by * factor; y < y1; y++)
            {
                var row = y * Width * n;
                for (var x = 0; x < Width; x++)
                {
                    var bx = x / factor;
                    counts[bx]++;
                    for (var c = 0; c < n; c++)
                        sums[bx * n + c] += Pixels[row + x * n + c];
                }
            }
            var dst = by * w * n;
            for (var bx = 0; bx < w; bx++)
            {
                var count = counts[bx];
                for (var c = 0; c < n; c++)
                    result.Pixels[dst + bx * n + c] = (byte)((sums[bx * n + c] + count / 2) / count);
            }
        });
        return result;
    }

    /// <summary>Reduction to any smaller size, as Pillow's BOX filter does it.</summary>
    public ScanRaster ResizeBox(int width, int height)
    {
        if (width == Width && height == Height) return this;
        var horizontal = ResampleAxis(this, width, Height, horizontal: true);
        return ResampleAxis(horizontal, width, height, horizontal: false);
    }

    private static ScanRaster ResampleAxis(ScanRaster src, int width, int height, bool horizontal)
    {
        var n = src.Channels;
        var dst = new ScanRaster(width, height, n);
        var srcLength = horizontal ? src.Width : src.Height;
        var dstLength = horizontal ? width : height;
        if (srcLength == dstLength)
        {
            Array.Copy(src.Pixels, dst.Pixels, dst.Pixels.Length);
            return dst;
        }
        var scale = (double)srcLength / dstLength;
        // Pillow's BOX: the source pixels whose centres fall inside the output
        // pixel, weighted equally. The fidelity limits of the scan encoder were
        // measured with exactly this reduction.
        var filterScale = Math.Max(1.0, scale);
        var support = 0.5 * filterScale;
        var starts = new int[dstLength];
        var weights = new double[dstLength][];
        for (var o = 0; o < dstLength; o++)
        {
            var center = (o + 0.5) * scale;
            var first = Math.Max(0, (int)(center - support + 0.5));
            var last = Math.Min(srcLength, (int)(center + support + 0.5));
            if (last <= first) last = Math.Min(srcLength, first + 1);
            var w = new double[last - first];
            double total = 0;
            for (var s = first; s < last; s++)
            {
                var x = (s - center + 0.5) / filterScale;
                var value = x >= -0.5 && x < 0.5 ? 1.0 : 0.0;
                w[s - first] = value;
                total += value;
            }
            if (total <= 0)
            {
                w = new[] { 1.0 };
                total = 1;
                first = Math.Min(srcLength - 1, (int)center);
            }
            for (var k = 0; k < w.Length; k++) w[k] /= total;
            starts[o] = first;
            weights[o] = w;
        }
        var lines = horizontal ? height : width;
        Lines(lines, (long)src.Width * src.Height * n, line =>
        {
            for (var o = 0; o < dstLength; o++)
            {
                var w = weights[o];
                for (var c = 0; c < n; c++)
                {
                    double acc = 0;
                    for (var k = 0; k < w.Length; k++)
                    {
                        var s = starts[o] + k;
                        var index = horizontal ? (line * src.Width + s) : (s * src.Width + line);
                        acc += w[k] * src.Pixels[index * n + c];
                    }
                    var d = horizontal ? (line * width + o) : (o * width + line);
                    dst.Pixels[d * n + c] = (byte)Math.Clamp((int)(acc + 0.5), 0, 255);
                }
            }
        });
        return dst;
    }

    /// <summary>
    /// Lanczos-3 reduction, as Pillow's LANCZOS with reducing_gap 3: a box
    /// reduction by a whole factor first, then Lanczos for the rest, so letters
    /// stay crisp instead of going soft.
    /// </summary>
    public ScanRaster ResizeLanczos(int width, int height)
    {
        if (width == Width && height == Height) return this;
        var source = this;
        var factor = (int)Math.Floor(Math.Min((double)Width / width, (double)Height / height) / 3.0);
        if (factor > 1)
            source = Reduce(factor);
        var horizontal = Lanczos(source, width, source.Height, horizontal: true);
        return Lanczos(horizontal, width, height, horizontal: false);
    }

    private static double Sinc(double x) => x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);

    private static ScanRaster Lanczos(ScanRaster src, int width, int height, bool horizontal)
    {
        var n = src.Channels;
        var srcLength = horizontal ? src.Width : src.Height;
        var dstLength = horizontal ? width : height;
        var dst = new ScanRaster(width, height, n);
        if (srcLength == dstLength)
        {
            Array.Copy(src.Pixels, dst.Pixels, dst.Pixels.Length);
            return dst;
        }
        var scale = (double)srcLength / dstLength;
        var filterScale = Math.Max(1.0, scale);
        var support = 3.0 * filterScale;
        var starts = new int[dstLength];
        var weights = new int[dstLength][];
        for (var o = 0; o < dstLength; o++)
        {
            var center = (o + 0.5) * scale;
            var first = Math.Max(0, (int)Math.Floor(center - support));
            var last = Math.Min(srcLength - 1, (int)Math.Ceiling(center + support));
            var w = new double[last - first + 1];
            double total = 0;
            for (var s = first; s <= last; s++)
            {
                var x = (s + 0.5 - center) / filterScale;
                var value = Math.Abs(x) < 3 ? Sinc(x) * Sinc(x / 3) : 0;
                w[s - first] = value;
                total += value;
            }
            // Fixed point (14 bits) keeps the inner loop in integers.
            var fixedWeights = new int[w.Length];
            for (var k = 0; k < w.Length; k++)
                fixedWeights[k] = (int)Math.Round(w[k] / total * 16384);
            starts[o] = first;
            weights[o] = fixedWeights;
        }
        var lines = horizontal ? height : width;
        var srcStride = src.Width * n;
        Parallel.For(0, lines, line =>
        {
            for (var o = 0; o < dstLength; o++)
            {
                var w = weights[o];
                var start = starts[o];
                for (var c = 0; c < n; c++)
                {
                    var acc = 8192;
                    if (horizontal)
                    {
                        var index = line * srcStride + start * n + c;
                        for (var k = 0; k < w.Length; k++, index += n)
                            acc += w[k] * src.Pixels[index];
                        dst.Pixels[(line * width + o) * n + c] = (byte)Math.Clamp(acc >> 14, 0, 255);
                    }
                    else
                    {
                        var index = start * srcStride + line * n + c;
                        for (var k = 0; k < w.Length; k++, index += srcStride)
                            acc += w[k] * src.Pixels[index];
                        dst.Pixels[(o * width + line) * n + c] = (byte)Math.Clamp(acc >> 14, 0, 255);
                    }
                }
            }
        });
        return dst;
    }

    /// <summary>Bilinear resampling (used to spread a coarse paper map over the page).</summary>
    public ScanRaster ResizeBilinear(int width, int height)
    {
        if (width == Width && height == Height) return this;
        var n = Channels;
        var dst = new ScanRaster(width, height, n);
        var sx = (double)Width / width;
        var sy = (double)Height / height;
        var x0 = new int[width];
        var x1 = new int[width];
        var fx = new int[width];
        for (var x = 0; x < width; x++)
        {
            var p = Math.Clamp((x + 0.5) * sx - 0.5, 0, Width - 1);
            x0[x] = (int)p;
            x1[x] = Math.Min(Width - 1, x0[x] + 1);
            fx[x] = (int)((p - x0[x]) * 256);
        }
        Lines(height, (long)width * height * n, y =>
        {
            var py = Math.Clamp((y + 0.5) * sy - 0.5, 0, Height - 1);
            var y0 = (int)py;
            var y1 = Math.Min(Height - 1, y0 + 1);
            var fy = (int)((py - y0) * 256);
            var r0 = y0 * Width;
            var r1 = y1 * Width;
            var d = y * width * n;
            for (var x = 0; x < width; x++)
            {
                for (var c = 0; c < n; c++)
                {
                    int a = Pixels[(r0 + x0[x]) * n + c], b = Pixels[(r0 + x1[x]) * n + c];
                    int e = Pixels[(r1 + x0[x]) * n + c], f = Pixels[(r1 + x1[x]) * n + c];
                    var top = a * 256 + (b - a) * fx[x];
                    var bottom = e * 256 + (f - e) * fx[x];
                    dst.Pixels[d + x * n + c] = (byte)((top * 256 + (bottom - top) * fy + 32768) >> 16);
                }
            }
        });
        return dst;
    }

    /// <summary>Largest value in a size × size neighbourhood, per channel.</summary>
    public ScanRaster MaxFilter(int size) => RankFilter(size, max: true);

    /// <summary>Smallest value in a size × size neighbourhood, per channel.</summary>
    public ScanRaster MinFilter(int size) => RankFilter(size, max: false);

    private ScanRaster RankFilter(int size, bool max)
    {
        var r = size / 2;
        if (r <= 0) return this;
        var rows = new ScanRaster(Width, Height, Channels);
        var n = Channels;
        var samples = (long)Pixels.Length * size;
        Lines(Height, samples, y =>
        {
            var row = y * Width;
            for (var x = 0; x < Width; x++)
            {
                var lo = Math.Max(0, x - r);
                var hi = Math.Min(Width - 1, x + r);
                for (var c = 0; c < n; c++)
                {
                    int v = Pixels[(row + lo) * n + c];
                    for (var k = lo + 1; k <= hi; k++)
                    {
                        int p = Pixels[(row + k) * n + c];
                        v = max ? Math.Max(v, p) : Math.Min(v, p);
                    }
                    rows.Pixels[(row + x) * n + c] = (byte)v;
                }
            }
        });
        var result = new ScanRaster(Width, Height, Channels);
        Lines(Height, samples, y =>
        {
            var lo = Math.Max(0, y - r);
            var hi = Math.Min(Height - 1, y + r);
            for (var x = 0; x < Width; x++)
            {
                for (var c = 0; c < n; c++)
                {
                    int v = rows.Pixels[(lo * Width + x) * n + c];
                    for (var k = lo + 1; k <= hi; k++)
                    {
                        int p = rows.Pixels[(k * Width + x) * n + c];
                        v = max ? Math.Max(v, p) : Math.Min(v, p);
                    }
                    result.Pixels[(y * Width + x) * n + c] = (byte)v;
                }
            }
        });
        return result;
    }

    /// <summary>Mean over a (2·radius+1)² box, edges extended (Pillow's BoxBlur).</summary>
    public ScanRaster BoxBlur(int radius)
    {
        if (radius <= 0) return this;
        var n = Channels;
        var size = 2 * radius + 1;
        var rows = new int[Width * Height * n];
        Lines(Height, rows.Length, y =>
        {
            var row = y * Width;
            for (var c = 0; c < n; c++)
            {
                var acc = 0;
                for (var k = -radius; k <= radius; k++)
                    acc += Pixels[(row + Math.Clamp(k, 0, Width - 1)) * n + c];
                for (var x = 0; x < Width; x++)
                {
                    rows[(row + x) * n + c] = acc;
                    acc += Pixels[(row + Math.Min(Width - 1, x + radius + 1)) * n + c] -
                           Pixels[(row + Math.Max(0, x - radius)) * n + c];
                }
            }
        });
        var result = new ScanRaster(Width, Height, n);
        var area = size * size;
        Lines(Width, rows.Length, x =>
        {
            for (var c = 0; c < n; c++)
            {
                var acc = 0;
                for (var k = -radius; k <= radius; k++)
                    acc += rows[(Math.Clamp(k, 0, Height - 1) * Width + x) * n + c];
                for (var y = 0; y < Height; y++)
                {
                    result.Pixels[(y * Width + x) * n + c] = (byte)((acc + area / 2) / area);
                    acc += rows[(Math.Min(Height - 1, y + radius + 1) * Width + x) * n + c] -
                           rows[(Math.Max(0, y - radius) * Width + x) * n + c];
                }
            }
        });
        return result;
    }

    /// <summary>The darkest pixel of every step × step block (thin pale lines survive).</summary>
    public ScanRaster MinReduce(int step)
    {
        if (step <= 1) return this;
        var w = Math.Max(1, Width / step);
        var h = Math.Max(1, Height / step);
        var result = new ScanRaster(w, h, 1);
        var gray = ToGray();
        for (var by = 0; by < h; by++)
        {
            for (var bx = 0; bx < w; bx++)
            {
                var v = 255;
                for (var y = by * step; y < Math.Min(Height, (by + 1) * step); y++)
                {
                    var row = y * Width;
                    for (var x = bx * step; x < Math.Min(Width, (bx + 1) * step); x++)
                        v = Math.Min(v, gray.Pixels[row + x]);
                }
                result.Pixels[by * w + bx] = (byte)v;
            }
        }
        return result;
    }

    /// <summary>Histogram of a grey raster.</summary>
    public int[] Histogram()
    {
        var hist = new int[256];
        var length = PixelCount * Channels;
        for (var i = 0; i < length; i++) hist[Pixels[i]]++;
        return hist;
    }

    /// <summary>Share of a mask that is set (0..1).</summary>
    public double Coverage()
    {
        long set = 0;
        var length = PixelCount;
        for (var i = 0; i < length; i++)
            if (Pixels[i] != 0) set++;
        return (double)set / Math.Max(1, length);
    }

    /// <summary>Mask dilated by <paramref name="radius"/> pixels (square neighbourhood).</summary>
    public ScanRaster Grow(int radius) => MaxFilter(2 * radius + 1);

    /// <summary>The value below which a share <paramref name="q"/> of the histogram lies.</summary>
    public static int Percentile(int[] hist, double q)
    {
        long total = 0;
        foreach (var c in hist) total += c;
        long acc = 0;
        for (var v = 0; v < hist.Length; v++)
        {
            acc += hist[v];
            if (acc >= total * q) return v;
        }
        return 255;
    }

    /// <summary>Otsu's threshold; the middle of the gap when several levels tie.</summary>
    public static int OtsuThreshold(int[] hist)
    {
        long total = 0, sumAll = 0;
        for (var i = 0; i < 256; i++)
        {
            total += hist[i];
            sumAll += (long)i * hist[i];
        }
        if (total == 0) return 128;
        long wB = 0, sumB = 0;
        double best = -1;
        int first = 128, last = 128;
        for (var i = 0; i < 256; i++)
        {
            wB += hist[i];
            if (wB == 0) continue;
            var wF = total - wB;
            if (wF == 0) break;
            sumB += (long)i * hist[i];
            var mB = (double)sumB / wB;
            var mF = (double)(sumAll - sumB) / wF;
            var between = (double)wB * wF * (mB - mF) * (mB - mF);
            if (between > best * (1 + 1e-9))
            {
                best = between;
                first = last = i;
            }
            else if (between >= best * (1 - 1e-9))
            {
                last = i;
            }
        }
        return (first + last) / 2;
    }
}
