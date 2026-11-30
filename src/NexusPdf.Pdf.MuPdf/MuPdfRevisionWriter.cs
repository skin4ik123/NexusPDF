using MuPDF.NET;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf;

/// <summary>
/// Минимальная ревизия поверх исходного файла — так, как дописывает Acrobat.
///
/// PDFium при дописывании переписывает заново всё, что успел прочитать:
/// сотни неизменённых виджетов, страниц и шрифтов, да ещё с округлением чисел
/// до float. Подпись прав Reader (UR3) Acrobat проверяет, сверяя каждую
/// ревизию после неё с тем, что права разрешают; поэтому здесь из записанного
/// PDFium файла берутся только объекты, которые действительно изменились по
/// смыслу или появились, и дописываются ОДНОЙ ревизией к исходным байтам.
/// MuPDF при этом шифрует новые объекты ключом документа (шифрование файла
/// остаётся прежним) и пишет корректную таблицу ссылок того же вида.
/// </summary>
public sealed class MuPdfRevisionWriter : IPdfRevisionWriter
{
    // pdf_write_options.do_encrypt: 0 — оставить шифрование как есть.
    private const int EncryptKeep = 0;

    /// <summary>Ключи словаря потока, описывающие кодирование: данные сравниваются раскодированными.</summary>
    private static readonly HashSet<string> StreamEncodingKeys =
        new(StringComparer.Ordinal) { "Length", "Filter", "DecodeParms", "DL" };

    public bool CompactIncrement(string originalPath, string savedPath, string? password)
    {
        if (!StartsWithFile(savedPath, originalPath))
            return Skip("записанный файл не начинается с исходных байтов");

        var work = savedPath + ".rev-" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(originalPath, work);
            // Исходник бывает только для чтения (вложение письма, файл с носителя):
            // копия наследует атрибут, а к ней нужно дописывать.
            File.SetAttributes(work, File.GetAttributes(work) & ~FileAttributes.ReadOnly);
            List<int>? changed;
            using (var saved = Open(savedPath, password))
            using (var target = Open(work, password))
            {
                // Перестроенный при чтении файл: смыслу объектов в нём верить нельзя,
                // а к исходнику, который пришлось чинить, дописывать нельзя вовсе.
                if (saved.IsRepaired || target.IsRepaired || !target.CanSaveIncrementally())
                    return Skip("файл пришлось перестраивать при чтении");

                changed = FindChanged(saved, target);
                if (changed == null)
                    return Skip("номер служебного объекта исходника занят другим объектом");
                // Права Reader разрешают заполнять поля и комментировать, но не
                // менять содержимое страниц (надписи, правка текста, картинки).
                // С такими правками подпись прав нарушена по смыслу, и Reader
                // выключил бы расширенные функции с предупреждением; без неё он
                // открывает форму как обычную. Цифровые подписи не трогаются.
                var contentChanged = ChangesPageContent(saved, target, changed);
                foreach (var xref in changed)
                    CopyObject(saved, target, xref);
                var rightsDropped = contentChanged && RemoveUsageRights(target);
                if (rightsDropped)
                    changed.Remove(target.PdfCatalog); // каталог теперь намеренно другой
                if (changed.Count > 0 || rightsDropped)
                    target.Save(work, incremental: 1, encryption: EncryptKeep);
            }

            // Изменений по смыслу нет — результат и есть исходный файл как он был.
            if (!Verify(work, savedPath, originalPath, password, changed))
                return Skip("перенесённые объекты не совпали с записанными");
            File.Move(work, savedPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Приведение — улучшение, а не условие сохранения: файл PDFium остаётся.
            return Skip(ex.Message);
        }
        finally
        {
            if (File.Exists(work))
                File.Delete(work);
        }
    }

    public void WriteFieldValues(string path, string? password, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0)
            return;
        using var doc = Open(path, password);
        if (PdfObjectText.Parse(doc.XrefObject(doc.PdfCatalog, ascii: true)) is not PdfDictionary catalog)
            return;
        var fields = new Dictionary<string, int>(StringComparer.Ordinal);
        if (Value(doc, catalog["AcroForm"]) is PdfDictionary form && Value(doc, form["Fields"]) is PdfArray roots)
        {
            var visited = new HashSet<int>();
            foreach (var root in roots.Items)
                CollectFields(doc, root, "", fields, visited, 0);
        }

