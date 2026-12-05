using System.Text;
using mupdf;

namespace NexusPdf.Pdf.MuPdf.Engine;

internal enum ContentObjectKind
{
    Text,
    Path,
    Image,
    Shading,
    Form,
}

/// <summary>Прямоугольник в координатах PDF (x0 ≤ x1, y0 ≤ y1).</summary>
internal readonly record struct ContentBox(double X0, double Y0, double X1, double Y1)
{
    public double Width => X1 - X0;
    public double Height => Y1 - Y0;

    public static ContentBox Of(Affine m, double x0, double y0, double x1, double y1)
    {
        var (a, b, c, d) = m.ApplyRect(x0, y0, x1, y1);
        return new ContentBox(a, b, c, d);
    }

    public ContentBox Union(ContentBox other) =>
        new(Math.Min(X0, other.X0), Math.Min(Y0, other.Y0), Math.Max(X1, other.X1), Math.Max(Y1, other.Y1));

    public ContentBox Intersect(ContentBox other) =>
        new(Math.Max(X0, other.X0), Math.Max(Y0, other.Y0), Math.Min(X1, other.X1), Math.Min(Y1, other.Y1));

    public bool Contains(double x, double y) => x >= X0 && x <= X1 && y >= Y0 && y <= Y1;
}

/// <summary>Последовательность помеченного содержимого (BMC/BDC … EMC).</summary>
internal sealed class ContentMarkedSequence
{
    public required string Tag { get; init; }

    /// <summary>Начало оператора BMC/BDC (вместе с операндами).</summary>
    public required int Start { get; init; }

    /// <summary>Конец самого оператора BMC/BDC.</summary>
    public required int HeaderEnd { get; init; }

    /// <summary>Конец оператора EMC; -1 — последовательность не закрыта.</summary>
    public int End { get; set; } = -1;

    /// <summary>Словарь свойств, записанный в потоке (лексемы от &lt;&lt; до &gt;&gt;).</summary>
    public IReadOnlyList<ContentToken>? InlineProperties { get; init; }

    /// <summary>Словарь свойств из ресурсов /Properties.</summary>
    public PdfObj? NamedProperties { get; init; }

    /// <summary>Уровень вложенности потока: 0 — содержимое страницы.</summary>
    public required int Level { get; init; }

    public required int SaveDepth { get; init; }
    public required bool InText { get; init; }

    /// <summary>Внутри уравновешены q/Q и BT/ET: последовательность можно вырезать целиком.</summary>
    public bool Balanced { get; set; }

    /// <summary>Внутри есть операция вне своего q…Q: её действие переживает EMC.</summary>
    public bool Leaks { get; set; }

    /// <summary>Вырезать последовательность целиком можно, не изменив ничего снаружи.</summary>
    public bool Removable => End > Start && Balanced && !Leaks && !InText;

    public List<ContentObject> Objects { get; } = [];

    private Dictionary<string, byte[]>? _inline;
    private Dictionary<string, int>? _inlineLengths;

    /// <summary>
    /// Строковое свойство; null — нет, не строка или длиннее предела.
    /// <paramref name="length"/> — длина значения в байтах, даже слишком длинного:
    /// по ней читатель меток считает свой бюджет.
    /// </summary>
    public string? Property(byte[] data, string key, int maxBytes, out int length)
    {
        length = 0;
        if (InlineProperties != null)
        {
            if (_inline == null)
            {
                _inlineLengths = new Dictionary<string, int>(StringComparer.Ordinal);
                _inline = PdfContentValues.InlineDictStrings(data, InlineProperties, 32 * 1024 * 1024, _inlineLengths);
            }
            length = _inlineLengths!.GetValueOrDefault(key);
            return length <= maxBytes && _inline.TryGetValue(key, out var bytes) ? PdfContentValues.TextString(bytes) : null;
        }
        if (NamedProperties == null)
            return null;
        var value = mupdf.mupdf.pdf_dict_gets(NamedProperties, key);
        if (mupdf.mupdf.pdf_is_string(value) == 0)
            return null;
        length = (int)Math.Min(mupdf.mupdf.pdf_to_str_len(value), int.MaxValue);
        return length <= maxBytes ? mupdf.mupdf.pdf_to_text_string(value) : null;
    }
}

/// <summary>Текст одного оператора показа (Tj, TJ, ', ").</summary>
internal sealed class ContentText
{
    public required MuPdfContentFont? Font { get; init; }
    public required string FontResource { get; init; }
    public required double Size { get; init; }
    public required double Th { get; init; }
    public required double Tc { get; init; }
    public required double Tw { get; init; }
    public required double Ts { get; init; }
    public required int RenderMode { get; init; }

    /// <summary>Матрица текста в начале показа (пространство текста → пространство CTM).</summary>
    public required Affine TmStart { get; init; }

    /// <summary>Матрица строки (Tlm) во время показа и матрица текста после него.</summary>
    public required Affine Tlm { get; init; }
    public Affine TmEnd { get; set; }

    public string Value { get; set; } = "";

    /// <summary>Сдвиг вдоль строки по каждой единице UTF-16 (в единицах PDF).</summary>
    public List<double> Advances { get; } = [];

    /// <summary>После каких единиц UTF-16 сдвиг в TJ оставил промежуток-пробел.</summary>
    public List<int> SpaceAfter { get; } = [];

    /// <summary>Глифы и их точки привязки (координаты PDF).</summary>
    public List<(ContentGlyph Glyph, double X, double Y)> Glyphs { get; } = [];

    /// <summary>Перемещение точки текста за весь показ — в пространстве текста.</summary>
    public (double Tx, double Ty) Displacement { get; set; }

