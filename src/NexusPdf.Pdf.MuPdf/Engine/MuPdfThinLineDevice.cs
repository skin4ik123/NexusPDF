using mupdf;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Прослойка перед устройством рисования MuPDF для показа на экране: всё
/// передаётся как есть, кроме линий тоньше пикселя.
///
/// Линии бланков и таблиц в PDF часто не обводка, а залитый прямоугольник
/// толщиной 0,1–0,9 пт (так выводят Word и генераторы форм). При обычном
/// масштабе он тоньше пикселя, и MuPDF честно закрашивает долю пикселя: линия
/// выходит то серой в два пикселя, то почти невидимой — бланк выглядит
/// выцветшим, а часть клеток пропадает. Acrobat («Усиление тонких линий») и
/// прежний движок рисуют такую линию чёткой полосой в один пиксель, и здесь
/// так же: залитая фигура или сплошная обводка, целиком лежащая в полосе тоньше
/// пикселя, рисуется прямоугольником в пиксель по сетке экрана, по одному на
/// каждый её кусок (пунктир из прямоугольников остаётся пунктиром).
///
/// В печать и экспорт идёт точная геометрия — прослойка там не ставится.
/// Ошибка устройства, как и у самого MuPDF, выключает рисование до конца
/// страницы и выбрасывается после него (<see cref="ThrowIfFailed"/>): через
/// обратный вызов из нативного кода исключение передать нельзя.
/// </summary>
internal sealed class MuPdfThinLineDevice : FzDevice2
{
    /// <summary>Короче этого (в пикселях) — точка, а не линия; её не трогаем.</summary>
    private const float MinLengthPx = 1.5f;

    private readonly fz_device _target;
    private readonly fz_matrix _identity = new() { a = 1, b = 0, c = 0, d = 1, e = 0, f = 0 };
    private readonly SubpathBounds _walker = new();
    private Exception? _error;

    public MuPdfThinLineDevice(FzDevice target)
    {
        _target = target.m_internal;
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
        use_virtual_render_flags();
        use_virtual_set_default_colorspaces();
        use_virtual_begin_layer();
        use_virtual_end_layer();
        use_virtual_begin_structure();
        use_virtual_end_structure();
        use_virtual_begin_metatext();
        use_virtual_end_metatext();
    }

    /// <summary>Ошибка, случившаяся при рисовании, — после прогона страницы.</summary>
    public void ThrowIfFailed()
    {
        if (_error != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_error).Throw();
    }

    private bool Failed(Exception ex)
    {
        _error ??= ex;
        return true;
    }

    // ----- тонкие линии -----