        var written = 0;
        foreach (var (name, value) in values)
        {
            if (!fields.TryGetValue(name, out var xref) ||
                PdfObjectText.Parse(doc.XrefObject(xref, ascii: true)) is not PdfDictionary field)
                continue;
            field.Remove("V");
            field.Entries.Add(new("V", PdfObjectText.Parse(PdfObjectText.EncodeTextString(value))));
            doc.UpdateObject(xref, field.ToString());
            written++;
        }
        if (written > 0)
            doc.Save(path, incremental: 1, encryption: EncryptKeep);
    }

    /// <summary>Полное имя → объект конечного поля (того, у которого /V).</summary>
    private static void CollectFields(Document doc, PdfValue reference, string parent,
        Dictionary<string, int> fields, HashSet<int> visited, int depth)
    {
        // Предел глубины и числа полей: переполнение стека не перехватить.
        if (depth > 64 || visited.Count >= 50_000)
            return;
        if (Number(reference) is not { } number || !visited.Add(number) ||
            Value(doc, reference) is not PdfDictionary dict)
            return;
        var part = dict["T"] is PdfScalar t && PdfObjectText.StringBytes(t) is { } bytes
            ? PdfObjectText.DecodeTextString(bytes)
            : null;
        var name = part == null ? parent : parent.Length == 0 ? part : parent + "." + part;
        var kids = Value(doc, dict["Kids"]) is PdfArray array ? array.Items : [];
        var childFields = kids.Where(k => Value(doc, k) is PdfDictionary d && d["T"] != null).ToList();
        if (childFields.Count == 0)
        {
            if (part != null)
                fields.TryAdd(name, number);
            return;
        }
        foreach (var kid in childFields)
            CollectFields(doc, kid, name, fields, visited, depth + 1);
    }

    private static int? Number(PdfValue? value) =>
        value is PdfScalar s && s.Canonical.StartsWith("R:", StringComparison.Ordinal)
            ? ParseReference(s.Raw)
            : null;

    private static PdfValue? Value(Document doc, PdfValue? value) =>
        Number(value) is { } number ? PdfObjectText.Parse(doc.XrefObject(number, ascii: true)) : value;

    private static bool Skip(string reason)
    {
        // Приведение — улучшение, а не условие сохранения: файл PDFium остаётся.
        System.Diagnostics.Trace.TraceWarning("Ревизия не приведена к минимальной: " + reason);
        return false;
    }

    public bool RepairFullRewrite(string originalPath, string savedPath, string? password)
    {
        var work = savedPath + ".fix-" + Guid.NewGuid().ToString("N");
        try
        {
            bool changed;
            using (var saved = Open(savedPath, password))
            using (var original = Open(originalPath, password))
            {
                changed = RestoreMetadata(original, saved);
                changed |= RemoveUsageRights(saved);
                if (!changed)
                    return false;
                if (saved.CanSaveIncrementally())
                    saved.Save(savedPath, incremental: 1, encryption: EncryptKeep);
                else
                    saved.Save(work, encryption: EncryptKeep);
            }
            if (File.Exists(work))
                File.Move(work, savedPath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Перезаписанный файл не исправлен: " + ex.Message);
            return false;
        }
        finally
        {
            if (File.Exists(work))
                File.Delete(work);
        }
    }

    /// <summary>
    /// PDFium пишет поток XMP-метаданных незашифрованным даже там, где файл
    /// требует его шифровать (/EncryptMetadata по умолчанию true): любой
    /// читатель «расшифровывает» его в мусор. Метаданные NexusPDF не правит,
    /// поэтому испорченный поток заменяется исходным — шифрует его MuPDF.
    /// </summary>
    private static bool RestoreMetadata(Document original, Document saved)
    {
        var savedXref = MetadataXref(saved);
        var originalXref = MetadataXref(original);
        if (savedXref <= 0 || originalXref <= 0)
            return false;
        var before = original.XrefStream(originalXref);
        var now = saved.XrefStream(savedXref);
        if (before == null || now == null || !LooksLikeXml(before) || LooksLikeXml(now))
            return false;
        // XMP принято хранить несжатым: его читают и программы, не знающие PDF.
        saved.UpdateStream(savedXref, before, compress: false);
        return true;
    }

    private static int MetadataXref(Document doc)
    {
        var (type, value) = doc.XrefGetKey(doc.PdfCatalog, "Metadata");
        return type == "xref" ? ParseReference(value) : 0;
    }

    private static bool LooksLikeXml(byte[] data)
    {
        var span = data.AsSpan();
        if (span.StartsWith("\uFEFF"u8)) span = span[3..]; // BOM UTF-8
        span = span.TrimStart(" \t\r\n"u8);
        return span.Length > 0 && span[0] == (byte)'<';
    }

    /// <summary>
    /// Подпись прав Reader после полной перезаписи заведомо недействительна;
    /// без неё Reader открывает форму как обычную, без сообщения «документ
    /// изменён, расширенные функции недоступны».
    /// </summary>
    private static bool RemoveUsageRights(Document doc)
    {
        var catalog = doc.PdfCatalog;
        if (PdfObjectText.Parse(doc.XrefObject(catalog, ascii: true)) is not PdfDictionary root)
            return false;
        if (root["Perms"] is not { } perms)
            return false;

        // /Perms — словарь прямо в каталоге или отдельный объект.
        var permsXref = perms is PdfScalar s && s.Canonical.StartsWith("R:", StringComparison.Ordinal)
            ? ParseReference(s.Raw)
            : 0;
        var permsDict = permsXref > 0
            ? PdfObjectText.Parse(doc.XrefObject(permsXref, ascii: true)) as PdfDictionary
            : perms as PdfDictionary;
        if (permsDict == null || !(permsDict.Remove("UR3") | permsDict.Remove("UR")))
            return false;

        if (permsDict.Entries.Count == 0)
            root.Remove("Perms");
        else if (permsXref > 0)
            doc.UpdateObject(permsXref, permsDict.ToString());
        doc.UpdateObject(catalog, root.ToString());
        return true;
    }

    private static int ParseReference(string text) =>
        int.Parse(text.Trim().Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Номера объектов, которые в записанном файле не такие, как в исходном,
    /// или новые. null — сравнить нельзя (номер занят в исходнике служебным
    /// объектом и т. п.): тогда приводить нельзя.
    /// </summary>
    private static List<int>? FindChanged(Document saved, Document original)
    {
        var changed = new List<int>();
        var originalLength = original.XrefLength;
        // Словарь шифрования: если в исходнике он был прямо в трейлере, PDFium
        // выносит его в отдельный объект. Шифрование файла остаётся исходным.
        var (encryptType, encryptValue) = saved.XrefGetKey(-1, "Encrypt");
        var encryptXref = encryptType == "xref" ? ParseReference(encryptValue) : 0;
        for (var xref = 1; xref < saved.XrefLength; xref++)
        {
            if (xref == encryptXref)
                continue;
            var now = Describe(saved, xref);
            if (now == null || now.IsService || now.IsMetadata)
                continue;
            var before = xref < originalLength ? Describe(original, xref) : null;
            if (before is { IsService: true })
                return null;
            if (before == null || !Same(before, now))
                changed.Add(xref);
        }
        return changed;
    }

    /// <summary>
    /// Меняется ли содержимое страниц: число страниц, их потоки содержимого,
    /// ресурсы или словарь страницы помимо списка аннотаций.
    /// </summary>
    private static bool ChangesPageContent(Document saved, Document original, List<int> changed)
    {
        if (saved.PageCount != original.PageCount)
            return true;
        var touched = changed.ToHashSet();
        var ignored = new HashSet<string>(StringComparer.Ordinal) { "Annots" };
        for (var i = 0; i < saved.PageCount; i++)
        {
            var now = saved.PageXref(i);
            var before = original.PageXref(i);
            if (PageParts(saved, now).Concat(PageParts(original, before)).Any(touched.Contains))
                return true;
            if (touched.Contains(now) &&
                PdfObjectText.Parse(saved.XrefObject(now, ascii: true)) is PdfDictionary a &&
                PdfObjectText.Parse(original.XrefObject(before, ascii: true)) is PdfDictionary b &&
                a.CanonicalWithout(ignored) != b.CanonicalWithout(ignored))
                return true;
        }
        return false;
    }

    /// <summary>Отдельные объекты, из которых складывается вид страницы: /Contents и /Resources.</summary>
    private static IEnumerable<int> PageParts(Document doc, int pageXref)
    {
        foreach (var key in new[] { "Contents", "Resources" })
        {
            var (type, value) = doc.XrefGetKey(pageXref, key);
            if (type == "xref")
            {
                var xref = ParseReference(value);
                yield return xref;
                // /Contents — ссылка на массив потоков: важны и сами потоки.
                if (doc.XrefIsStream(xref))
                    continue;
                value = doc.XrefObject(xref, ascii: true);
                type = value.TrimStart().StartsWith('[') ? "array" : type;
            }
            if (type == "array" && PdfObjectText.Parse(value) is PdfArray array)
            {
                foreach (var item in array.Items)
                {
                    if (item is PdfScalar s && s.Canonical.StartsWith("R:", StringComparison.Ordinal))
                        yield return ParseReference(s.Raw);
                }
            }
        }
    }

    private sealed record ObjectState(string Canonical, byte[] Data, bool IsService, bool IsContent, bool IsMetadata = false);

    /// <summary>
    /// По смыслу одно и то же. Пустое содержимое (внешний вид, форма) и
    /// содержимое из одних пробелов не различаются.
    /// </summary>
    private static bool Same(ObjectState a, ObjectState b) =>
        a.Canonical == b.Canonical &&
        (a.Data.AsSpan().SequenceEqual(b.Data) || (a.IsContent && b.IsContent && IsBlank(a.Data) && IsBlank(b.Data)));

    /// <summary>Объект по смыслу; null — объекта нет (свободный номер, null).</summary>
    private static ObjectState? Describe(Document doc, int xref)
    {
        string text;
        try
        {
            text = doc.XrefObject(xref, ascii: true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Свободный номер: MuPDF сообщает «cannot find object in xref».
            return null;
        }
        if (string.IsNullOrWhiteSpace(text) || text.Trim() == "null")
            return null;
        var value = PdfObjectText.Parse(text);
        if (value is not PdfDictionary dict)
            return new ObjectState(value.Canonical, [], false, false);

        // Таблицы ссылок и потоки объектов — устройство файла, не содержимое:
        // их пишет заново тот, кто дописывает.
        var type = dict["Type"]?.Canonical;
        if (type is "/XRef" or "/ObjStm")
            return new ObjectState("", [], true, false);

        if (!doc.XrefIsStream(xref))
            return new ObjectState(dict.Canonical, [], false, false);
        var data = doc.XrefStream(xref) ?? [];
        // Метаданные XMP NexusPDF не правит, а PDFium в зашифрованном файле
        // пишет их незашифрованными — то есть портит: такой поток не переносится.
        return new ObjectState(dict.CanonicalWithout(StreamEncodingKeys), data, false, IsContentStream(dict),
            IsMetadata: type == "/Metadata");
    }

    private static void CopyObject(Document from, Document to, int xref)
    {
        while (xref >= to.XrefLength)
            to.GetNewXref();

        var value = PdfObjectText.Parse(from.XrefObject(xref, ascii: true));
        if (value is PdfDictionary dict && from.XrefIsStream(xref))
        {
            // Данные переносятся раскодированными и сжимаются заново: прежние
            // /Filter и /DecodeParms к ним уже не относятся.
            foreach (var key in StreamEncodingKeys)
                dict.Remove(key);
            var data = from.XrefStream(xref) ?? [];
            if (data.Length == 0)
            {
                // Пустой поток MuPDF.NET записать не даёт. Пустое содержимое
                // (внешний вид поля, форма) по смыслу — то же, что один пробел;
                // любой другой пустой поток — повод оставить запись PDFium.
                if (!IsContentStream(dict))
                    throw new InvalidOperationException($"Пустой поток {xref} — не содержимое страницы или формы.");
                data = " "u8.ToArray();
            }
            to.UpdateObject(xref, dict.ToString());
            to.UpdateStream(xref, data, compress: true);
            return;
        }
        to.UpdateObject(xref, value.ToString());
    }

    /// <summary>Поток — содержимое (внешний вид, форма XObject), а не файл или метаданные.</summary>
    private static bool IsContentStream(PdfDictionary dict) =>
        dict["Subtype"]?.Canonical == "/Form" || dict["Resources"] != null || dict["BBox"] != null;

    private static bool IsBlank(byte[] data) =>
        data.All(b => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)'\f' or 0);

    /// <summary>
    /// Итог: исходные байты на месте, файл читается без починки, и каждый
    /// перенесённый объект по смыслу равен записанному PDFium.
    /// </summary>
    private static bool Verify(string result, string savedPath, string originalPath, string? password, List<int> changed)
    {
        if (!StartsWithFile(result, originalPath))
            return false;
        using var check = Open(result, password);
        if (check.IsRepaired)
            return false;
        using var saved = Open(savedPath, password);
        foreach (var xref in changed)
        {
            var expected = Describe(saved, xref);
            var actual = Describe(check, xref);
            if (expected == null || actual == null || !Same(expected, actual))
                return false;
        }
        return true;
    }

    private static bool StartsWithFile(string path, string prefixPath)
    {
        using var file = File.OpenRead(path);
        using var prefix = File.OpenRead(prefixPath);
        if (file.Length < prefix.Length)
            return false;
        var a = new byte[81920];
        var b = new byte[81920];
        while (true)
        {
            var read = prefix.Read(b, 0, b.Length);
            if (read == 0)
                return true;
            file.ReadExactly(a, 0, read);
            if (!a.AsSpan(0, read).SequenceEqual(b.AsSpan(0, read)))
                return false;
        }
    }

    private static Document Open(string path, string? password)
    {
        var doc = new Document(path);
        if (doc.NeedsPass && doc.Authenticate(password ?? "") == 0)
        {
            doc.Dispose();
            throw new PdfPasswordRequiredException();
        }
        return doc;
    }
}
