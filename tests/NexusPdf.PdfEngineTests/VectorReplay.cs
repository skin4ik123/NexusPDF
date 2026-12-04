using System.Reflection;
using System.Runtime.InteropServices;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Обратное воспроизведение векторной записи страницы через MuPDF в растр.
/// Так запись проверяется без принтера и без WPF: если воспроизведение
/// совпадает с обычным растром страницы, значит, в записи есть всё — пути,
/// цвета, глифы, картинки, обрезки и прозрачность на своих местах.
/// </summary>
internal static class VectorReplay
{
    private static readonly ConstructorInfo FloatPointer = typeof(SWIGTYPE_p_float).GetConstructor(
        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null, [typeof(IntPtr), typeof(bool)], null)!;

    private static readonly MethodInfo FloatAddress = typeof(SWIGTYPE_p_float).GetMethod("getCPtr",
        BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public, [typeof(SWIGTYPE_p_float)])!;

    /// <summary>Лист в BGRA: <paramref name="pxPerPt"/> точек на пункт, белая бумага.</summary>
    public static RenderedPageImage ToImage(VectorDrawing drawing, int width, int height, double pxPerPt)
    {
        var colour = Marshal.AllocHGlobal(16);
        try
        {
            using var pixmap = new FzPixmap(mupdf.mupdf.fz_device_bgr(), width, height, new FzSeparations(), 1);
            pixmap.fz_clear_pixmap_with_value(255);
            using var device = mupdf.mupdf.fz_new_draw_device(new FzMatrix(), pixmap);
            var scale = new VectorMatrix(pxPerPt, 0, 0, pxPerPt, 0, 0);
            var pops = new Stack<Action>();
            var rgb = mupdf.mupdf.fz_device_rgb();
            var cp = new FzColorParams();
            var infinite = new FzRect(FzRect.Fixed.Fixed_INFINITE);

            foreach (var op in drawing.Ops)
            {
                switch (op)
                {
                    case VectorFill fill:
                        device.fz_fill_path(Path(fill.Path), fill.EvenOdd ? 1 : 0, Fz(fill.Matrix.Then(scale)),
                            rgb, Colour(colour, fill.Argb), Alpha(fill.Argb), cp);
                        break;
                    case VectorStroke stroke:
                        device.fz_stroke_path(Path(stroke.Path), Stroke(stroke.Style), Fz(stroke.Matrix.Then(scale)),
                            rgb, Colour(colour, stroke.Argb), Alpha(stroke.Argb), cp);
                        break;
                    case VectorClip clip:
                        device.fz_clip_path(Path(clip.Path), clip.EvenOdd ? 1 : 0, Fz(clip.Matrix.Then(scale)), infinite);
                        pops.Push(device.fz_pop_clip);
                        break;
                    case VectorImage image:
                        device.fz_fill_image(Image(image.Width, image.Height, image.Pbgra, alpha: false),
                            Fz(image.Matrix.Then(scale)), 1, cp);
                        break;
                    case VectorMask mask:
                        device.fz_clip_image_mask(Image(mask.Width, mask.Height, mask.Alpha, alpha: true),
                            Fz(mask.Matrix.Then(scale)), infinite);
                        pops.Push(device.fz_pop_clip);
                        break;
                    case VectorOpacity opacity:
                        device.fz_begin_group(infinite, new FzColorspace(), 1, 0, 0, opacity.Alpha);
                        pops.Push(device.fz_end_group);
                        break;
                    case VectorPop:
                        pops.Pop()();
                        break;
                }
            }
            device.fz_close_device();

            var stride = width * 4;
            var bytes = new byte[stride * height];
            var samples = (IntPtr)pixmap.fz_pixmap_samples_int();
            var sourceStride = pixmap.fz_pixmap_stride();
            for (var y = 0; y < height; y++)
                Marshal.Copy(samples + y * sourceStride, bytes, y * stride, stride);
            return new RenderedPageImage(width, height, stride, bytes);
        }
        finally
        {
            Marshal.FreeHGlobal(colour);
        }
    }

    private static FzMatrix Fz(VectorMatrix m) =>
        new((float)m.A, (float)m.B, (float)m.C, (float)m.D, (float)m.E, (float)m.F);

    private static float Alpha(uint argb) => (argb >> 24) / 255f;

