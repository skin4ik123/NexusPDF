using System.Reflection;
using System.Runtime.InteropServices;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Устройство MuPDF, которое не рисует, а записывает страницу командами для
/// векторной печати (<see cref="VectorDrawing"/>): пути с матрицей, текст —
/// контурами глифов, картинки — в своём разрешении (не выше нужного принтеру),
/// градиенты — растром ровно своей области.
///
/// Передать векторами можно не всё: режимы наложения (кроме обычного), мягкие
/// маски, узоры-плитки, шрифты Type3 и обрезка по обводке. Встретив такое,
/// запись останавливается и называет причину — страница печатается растром,
/// как раньше. Ошибка внутри обратного вызова тоже не роняет печать: страница
/// уходит растром, а причина остаётся в записи.
/// </summary>
internal sealed class MuPdfVectorRecorder : FzDevice2
{
    /// <summary>Самая длинная сторона растра градиента, пикселей.</summary>
    private const int MaxShadeSidePx = 6000;

    private readonly VectorDrawing _drawing = new();
    private readonly double _pxPerPt;
    private readonly PathCollector _paths = new();
    private readonly SWIGTYPE_p_void _walkerArg;
    private readonly Dictionary<(IntPtr Font, int Gid), VectorPath?> _glyphs = new();
    private readonly Stack<Box> _clips = new();
    private readonly fz_colorspace _rgb = mupdf.mupdf.ll_fz_device_rgb();
    private readonly fz_colorspace _bgr = mupdf.mupdf.ll_fz_device_bgr();

    /// <param name="pxPerPt">Точек принтера на пункт листа.</param>
    /// <param name="limits">Область листа, где страница вообще видна: дальше градиенты не растрируются.</param>
    public MuPdfVectorRecorder(double pxPerPt, (double X0, double Y0, double X1, double Y1) limits)
    {
        _pxPerPt = Math.Max(0.1, pxPerPt);
        _clips.Push(new Box(limits.X0, limits.Y0, limits.X1, limits.Y1));
        _walkerArg = MuPdfInterop.WalkerArgument(_paths);
        use_virtual_close_device();
        use_virtual_fill_path();
        use_virtual_stroke_path();
        use_virtual_clip_path();
        use_virtual_clip_stroke_path();
        use_virtual_fill_text();
        use_virtual_stroke_text();
        use_virtual_clip_text();
        use_virtual_clip_stroke_text();
        use_virtual_ignore_text();
        use_virtual_fill_shade();
        use_virtual_fill_image();
        use_virtual_fill_image_mask();
        use_virtual_clip_image_mask();
        use_virtual_pop_clip();
        use_virtual_begin_mask();
        use_virtual_end_mask();
        use_virtual_begin_group();
        use_virtual_end_group();
        use_virtual_begin_tile();
        use_virtual_end_tile();
    }

    /// <summary>Записанная страница; при ошибке записи — с причиной печатать растром.</summary>
    public VectorDrawing Drawing => _drawing;

    private List<VectorOp> Ops => _drawing.Ops;

    private bool Stopped => _drawing.RasterReason != null;

    private void Raster(string reason) => _drawing.RasterReason ??= reason;

    private bool Failed(Exception ex)
    {
        Raster("ошибка записи: " + ex.Message);
        return true;
    }

    // ----- пути -----

