using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Изображение → объект XObject документа.
///
/// Готовый JPEG кладётся байт в байт (DCTDecode): повторное сжатие только
/// портило бы фото. Остальное — без потерь (Flate); прозрачность — отдельной
/// маской /SMask, только если в картинке действительно есть прозрачные точки;
/// серая картинка пишется одним каналом — втрое меньше.
/// </summary>
internal static class MuPdfImageWriter
{
    public static PdfObj Add(PdfDocument doc, byte[] bgra, int width, int height, byte[]? jpeg)
    {
        if (jpeg is { Length: > 0 } && JpegInfo.TryRead(jpeg) is { } info)
            return AddJpeg(doc, jpeg, info);

        if (width < 1 || height < 1 || bgra.Length < (long)width * height * 4)
            throw new PdfEngineException("Некорректное изображение.");

        var pixels = width * height;
        var gray = true;
        var opaque = true;
        for (var p = 0; p < pixels && (gray || opaque); p++)
        {
            var o = p * 4;
            if (bgra[o] != bgra[o + 1] || bgra[o + 1] != bgra[o + 2])
                gray = false;
            if (bgra[o + 3] != 255)
                opaque = false;
        }

        var channels = gray ? 1 : 3;
        var colour = new byte[pixels * channels];
        var alpha = opaque ? null : new byte[pixels];
        for (var p = 0; p < pixels; p++)
        {
            var o = p * 4;
            if (gray)
            {
                colour[p] = bgra[o];
            }
            else
            {
                colour[p * 3] = bgra[o + 2];
                colour[p * 3 + 1] = bgra[o + 1];
                colour[p * 3 + 2] = bgra[o];
            }
            if (alpha != null)
                alpha[p] = bgra[o + 3];
        }

        var dict = ImageDict(doc, width, height, gray ? "DeviceGray" : "DeviceRGB", 8);
        if (alpha != null)
        {
            var mask = ImageDict(doc, width, height, "DeviceGray", 8);
            mupdf.mupdf.pdf_dict_puts(dict, "SMask", MuPdfContent.AddFlateStream(doc, mask, alpha));
        }
        return MuPdfContent.AddFlateStream(doc, dict, colour);
    }

    private static PdfObj ImageDict(PdfDocument doc, int width, int height, string colourSpace, int bits)
    {
        var dict = mupdf.mupdf.pdf_new_dict(doc, 8);
        mupdf.mupdf.pdf_dict_puts(dict, "Type", mupdf.mupdf.pdf_new_name("XObject"));
        mupdf.mupdf.pdf_dict_puts(dict, "Subtype", mupdf.mupdf.pdf_new_name("Image"));
        mupdf.mupdf.pdf_dict_puts(dict, "Width", mupdf.mupdf.pdf_new_int(width));
        mupdf.mupdf.pdf_dict_puts(dict, "Height", mupdf.mupdf.pdf_new_int(height));
        mupdf.mupdf.pdf_dict_puts(dict, "ColorSpace", mupdf.mupdf.pdf_new_name(colourSpace));
        mupdf.mupdf.pdf_dict_puts(dict, "BitsPerComponent", mupdf.mupdf.pdf_new_int(bits));
        return dict;
    }

    private static PdfObj AddJpeg(PdfDocument doc, byte[] jpeg, JpegInfo info)
    {
        var space = info.Components switch
        {
            1 => "DeviceGray",
            4 => "DeviceCMYK",
            _ => "DeviceRGB",
        };
        var dict = ImageDict(doc, info.Width, info.Height, space, 8);
        if (info.Components == 4 && info.AdobeInverted)
        {
            // CMYK из Photoshop хранится инвертированным (маркер Adobe APP14).
            var decode = mupdf.mupdf.pdf_new_array(doc, 8);
            for (var i = 0; i < 4; i++)
            {
                mupdf.mupdf.pdf_array_push(decode, mupdf.mupdf.pdf_new_int(1));
                mupdf.mupdf.pdf_array_push(decode, mupdf.mupdf.pdf_new_int(0));
            }
            mupdf.mupdf.pdf_dict_puts(dict, "Decode", decode);
        }
        mupdf.mupdf.pdf_dict_puts(dict, "Filter", mupdf.mupdf.pdf_new_name("DCTDecode"));
        using var buffer = MuPdfInterop.Buffer(jpeg);
        return mupdf.mupdf.pdf_add_stream(doc, buffer, dict, 1);
    }

    /// <summary>Размер и число каналов из заголовка JPEG (маркер SOFn).</summary>
    internal readonly record struct JpegInfo(int Width, int Height, int Components, bool AdobeInverted)
    {
        public static JpegInfo? TryRead(byte[] data)
        {
            if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
                return null;
            var adobe = false;
            var i = 2;
            while (i + 4 <= data.Length)
            {
                if (data[i] != 0xFF)
                    return null;
                var marker = data[i + 1];
                if (marker == 0xFF)
                {
                    i++;
                    continue;
                }
                if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7))
                {
                    i += 2;
                    continue;
                }
                var length = (data[i + 2] << 8) | data[i + 3];
                if (length < 2 || i + 2 + length > data.Length)
                    return null;
                if (marker == 0xEE && length >= 7 &&
                    data[i + 4] == (byte)'A' && data[i + 5] == (byte)'d' && data[i + 6] == (byte)'o')
                    adobe = true;
                var isFrame = marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC;
                if (isFrame && length >= 8)
                {
                    var height = (data[i + 5] << 8) | data[i + 6];
                    var width = (data[i + 7] << 8) | data[i + 8];
                    var components = data[i + 9];
                    if (width < 1 || height < 1 || components is not (1 or 3 or 4))
                        return null;
                    return new JpegInfo(width, height, components, adobe);
                }
                if (marker is 0xD9 or 0xDA)
                    return null; // кадр должен идти до данных
                i += 2 + length;
            }
            return null;
        }
    }
}
