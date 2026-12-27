using System.Globalization;
using System.IO.Compression;
using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Правка содержимого и ресурсов страницы на уровне объектов PDF.
///
/// Новое содержимое ДОПИСЫВАЕТСЯ отдельным потоком поверх старого, старый
/// поток не переписывается: цвета, шрифты, плашки и всё, что движок мог бы
/// не понять, остаются байт в байт (PDFium пересобирал весь поток страницы и
/// терял, например, цвета CMYK — их приходилось спасать отдельно).
/// </summary>
internal static class MuPdfContent
{
    public static string Num(double value) =>
        Math.Abs(value) < 1e-9 ? "0" : Math.Round(value, 5).ToString("0.#####", CultureInfo.InvariantCulture);

    /// <summary>Склеенное и раскодированное содержимое страницы.</summary>
    public static byte[] Read(PdfDocument doc, PdfObj pageObj)
    {
        var contents = mupdf.mupdf.pdf_dict_gets(pageObj, "Contents");
        if (MuPdfInterop.IsNull(contents))
            return [];
        using var stream = mupdf.mupdf.pdf_open_contents_stream(doc, contents);
        using var buffer = mupdf.mupdf.fz_read_all(stream, 4096);
        return MuPdfInterop.Bytes(buffer);
    }

    /// <summary>Новый поток, сжатый Flate.</summary>
    public static PdfObj AddFlateStream(PdfDocument doc, PdfObj? dict, byte[] data)
    {
        dict ??= mupdf.mupdf.pdf_new_dict(doc, 2);
        mupdf.mupdf.pdf_dict_puts(dict, "Filter", mupdf.mupdf.pdf_new_name("FlateDecode"));
        using var buffer = MuPdfInterop.Buffer(Deflate(data));
        return mupdf.mupdf.pdf_add_stream(doc, buffer, dict, 1);
    }

    /// <summary>Новое содержимое существующего потока, сжатое Flate (прежние фильтры уходят).</summary>
    public static void UpdateFlateStream(PdfDocument doc, PdfObj stream, byte[] data)
    {
        mupdf.mupdf.pdf_dict_dels(stream, "DecodeParms");
        mupdf.mupdf.pdf_dict_puts(stream, "Filter", mupdf.mupdf.pdf_new_name("FlateDecode"));
        using var buffer = MuPdfInterop.Buffer(Deflate(data));
        mupdf.mupdf.pdf_update_stream(doc, stream, buffer, 1);
    }