    /// <summary>Поток, в котором записан показ: границы объекта — в его байтах (у текста формы это поток формы).</summary>
    public byte[] Source { get; init; } = [];
}

/// <summary>
/// Объект содержимого страницы — как его понимает читатель: один показ текста,
/// один закрашенный или обведённый путь, одно изображение, одна заливка
/// градиентом, одна форма.
/// </summary>
internal sealed class ContentObject
{
    public required ContentObjectKind Kind { get; init; }

    /// <summary>Адрес: номер на уровне страницы, затем номера внутри форм.</summary>
    public required int[] Path { get; init; }

    /// <summary>Границы оператора рисования в байтах потока своего уровня.</summary>
    public required int Start { get; init; }
    public required int End { get; init; }

    /// <summary>Путь: начало построения (первый оператор m/l/re…).</summary>
    public int PathStart { get; init; }

    public required string Operator { get; init; }

    /// <summary>Пространство объекта → координаты PDF страницы (с матрицами форм).</summary>
    public required Affine Ctm { get; init; }

    public required ContentMarkedSequence[] Marks { get; init; }

    /// <summary>Рамка на странице; null — пустой объект.</summary>
    public ContentBox? Bounds { get; set; }

    /// <summary>Область обтравки (описанная рамка) в момент рисования.</summary>
    public ContentBox? Clip { get; init; }

    public uint FillArgb { get; init; }
    public uint StrokeArgb { get; init; }

    public bool Filled { get; init; }
    public bool Stroked { get; init; }
    public bool HasCurves { get; init; }

    /// <summary>Путь одновременно задаёт обтравку (W n не объект, а W f — объект с обтравкой).</summary>
    public bool Clipping { get; init; }

    /// <summary>Толщина линии в единицах PDF.</summary>
    public double LineWidth { get; init; }

    /// <summary>Толщина линии, как записана (w, LW), без матриц.</summary>
    public double RawLineWidth { get; init; }

    /// <summary>Узлы пути в координатах PDF (у кривых — и опорные точки).</summary>
    public List<(double X, double Y, bool Curve)>? Nodes { get; init; }

    public ContentText? Text { get; init; }

    /// <summary>Изображение или форма из ресурсов.</summary>
    public PdfObj? XObject { get; init; }
    public string? ResourceName { get; init; }

    public bool TopLevel => Path.Length == 1;
}

/// <summary>
/// Разбор потока содержимого страницы на объекты — со спуском в формы.
///
/// Свой разбор нужен правке: у каждого объекта есть адрес и точные границы
/// в байтах, поэтому объект можно убрать или заменить, не трогая соседей и не
/// перезаписывая страницу целиком (MuPDF так не умеет, а перезапись теряла
/// бы то, чего генератор не знает). Шрифты, кодировки и ширины берутся у
/// MuPDF — текст и позиции те же, что при отрисовке.
/// </summary>
internal sealed class MuPdfContentModel : IDisposable
{
    private const int MaxFormDepth = 8;

    /// <summary>Сдвиг вправо в TJ на такую долю кегля и больше — промежуток между словами.</summary>
    internal const double GapAsSpaceEm = 0.25;

    private readonly PdfDocument _doc;
    private readonly bool _descend;
    private readonly int _maxObjects;
    private readonly CancellationToken _ct;
    private readonly Dictionary<int, MuPdfContentFont?> _fonts = [];
    private readonly List<MuPdfContentFont> _ownedFonts = [];
    private readonly HashSet<int> _formStack = [];
    private int _operations;

    private MuPdfContentModel(PdfDocument doc, byte[] data, bool descend, int maxObjects, CancellationToken ct)
    {
        _doc = doc;
        Data = data;
        _descend = descend;
        _maxObjects = maxObjects;
        _ct = ct;
    }

    /// <summary>Содержимое страницы (склеенные потоки /Contents).</summary>
    public byte[] Data { get; }

    /// <summary>Все объекты в порядке рисования, вложенные включительно.</summary>
    public List<ContentObject> Objects { get; } = [];

    /// <summary>Помеченные последовательности уровня страницы.</summary>
    public List<ContentMarkedSequence> Sequences { get; } = [];

    /// <summary>Объектов больше предела — разобрано не всё.</summary>
    public bool Truncated { get; private set; }

    /// <summary>Есть заливка градиентом на уровне страницы.</summary>
    public bool HasShading { get; private set; }

    public IEnumerable<ContentObject> TopLevelObjects => Objects.Where(o => o.TopLevel);

    /// <param name="pageToUser">Не нужен: координаты объектов — координаты PDF страницы.</param>
    public static MuPdfContentModel Read(
        PdfDocument doc, PdfObj pageObj, bool descendForms, CancellationToken ct, int maxObjects = 500_000)
    {
        var model = new MuPdfContentModel(doc, MuPdfContent.Read(doc, pageObj), descendForms, maxObjects, ct);
        var resources = mupdf.mupdf.pdf_dict_get_inheritable(pageObj, mupdf.mupdf.pdf_new_name("Resources"));
        try
        {
            model.Interpret(model.Data, resources, new GState(), [], [], level: 0);
        }
        catch
        {
            model.Dispose();
            throw;
        }
        return model;
    }

    public void Dispose()
    {
        foreach (var font in _ownedFonts)
            font.Dispose();
        _ownedFonts.Clear();
        _fonts.Clear();
    }

    // ----- Состояние графики -----

    private sealed class ColorSpace
    {
        public static readonly ColorSpace Gray = new() { Kind = Space.Gray, Components = 1 };
        public static readonly ColorSpace Rgb = new() { Kind = Space.Rgb, Components = 3 };
        public static readonly ColorSpace Cmyk = new() { Kind = Space.Cmyk, Components = 4 };
        public static readonly ColorSpace Pattern = new() { Kind = Space.Pattern, Components = 0 };

