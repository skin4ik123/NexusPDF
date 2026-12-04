using System.Text;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// PDF из объектов, записанных как есть (номера с первого, каталог — первый):
/// для случаев, которых не выдаёт ни один генератор.
/// </summary>
internal static class RawPdf
{
    /// <returns>Путь к файлу в новой временной папке.</returns>
    public static string Write(params string[] objects)
    {
        var body = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(body.Length);
            body.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        var xref = body.Length;
        body.Append("xref\n0 ").Append(objects.Length + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets)
            body.Append(offset.ToString("D10")).Append(" 00000 n \n");
        body.Append("trailer\n<< /Root 1 0 R /Size ").Append(objects.Length + 1)
            .Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");

        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "src.pdf");
        File.WriteAllBytes(path, Encoding.Latin1.GetBytes(body.ToString()));
        return path;
    }

    public static string Stream(string dictionary, string data) =>
        $"<< {dictionary} /Length {data.Length} >>\nstream\n{data}\nendstream";

    /// <summary>Форма-рисунок (внешний вид поля, картинка страницы).</summary>
    public static string Form(string content, string box = "[0 0 20 20]") =>
        Stream($"/Type /XObject /Subtype /Form /BBox {box} /Resources << >>", content);
}
