namespace NexusPdf.PdfEngineTests;

/// <summary>Пакет XFA сохранённого файла — байтами, как он лежит в документе.</summary>
internal static class XfaPackets
{
    /// <summary>
    /// Пакет <paramref name="packetName"/> из /AcroForm /XFA; null — весь XDP,
    /// если XFA хранится одним потоком. Нет пакета — null.
    /// </summary>
    public static byte[]? Read(string path, string? password, string? packetName)
    {
        using var doc = mupdf.mupdf.pdf_open_document(path);
        if (password != null && mupdf.mupdf.pdf_authenticate_password(doc, password) == 0)
            throw new InvalidOperationException("Пароль не подошёл.");
        var root = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(doc), "Root");
        var xfa = mupdf.mupdf.pdf_dict_getp(root, "AcroForm/XFA");
        if (mupdf.mupdf.pdf_is_stream(xfa) != 0)
            return packetName == null ? Load(xfa) : null;
        if (packetName == null || mupdf.mupdf.pdf_is_array(xfa) == 0)
            return null;
        for (var i = 0; i + 1 < mupdf.mupdf.pdf_array_len(xfa); i += 2)
        {
            if (mupdf.mupdf.pdf_to_text_string(mupdf.mupdf.pdf_array_get(xfa, i)) == packetName)
                return Load(mupdf.mupdf.pdf_array_get(xfa, i + 1));
        }
        return null;
    }

    private static byte[] Load(mupdf.PdfObj stream)
    {
        using var buffer = mupdf.mupdf.pdf_load_stream(stream);
        return MuPDF.NET.Utils.BinFromBuffer(buffer) ?? [];
    }
}