        public enum Space { Gray, Rgb, Cmyk, Lab, Indexed, Tint, Pattern }

        public Space Kind { get; init; }
        public int Components { get; init; }
        public ColorSpace? Base { get; init; }
        public byte[]? Lookup { get; init; }

        /// <summary>Начальный цвет пространства (PDF 8.6.5): чёрный, индекс 0, полный оттенок.</summary>
        public double[] Initial => Kind switch
        {
            Space.Cmyk => [0, 0, 0, 1],
            Space.Rgb or Space.Lab => [0, 0, 0],
            Space.Tint => Enumerable.Repeat(1.0, Math.Max(1, Components)).ToArray(),
            Space.Indexed => [0],
            Space.Pattern => [],
            _ => [0],
        };

        public uint ToRgb(double[] c)
        {
            double r, g, b;
            switch (Kind)
            {
                case Space.Rgb:
                    (r, g, b) = (At(c, 0), At(c, 1), At(c, 2));
                    break;
                case Space.Cmyk:
                {
                    var k = At(c, 3);
                    (r, g, b) = ((1 - At(c, 0)) * (1 - k), (1 - At(c, 1)) * (1 - k), (1 - At(c, 2)) * (1 - k));
                    break;
                }
                case Space.Lab:
                    r = g = b = At(c, 0) / 100.0;
                    break;
                case Space.Indexed when Base != null && Lookup != null:
                {
                    var index = (int)Math.Round(At(c, 0, 255));
                    var n = Base.Components;
                    var values = new double[n];
                    for (var i = 0; i < n; i++)
                        values[i] = index * n + i < Lookup.Length ? Lookup[index * n + i] / 255.0 : 0;
                    return Base.ToRgb(values);
                }
                case Space.Tint:
                    // Плашечный цвет без пересчёта функции: светлота по оттенку.
                    r = g = b = 1 - (c.Length > 0 ? c.Average(v => Math.Clamp(v, 0, 1)) : 1);
                    break;
                case Space.Pattern:
                    r = g = b = 0;
                    break;
                default:
                    r = g = b = At(c, 0);
                    break;
            }
            return (Byte(r) << 16) | (Byte(g) << 8) | Byte(b);
        }

        private static double At(double[] c, int i, double max = 1) => i < c.Length ? Math.Clamp(c[i], 0, max) : 0;

        private static uint Byte(double v) => (uint)Math.Round(Math.Clamp(v, 0, 1) * 255);
    }

    private sealed class GState
    {
        public Affine Ctm = Affine.Identity;
        public ColorSpace FillSpace = ColorSpace.Gray;
        public ColorSpace StrokeSpace = ColorSpace.Gray;
        public uint FillRgb;
        public uint StrokeRgb;
        public double FillAlpha = 1;
        public double StrokeAlpha = 1;
        public double LineWidth = 1;
        public MuPdfContentFont? Font;
        public string FontName = "";
        public double Size;
        public double Tc, Tw, Th = 1, TL, Ts;
        public int Tr;
        public ContentBox? Clip;

        public GState Clone() => (GState)MemberwiseClone();

        public uint FillArgb => ((uint)Math.Round(Math.Clamp(FillAlpha, 0, 1) * 255) << 24) | FillRgb;
        public uint StrokeArgb => ((uint)Math.Round(Math.Clamp(StrokeAlpha, 0, 1) * 255) << 24) | StrokeRgb;
    }

    // ----- Разбор -----