    public override void fill_path(fz_context ctx, SWIGTYPE_p_fz_path path, int evenOdd, fz_matrix ctm,
        fz_colorspace cs, SWIGTYPE_p_float color, float alpha, fz_color_params cp)
    {
        if (_error != null) return;
        try
        {
            using var box = mupdf.mupdf.ll_fz_bound_path(path, null, ctm);
            if (!TryDrawThin(path, ctm, box, cs, color, alpha, cp))
                mupdf.mupdf.ll_fz_fill_path(_target, path, evenOdd, ctm, cs, color, alpha, cp);
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void stroke_path(fz_context ctx, SWIGTYPE_p_fz_path path, fz_stroke_state stroke, fz_matrix ctm,
        fz_colorspace cs, SWIGTYPE_p_float color, float alpha, fz_color_params cp)
    {
        if (_error != null) return;
        try
        {
            // Пунктир полосой не нарисуешь — его утолщает MuPDF сам
            // (минимальная толщина обводки в контексте).
            var drawn = false;
            if (stroke.dash_len == 0 && stroke.linewidth * Expansion(ctm) < 1)
            {
                using var box = mupdf.mupdf.ll_fz_bound_path(path, stroke, ctm);
                drawn = TryDrawThin(path, ctm, box, cs, color, alpha, cp);
            }
            if (!drawn)
                mupdf.mupdf.ll_fz_stroke_path(_target, path, stroke, ctm, cs, color, alpha, cp);
        }
        catch (Exception ex) when (Failed(ex)) { }
    }

    /// <summary>Во сколько раз матрица растягивает длины (в среднем по осям).</summary>
    private static float Expansion(fz_matrix m) => MathF.Sqrt(MathF.Abs(m.a * m.d - m.b * m.c));

    /// <summary>
    /// Фигура в полосе тоньше пикселя — полосами в пиксель по сетке, по одной
    /// на кусок пути. Иначе false: рисовать как есть.
    /// </summary>
    private bool TryDrawThin(SWIGTYPE_p_fz_path path, fz_matrix ctm, fz_rect box,
        fz_colorspace cs, SWIGTYPE_p_float color, float alpha, fz_color_params cp)
    {
        var w = box.x1 - box.x0;
        var h = box.y1 - box.y0;
        if (!(w >= 0 && h >= 0) || Math.Min(w, h) >= 1 || Math.Max(w, h) < MinLengthPx)
            return false;
        var horizontal = w >= h;

        if (_walker.Self == null)
            return false;
        _walker.Reset(ctm);
        // Обёртка MuPDF находит обходчик по последнему аргументу.
        mupdf.mupdf.ll_fz_walk_path(path, _walker.m_internal, _walker.Self);
        _walker.Finish();
        if (_walker.Pieces.Count == 0)
            return false;

        var band = mupdf.mupdf.ll_fz_new_path();
        try
        {
            foreach (var (x0, y0, x1, y1) in _walker.Pieces)
            {
                // Одинокая точка пути (moveto без линии) ничего не рисует.
                if ((horizontal ? x1 - x0 : y1 - y0) <= 0)
                    continue;
                if (horizontal)
                {
                    var row = MathF.Floor((y0 + y1) / 2);
                    mupdf.mupdf.ll_fz_rectto(band, x0, row, Math.Max(x1, x0 + 1), row + 1);
                }
                else
                {
                    var column = MathF.Floor((x0 + x1) / 2);
                    mupdf.mupdf.ll_fz_rectto(band, column, y0, column + 1, Math.Max(y1, y0 + 1));
                }
            }
            mupdf.mupdf.ll_fz_fill_path(_target, band, 0, _identity, cs, color, alpha, cp);
        }
        finally
        {
            mupdf.mupdf.ll_fz_drop_path(band);
        }
        return true;
    }

    /// <summary>Рамки кусков пути (от moveto до moveto) в пространстве устройства.</summary>
    private sealed class SubpathBounds : FzPathWalker2
    {
        private float _a, _b, _c, _d, _e, _f;
        private float _x0, _y0, _x1, _y1;
        private bool _open;

        public List<(float X0, float Y0, float X1, float Y1)> Pieces { get; } = new();

        /// <summary>
        /// Указатель на структуру обходчика: по нему обёртка MuPDF находит
        /// этот объект в каждом вызове. Обёртка SWIG прячет его конструкторы, поэтому — через
        /// отражение; не вышло — тонкие линии рисуются как есть.
        /// </summary>
        public SWIGTYPE_p_void? Self { get; }

        public SubpathBounds()
        {
            Self = SelfPointer(this);
            use_virtual_moveto();
            use_virtual_lineto();
            use_virtual_curveto();
            use_virtual_closepath();
            use_virtual_quadto();
            use_virtual_curvetov();
            use_virtual_curvetoy();
            use_virtual_rectto();
        }

        public void Reset(fz_matrix m)
        {
            (_a, _b, _c, _d, _e, _f) = (m.a, m.b, m.c, m.d, m.e, m.f);
            Pieces.Clear();
            _open = false;
        }

        private void Flush()
        {
            if (_open)
                Pieces.Add((_x0, _y0, _x1, _y1));
            _open = false;
        }

        private void Point(float x, float y)
        {
            var dx = x * _a + y * _c + _e;
            var dy = x * _b + y * _d + _f;
            if (!_open)
            {
                (_x0, _y0, _x1, _y1) = (dx, dy, dx, dy);
                _open = true;
                return;
            }
            _x0 = Math.Min(_x0, dx);
            _y0 = Math.Min(_y0, dy);
            _x1 = Math.Max(_x1, dx);
            _y1 = Math.Max(_y1, dy);
        }

        public override void moveto(fz_context ctx, float x, float y)
        {
            Flush();
            Point(x, y);
        }

        public override void lineto(fz_context ctx, float x, float y) => Point(x, y);

        public override void curveto(fz_context ctx, float x1, float y1, float x2, float y2, float x3, float y3)
        {
            Point(x1, y1);
            Point(x2, y2);
            Point(x3, y3);
        }

        public override void quadto(fz_context ctx, float x1, float y1, float x2, float y2)
        {
            Point(x1, y1);
            Point(x2, y2);
        }

        public override void curvetov(fz_context ctx, float x2, float y2, float x3, float y3)
        {
            Point(x2, y2);
            Point(x3, y3);
        }

        public override void curvetoy(fz_context ctx, float x1, float y1, float x3, float y3)
        {
            Point(x1, y1);
            Point(x3, y3);
        }

        public override void closepath(fz_context ctx) { }

        public override void rectto(fz_context ctx, float x0, float y0, float x1, float y1)
        {
            Flush();
            Point(x0, y0);
            Point(x1, y0);
            Point(x1, y1);
            Point(x0, y1);
            Flush();
        }

        private static SWIGTYPE_p_void? SelfPointer(FzPathWalker2 walker)
        {
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance
                | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            try
            {
                // Как в PyMuPDF: fz_walk_path(path, walker, walker.m_internal).
                var getPtr = typeof(fz_path_walker).GetMethod("getCPtr", any, [typeof(fz_path_walker)]);
                var ctor = typeof(SWIGTYPE_p_void).GetConstructor(any, [typeof(IntPtr), typeof(bool)]);
                if (getPtr?.Invoke(null, [walker.m_internal]) is not System.Runtime.InteropServices.HandleRef handle
                    || handle.Handle == IntPtr.Zero || ctor == null)
                    return null;
                return (SWIGTYPE_p_void)ctor.Invoke([handle.Handle, false]);
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Последний кусок пути (после обхода).</summary>
        public void Finish() => Flush();
    }

    // ----- всё остальное — как есть -----

    public override void close_device(fz_context ctx)
    {
        try { mupdf.mupdf.ll_fz_close_device(_target); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_path(fz_context ctx, SWIGTYPE_p_fz_path path, int evenOdd, fz_matrix ctm, fz_rect scissor)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_clip_path(_target, path, evenOdd, ctm, scissor); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_stroke_path(fz_context ctx, SWIGTYPE_p_fz_path path, fz_stroke_state stroke, fz_matrix ctm, fz_rect scissor)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_clip_stroke_path(_target, path, stroke, ctm, scissor); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void fill_text(fz_context ctx, fz_text text, fz_matrix ctm, fz_colorspace cs, SWIGTYPE_p_float color,
        float alpha, fz_color_params cp)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_fill_text(_target, text, ctm, cs, color, alpha, cp); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void stroke_text(fz_context ctx, fz_text text, fz_stroke_state stroke, fz_matrix ctm, fz_colorspace cs,
        SWIGTYPE_p_float color, float alpha, fz_color_params cp)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_stroke_text(_target, text, stroke, ctm, cs, color, alpha, cp); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_text(fz_context ctx, fz_text text, fz_matrix ctm, fz_rect scissor)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_clip_text(_target, text, ctm, scissor); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_stroke_text(fz_context ctx, fz_text text, fz_stroke_state stroke, fz_matrix ctm, fz_rect scissor)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_clip_stroke_text(_target, text, stroke, ctm, scissor); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void ignore_text(fz_context ctx, fz_text text, fz_matrix ctm)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_ignore_text(_target, text, ctm); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void fill_shade(fz_context ctx, fz_shade shade, fz_matrix ctm, float alpha, fz_color_params cp)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_fill_shade(_target, shade, ctm, alpha, cp); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void fill_image(fz_context ctx, fz_image image, fz_matrix ctm, float alpha, fz_color_params cp)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_fill_image(_target, image, ctm, alpha, cp); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void fill_image_mask(fz_context ctx, fz_image image, fz_matrix ctm, fz_colorspace cs, SWIGTYPE_p_float color,
        float alpha, fz_color_params cp)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_fill_image_mask(_target, image, ctm, cs, color, alpha, cp); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void clip_image_mask(fz_context ctx, fz_image image, fz_matrix ctm, fz_rect scissor)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_clip_image_mask(_target, image, ctm, scissor); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void pop_clip(fz_context ctx)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_pop_clip(_target); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void begin_mask(fz_context ctx, fz_rect area, int luminosity, fz_colorspace cs, SWIGTYPE_p_float bc,
        fz_color_params cp)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_begin_mask(_target, area, luminosity, cs, bc, cp); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void end_mask(fz_context ctx, fz_function fn)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_end_mask_tr(_target, fn); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void begin_group(fz_context ctx, fz_rect area, fz_colorspace cs, int isolated, int knockout,
        int blendmode, float alpha)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_begin_group(_target, area, cs, isolated, knockout, blendmode, alpha); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void end_group(fz_context ctx)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_end_group(_target); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override int begin_tile(fz_context ctx, fz_rect area, fz_rect view, float xstep, float ystep, fz_matrix ctm,
        int id, int docId)
    {
        if (_error != null) return 0;
        try { return mupdf.mupdf.ll_fz_begin_tile_tid(_target, area, view, xstep, ystep, ctm, id, docId); }
        catch (Exception ex) when (Failed(ex)) { return 0; }
    }

    public override void end_tile(fz_context ctx)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_end_tile(_target); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void render_flags(fz_context ctx, int set, int clear)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_render_flags(_target, set, clear); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void set_default_colorspaces(fz_context ctx, fz_default_colorspaces colorspaces)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_set_default_colorspaces(_target, colorspaces); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void begin_layer(fz_context ctx, string name)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_begin_layer(_target, name); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void end_layer(fz_context ctx)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_end_layer(_target); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void begin_structure(fz_context ctx, fz_structure standard, string raw, int index)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_begin_structure(_target, standard, raw, index); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void end_structure(fz_context ctx)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_end_structure(_target); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void begin_metatext(fz_context ctx, fz_metatext meta, string text)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_begin_metatext(_target, meta, text); }
        catch (Exception ex) when (Failed(ex)) { }
    }

    public override void end_metatext(fz_context ctx)
    {
        if (_error != null) return;
        try { mupdf.mupdf.ll_fz_end_metatext(_target); }
        catch (Exception ex) when (Failed(ex)) { }
    }
}
