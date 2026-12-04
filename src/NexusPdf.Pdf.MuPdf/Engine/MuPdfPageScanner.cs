using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Путь, нарисованный на странице (одна операция рисования: заливка и/или обводка).</summary>
internal sealed class ScannedPath
{
    /// <summary>Подпути в пространстве страницы MuPDF; у каждого — точки и признак замкнутости.</summary>
    public List<(List<PathPoint> Points, bool Closed)> Subpaths { get; } = [];
    public bool Filled { get; set; }
    public bool Stroked { get; set; }
    public float FillAlpha { get; set; }
    public float StrokeAlpha { get; set; }
    /// <summary>Толщина линии в пунктах страницы (0 — самая тонкая линия устройства).</summary>
    public double StrokeWidth { get; set; }
    /// <summary>Рамка в пространстве страницы MuPDF (без толщины линии).</summary>
    public (double X0, double Y0, double X1, double Y1) Bounds { get; set; }
    /// <summary>Кривые Безье в пути есть.</summary>
    public bool HasCurves { get; set; }
    internal (Affine Ctm, (double, double, double, double) Bounds) Key;
}

/// <summary>Точка пути; у кривой — три точки подряд с признаком Curve (две управляющие и конец).</summary>
internal readonly record struct PathPoint(double X, double Y, PathPointKind Kind);

internal enum PathPointKind { Move, Line, Curve }

/// <summary>Изображение, нарисованное на странице.</summary>
internal sealed class ScannedImage : IDisposable
{
    private fz_image? _image;

    public ScannedImage(fz_image image, Affine ctm, bool isStencil)
    {
        _image = mupdf.mupdf.ll_fz_keep_image(image);
        Ctm = ctm;
        IsStencil = isStencil;
        PixelWidth = image.w;
        PixelHeight = image.h;
    }

    /// <summary>Единичный квадрат изображения → пространство страницы MuPDF.</summary>
    public Affine Ctm { get; }
    public bool IsStencil { get; }
    public int PixelWidth { get; }
    public int PixelHeight { get; }
    public fz_image Image => _image ?? throw new ObjectDisposedException(nameof(ScannedImage));

    public (double X0, double Y0, double X1, double Y1) Bounds => Ctm.ApplyRect(0, 0, 1, 1);

    /// <summary>Размер на странице, пункты (длины сторон единичного квадрата после матрицы).</summary>
    public double WidthPt => Math.Sqrt(Ctm.A * Ctm.A + Ctm.B * Ctm.B);
    public double HeightPt => Math.Sqrt(Ctm.C * Ctm.C + Ctm.D * Ctm.D);

    public void Dispose()
    {
        if (_image != null)
            mupdf.mupdf.ll_fz_drop_image(_image);
        _image = null;
    }
}

/// <summary>
/// Что нарисовано на странице: пути, изображения, количество знаков текста.
///
/// Страницу разбирает сам MuPDF (вложенные формы, встроенные изображения,
/// матрицы — всё учтено), а это устройство только записывает, что пришло.
/// Рисование масок (мягкая маска изображения, маска группы) — не содержимое
/// страницы и пропускается. Обратные вызовы идут из нативного кода: ни одно
/// исключение не должно выйти наружу, первое запоминается и бросается после.
/// </summary>
internal sealed class MuPdfPageScanner : FzDevice2, IDisposable
{
    private readonly bool _paths;
    private readonly bool _images;
    private readonly int _maxPaths;
    private int _maskDepth;
    private Exception? _failure;

    public List<ScannedPath> Paths { get; } = [];
    public List<ScannedImage> Images { get; } = [];
    public int TextChars { get; private set; }

    private MuPdfPageScanner(bool paths, bool images, int maxPaths)
    {
        _paths = paths;
        _images = images;
        _maxPaths = maxPaths;
        if (paths)
        {
            use_virtual_fill_path();
            use_virtual_stroke_path();
        }
        if (images)
        {
            use_virtual_fill_image();
            use_virtual_fill_image_mask();
        }
        use_virtual_fill_text();
        use_virtual_stroke_text();
        use_virtual_clip_text();
        use_virtual_clip_stroke_text();
        use_virtual_ignore_text();
        use_virtual_begin_mask();
        use_virtual_end_mask();
    }

    /// <summary>Содержимое страницы без аннотаций и полей — как объекты страницы у PDFium.</summary>
    /// <param name="maxPaths">Предел числа путей: чертёж из САПР может нести миллионы отрезков.</param>
    public static MuPdfPageScanner Scan(MuPdfPage page, bool paths, bool images, int maxPaths = 200_000,
        CancellationToken ct = default) =>
        Capture((device, cookie) => mupdf.mupdf.pdf_run_page_contents(page.Pdf, device, Affine.Identity.ToFz(), cookie),
            paths, images, maxPaths, ct);