    /// <param name="gs">Состояние графики на входе: у страницы — исходное, у формы — состояние вызвавшего её потока.</param>
    private void Interpret(
        byte[] data, PdfObj resources, GState gs,
        int[] prefix, ContentMarkedSequence[] outerMarks, int level)
    {
        var stack = new Stack<GState>();
        var marks = new List<ContentMarkedSequence>();
        var index = 0;
        var inText = false;
        var tm = Affine.Identity;
        var tlm = Affine.Identity;

        // Текущий путь.
        var nodes = new List<(double X, double Y, bool Curve)>();
        var pathStart = -1;
        var subpathStart = (X: 0.0, Y: 0.0);
        var current = (X: 0.0, Y: 0.0);
        var curves = false;
        var clipPending = false;

        ContentMarkedSequence[] MarkSnapshot() =>
            marks.Count == 0 ? outerMarks : [.. outerMarks, .. marks];

        void AddObject(ContentObject obj)
        {
            Objects.Add(obj);
            foreach (var mark in marks)
                mark.Objects.Add(obj);
            if (Objects.Count >= _maxObjects)
                Truncated = true;
        }

        foreach (var op in PdfContentLexer.Operations(data))
        {
            if (Truncated)
                return;
            if ((++_operations & 0xFFF) == 0)
                _ct.ThrowIfCancellationRequested();
            if (marks.Count > 0 && op.Operator is not ("q" or "BMC" or "BDC" or "EMC" or "MP" or "DP"))
            {
                foreach (var mark in marks)
                {
                    if (stack.Count <= mark.SaveDepth)
                        mark.Leaks = true;
                }
            }
            var a = op.Operands;
            double N(int i) => i < a.Length ? PdfContentValues.Number(data, a[i]) : 0;
            double[] Numbers()
            {
                var values = new List<double>(a.Length);
                foreach (var t in a)
                {
                    if (t.Kind == ContentTokenKind.Number)
                        values.Add(PdfContentValues.Number(data, t));
                }
                return values.ToArray();
            }
            (double X, double Y) P(double x, double y) => gs.Ctm.Apply(x, y);

            switch (op.Operator)
            {
                // --- состояние графики ---
                case "q":
                    stack.Push(gs.Clone());
                    break;
                case "Q":
                    if (stack.Count > 0)
                        gs = stack.Pop();
                    break;
                case "cm" when a.Length >= 6:
                    gs.Ctm = new Affine(N(0), N(1), N(2), N(3), N(4), N(5)).Then(gs.Ctm);
                    break;
                case "w" when a.Length >= 1:
                    gs.LineWidth = N(0);
                    break;
                case "gs" when a.Length >= 1:
                    ApplyExtGState(resources, PdfContentValues.Name(data, a[0]), gs);
                    break;

                // --- цвет ---
                case "g":
                    gs.FillSpace = ColorSpace.Gray;
                    gs.FillRgb = ColorSpace.Gray.ToRgb(Numbers());
                    break;
                case "G":
                    gs.StrokeSpace = ColorSpace.Gray;
                    gs.StrokeRgb = ColorSpace.Gray.ToRgb(Numbers());
                    break;
                case "rg":
                    gs.FillSpace = ColorSpace.Rgb;
                    gs.FillRgb = ColorSpace.Rgb.ToRgb(Numbers());
                    break;
                case "RG":
                    gs.StrokeSpace = ColorSpace.Rgb;
                    gs.StrokeRgb = ColorSpace.Rgb.ToRgb(Numbers());
                    break;
                case "k":
                    gs.FillSpace = ColorSpace.Cmyk;
                    gs.FillRgb = ColorSpace.Cmyk.ToRgb(Numbers());
                    break;
                case "K":
                    gs.StrokeSpace = ColorSpace.Cmyk;
                    gs.StrokeRgb = ColorSpace.Cmyk.ToRgb(Numbers());
                    break;
                case "cs" when a.Length >= 1:
                    gs.FillSpace = LoadColorSpace(resources, PdfContentValues.Name(data, a[0]));
                    gs.FillRgb = gs.FillSpace.ToRgb(gs.FillSpace.Initial);
                    break;
                case "CS" when a.Length >= 1:
                    gs.StrokeSpace = LoadColorSpace(resources, PdfContentValues.Name(data, a[0]));
                    gs.StrokeRgb = gs.StrokeSpace.ToRgb(gs.StrokeSpace.Initial);
                    break;
                case "sc" or "scn":
                    gs.FillRgb = gs.FillSpace.ToRgb(Numbers());
                    break;
                case "SC" or "SCN":
                    gs.StrokeRgb = gs.StrokeSpace.ToRgb(Numbers());
                    break;

                // --- построение пути ---
                case "m" when a.Length >= 2:
                    if (pathStart < 0) pathStart = op.Start;
                    current = subpathStart = P(N(0), N(1));
                    nodes.Add((current.X, current.Y, false));
                    break;
                case "l" when a.Length >= 2:
                    if (pathStart < 0) pathStart = op.Start;
                    current = P(N(0), N(1));
                    nodes.Add((current.X, current.Y, false));
                    break;
                case "c" when a.Length >= 6:
                case "v" when a.Length >= 4:
                case "y" when a.Length >= 4:
                {
                    if (pathStart < 0) pathStart = op.Start;
                    curves = true;
                    var count = op.Operator == "c" ? 3 : 2;
                    for (var i = 0; i < count; i++)
                    {
                        var point = P(N(i * 2), N(i * 2 + 1));
                        nodes.Add((point.X, point.Y, true));
                        current = point;
                    }
                    break;
                }
                case "h":
                    if (nodes.Count > 0)
                    {
                        nodes.Add((subpathStart.X, subpathStart.Y, false));
                        current = subpathStart;
                    }
                    break;
                case "re" when a.Length >= 4:
                {
                    if (pathStart < 0) pathStart = op.Start;
                    var (x, y, w, h) = (N(0), N(1), N(2), N(3));
                    foreach (var (px, py) in new[] { (x, y), (x + w, y), (x + w, y + h), (x, y + h), (x, y) })
                    {
                        var point = P(px, py);
                        nodes.Add((point.X, point.Y, false));
                    }
                    current = subpathStart = P(x, y);
                    break;
                }
                case "W" or "W*":
                    clipPending = true;
                    break;

                // --- рисование пути ---
                case "S" or "s" or "f" or "F" or "f*" or "B" or "B*" or "b" or "b*" or "n":
                {
                    if (op.Operator is "s" or "b" or "b*" && nodes.Count > 0)
                        nodes.Add((subpathStart.X, subpathStart.Y, false));
                    ContentBox? box = nodes.Count == 0 ? null : new ContentBox(
                        nodes.Min(p => p.X), nodes.Min(p => p.Y), nodes.Max(p => p.X), nodes.Max(p => p.Y));
                    var clipBefore = gs.Clip;
                    if (clipPending && box is { } clipBox)
                        gs.Clip = gs.Clip is { } existing ? existing.Intersect(clipBox) : clipBox;
                    if (op.Operator != "n" && box is { } bounds)
                    {
                        var stroked = op.Operator is "S" or "s" or "B" or "B*" or "b" or "b*";
                        var filled = op.Operator != "S" && op.Operator != "s";
                        var scale = Math.Sqrt(Math.Abs(gs.Ctm.A * gs.Ctm.D - gs.Ctm.B * gs.Ctm.C));
                        var width = gs.LineWidth * scale;
                        if (stroked)
                        {
                            var half = Math.Max(width, 0) / 2;
                            bounds = new ContentBox(bounds.X0 - half, bounds.Y0 - half, bounds.X1 + half, bounds.Y1 + half);
                        }
                        AddObject(new ContentObject
                        {
                            Kind = ContentObjectKind.Path,
                            Path = [.. prefix, index++],
                            Start = op.Start,
                            End = op.End,
                            PathStart = pathStart < 0 ? op.Start : pathStart,
                            Operator = op.Operator,
                            Ctm = gs.Ctm,
                            Marks = MarkSnapshot(),
                            Bounds = bounds,
                            Clip = clipBefore,
                            FillArgb = gs.FillArgb,
                            StrokeArgb = gs.StrokeArgb,
                            Filled = filled,
                            Stroked = stroked,
                            HasCurves = curves,
                            Clipping = clipPending,
                            LineWidth = width,
                            RawLineWidth = gs.LineWidth,
                            Nodes = [.. nodes],
                        });
                    }
                    nodes.Clear();
                    pathStart = -1;
                    curves = false;
                    clipPending = false;
                    break;
                }

                // --- текст ---
                case "BT":
                    inText = true;
                    tm = tlm = Affine.Identity;
                    break;
                case "ET":
                    inText = false;
                    break;
                case "Tc" when a.Length >= 1:
                    gs.Tc = N(0);
                    break;
                case "Tw" when a.Length >= 1:
                    gs.Tw = N(0);
                    break;
                case "Tz" when a.Length >= 1:
                    gs.Th = N(0) / 100.0;
                    break;
                case "TL" when a.Length >= 1:
                    gs.TL = N(0);
                    break;
                case "Ts" when a.Length >= 1:
                    gs.Ts = N(0);
                    break;
                case "Tr" when a.Length >= 1:
                    gs.Tr = (int)N(0);
                    break;
                case "Tf" when a.Length >= 2:
                    gs.FontName = PdfContentValues.Name(data, a[0]);
                    gs.Font = LoadFont(resources, gs.FontName);
                    gs.Size = N(1);
                    break;
                case "Td" when a.Length >= 2:
                    tm = tlm = Affine.Translate(N(0), N(1)).Then(tlm);
                    break;
                case "TD" when a.Length >= 2:
                    gs.TL = -N(1);
                    tm = tlm = Affine.Translate(N(0), N(1)).Then(tlm);
                    break;
                case "Tm" when a.Length >= 6:
                    tm = tlm = new Affine(N(0), N(1), N(2), N(3), N(4), N(5));
                    break;
                case "T*":
                    tm = tlm = Affine.Translate(0, -gs.TL).Then(tlm);
                    break;
                case "Tj" or "TJ" or "'" or "\"":
                {
                    if (op.Operator == "\"" && a.Length >= 3)
                    {
                        gs.Tw = N(0);
                        gs.Tc = N(1);
                    }
                    if (op.Operator is "'" or "\"")
                        tm = tlm = Affine.Translate(0, -gs.TL).Then(tlm);
                    var text = Show(data, op, gs, tm, tlm);
                    tm = text.TmEnd;
                    // Показ без единой буквы (пустая строка, нет шрифта) объектом не
                    // считается — как у PDFium: выделять и править в нём нечего.
                    if (text.Glyphs.Count == 0)
                        break;
                    AddObject(new ContentObject
                    {
                        Kind = ContentObjectKind.Text,
                        Path = [.. prefix, index++],
                        Start = op.Start,
                        End = op.End,
                        Operator = op.Operator,
                        Ctm = gs.Ctm,
                        Marks = MarkSnapshot(),
                        Bounds = TextBounds(text, gs.Ctm),
                        Clip = gs.Clip,
                        FillArgb = gs.FillArgb,
                        StrokeArgb = gs.StrokeArgb,
                        Text = text,
                    });
                    break;
                }

                // --- изображения, формы, заливки ---
                case "Do" when a.Length >= 1:
                {
                    var name = PdfContentValues.Name(data, a[0]);
                    var xobject = Resource(resources, "XObject", name);
                    var subtype = MuPdfInterop.IsNull(xobject) ? "" : MuPdfInterop.NameOf(xobject, "Subtype");
                    if (subtype == "Image")
                    {
                        AddObject(new ContentObject
                        {
                            Kind = ContentObjectKind.Image,
                            Path = [.. prefix, index++],
                            Start = op.Start,
                            End = op.End,
                            Operator = op.Operator,
                            Ctm = gs.Ctm,
                            Marks = MarkSnapshot(),
                            Bounds = ContentBox.Of(gs.Ctm, 0, 0, 1, 1),
                            Clip = gs.Clip,
                            FillArgb = gs.FillArgb,
                            XObject = xobject,
                            ResourceName = name,
                        });
                    }
                    else if (subtype == "Form")
                    {
                        var formPath = (int[])[.. prefix, index++];
                        var matrix = FormMatrix(xobject);
                        var formCtm = matrix.Then(gs.Ctm);
                        var bbox = MuPdfInterop.RectOf(xobject, "BBox");
                        ContentBox? formBox = bbox is { } r ? ContentBox.Of(formCtm, r.X0, r.Y0, r.X1, r.Y1) : null;
                        AddObject(new ContentObject
                        {
                            Kind = ContentObjectKind.Form,
                            Path = formPath,
                            Start = op.Start,
                            End = op.End,
                            Operator = op.Operator,
                            Ctm = formCtm,
                            Marks = MarkSnapshot(),
                            Bounds = formBox,
                            Clip = gs.Clip,
                            XObject = xobject,
                            ResourceName = name,
                        });
                        if (_descend)
                        {
                            // Форма рисуется в состоянии графики вызвавшего потока: цвет,
                            // прозрачность, шрифт и интервалы, не заданные в ней самой, — оттуда.
                            var inherited = gs.Clone();
                            inherited.Ctm = formCtm;
                            inherited.Clip = formBox is { } fb && gs.Clip is { } c ? c.Intersect(fb) : formBox ?? gs.Clip;
                            if (IsTransparencyGroup(xobject))
                            {
                                // Группа прозрачности начинается непрозрачной: прозрачность
                                // вызвавшего потока ложится на неё целиком, а не на каждый объект.
                                inherited.FillAlpha = 1;
                                inherited.StrokeAlpha = 1;
                            }
                            Descend(xobject, resources, inherited, formPath, MarkSnapshot(), level + 1);
                        }
                    }
                    break;
                }
                case "BI":
                    AddObject(new ContentObject
                    {
                        Kind = ContentObjectKind.Image,
                        Path = [.. prefix, index++],
                        Start = op.Start,
                        End = op.End,
                        Operator = op.Operator,
                        Ctm = gs.Ctm,
                        Marks = MarkSnapshot(),
                        Bounds = ContentBox.Of(gs.Ctm, 0, 0, 1, 1),
                        Clip = gs.Clip,
                        FillArgb = gs.FillArgb,
                    });
                    break;
                case "sh":
                    if (level == 0)
                        HasShading = true;
                    AddObject(new ContentObject
                    {
                        Kind = ContentObjectKind.Shading,
                        Path = [.. prefix, index++],
                        Start = op.Start,
                        End = op.End,
                        Operator = op.Operator,
                        Ctm = gs.Ctm,
                        Marks = MarkSnapshot(),
                        Bounds = gs.Clip,
                        Clip = gs.Clip,
                    });
                    break;

                // --- помеченное содержимое ---
                case "BMC" or "BDC":
                {
                    var tag = a.Length >= 1 && a[0].Kind == ContentTokenKind.Name ? PdfContentValues.Name(data, a[0]) : "";
                    IReadOnlyList<ContentToken>? inline = null;
                    PdfObj? named = null;
                    if (op.Operator == "BDC" && a.Length >= 2)
                    {
                        if (a[1].Kind == ContentTokenKind.DictStart)
                            inline = a[1..];
                        else if (a[1].Kind == ContentTokenKind.Name)
                            named = Resource(resources, "Properties", PdfContentValues.Name(data, a[1]));
                    }
                    var sequence = new ContentMarkedSequence
                    {
                        Tag = tag,
                        Start = op.Start,
                        HeaderEnd = op.End,
                        InlineProperties = inline,
                        NamedProperties = named is { } n && mupdf.mupdf.pdf_is_dict(n) != 0 ? n : null,
                        Level = level,
                        SaveDepth = stack.Count,
                        InText = inText,
                    };
                    marks.Add(sequence);
                    if (level == 0)
                        Sequences.Add(sequence);
                    break;
                }
                case "EMC":
                    if (marks.Count > 0)
                    {
                        var sequence = marks[^1];
                        marks.RemoveAt(marks.Count - 1);
                        sequence.End = op.End;
                        sequence.Balanced = sequence.SaveDepth == stack.Count && sequence.InText == inText;
                    }
                    break;
            }
        }
    }

