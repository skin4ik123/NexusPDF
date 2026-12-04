namespace NexusPdf.Pdf.Abstractions;

/// <summary>
/// Страница, записанная для векторной печати: последовательность простых
/// команд рисования в пунктах листа (ось Y вниз). Текст приходит контурами
/// глифов, картинки — растром в своём разрешении, градиенты — растром ровно
/// своей области. Что передать векторами нельзя (режимы наложения, мягкие
/// маски), отмечено в <see cref="RasterReason"/> — такая страница печатается
/// растром целиком, как раньше.
/// </summary>
public sealed class VectorDrawing
{
    public List<VectorOp> Ops { get; } = new();

    /// <summary>Почему страницу нельзя передать векторами; null — можно.</summary>
    public string? RasterReason { get; set; }
}

/// <summary>Аффинная матрица (a b c d e f), точка — вектор-строка: (x, y) · M.</summary>
public readonly record struct VectorMatrix(double A, double B, double C, double D, double E, double F)
{
    public static VectorMatrix Identity { get; } = new(1, 0, 0, 1, 0, 0);

    public bool IsIdentity => this == Identity;

    /// <summary>Сначала this, потом <paramref name="next"/>.</summary>
    public VectorMatrix Then(VectorMatrix next) => new(
        A * next.A + B * next.C,
        A * next.B + B * next.D,
        C * next.A + D * next.C,
        C * next.B + D * next.D,
        E * next.A + F * next.C + next.E,
        E * next.B + F * next.D + next.F);

    public (double X, double Y) Apply(double x, double y) => (x * A + y * C + E, x * B + y * D + F);

    /// <summary>Во сколько раз матрица растягивает длины (среднее геометрическое по осям).</summary>
    public double Expansion => Math.Sqrt(Math.Abs(A * D - B * C));
}

/// <summary>Команда пути.</summary>
public enum VectorVerb : byte
{
    /// <summary>Начало подпути: x, y.</summary>
    Move,
    /// <summary>Отрезок: x, y.</summary>
    Line,
    /// <summary>Кубическая кривая: x1, y1, x2, y2, x3, y3.</summary>
    Cubic,
    /// <summary>Замкнуть подпуть.</summary>
    Close,
}

/// <summary>Путь: команды и их координаты подряд.</summary>
public sealed class VectorPath
{
    public VectorPath(VectorVerb[] verbs, float[] coords)
    {
        Verbs = verbs;
        Coords = coords;
    }

    public VectorVerb[] Verbs { get; }
    public float[] Coords { get; }
    public bool IsEmpty => Verbs.Length == 0;
}

public enum VectorLineCap : byte { Butt, Round, Square }

public enum VectorLineJoin : byte { Miter, Round, Bevel }

/// <summary>Обводка. Толщина и штрихи — в пространстве пути (до матрицы).</summary>
public sealed record VectorStrokeStyle(
    float Width,
    VectorLineCap StartCap,
    VectorLineCap EndCap,
    VectorLineCap DashCap,
    VectorLineJoin Join,
    float MiterLimit,
    float[]? Dashes,
    float DashPhase);

/// <summary>Команда рисования. Push-команды закрываются <see cref="VectorPop"/> в порядке стека.</summary>
public abstract record VectorOp;

/// <summary>Залить путь цветом ARGB.</summary>
public sealed record VectorFill(VectorPath Path, VectorMatrix Matrix, bool EvenOdd, uint Argb) : VectorOp;

/// <summary>Обвести путь: перо задано в пространстве пути и растягивается матрицей.</summary>
public sealed record VectorStroke(VectorPath Path, VectorMatrix Matrix, VectorStrokeStyle Style, uint Argb) : VectorOp;

/// <summary>Сузить область рисования до пути (push).</summary>
public sealed record VectorClip(VectorPath Path, VectorMatrix Matrix, bool EvenOdd) : VectorOp;

/// <summary>
/// Картинка: BGRA с домноженной прозрачностью (Pbgra32), строки сверху вниз;
/// матрица переводит единичный квадрат в место на листе.
/// <paramref name="Interpolate"/> = false — увеличивать без сглаживания,
/// ступенями (штрихкоды, QR, пиксельная графика).
/// </summary>
public sealed record VectorImage(int Width, int Height, byte[] Pbgra, VectorMatrix Matrix, bool Interpolate) : VectorOp;

/// <summary>Прозрачность всего, что дальше, до парного <see cref="VectorPop"/> (push).</summary>
public sealed record VectorOpacity(float Alpha) : VectorOp;

/// <summary>
/// Маска прозрачности (push): 8-битная непрозрачность, единичный квадрат
/// переводится матрицей на лист; вне маски ничего не рисуется.
/// </summary>
public sealed record VectorMask(int Width, int Height, byte[] Alpha, VectorMatrix Matrix) : VectorOp;

/// <summary>Снять последний push.</summary>
public sealed record VectorPop : VectorOp
{
    public static VectorPop Instance { get; } = new();
}

/// <summary>
/// Страница документа на листе раскладки: что рисовать (как при печати) и
/// куда — матрица отображаемой страницы (пункты, ось Y вниз) в лист и
/// видимая часть листа.
/// </summary>
public sealed record SheetPageSpec(
    IPdfDocumentHandle Source,
    int PageIndex,
    int ExtraQuarterTurns,
    PrintContentOptions Options,
    VectorMatrix ToSheet,
    double ClipX,
    double ClipY,
    double ClipWidth,
    double ClipHeight);

/// <summary>
/// Лист будущего PDF: размер в пунктах, страницы документа и запись поверх
/// них (метки листа). Из записи берутся заливки и обводки.
/// </summary>
public sealed record SheetSpec(double WidthPt, double HeightPt, IReadOnlyList<SheetPageSpec> Pages, VectorDrawing? Overlay);