    /// <summary>Разбор того, что рисует <paramref name="run"/> (например, отдельный кусок содержимого).</summary>
    public static MuPdfPageScanner Capture(Action<FzDevice, FzCookie> run, bool paths, bool images, int maxPaths = 200_000,
        CancellationToken ct = default)
    {
        var scanner = new MuPdfPageScanner(paths, images, maxPaths);
        try
        {
            using var cookie = new FzCookie();
            using (ct.Register(() => cookie.m_internal.abort = 1))
            {
                try
                {
                    run(scanner, cookie);
                }
                finally
                {
                    mupdf.mupdf.fz_close_device(scanner);
                }
            }
            ct.ThrowIfCancellationRequested();
            if (scanner._failure != null)
                throw new PdfEngineException("Разбор страницы не удался: " + scanner._failure.Message, scanner._failure);
            return scanner;
        }
        catch
        {
            scanner.Dispose();
            throw;
        }
    }

    // ----- Пути -----

    public override void fill_path(fz_context arg_0, SWIGTYPE_p_fz_path arg_1, int arg_2, fz_matrix arg_3,
        fz_colorspace arg_4, SWIGTYPE_p_float arg_5, float arg_6, fz_color_params arg_7) =>
        Guard(() => AddPath(arg_1, arg_3, stroke: null, alpha: arg_6));

    public override void stroke_path(fz_context arg_0, SWIGTYPE_p_fz_path arg_1, fz_stroke_state arg_2,
        fz_matrix arg_3, fz_colorspace arg_4, SWIGTYPE_p_float arg_5, float arg_6, fz_color_params arg_7) =>
        Guard(() => AddPath(arg_1, arg_3, arg_2, arg_6));

    private void AddPath(SWIGTYPE_p_fz_path path, fz_matrix matrix, fz_stroke_state? stroke, float alpha)
    {
        if (!_paths || _maskDepth > 0 || Paths.Count >= _maxPaths)
            return;
        var ctm = Affine.From(matrix);
        var raw = mupdf.mupdf.ll_fz_bound_path(path, null, matrix);
        var bounds = ((double)raw.x0, (double)raw.y0, (double)raw.x1, (double)raw.y1);
        // Заливка с обводкой (B) приходит двумя вызовами с одним путём — это один объект.
        if (stroke != null && Paths.Count > 0 && Paths[^1] is { Filled: true, Stroked: false } last &&
            last.Key == (ctm, bounds))
        {
            last.Stroked = true;
            last.StrokeAlpha = alpha;
            last.StrokeWidth = stroke.linewidth * Expansion(ctm);
            return;
        }
        var scanned = new ScannedPath
        {
            Filled = stroke == null,
            Stroked = stroke != null,
            FillAlpha = stroke == null ? alpha : 0,
            StrokeAlpha = stroke != null ? alpha : 0,
            StrokeWidth = stroke != null ? stroke.linewidth * Expansion(ctm) : 0,
            Bounds = bounds,
            Key = (ctm, bounds),
        };
        using var walker = new Walker(scanned, ctm);
        mupdf.mupdf.ll_fz_walk_path(path, walker.m_internal, MuPdfInterop.WalkerArgument(walker));
        if (walker.Failure != null)
            throw walker.Failure;
        Paths.Add(scanned);
    }

    private static double Expansion(Affine m) => Math.Sqrt(Math.Abs(m.A * m.D - m.B * m.C));

    /// <summary>Обход пути: точки сразу в пространство страницы.</summary>
    private sealed class Walker : FzPathWalker2
    {
        private readonly ScannedPath _target;
        private readonly Affine _ctm;
        private List<PathPoint>? _current;
        private double _x, _y;

        public Walker(ScannedPath target, Affine ctm)
        {
            _target = target;
            _ctm = ctm;
            use_virtual_moveto();
            use_virtual_lineto();
            use_virtual_curveto();
            use_virtual_closepath();
            use_virtual_quadto();
            use_virtual_curvetov();
            use_virtual_curvetoy();
            use_virtual_rectto();
        }

        public Exception? Failure { get; private set; }

        /// <summary>Обратный вызов из нативного кода: исключение наружу не выпускается.</summary>
        private void Guard(Action action)
        {
            if (Failure != null) return;
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Failure = ex;
            }
        }

        private void Point(double x, double y, PathPointKind kind)
        {
            if (_current == null)
            {
                _current = [];
                _target.Subpaths.Add((_current, false));
            }
            var (px, py) = _ctm.Apply(x, y);
            _current.Add(new PathPoint(px, py, kind));
        }

        public override void moveto(fz_context arg_0, float arg_1, float arg_2) => Guard(() => Move(arg_1, arg_2));

        public override void lineto(fz_context arg_0, float arg_1, float arg_2) => Guard(() => Line(arg_1, arg_2));

        public override void curveto(fz_context arg_0, float arg_1, float arg_2, float arg_3, float arg_4, float arg_5, float arg_6) =>
            Guard(() => Curve(arg_1, arg_2, arg_3, arg_4, arg_5, arg_6));

        public override void curvetov(fz_context arg_0, float arg_1, float arg_2, float arg_3, float arg_4) =>
            Guard(() => Curve(_x, _y, arg_1, arg_2, arg_3, arg_4));