    /// <summary>Показ строки: буквы, их места и сдвиг матрицы текста.</summary>
    private ContentText Show(byte[] data, ContentOperation op, GState gs, Affine tmStart, Affine tlm)
    {
        var tm = tmStart;
        var text = new ContentText
        {
            Font = gs.Font,
            FontResource = gs.FontName,
            Size = gs.Size,
            Th = gs.Th,
            Tc = gs.Tc,
            Tw = gs.Tw,
            Ts = gs.Ts,
            RenderMode = gs.Tr,
            TmStart = tm,
            Tlm = tlm,
            Source = data,
        };
        var start = tm;
        var afterLetters = tm; // матрица текста сразу за последней буквой, до хвостовых сдвигов
        var vertical = gs.Font?.WMode == 1;
        var value = new StringBuilder();
        var origins = new List<(double X, double Y, int Units)>();

        void ShowString(ContentToken token)
        {
            if (gs.Font == null)
                return;
            foreach (var glyph in gs.Font.Decode(PdfContentValues.StringBytes(data, token)))
            {
                var trm = new Affine(gs.Size * gs.Th, 0, 0, gs.Size, 0, gs.Ts).Then(tm).Then(gs.Ctm);
                var (x, y) = trm.Apply(0, 0);
                text.Glyphs.Add((glyph, x, y));
                origins.Add((x, y, glyph.Unicode.Length));
                value.Append(glyph.Unicode);
                var space = glyph.WordSpace ? gs.Tw : 0;
                tm = vertical
                    ? Affine.Translate(0, glyph.VerticalAdvance / 1000.0 * gs.Size + gs.Tc + space).Then(tm)
                    : Affine.Translate((glyph.Width / 1000.0 * gs.Size + gs.Tc + space) * gs.Th, 0).Then(tm);
                afterLetters = tm;
            }
        }

        if (op.Operator == "TJ")
        {
            foreach (var token in op.Operands)
            {
                if (token.Kind is ContentTokenKind.String or ContentTokenKind.HexString)
                {
                    ShowString(token);
                }
                else if (token.Kind == ContentTokenKind.Number)
                {
                    var adjust = -PdfContentValues.Number(data, token) / 1000.0 * gs.Size;
                    // Сдвиг вправо на заметную долю кегля — промежуток между словами.
                    if (!vertical && adjust >= GapAsSpaceEm * Math.Abs(gs.Size) && value.Length > 0 &&
                        (text.SpaceAfter.Count == 0 || text.SpaceAfter[^1] != value.Length - 1))
                        text.SpaceAfter.Add(value.Length - 1);
                    tm = vertical
                        ? Affine.Translate(0, adjust).Then(tm)
                        : Affine.Translate(adjust * gs.Th, 0).Then(tm);
                }
            }
        }
        else
        {
            var last = op.Operands.LastOrDefault(t => t.Kind is ContentTokenKind.String or ContentTokenKind.HexString);
            if (last.Kind is ContentTokenKind.String or ContentTokenKind.HexString)
                ShowString(last);
        }

        // Сдвиг после последней буквы — уже не «внутри» показа: промежуток до
        // следующего объекта виден по их местам, а пробелом внутри он не считается.
        if (text.SpaceAfter.Count > 0 && text.SpaceAfter[^1] == value.Length - 1)
            text.SpaceAfter.RemoveAt(text.SpaceAfter.Count - 1);

        text.Value = value.ToString();
        text.TmEnd = tm;
        // Сдвиг в пространстве текста: разница матриц, приведённая к их осям.
        var (sx, sy) = start.Apply(0, 0);
        var (ex, ey) = tm.Apply(0, 0);
        var linear = new Affine(start.A, start.B, start.C, start.D, 0, 0);
        var det = linear.A * linear.D - linear.B * linear.C;
        text.Displacement = Math.Abs(det) > 1e-12 ? linear.Invert().Apply(ex - sx, ey - sy) : (0, 0);

        // Сдвиг по буквам — вдоль строки, от точки буквы до точки следующей; у
        // последней — её собственная ширина (хвостовой сдвиг TJ в неё не входит:
        // иначе конец строки уезжал бы на промежуток до следующего слова, и
        // пробел между объектами было бы не разглядеть).
        var full = start.Then(gs.Ctm);
        var length = Math.Sqrt(full.A * full.A + full.B * full.B);
        var (ux, uy) = length > 1e-12 ? (full.A / length, full.B / length) : (1.0, 0.0);
        var (endX, endY) = new Affine(gs.Size * gs.Th, 0, 0, gs.Size, 0, gs.Ts).Then(afterLetters).Then(gs.Ctm).Apply(0, 0);
        for (var k = 0; k < origins.Count; k++)
        {
            var (x, y, units) = origins[k];
            var (nx, ny) = k + 1 < origins.Count ? (origins[k + 1].X, origins[k + 1].Y) : (endX, endY);
            var advance = Math.Max(0, (nx - x) * ux + (ny - y) * uy);
            for (var u = 0; u < units; u++)
                text.Advances.Add(u == 0 ? advance : 0);
        }
        return text;
    }

