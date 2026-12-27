using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace NexusPdf.Printing;

/// <summary>
/// Перевод готового листа в выбранный цветовой режим.
///
/// Делается ПРОГРАММОЙ, а не драйвером, и намеренно: «оттенки серого» у разных
/// драйверов означают разное, а у части монохромных принтеров цветной лист
/// уходит на устройство как есть и превращается в кашу уже там. Здесь результат
/// один и тот же на любом принтере, и его видно в предпросмотре до печати —
/// именно за этим предпросмотр и нужен.
///
/// Режим <see cref="ColorMode.PrinterDefault"/> сюда не доходит: он означает
/// «не трогать, пусть решает драйвер».
/// </summary>
public static class ColorConversion
{
    /// <summary>
    /// Порог чёрного для монохромного режима. Взят по светлой стороне: текст
    /// со сглаживанием состоит в основном из полутонов, и порог посередине
    /// съедал бы тонкие штрихи вместе с ними.
    /// </summary>
    private const int MonochromeThreshold = 186;

    /// <summary>Переводит BGRA-буфер на месте. Возвращает false, если делать нечего.</summary>
    /// <param name="width">Ширина листа в пикселях — нужна рассеиванию ошибки.</param>
    public static bool Apply(byte[] bgra, ColorMode mode, int width)
    {
        switch (mode)
        {
            case ColorMode.Grayscale:
                ToGrayscale(bgra);
                return true;
            case ColorMode.Monochrome:
                ToMonochrome(bgra, width);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Яркость по стандартным весам восприятия — та же формула, что у растров страниц.</summary>
    public static void ToGrayscale(byte[] bgra)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(bgra.AsSpan());
        var i = 0;
        if (BitConverter.IsLittleEndian && Vector256.IsHardwareAccelerated)
        {
            // Все суммы <= 255000 представимы точно. Шаг 1/1000 больше
            // погрешности float во всём диапазоне, усечение совпадает с /1000.
            var mask = Vector256.Create(255u);
            var alpha = Vector256.Create(0xff000000u);
            ref var first = ref MemoryMarshal.GetReference(pixels);
            for (; i <= pixels.Length - Vector256<uint>.Count; i += Vector256<uint>.Count)
            {
                var v = Vector256.LoadUnsafe(ref first, (nuint)i);
                var sum = (v & mask) * 114u + ((v >> 8) & mask) * 587u + ((v >> 16) & mask) * 299u;
                var gray = Vector256.ConvertToInt32(Vector256.ConvertToSingle(sum.AsInt32()) / 1000f).AsUInt32();
                ((v & alpha) | gray * 0x010101u).StoreUnsafe(ref first, (nuint)i);
            }
        }
        for (; i < pixels.Length; i++)
        {
            var o = i * 4;
            var luma = (byte)((bgra[o + 2] * 299 + bgra[o + 1] * 587 + bgra[o] * 114) / 1000);
            bgra[o] = bgra[o + 1] = bgra[o + 2] = luma;
        }
    }

    /// <summary>
    /// Один чёрный без полутонов, с рассеиванием ошибки по Флойду — Стайнбергу.
    ///
    /// Простой порог превращает фотографию в чёрное пятно, а сглаженный текст —
    /// в рваные буквы. Рассеивание сохраняет и то, и другое: полутон передаётся
    /// плотностью точек, а это ровно то, что умеет монохромный принтер.
    /// </summary>
    public static void ToMonochrome(byte[] bgra)
    {
        ToMonochrome(bgra, InferWidth(bgra));
    }

    /// <param name="width">Ширина в пикселях: без неё ошибку некуда переносить построчно.</param>
    public static void ToMonochrome(byte[] bgra, int width)
    {
        if (width <= 0) return;
        var height = (int)(bgra.LongLength / 4 / width);
        if (height <= 0) return;

        // Позицию x уже прочитали на предыдущем шаге. В неё можно
        // записать сумму для следующей строки. Две незавершённые суммы
        // храним отдельно, сохраняя исходный порядок сложения ошибок.
        var errors = new double[width + 1];
        for (var y = 0; y < height; y++)
        {
            var row = bgra.AsSpan(y * width * 4, width * 4);
            double carry = 0, left = 0, middle = 0;
            for (var x = 0; x < width; x++)
            {
                var o = x * 4;
                var luma = (row[o + 2] * 299 + row[o + 1] * 587 + row[o] * 114) / 1000.0;
                var value = luma + (errors[x + 1] + carry);
                var output = Convert.ToInt32(value >= MonochromeThreshold) * 255;
                var error = value - output;
                row[o] = row[o + 1] = row[o + 2] = (byte)output;
                carry = error * (7.0 / 16);
                errors[x] = left + error * (3.0 / 16);
                left = middle + error * (5.0 / 16);
                middle = error * (1.0 / 16);
            }
            errors[width] = left;
        }
    }

    /// <summary>
    /// Ширина неизвестна — считаем буфер одной строкой. Тогда рассеивание
    /// вырождается в порог по строке, но результат всё равно монохромный, а не
    /// молча цветной.
    /// </summary>
    private static int InferWidth(byte[] bgra) => (int)Math.Min(int.MaxValue, bgra.LongLength / 4);
}