    private static byte[] Deflate(byte[] data)
    {
        using var packed = new MemoryStream();
        using (var z = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(data);
        return packed.ToArray();
    }

    /// <summary>
    /// Операции поверх содержимого страницы. Старое содержимое берётся в q…Q
    /// (с закрытием незакрытых им сохранений состояния), чтобы его матрица,
    /// цвета и обрезка не сдвинули и не обрезали дописанное.
    /// </summary>
    public static void Append(PdfDocument doc, PdfObj pageObj, string operations, string underlay = "")
    {
        if (operations.Length == 0 && underlay.Length == 0)
            return;
        var contents = mupdf.mupdf.pdf_dict_gets(pageObj, "Contents");
        var parts = new List<PdfObj>();
        if (mupdf.mupdf.pdf_is_array(contents) != 0)
        {
            for (var i = 0; i < mupdf.mupdf.pdf_array_len(contents); i++)
            {
                var part = mupdf.mupdf.pdf_array_get(contents, i);
                if (mupdf.mupdf.pdf_is_stream(part) != 0)
                    parts.Add(part);
            }
        }
        else if (mupdf.mupdf.pdf_is_stream(contents) != 0)
        {
            parts.Add(contents);
        }

        var tail = new StringBuilder();
        var array = mupdf.mupdf.pdf_new_array(doc, parts.Count + 3);
        // Each underlay is a balanced q ... Q block in the original PDF frame.
        if (underlay.Length != 0)
            mupdf.mupdf.pdf_array_push(array, AddFlateStream(doc, null, Encoding.Latin1.GetBytes(underlay)));
        if (operations.Length == 0)
        {
            foreach (var part in parts) mupdf.mupdf.pdf_array_push(array, part);
            mupdf.mupdf.pdf_dict_puts(pageObj, "Contents", array);
            return;
        }
        if (parts.Count > 0)
        {
            var unclosed = PdfContentLexer.UnclosedSaves(Read(doc, pageObj));
            using var open = MuPdfInterop.Buffer("q\n"u8.ToArray());
            mupdf.mupdf.pdf_array_push(array, mupdf.mupdf.pdf_add_stream(doc, open, mupdf.mupdf.pdf_new_dict(doc, 1), 0));
            foreach (var part in parts)
                mupdf.mupdf.pdf_array_push(array, part);
            tail.Append('\n');
            for (var i = 0; i <= unclosed; i++)
                tail.Append("Q\n");
        }
        tail.Append(operations);
        mupdf.mupdf.pdf_array_push(array, AddFlateStream(doc, null, Encoding.Latin1.GetBytes(tail.ToString())));
        mupdf.mupdf.pdf_dict_puts(pageObj, "Contents", array);
    }

    /// <summary>
    /// Всё содержимое страницы — одним новым потоком. Новый объект, а не
    /// правка старого: поток содержимого бывает общим у нескольких страниц.
    /// </summary>
    public static void Replace(PdfDocument doc, PdfObj pageObj, byte[] data) =>
        mupdf.mupdf.pdf_dict_puts(pageObj, "Contents", AddFlateStream(doc, null, data));

    /// <summary>
    /// Отрисовка куска содержимого с ресурсами страницы, не трогая документ.
    /// Поток читается прямо из буфера: pdf_process_contents открывает поток
    /// по НОМЕРУ объекта в переданном документе, поэтому поток из временного
    /// документа подменился бы чужим объектом живого. pdf_process_glyph
    /// принимает содержимое буфером (так рисуются глифы Type3) и разбирает
    /// его тем же путём, с теми же ресурсами.
    /// </summary>
    public static void Run(PdfDocument doc, PdfObj resources, byte[] content, FzDevice device, FzMatrix ctm,
        string usage, FzCookie cookie)
    {
        using var buffer = MuPdfInterop.Buffer(content);
        using var colorspaces = mupdf.mupdf.fz_new_default_colorspaces();
        // Обёртка не принимает null вместо состояния графики: «нет состояния»
        // — пустой объект (внутри NULL), тогда MuPDF начинает с исходного.
        using var noState = new PdfGstate();
        using var noFill = new PdfGstate();
        using var noStroke = new PdfGstate();
        var processor = MuPdfInterop.NewRunProcessor(doc, device, ctm, -1, usage, noState, colorspaces, cookie, noFill, noStroke);
        try
        {
            mupdf.mupdf.pdf_process_glyph(processor, doc, resources, buffer);
            mupdf.mupdf.pdf_close_processor(processor);
        }
        finally
        {
            processor.Dispose();
        }
    }

    /// <summary>
    /// Ресурсы страницы, которые можно править: свой словарь страницы (не
    /// унаследованный от дерева и не общий с другими страницами).
    /// </summary>
    public static PdfObj OwnResources(PdfDocument doc, PdfObj pageObj)
    {
        var own = mupdf.mupdf.pdf_dict_gets(pageObj, "Resources");
        if (mupdf.mupdf.pdf_is_dict(own) != 0 && mupdf.mupdf.pdf_is_indirect(own) == 0)
            return own;
        var inherited = mupdf.mupdf.pdf_dict_get_inheritable(pageObj, mupdf.mupdf.pdf_new_name("Resources"));
        var copy = mupdf.mupdf.pdf_is_dict(inherited) != 0
            ? mupdf.mupdf.pdf_copy_dict(inherited)
            : mupdf.mupdf.pdf_new_dict(doc, 4);
        mupdf.mupdf.pdf_dict_puts(pageObj, "Resources", copy);
        return mupdf.mupdf.pdf_dict_gets(pageObj, "Resources");
    }

    /// <summary>Ресурс под свободным именем «префикс + номер»; возвращается имя.</summary>
    public static string AddResource(PdfDocument doc, PdfObj pageObj, string category, string prefix, PdfObj value)
    {
        var resources = OwnResources(doc, pageObj);
        var group = mupdf.mupdf.pdf_dict_gets(resources, category);
        if (mupdf.mupdf.pdf_is_dict(group) == 0)
        {
            mupdf.mupdf.pdf_dict_puts(resources, category, mupdf.mupdf.pdf_new_dict(doc, 4));
        }
        else if (mupdf.mupdf.pdf_is_indirect(group) != 0)
        {
            mupdf.mupdf.pdf_dict_puts(resources, category, mupdf.mupdf.pdf_copy_dict(group));
        }
        group = mupdf.mupdf.pdf_dict_gets(resources, category);
        for (var n = 1; ; n++)
        {
            var name = prefix + n.ToString(CultureInfo.InvariantCulture);
            if (!MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(group, name)))
                continue;
            mupdf.mupdf.pdf_dict_puts(group, name, value);
            return name;
        }
    }

    /// <summary>Нормализованный /Rotate страницы в четвертях по часовой.</summary>
    public static int Rotation(PdfObj pageObj)
    {
        var rotate = mupdf.mupdf.pdf_to_int(mupdf.mupdf.pdf_dict_get_inheritable(pageObj, mupdf.mupdf.pdf_new_name("Rotate")));
        return ((rotate % 360) + 360) % 360 / 90;
    }

    /// <summary>
    /// Рамка страницы без её загрузки: размер в пространстве страницы и
    /// переход из него в координаты PDF — те же, что у <see cref="MuPdfPage"/>.
    /// </summary>
    public static (double Width, double Height, Affine PageToUser) Frame(PdfObj pageObj)
    {
        using var box = new FzRect();
        using var ctm = new FzMatrix();
        mupdf.mupdf.pdf_page_obj_transform(pageObj, box, ctm);
        var userToPage = Affine.From(ctm);
        var (x0, y0, x1, y1) = userToPage.ApplyRect(box.x0, box.y0, box.x1, box.y1);
        userToPage = userToPage.Then(Affine.Translate(-x0, -y0));
        if (!(x1 - x0 > 0) || !(y1 - y0 > 0))
            throw new PdfEngineException("У страницы пустая рамка.");
        return (x1 - x0, y1 - y0, userToPage.Invert());
    }
}