    /// <summary>Рамка показа: чернила глифов, а у одних пробелов — их место на строке.</summary>
    private static ContentBox? TextBounds(ContentText text, Affine ctm)
    {
        ContentBox? ink = null;
        ContentBox? loose = null;
        var font = text.Font;
        if (font == null || text.Glyphs.Count == 0)
            return null;
        var trmBase = new Affine(text.Size * text.Th, 0, 0, text.Size, 0, text.Ts);
        var tm = text.TmStart;
        var full = text.TmStart.Then(ctm);
        foreach (var (glyph, x, y) in text.Glyphs)
        {
            // Матрица глифа: от точки привязки с осями показа.
            var trm = new Affine(full.A * text.Size * text.Th, full.B * text.Size * text.Th,
                full.C * text.Size, full.D * text.Size, x, y);
            if (font.Ink(glyph.Gid) is { } glyphInk)
            {
                var b = ContentBox.Of(trm, glyphInk.X0, glyphInk.Y0, glyphInk.X1, glyphInk.Y1);
                ink = ink is { } i ? i.Union(b) : b;
            }
            var ascent = font.Ascent != 0 ? font.Ascent / 1000.0 : 0.8;
            var descent = font.Descent != 0 ? font.Descent / 1000.0 : -0.2;
            var l = ContentBox.Of(trm, 0, descent, Math.Max(glyph.Width, 1) / 1000.0, ascent);
            loose = loose is { } lb ? lb.Union(l) : l;
        }
        _ = trmBase;
        _ = tm;
        return ink ?? loose;
    }