        public override void curvetoy(fz_context arg_0, float arg_1, float arg_2, float arg_3, float arg_4) =>
            Guard(() => Curve(arg_1, arg_2, arg_3, arg_4, arg_3, arg_4));

        // Квадратичная кривая — кубической с теми же концами.
        public override void quadto(fz_context arg_0, float arg_1, float arg_2, float arg_3, float arg_4) =>
            Guard(() => Curve(
                _x + 2.0 / 3 * (arg_1 - _x), _y + 2.0 / 3 * (arg_2 - _y),
                arg_3 + 2.0 / 3 * (arg_1 - arg_3), arg_4 + 2.0 / 3 * (arg_2 - arg_4),
                arg_3, arg_4));

        // Прямоугольник приходит углами (x0, y0) — (x1, y1).
        public override void rectto(fz_context arg_0, float arg_1, float arg_2, float arg_3, float arg_4) =>
            Guard(() =>
            {
                Move(arg_1, arg_2);
                Line(arg_3, arg_2);
                Line(arg_3, arg_4);
                Line(arg_1, arg_4);
                Close();
            });

        public override void closepath(fz_context arg_0) => Guard(Close);

        private void Move(double x, double y)
        {
            _current = null;
            Point(x, y, PathPointKind.Move);
            (_x, _y) = (x, y);
        }

        private void Line(double x, double y)
        {
            Point(x, y, PathPointKind.Line);
            (_x, _y) = (x, y);
        }

        private void Curve(double x1, double y1, double x2, double y2, double x3, double y3)
        {
            _target.HasCurves = true;
            Point(x1, y1, PathPointKind.Curve);
            Point(x2, y2, PathPointKind.Curve);
            Point(x3, y3, PathPointKind.Curve);
            (_x, _y) = (x3, y3);
        }

        private void Close()
        {
            if (_current == null) return;
            var index = _target.Subpaths.FindLastIndex(s => ReferenceEquals(s.Points, _current));
            if (index >= 0)
                _target.Subpaths[index] = (_current, true);
            var (ix, iy) = _ctm.Invert().Apply(_current[0].X, _current[0].Y);
            (_x, _y) = (ix, iy);
            _current = null;
        }
    }

    // ----- Изображения -----

    public override void fill_image(fz_context arg_0, fz_image arg_1, fz_matrix arg_2, float arg_3, fz_color_params arg_4) =>
        Guard(() => AddImage(arg_1, arg_2, stencil: false));

    public override void fill_image_mask(fz_context arg_0, fz_image arg_1, fz_matrix arg_2, fz_colorspace arg_3,
        SWIGTYPE_p_float arg_4, float arg_5, fz_color_params arg_6) =>
        Guard(() => AddImage(arg_1, arg_2, stencil: true));

    private void AddImage(fz_image image, fz_matrix matrix, bool stencil)
    {
        if (!_images || _maskDepth > 0)
            return;
        Images.Add(new ScannedImage(image, Affine.From(matrix), stencil));
    }

    // ----- Текст: только счёт знаков -----

    public override void fill_text(fz_context arg_0, fz_text arg_1, fz_matrix arg_2, fz_colorspace arg_3,
        SWIGTYPE_p_float arg_4, float arg_5, fz_color_params arg_6) => Guard(() => CountText(arg_1));

    public override void stroke_text(fz_context arg_0, fz_text arg_1, fz_stroke_state arg_2, fz_matrix arg_3,
        fz_colorspace arg_4, SWIGTYPE_p_float arg_5, float arg_6, fz_color_params arg_7) => Guard(() => CountText(arg_1));

    public override void clip_text(fz_context arg_0, fz_text arg_1, fz_matrix arg_2, fz_rect arg_3) =>
        Guard(() => CountText(arg_1));

    public override void clip_stroke_text(fz_context arg_0, fz_text arg_1, fz_stroke_state arg_2, fz_matrix arg_3,
        fz_rect arg_4) => Guard(() => CountText(arg_1));

    // Невидимый текст (слой распознавания под сканом) — тоже текст страницы.
    public override void ignore_text(fz_context arg_0, fz_text arg_1, fz_matrix arg_2) => Guard(() => CountText(arg_1));

    private void CountText(fz_text text)
    {
        if (_maskDepth > 0) return;
        for (var span = text.head; span != null; span = span.next)
            TextChars += span.len;
    }

    // ----- Маски -----

    public override void begin_mask(fz_context arg_0, fz_rect arg_1, int arg_2, fz_colorspace arg_3,
        SWIGTYPE_p_float arg_4, fz_color_params arg_5) => _maskDepth++;

    public override void end_mask(fz_context arg_0, fz_function arg_1) => _maskDepth = Math.Max(0, _maskDepth - 1);

    private void Guard(Action action)
    {
        if (_failure != null) return;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _failure = ex;
        }
    }

    public new void Dispose()
    {
        foreach (var image in Images)
            image.Dispose();
        Images.Clear();
        base.Dispose();
    }
}
