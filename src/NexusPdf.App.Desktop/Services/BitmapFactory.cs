using System.Windows.Media;
using System.Windows.Media.Imaging;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.App.Desktop.Services;

public static class BitmapFactory
{
    // WPF копирует весь BGRA-буфер. Большую страницу готовим без
    // блокировки диспетчера, миниатюру дешевле скопировать сразу.
    public static Task<BitmapSource> PrepareAsync(RenderedPageImage image, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return image.Bgra.Length < 1024 * 1024
            ? Task.FromResult(ToBitmapSource(image))
            : Task.Run(() => ToBitmapSource(image), ct);
    }

    /// <summary>Преобразует BGRA-растр движка в замороженный BitmapSource (можно использовать из любого потока).</summary>
    public static BitmapSource ToBitmapSource(RenderedPageImage image)
    {
        var bitmap = BitmapSource.Create(
            image.PixelWidth, image.PixelHeight, 96, 96,
            PixelFormats.Bgra32, null, image.Bgra, image.Stride);
        bitmap.Freeze();
        return bitmap;
    }
}