    private MuPdfContentFont? LoadFont(PdfObj resources, string name)
    {
        var dict = Resource(resources, "Font", name);
        if (mupdf.mupdf.pdf_is_dict(dict) == 0)
            return null;
        var num = mupdf.mupdf.pdf_to_num(dict);
        if (num > 0 && _fonts.TryGetValue(num, out var cached))
            return cached;
        var font = MuPdfContentFont.Load(_doc, resources, dict);
        if (font != null)
            _ownedFonts.Add(font);
        if (num > 0)
            _fonts[num] = font;
        return font;
    }

    private static PdfObj Resource(PdfObj resources, string category, string name)
    {
        if (mupdf.mupdf.pdf_is_dict(resources) == 0 || name.Length == 0)
            return new PdfObj();
        var group = mupdf.mupdf.pdf_dict_gets(resources, category);
        if (mupdf.mupdf.pdf_is_dict(group) == 0)
            return new PdfObj();
        // Имя с байтами не в UTF-8 строкой не передать: по дороге оно стало бы
        // другим именем, и шрифт страницы не нашёлся бы — строку таким
        // шрифтом нельзя было ни выбрать, ни править.
        return PdfContentValues.HasRawBytes(name)
            ? mupdf.mupdf.pdf_dict_get(group, MuPdfInterop.ParsedName(group, PdfContentValues.NameToken(name)))
            : mupdf.mupdf.pdf_dict_gets(group, name);
    }

    private static void ApplyExtGState(PdfObj resources, string name, GState gs)
    {
        var state = Resource(resources, "ExtGState", name);
        if (mupdf.mupdf.pdf_is_dict(state) == 0)
            return;
        var ca = mupdf.mupdf.pdf_dict_gets(state, "ca");
        if (mupdf.mupdf.pdf_is_number(ca) != 0)
            gs.FillAlpha = Math.Clamp(mupdf.mupdf.pdf_to_real(ca), 0, 1);
        var CA = mupdf.mupdf.pdf_dict_gets(state, "CA");
        if (mupdf.mupdf.pdf_is_number(CA) != 0)
            gs.StrokeAlpha = Math.Clamp(mupdf.mupdf.pdf_to_real(CA), 0, 1);
        var lw = mupdf.mupdf.pdf_dict_gets(state, "LW");
        if (mupdf.mupdf.pdf_is_number(lw) != 0)
            gs.LineWidth = mupdf.mupdf.pdf_to_real(lw);
    }