    private static SWIGTYPE_p_float Colour(IntPtr memory, uint argb)
    {
        float[] rgb = [((argb >> 16) & 0xFF) / 255f, ((argb >> 8) & 0xFF) / 255f, (argb & 0xFF) / 255f];
        Marshal.Copy(rgb, 0, memory, 3);
        return (SWIGTYPE_p_float)FloatPointer.Invoke([memory, false]);
    }

    private static FzPath Path(VectorPath source)
    {
        var path = mupdf.mupdf.fz_new_path();
        var c = source.Coords;
        var i = 0;
        foreach (var verb in source.Verbs)
        {
            switch (verb)
            {
                case VectorVerb.Move: path.fz_moveto(c[i], c[i + 1]); i += 2; break;
                case VectorVerb.Line: path.fz_lineto(c[i], c[i + 1]); i += 2; break;
                case VectorVerb.Cubic: path.fz_curveto(c[i], c[i + 1], c[i + 2], c[i + 3], c[i + 4], c[i + 5]); i += 6; break;
                case VectorVerb.Close: path.fz_closepath(); break;
            }
        }
        return path;
    }

    private static FzStrokeState Stroke(VectorStrokeStyle style)
    {
        var dashes = style.Dashes ?? [];
        var state = mupdf.mupdf.fz_new_stroke_state_with_dash_len(dashes.Length);
        var s = state.m_internal;
        s.linewidth = style.Width;
        s.miterlimit = style.MiterLimit;
        s.start_cap = Cap(style.StartCap);
        s.end_cap = Cap(style.EndCap);
        s.dash_cap = Cap(style.DashCap);
        s.linejoin = style.Join switch
        {
            VectorLineJoin.Round => fz_linejoin.FZ_LINEJOIN_ROUND,
            VectorLineJoin.Bevel => fz_linejoin.FZ_LINEJOIN_BEVEL,
            _ => fz_linejoin.FZ_LINEJOIN_MITER,
        };
        s.dash_len = dashes.Length;
        s.dash_phase = style.DashPhase;
        if (dashes.Length > 0)
        {
            var address = ((HandleRef)FloatAddress.Invoke(null, [s.dash_list])!).Handle;
            Marshal.Copy(dashes, 0, address, dashes.Length);
        }
        return state;

        static fz_linecap Cap(VectorLineCap cap) => cap switch
        {
            VectorLineCap.Round => fz_linecap.FZ_LINECAP_ROUND,
            VectorLineCap.Square => fz_linecap.FZ_LINECAP_SQUARE,
            _ => fz_linecap.FZ_LINECAP_BUTT,
        };
    }

    private static FzImage Image(int width, int height, byte[] data, bool alpha)
    {
        var pixmap = alpha
            ? new FzPixmap(new FzColorspace(), width, height, new FzSeparations(), 1)
            : new FzPixmap(mupdf.mupdf.fz_device_bgr(), width, height, new FzSeparations(), 1);
        var n = alpha ? 1 : 4;
        var stride = pixmap.fz_pixmap_stride();
        var samples = (IntPtr)pixmap.fz_pixmap_samples_int();
        for (var y = 0; y < height; y++)
            Marshal.Copy(data, y * width * n, samples + y * stride, width * n);
        return mupdf.mupdf.fz_new_image_from_pixmap(pixmap, new FzImage());
    }

    /// <summary>Средняя разница каналов и доля заметно разных точек (больше 64 по любому каналу).</summary>
    public static (double MeanDiff, double BadShare) Compare(RenderedPageImage a, RenderedPageImage b)
    {
        long sum = 0, bad = 0;
        var pixels = (long)a.PixelWidth * a.PixelHeight;
        for (var y = 0; y < a.PixelHeight; y++)
        for (var x = 0; x < a.PixelWidth; x++)
        {
            var o1 = y * a.Stride + x * 4;
            var o2 = y * b.Stride + x * 4;
            var worst = 0;
            for (var c = 0; c < 3; c++)
            {
                var d = Math.Abs(a.Bgra[o1 + c] - b.Bgra[o2 + c]);
                sum += d;
                worst = Math.Max(worst, d);
            }
            if (worst > 64) bad++;
        }
        return (sum / (3.0 * pixels), bad / (double)pixels);
    }
}
