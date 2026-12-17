using MuPDF.NET;
using NexusPdf.Imaging.Scans;

namespace NexusPdf.Pdf.MuPdf;

/// <summary>JPEG for the scan encoders, through MuPDF (no other image library).</summary>
internal sealed class MuPdfScanCodec : IScanImageCodec
{
    public static MuPdfScanCodec Instance { get; } = new();

    public byte[] EncodeJpeg(ScanRaster image, int quality)
    {
        using var pix = ToPixmap(image);
        return pix.ToBytes("jpeg", quality);
    }

    public ScanRaster DecodeGray(byte[] jpeg)
    {
        using var pix = new Pixmap(jpeg);
        return ToRaster(pix, gray: true);
    }

    public ScanRaster Decode(byte[] jpeg)
    {
        using var pix = new Pixmap(jpeg);
        return ToRaster(pix);
    }

    public static Pixmap ToPixmap(ScanRaster image) =>
        new(image.Channels == 1 ? Colorspace.Gray : Colorspace.Rgb, image.Width, image.Height, image.Pixels, false);

    /// <summary>Samples of a pixmap without alpha as a grey or RGB raster.</summary>
    public static ScanRaster ToRaster(Pixmap pix, bool gray = false)
    {
        var source = pix;
        var owned = new List<Pixmap>();
        try
        {
            if (source.Alpha != 0)
            {
                source = new Pixmap(source, 0);
                owned.Add(source);
            }
            var colours = source.N - source.Alpha;
            if (gray && colours != 1)
            {
                source = new Pixmap(Colorspace.Gray, source);
                owned.Add(source);
            }
            else if (colours is not (1 or 3))
            {
                source = new Pixmap(Colorspace.Rgb, source);
                owned.Add(source);
            }
            var n = source.N;
            var raster = new ScanRaster(source.Width, source.Height, n);
            var samples = source.Samples;
            var stride = source.Stride;
            var row = source.Width * n;
            if (stride == row)
            {
                Buffer.BlockCopy(samples, 0, raster.Pixels, 0, row * source.Height);
            }
            else
            {
                for (var y = 0; y < source.Height; y++)
                    Buffer.BlockCopy(samples, y * stride, raster.Pixels, y * row, row);
            }
            return raster;
        }
        finally
        {
            foreach (var p in owned) p.Dispose();
        }
    }
}