    private static ColorSpace LoadColorSpace(PdfObj resources, string name) => name switch
    {
        "DeviceGray" or "G" or "CalGray" => ColorSpace.Gray,
        "DeviceRGB" or "RGB" or "CalRGB" => ColorSpace.Rgb,
        "DeviceCMYK" or "CMYK" => ColorSpace.Cmyk,
        "Pattern" => ColorSpace.Pattern,
        _ => Describe(Resource(resources, "ColorSpace", name), 0),
    };

    private static ColorSpace Describe(PdfObj cs, int depth)
    {
        if (depth > 4 || MuPdfInterop.IsNull(cs))
            return ColorSpace.Gray;
        if (mupdf.mupdf.pdf_is_name(cs) != 0)
        {
            return mupdf.mupdf.pdf_to_name(cs) switch
            {
                "DeviceRGB" or "RGB" or "CalRGB" => ColorSpace.Rgb,
                "DeviceCMYK" or "CMYK" => ColorSpace.Cmyk,
                "Pattern" => ColorSpace.Pattern,
                _ => ColorSpace.Gray,
            };
        }
        if (mupdf.mupdf.pdf_is_array(cs) == 0 || mupdf.mupdf.pdf_array_len(cs) == 0)
            return ColorSpace.Gray;
        var family = mupdf.mupdf.pdf_to_name(mupdf.mupdf.pdf_array_get(cs, 0));
        switch (family)
        {
            case "ICCBased":
            {
                var n = mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_array_get(cs, 1), "N"));
                return n switch { 3 => ColorSpace.Rgb, 4 => ColorSpace.Cmyk, _ => ColorSpace.Gray };
            }
            case "CalRGB":
                return ColorSpace.Rgb;
            case "Lab":
                return new ColorSpace { Kind = ColorSpace.Space.Lab, Components = 3 };
            case "Indexed" or "I":
            {
                var baseSpace = Describe(mupdf.mupdf.pdf_array_get(cs, 1), depth + 1);
                var lookupObj = mupdf.mupdf.pdf_array_get(cs, 3);
                byte[] lookup;
                if (mupdf.mupdf.pdf_is_string(lookupObj) != 0)
                {
                    // Таблица — байты: с нулями и байтами старше 0x7F, которые
                    // строкой .NET не передать.
                    lookup = MuPdfInterop.StringBytes(lookupObj);
                }
                else if (mupdf.mupdf.pdf_is_stream(lookupObj) != 0)
                {
                    using var buffer = mupdf.mupdf.pdf_load_stream(lookupObj);
                    lookup = MuPdfInterop.Bytes(buffer);
                }
                else
                {
                    lookup = [];
                }
                return new ColorSpace { Kind = ColorSpace.Space.Indexed, Components = 1, Base = baseSpace, Lookup = lookup };
            }
            case "Separation":
                return new ColorSpace { Kind = ColorSpace.Space.Tint, Components = 1 };
            case "DeviceN":
            {
                var names = mupdf.mupdf.pdf_array_get(cs, 1);
                var n = mupdf.mupdf.pdf_is_array(names) != 0 ? mupdf.mupdf.pdf_array_len(names) : 1;
                return new ColorSpace { Kind = ColorSpace.Space.Tint, Components = Math.Max(1, n) };
            }
            case "Pattern":
                return ColorSpace.Pattern;
            default:
                return Describe(mupdf.mupdf.pdf_array_get(cs, 0), depth + 1);
        }
    }

    private static Affine FormMatrix(PdfObj xobject)
    {
        var matrix = mupdf.mupdf.pdf_dict_gets(xobject, "Matrix");
        if (mupdf.mupdf.pdf_is_array(matrix) == 0 || mupdf.mupdf.pdf_array_len(matrix) < 6)
            return Affine.Identity;
        double At(int i) => mupdf.mupdf.pdf_to_real(mupdf.mupdf.pdf_array_get(matrix, i));
        return new Affine(At(0), At(1), At(2), At(3), At(4), At(5));
    }

    private static bool IsTransparencyGroup(PdfObj xobject)
    {
        var group = mupdf.mupdf.pdf_dict_gets(xobject, "Group");
        return mupdf.mupdf.pdf_is_dict(group) != 0 && MuPdfInterop.NameOf(group, "S") == "Transparency";
    }

    private void Descend(PdfObj xobject, PdfObj parentResources, GState inherited,
        int[] prefix, ContentMarkedSequence[] marks, int level)
    {
        // Глубина и цикл (форма, рисующая саму себя) ограничены: такой файл
        // увёл бы разбор в бесконечность.
        var num = mupdf.mupdf.pdf_to_num(xobject);
        if (level > MaxFormDepth || mupdf.mupdf.pdf_is_stream(xobject) == 0 || (num > 0 && !_formStack.Add(num)))
            return;
        try
        {
            byte[] data;
            try
            {
                using var buffer = mupdf.mupdf.pdf_load_stream(xobject);
                data = MuPdfInterop.Bytes(buffer);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                return; // испорченный поток формы — её объекты просто не видны правке
            }
            var resources = mupdf.mupdf.pdf_dict_gets(xobject, "Resources");
            if (mupdf.mupdf.pdf_is_dict(resources) == 0)
                resources = parentResources;
            Interpret(data, resources, inherited, prefix, marks, level);
        }
        finally
        {
            if (num > 0)
                _formStack.Remove(num);
        }
    }
}
