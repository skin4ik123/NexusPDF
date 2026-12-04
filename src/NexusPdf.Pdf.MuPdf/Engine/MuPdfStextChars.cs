using System.Reflection;
using System.Runtime.InteropServices;
using mupdf;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>Знак текстового слоя MuPDF, прочитанный одним махом.</summary>
internal struct StextChar
{
    public int C;
    public uint Argb;
    public float OriginX, OriginY;
    public float UlX, UlY, UrX, UrY, LlX, LlY, LrX, LrY;
    public float Size;
    public IntPtr Font;
}

/// <summary>
/// Быстрый обход знаков строки текстового слоя.
///
/// Обёртка SWIG на каждый знак — это два десятка переходов в нативный код
/// и полдюжины объектов с финализатором (рамка, её четыре угла, точка
/// привязки); на странице статьи это 30–60 мс только на чтение полей. Знаки
/// здесь читаются прямо из памяти fz_stext_char по раскладке MuPDF 1.28.
/// Раскладка сверяется с обёрткой на первом знаке каждой страницы; не
/// совпала (другая версия MuPDF) — обход идёт через обёртку, медленно, но
/// верно.
/// </summary>
internal static unsafe class MuPdfStextChars
{
    // struct fz_stext_char { int c; uint16 bidi, flags; uint32 argb; fz_point origin;
    //                        fz_quad quad (ul, ur, ll, lr); float size; fz_font *font; fz_stext_char *next; }
    private const int OffArgb = 8, OffOrigin = 12, OffQuad = 20, OffSize = 52, OffFont = 56, OffNext = 64;

    private static readonly Func<fz_stext_char, HandleRef>? CharPtr = Bind<fz_stext_char>();
    private static readonly Func<fz_font, HandleRef>? FontPtr = Bind<fz_font>();
    private static readonly ConstructorInfo? FontCtor = typeof(fz_font).GetConstructor(
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, [typeof(IntPtr), typeof(bool)]);

    private static Func<T, HandleRef>? Bind<T>()
    {
        var method = typeof(T).GetMethod("getCPtr", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
            [typeof(T)]);
        if (method == null || method.ReturnType != typeof(HandleRef))
            return null;
        try
        {
            return (Func<T, HandleRef>)Delegate.CreateDelegate(typeof(Func<T, HandleRef>), method);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Указатель на первый знак строки, если раскладка подтверждена; иначе ноль.</summary>
    public static IntPtr First(fz_stext_line line)
    {
        if (CharPtr == null || FontPtr == null || FontCtor == null)
            return IntPtr.Zero;
        var first = line.first_char;
        if (first == null)
            return IntPtr.Zero;
        var p = CharPtr(first).Handle;
        return p != IntPtr.Zero && Matches(p, first) ? p : IntPtr.Zero;
    }

    public static IntPtr Next(IntPtr p) => *(IntPtr*)((byte*)p + OffNext);

    public static void Read(IntPtr p, out StextChar ch)
    {
        var b = (byte*)p;
        ch.C = *(int*)b;
        ch.Argb = *(uint*)(b + OffArgb);
        var f = (float*)(b + OffOrigin);
        ch.OriginX = f[0];
        ch.OriginY = f[1];
        var q = (float*)(b + OffQuad);
        ch.UlX = q[0]; ch.UlY = q[1];
        ch.UrX = q[2]; ch.UrY = q[3];
        ch.LlX = q[4]; ch.LlY = q[5];
        ch.LrX = q[6]; ch.LrY = q[7];
        ch.Size = *(float*)(b + OffSize);
        ch.Font = *(IntPtr*)(b + OffFont);
    }

    /// <summary>Тот же знак через обёртку SWIG (запасной путь).</summary>
    public static void Read(fz_stext_char c, out StextChar ch)
    {
        ch.C = c.c;
        ch.Argb = c.argb;
        using (var origin = c.origin)
        {
            ch.OriginX = origin.x;
            ch.OriginY = origin.y;
        }
        using (var q = c.quad)
        {
            using var ul = q.ul;
            using var ur = q.ur;
            using var ll = q.ll;
            using var lr = q.lr;
            ch.UlX = ul.x; ch.UlY = ul.y;
            ch.UrX = ur.x; ch.UrY = ur.y;
            ch.LlX = ll.x; ch.LlY = ll.y;
            ch.LrX = lr.x; ch.LrY = lr.y;
        }
        ch.Size = c.size;
        ch.Font = c.font is { } font && FontPtr != null ? FontPtr(font).Handle : IntPtr.Zero;
    }

    /// <summary>
    /// Обёртка над шрифтом текстового слоя, НЕ владеющая им: шрифт живёт,
    /// пока жив слой, и освобождать его не наше дело. Без быстрого пути —
    /// null (тогда шрифт берётся из обёртки знака).
    /// </summary>
    public static fz_font? Font(IntPtr p) =>
        p == IntPtr.Zero || FontCtor == null ? null : (fz_font)FontCtor.Invoke([p, false]);

    private static bool Matches(IntPtr p, fz_stext_char c)
    {
        Read(p, out var raw);
        Read(c, out var swig);
        return raw.C == swig.C && raw.Argb == swig.Argb && raw.Size == swig.Size
            && raw.OriginX == swig.OriginX && raw.OriginY == swig.OriginY
            && raw.UlX == swig.UlX && raw.UrY == swig.UrY && raw.LlX == swig.LlX && raw.LrY == swig.LrY
            && raw.Font == swig.Font
            && Next(p) == (c.next is { } next ? CharPtr!(next).Handle : IntPtr.Zero);
    }
}