    public override void fill_path(fz_context ctx, SWIGTYPE_p_fz_path path, int evenOdd, fz_matrix ctm,
        fz_colorspace cs, SWIGTYPE_p_float color, float alpha, fz_color_params cp)
    {
        if (Stopped) return;
        try
        {
            var collected = Collect(path);
            if (!collected.IsEmpty)
                Ops.Add(new VectorFill(collected, Matrix(ctm), evenOdd != 0, Argb(cs, color, alpha, cp)));
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void stroke_path(fz_context ctx, SWIGTYPE_p_fz_path path, fz_stroke_state stroke, fz_matrix ctm,
        fz_colorspace cs, SWIGTYPE_p_float color, float alpha, fz_color_params cp)
    {
        if (Stopped) return;
        try
        {
            var collected = Collect(path);
            if (!collected.IsEmpty)
                Ops.Add(new VectorStroke(collected, Matrix(ctm), Style(stroke), Argb(cs, color, alpha, cp)));
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_path(fz_context ctx, SWIGTYPE_p_fz_path path, int evenOdd, fz_matrix ctm, fz_rect scissor)
    {
        if (Stopped) return;
        try
        {
            Ops.Add(new VectorClip(Collect(path), Matrix(ctm), evenOdd != 0));
            using var bounds = mupdf.mupdf.ll_fz_bound_path(path, null, ctm);
            PushClipBox(new Box(bounds.x0, bounds.y0, bounds.x1, bounds.y1));
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_stroke_path(fz_context ctx, SWIGTYPE_p_fz_path path, fz_stroke_state stroke, fz_matrix ctm,
        fz_rect scissor) => Raster("обрезка по обводке");

    public override void pop_clip(fz_context ctx)
    {
        if (Stopped) return;
        Ops.Add(VectorPop.Instance);
        if (_clips.Count > 1)
            _clips.Pop();
    }

    // ----- текст: контуры глифов -----

    public override void fill_text(fz_context ctx, fz_text text, fz_matrix ctm, fz_colorspace cs, SWIGTYPE_p_float color,
        float alpha, fz_color_params cp)
    {
        if (Stopped) return;
        try
        {
            var glyphs = Glyphs(text);
            if (glyphs is { IsEmpty: false })
                Ops.Add(new VectorFill(glyphs, Matrix(ctm), false, Argb(cs, color, alpha, cp)));
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void stroke_text(fz_context ctx, fz_text text, fz_stroke_state stroke, fz_matrix ctm, fz_colorspace cs,
        SWIGTYPE_p_float color, float alpha, fz_color_params cp)
    {
        if (Stopped) return;
        try
        {
            var glyphs = Glyphs(text);
            if (glyphs is { IsEmpty: false })
                Ops.Add(new VectorStroke(glyphs, Matrix(ctm), Style(stroke), Argb(cs, color, alpha, cp)));
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_text(fz_context ctx, fz_text text, fz_matrix ctm, fz_rect scissor)
    {
        if (Stopped) return;
        try
        {
            var glyphs = Glyphs(text);
            if (glyphs == null)
                return;
            // Пустой текст как обрезка не оставляет видимым ничего — так и в PDF.
            var m = Matrix(ctm);
            Ops.Add(new VectorClip(glyphs, m, false));
            PushClipBox(Bounds(glyphs, m));
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_stroke_text(fz_context ctx, fz_text text, fz_stroke_state stroke, fz_matrix ctm,
        fz_rect scissor) => Raster("обрезка по обводке текста");

    public override void ignore_text(fz_context ctx, fz_text text, fz_matrix ctm)
    {
        // Невидимый текст (слой распознавания) на бумагу не идёт.
    }

    /// <summary>
    /// Все глифы текста одним путём в пространстве пользователя (до ctm):
    /// контур каждого глифа берётся один раз и переносится на место знака.
    /// null — шрифт без контуров (Type3, растровый): страница уходит растром.
    /// </summary>
    private VectorPath? Glyphs(fz_text text)
    {
        var verbs = new List<VectorVerb>();
        var coords = new List<float>();
        for (var span = text.head; span != null; span = span.next)
        {
            var font = span.font;
            if (font == null)
                continue;
            var fontPtr = Native.Ptr(font);
            if (mupdf.mupdf.ll_fz_font_t3_procs(font) is { } procs && Native.Ptr(procs) != IntPtr.Zero)
            {
                Raster("шрифт Type3");
                return null;
            }
            using var trm = span.trm;
            var (a, b, c, d) = (trm.a, trm.b, trm.c, trm.d);
            var count = span.len;
            if (count == 0)
                continue;
            var first = span.items;
            var items = Native.Ptr(first);
            if (!TextItems.Matches(items, first))
            {
                Raster("раскладка текста MuPDF изменилась");
                return null;
            }
            for (var i = 0; i < count; i++)
            {
                var (x, y, gid) = TextItems.Read(items, i);
                if (gid < 0)
                    continue;
                var glyph = Glyph(font, fontPtr, gid);
                if (glyph == null)
                    continue;
                Append(glyph, a, b, c, d, x, y, verbs, coords);
            }
        }
        return new VectorPath(verbs.ToArray(), coords.ToArray());
    }

    private VectorPath? Glyph(fz_font font, IntPtr fontPtr, int gid)
    {
        if (_glyphs.TryGetValue((fontPtr, gid), out var cached))
            return cached;
        VectorPath? result = null;
        using (var identity = new fz_matrix { a = 1, b = 0, c = 0, d = 1, e = 0, f = 0 })
        {
            var outline = mupdf.mupdf.ll_fz_outline_glyph(font, gid, identity);
            if (outline != null)
            {
                try
                {
                    var path = Collect(outline);
                    result = path.IsEmpty ? null : path;
                }
                finally
                {
                    mupdf.mupdf.ll_fz_drop_path(outline);
                }
            }
        }
        _glyphs[(fontPtr, gid)] = result;
        return result;
    }

    private static void Append(VectorPath glyph, double a, double b, double c, double d, double e, double f,
        List<VectorVerb> verbs, List<float> coords)
    {
        verbs.AddRange(glyph.Verbs);
        var src = glyph.Coords;
        for (var i = 0; i + 1 < src.Length; i += 2)
        {
            double x = src[i], y = src[i + 1];
            coords.Add((float)(x * a + y * c + e));
            coords.Add((float)(x * b + y * d + f));
        }
    }

    // ----- картинки и градиенты -----

    public override void fill_image(fz_context ctx, fz_image image, fz_matrix ctm, float alpha, fz_color_params cp)
    {
        if (Stopped) return;
        try
        {
            var picture = Picture(image, ctm, cp, stencil: null, alpha);
            if (picture != null)
                Ops.Add(picture);
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void fill_image_mask(fz_context ctx, fz_image image, fz_matrix ctm, fz_colorspace cs,
        SWIGTYPE_p_float color, float alpha, fz_color_params cp)
    {
        if (Stopped) return;
        try
        {
            var picture = Picture(image, ctm, cp, stencil: Argb(cs, color, 1, cp), alpha);
            if (picture != null)
                Ops.Add(picture);
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_image_mask(fz_context ctx, fz_image image, fz_matrix ctm, fz_rect scissor)
    {
        if (Stopped) return;
        try
        {
            var m = Matrix(ctm);
            var mask = Pixels(image, ctm, null, out var w, out var h, out var n, out var hasAlpha, out var stride);
            byte[] alpha;
            try
            {
                alpha = new byte[w * h];
                if (mask != null)
                {
                    var samples = (IntPtr)mupdf.mupdf.ll_fz_pixmap_samples_int(mask);
                    var row = new byte[stride];
                    for (var y = 0; y < h; y++)
                    {
                        Marshal.Copy(samples + y * stride, row, 0, stride);
                        // Маска — один канал непрозрачности (или серый, если пришла цветной).
                        var channel = hasAlpha ? n - 1 : 0;
                        for (var x = 0; x < w; x++)
                            alpha[y * w + x] = row[x * n + channel];
                    }
                }
            }
            finally
            {
                if (mask != null)
                    mupdf.mupdf.ll_fz_drop_pixmap(mask);
            }
            var (bw, bh, blocky, _) = Blocky(image, ctm, w, h, alpha, 1);
            Ops.Add(new VectorMask(bw, bh, blocky, m));
            PushClipBox(UnitBounds(m));
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    /// <summary>Самая большая картинка после размножения точек, точек.</summary>
    private const long MaxBlockyPixels = 4_000_000;

    /// <summary>
    /// Картинку без /Interpolate, увеличенную больше чем вдвое, MuPDF растрирует
    /// без сглаживания — ступенями: штрихкоды, QR и пиксельная графика на
    /// экране чёткие. Принтер же сглаживает картинку по-своему, и QR-код из
    /// 25×25 точек вышел бы на бумаге размытым. Поэтому каждая точка такой
    /// картинки размножается здесь до разрешения листа: сглаживание принтера
    /// задевает только край своей точки. Возвращает признак «сглаживать».
    /// </summary>
    private (int W, int H, byte[] Data, bool Interpolate) Blocky(fz_image image, fz_matrix ctm,
        int w, int h, byte[] data, int channels)
    {
        if (image.interpolate != 0 || w <= 0 || h <= 0)
            return (w, h, data, true);
        var sx = Math.Sqrt(ctm.a * ctm.a + ctm.b * ctm.b) * _pxPerPt / w;
        var sy = Math.Sqrt(ctm.c * ctm.c + ctm.d * ctm.d) * _pxPerPt / h;
        if (sx <= 2 && sy <= 2)
            return (w, h, data, true);

        var kx = Math.Max(1, (int)Math.Ceiling(sx));
        var ky = Math.Max(1, (int)Math.Ceiling(sy));
        while ((long)w * kx * h * ky > MaxBlockyPixels && (kx > 1 || ky > 1))
        {
            if (kx >= ky) kx = Math.Max(1, kx * 3 / 4);
            else ky = Math.Max(1, ky * 3 / 4);
        }
        if (kx == 1 && ky == 1)
            return (w, h, data, false);

        int bw = w * kx, bh = h * ky;
        var result = new byte[(long)bw * bh * channels];
        var row = new byte[bw * channels];
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
                for (var i = 0; i < kx; i++)
                    Buffer.BlockCopy(data, (y * w + x) * channels, row, (x * kx + i) * channels, channels);
            for (var j = 0; j < ky; j++)
                Buffer.BlockCopy(row, 0, result, (y * ky + j) * row.Length, row.Length);
        }
        return (bw, bh, result, false);
    }

    /// <summary>Картинка (или трафарет цвета <paramref name="stencil"/>) в Pbgra.</summary>
    private VectorImage? Picture(fz_image image, fz_matrix ctm, fz_color_params cp, uint? stencil, float alpha)
    {
        var pixmap = Pixels(image, ctm, stencil == null ? cp : null, out var w, out var h, out var n,
            out var hasAlpha, out var stride);
        if (pixmap == null)
            return null;
        try
        {
            if (stencil == null && n < (hasAlpha ? 4 : 3))
            {
                Raster("картинка без цвета");
                return null;
            }
            var bytes = new byte[w * h * 4];
            var samples = (IntPtr)mupdf.mupdf.ll_fz_pixmap_samples_int(pixmap);
            var row = new byte[stride];
            var opacity = Math.Clamp(alpha, 0f, 1f);
            for (var y = 0; y < h; y++)
            {
                Marshal.Copy(samples + y * stride, row, 0, stride);
                var o = y * w * 4;
                for (var x = 0; x < w; x++, o += 4)
                {
                    int bl, g, r, a;
                    if (stencil is { } argb)
                    {
                        // Трафарет: цвет заливки там, где маска непрозрачна.
                        a = row[x * n + (hasAlpha ? n - 1 : 0)] * (int)(argb >> 24) / 255;
                        bl = (int)(argb & 0xFF) * a / 255;
                        g = (int)((argb >> 8) & 0xFF) * a / 255;
                        r = (int)((argb >> 16) & 0xFF) * a / 255;
                    }
                    else
                    {
                        // MuPDF хранит цвет уже домноженным на прозрачность.
                        var p = x * n;
                        bl = row[p];
                        g = row[p + 1];
                        r = row[p + 2];
                        a = hasAlpha ? row[p + 3] : 255;
                    }
                    if (opacity < 1f)
                    {
                        bl = (int)(bl * opacity + 0.5f);
                        g = (int)(g * opacity + 0.5f);
                        r = (int)(r * opacity + 0.5f);
                        a = (int)(a * opacity + 0.5f);
                    }
                    bytes[o] = (byte)bl;
                    bytes[o + 1] = (byte)g;
                    bytes[o + 2] = (byte)r;
                    bytes[o + 3] = (byte)a;
                }
            }
            var (bw, bh, blocky, smooth) = Blocky(image, ctm, w, h, bytes, 4);
            return new VectorImage(bw, bh, blocky, Matrix(ctm), smooth);
        }
        finally
        {
            mupdf.mupdf.ll_fz_drop_pixmap(pixmap);
        }
    }

    /// <summary>
    /// Пиксели картинки не крупнее, чем нужно принтеру: MuPDF прореживает
    /// источник под заданное место на листе. С <paramref name="cp"/> — в BGR(A),
    /// без — как есть (маски, трафареты).
    /// </summary>
    private fz_pixmap? Pixels(fz_image image, fz_matrix ctm, fz_color_params? cp,
        out int w, out int h, out int n, out bool hasAlpha, out int stride)
    {
        var device = Affine.From(ctm).Then(Affine.Scale(_pxPerPt, _pxPerPt)).ToFz();
        var size = Native.Ints(2);
        var pixmap = mupdf.mupdf.ll_fz_get_pixmap_from_image(image, null, device.internal_(), size.First, size.Second);
        if (pixmap != null && cp != null && mupdf.mupdf.ll_fz_pixmap_colorspace(pixmap) != null)
        {
            var converted = mupdf.mupdf.ll_fz_convert_pixmap(pixmap, _bgr, null, null, cp, 1);
            mupdf.mupdf.ll_fz_drop_pixmap(pixmap);
            pixmap = converted;
        }
        if (pixmap == null)
        {
            w = h = n = stride = 0;
            hasAlpha = false;
            return null;
        }
        w = mupdf.mupdf.ll_fz_pixmap_width(pixmap);
        h = mupdf.mupdf.ll_fz_pixmap_height(pixmap);
        n = mupdf.mupdf.ll_fz_pixmap_components(pixmap);
        hasAlpha = mupdf.mupdf.ll_fz_pixmap_alpha(pixmap) != 0;
        stride = mupdf.mupdf.ll_fz_pixmap_stride(pixmap);
        // Цветная картинка без BGR — то, чего мы не просили; лучше растр.
        if (cp != null && n < (hasAlpha ? 4 : 3) && mupdf.mupdf.ll_fz_pixmap_colorspace(pixmap) != null)
        {
            mupdf.mupdf.ll_fz_drop_pixmap(pixmap);
            Raster("неожиданный формат картинки");
            return null;
        }
        return pixmap;
    }

    public override void fill_shade(fz_context ctx, fz_shade shade, fz_matrix ctm, float alpha, fz_color_params cp)
    {
        if (Stopped) return;
        try
        {
            using var bound = mupdf.mupdf.ll_fz_bound_shade(shade, ctm);
            var box = new Box(bound.x0, bound.y0, bound.x1, bound.y1).Intersect(_clips.Peek());
            if (box.IsEmpty)
                return;
            var scale = _pxPerPt;
            var longest = Math.Max(box.Width, box.Height) * scale;
            if (longest > MaxShadeSidePx)
                scale *= MaxShadeSidePx / longest;
            var w = Math.Max(1, (int)Math.Ceiling(box.Width * scale));
            var h = Math.Max(1, (int)Math.Ceiling(box.Height * scale));

            var pixmap = mupdf.mupdf.ll_fz_new_pixmap(_bgr, w, h, null, 1);
            try
            {
                mupdf.mupdf.ll_fz_clear_pixmap(pixmap);
                using var identity = Affine.Identity.ToFz();
                var draw = mupdf.mupdf.ll_fz_new_draw_device(identity.internal_(), pixmap);
                try
                {
                    var local = Affine.From(ctm)
                        .Then(Affine.Translate(-box.X0, -box.Y0))
                        .Then(Affine.Scale(scale, scale)).ToFz();
                    mupdf.mupdf.ll_fz_fill_shade(draw, shade, local.internal_(), alpha, cp);
                    mupdf.mupdf.ll_fz_close_device(draw);
                }
                finally
                {
                    mupdf.mupdf.ll_fz_drop_device(draw);
                }
                var bytes = new byte[w * h * 4];
                var stride = mupdf.mupdf.ll_fz_pixmap_stride(pixmap);
                var samples = (IntPtr)mupdf.mupdf.ll_fz_pixmap_samples_int(pixmap);
                for (var y = 0; y < h; y++)
                    Marshal.Copy(samples + y * stride, bytes, y * w * 4, w * 4);
                Ops.Add(new VectorImage(w, h, bytes,
                    new VectorMatrix(w / scale, 0, 0, h / scale, box.X0, box.Y0), Interpolate: true));
            }
            finally
            {
                mupdf.mupdf.ll_fz_drop_pixmap(pixmap);
            }
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    // ----- прозрачность -----

    public override void begin_group(fz_context ctx, fz_rect area, fz_colorspace cs, int isolated, int knockout,
        int blendmode, float alpha)
    {
        if (Stopped) return;
        if (blendmode != 0)
        {
            Raster("режим наложения");
            return;
        }
        if (knockout != 0)
        {
            Raster("группа с выбиванием");
            return;
        }
        // Обычная группа: её прозрачность применяется к ней целиком.
        Ops.Add(new VectorOpacity(Math.Clamp(alpha, 0f, 1f)));
    }

    public override void end_group(fz_context ctx)
    {
        if (Stopped) return;
        Ops.Add(VectorPop.Instance);
    }

    public override void begin_mask(fz_context ctx, fz_rect area, int luminosity, fz_colorspace cs, SWIGTYPE_p_float bc,
        fz_color_params cp) => Raster("мягкая маска");

    public override void end_mask(fz_context ctx, fz_function fn) { }

    public override int begin_tile(fz_context ctx, fz_rect area, fz_rect view, float xstep, float ystep, fz_matrix ctm,
        int id, int docId)
    {
        Raster("узор");
        return 0;
    }

    public override void end_tile(fz_context ctx) { }

    public override void close_device(fz_context ctx) { }

    // ----- общее -----

    private static VectorMatrix Matrix(fz_matrix m) => new(m.a, m.b, m.c, m.d, m.e, m.f);

    private VectorPath Collect(SWIGTYPE_p_fz_path path)
    {
        _paths.Reset();
        mupdf.mupdf.ll_fz_walk_path(path, _paths.m_internal, _walkerArg);
        return _paths.ToPath();
    }

    private static VectorStrokeStyle Style(fz_stroke_state s)
    {
        float[]? dashes = null;
        if (s.dash_len > 0)
        {
            dashes = new float[s.dash_len];
            Marshal.Copy(Native.Ptr(s.dash_list), dashes, 0, dashes.Length);
        }
        return new VectorStrokeStyle(
            s.linewidth, Cap(s.start_cap), Cap(s.end_cap), Cap(s.dash_cap),
            s.linejoin switch
            {
                fz_linejoin.FZ_LINEJOIN_ROUND => VectorLineJoin.Round,
                fz_linejoin.FZ_LINEJOIN_BEVEL => VectorLineJoin.Bevel,
                _ => VectorLineJoin.Miter,
            },
            s.miterlimit, dashes, s.dash_phase);

        static VectorLineCap Cap(fz_linecap cap) => cap switch
        {
            fz_linecap.FZ_LINECAP_ROUND => VectorLineCap.Round,
            fz_linecap.FZ_LINECAP_SQUARE => VectorLineCap.Square,
            // Треугольный конец (XPS) в PDF не встречается; ближайший — квадратный.
            fz_linecap.FZ_LINECAP_TRIANGLE => VectorLineCap.Square,
            _ => VectorLineCap.Butt,
        };
    }

    /// <summary>Цвет в sRGB с прозрачностью, как его показал бы MuPDF на экране.</summary>
    private uint Argb(fz_colorspace cs, SWIGTYPE_p_float color, float alpha, fz_color_params cp)
    {
        var a = (uint)Math.Clamp((int)Math.Round(alpha * 255), 0, 255);
        if (cs == null)
            return a << 24;
        var rgb = Native.Floats(3);
        mupdf.mupdf.ll_fz_convert_color(cs, color, _rgb, rgb.Pointer, null, cp);
        var r = Native.Channel(rgb.Values[0]);
        var g = Native.Channel(rgb.Values[1]);
        var b = Native.Channel(rgb.Values[2]);
        return a << 24 | r << 16 | g << 8 | b;
    }

    private void PushClipBox(Box box) => _clips.Push(box.Intersect(_clips.Peek()));

    private static Box UnitBounds(VectorMatrix m)
    {
        var (ax, ay) = m.Apply(0, 0);
        var (bx, by) = m.Apply(1, 0);
        var (cx, cy) = m.Apply(0, 1);
        var (dx, dy) = m.Apply(1, 1);
        return new Box(Math.Min(Math.Min(ax, bx), Math.Min(cx, dx)), Math.Min(Math.Min(ay, by), Math.Min(cy, dy)),
            Math.Max(Math.Max(ax, bx), Math.Max(cx, dx)), Math.Max(Math.Max(ay, by), Math.Max(cy, dy)));
    }

    private static Box Bounds(VectorPath path, VectorMatrix m)
    {
        if (path.Coords.Length < 2)
            return new Box(0, 0, 0, 0);
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        for (var i = 0; i + 1 < path.Coords.Length; i += 2)
        {
            var (x, y) = m.Apply(path.Coords[i], path.Coords[i + 1]);
            x0 = Math.Min(x0, x);
            y0 = Math.Min(y0, y);
            x1 = Math.Max(x1, x);
            y1 = Math.Max(y1, y);
        }
        return new Box(x0, y0, x1, y1);
    }

    private readonly record struct Box(double X0, double Y0, double X1, double Y1)
    {
        public double Width => X1 - X0;
        public double Height => Y1 - Y0;
        public bool IsEmpty => !(X1 > X0 && Y1 > Y0);

        public Box Intersect(Box other) => new(
            Math.Max(X0, other.X0), Math.Max(Y0, other.Y0), Math.Min(X1, other.X1), Math.Min(Y1, other.Y1));
    }

    /// <summary>Сбор пути в команды: квадратичные и сокращённые кривые — кубическими.</summary>
    private sealed class PathCollector : FzPathWalker2
    {
        private readonly List<VectorVerb> _verbs = new();
        private readonly List<float> _coords = new();
        private float _x, _y, _startX, _startY;

        public PathCollector()
        {
            use_virtual_moveto();
            use_virtual_lineto();
            use_virtual_curveto();
            use_virtual_closepath();
            use_virtual_quadto();
            use_virtual_curvetov();
            use_virtual_curvetoy();
            use_virtual_rectto();
        }

        public void Reset()
        {
            _verbs.Clear();
            _coords.Clear();
            _x = _y = _startX = _startY = 0;
        }

        public VectorPath ToPath() => new(_verbs.ToArray(), _coords.ToArray());

        public override void moveto(fz_context ctx, float x, float y)
        {
            _verbs.Add(VectorVerb.Move);
            _coords.Add(x);
            _coords.Add(y);
            (_x, _y, _startX, _startY) = (x, y, x, y);
        }

        public override void lineto(fz_context ctx, float x, float y)
        {
            _verbs.Add(VectorVerb.Line);
            _coords.Add(x);
            _coords.Add(y);
            (_x, _y) = (x, y);
        }

        public override void curveto(fz_context ctx, float x1, float y1, float x2, float y2, float x3, float y3) =>
            Cubic(x1, y1, x2, y2, x3, y3);

        public override void quadto(fz_context ctx, float x1, float y1, float x2, float y2) =>
            Cubic(_x + 2f / 3 * (x1 - _x), _y + 2f / 3 * (y1 - _y),
                x2 + 2f / 3 * (x1 - x2), y2 + 2f / 3 * (y1 - y2), x2, y2);

        public override void curvetov(fz_context ctx, float x2, float y2, float x3, float y3) =>
            Cubic(_x, _y, x2, y2, x3, y3);

        public override void curvetoy(fz_context ctx, float x1, float y1, float x3, float y3) =>
            Cubic(x1, y1, x3, y3, x3, y3);

        public override void closepath(fz_context ctx)
        {
            _verbs.Add(VectorVerb.Close);
            (_x, _y) = (_startX, _startY);
        }

        public override void rectto(fz_context ctx, float x0, float y0, float x1, float y1)
        {
            moveto(ctx, x0, y0);
            lineto(ctx, x1, y0);
            lineto(ctx, x1, y1);
            lineto(ctx, x0, y1);
            closepath(ctx);
        }

        private void Cubic(float x1, float y1, float x2, float y2, float x3, float y3)
        {
            _verbs.Add(VectorVerb.Cubic);
            _coords.Add(x1);
            _coords.Add(y1);
            _coords.Add(x2);
            _coords.Add(y2);
            _coords.Add(x3);
            _coords.Add(y3);
            (_x, _y) = (x3, y3);
        }
    }

    /// <summary>
    /// Знаки текста прямо из массива fz_text_item (x, y, adv — float; gid, ucs,
    /// cid — int): обёртка SWIG отдаёт только первый элемент. Раскладка
    /// сверяется с обёрткой при первом чтении.
    /// </summary>
    private static class TextItems
    {
        private const int Size = 24, OffX = 0, OffY = 4, OffGid = 12;

        public static unsafe (float X, float Y, int Gid) Read(IntPtr items, int i)
        {
            var p = (byte*)items + i * Size;
            return (*(float*)(p + OffX), *(float*)(p + OffY), *(int*)(p + OffGid));
        }

        public static bool Matches(IntPtr items, fz_text_item first)
        {
            if (items == IntPtr.Zero)
                return false;
            var (x, y, gid) = Read(items, 0);
            return x == first.x && y == first.y && gid == first.gid;
        }
    }

    /// <summary>Адреса объектов SWIG и временные нативные буферы (на потоке движка).</summary>
    internal static class Native
    {
        private static readonly Dictionary<Type, MethodInfo?> Getters = new();

        public static IntPtr Ptr(object obj)
        {
            var type = obj.GetType();
            MethodInfo? getter;
            lock (Getters)
            {
                if (!Getters.TryGetValue(type, out getter))
                {
                    for (var t = type; t != null && getter == null; t = t.BaseType)
                        getter = t.GetMethod("getCPtr", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                            [t]);
                    Getters[type] = getter;
                }
            }
            if (getter == null)
                throw new PdfEngineException($"Биндинг MuPDF изменился: нет адреса у {type.Name}.");
            return ((HandleRef)getter.Invoke(null, [obj])!).Handle;
        }

        [ThreadStatic] private static FloatBuffer? _floats;
        [ThreadStatic] private static IntPair? _ints;

        public static FloatBuffer Floats(int count)
        {
            _floats ??= new FloatBuffer(8);
            return _floats.Reset(count);
        }

        public static IntPair Ints(int count) => _ints ??= new IntPair();

        public static uint Channel(float v) => (uint)Math.Clamp((int)Math.Round(v * 255), 0, 255);

        private static T Wrap<T>(IntPtr address) =>
            (T)typeof(T).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
                    [typeof(IntPtr), typeof(bool)], null)!
                .Invoke([address, false]);

        /// <summary>Буфер float в нативной памяти: живёт весь процесс на потоке движка.</summary>
        public sealed class FloatBuffer
        {
            private readonly IntPtr _memory;
            private readonly float[] _values;

            public FloatBuffer(int capacity)
            {
                _memory = Marshal.AllocHGlobal(capacity * sizeof(float));
                _values = new float[capacity];
                Pointer = Wrap<SWIGTYPE_p_float>(_memory);
            }

            public SWIGTYPE_p_float Pointer { get; }

            private int _count;

            public FloatBuffer Reset(int count)
            {
                _count = Math.Min(count, _values.Length);
                return this;
            }

            /// <summary>Записать значения в нативную память.</summary>
            public FloatBuffer Set(params float[] values)
            {
                Reset(values.Length);
                Marshal.Copy(values, 0, _memory, _count);
                return this;
            }

            public float[] Values
            {
                get
                {
                    Marshal.Copy(_memory, _values, 0, _count);
                    return _values;
                }
            }
        }

        /// <summary>Пара int в нативной памяти — для выходных параметров.</summary>
        public sealed class IntPair
        {
            private readonly IntPtr _memory = Marshal.AllocHGlobal(2 * sizeof(int));

            public IntPair()
            {
                First = Wrap<SWIGTYPE_p_int>(_memory);
                Second = Wrap<SWIGTYPE_p_int>(_memory + sizeof(int));
            }

            public SWIGTYPE_p_int First { get; }
            public SWIGTYPE_p_int Second { get; }
        }
    }
}
