using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Слои документа (необязательные группы содержимого, OCG) прямо из объектов
/// PDF: список — из /OCProperties каталога, видимость по умолчанию — из его
/// конфигурации /D. MuPDF при открытии применяет ту же конфигурацию к показу,
/// поиску и печати, поэтому записанная видимость и есть то, что увидят везде.
/// </summary>
internal sealed partial class MuPdfDocumentHandle
{
    public Task<IReadOnlyList<PdfLayer>> GetLayersAsync(CancellationToken ct) =>
        Run<IReadOnlyList<PdfLayer>>(() => ReadLayers(Pdf), ct);

    public Task SaveWithLayerVisibilityAsync(
        IReadOnlyDictionary<string, bool> visibility, string targetPath, CancellationToken ct) =>
        Run(() =>
        {
            // Копия файла, каким он открыт: правки сессии сюда не идут, как и
            // раньше, — меняется только конфигурация слоёв.
            using var copy = Source.Reopen(Password);
            WriteDefaultVisibility(copy.Pdf, visibility);
            // Дописывается одна ревизия: подписи и всё остальное — байт в байт.
            MuPdfWriter.Save(copy.Pdf, targetPath, MuPdfSaveMode.Incremental, Source);
        }, ct);

    private static PdfObj? OcProperties(PdfDocument doc)
    {
        var root = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(doc), "Root");
        var properties = mupdf.mupdf.pdf_dict_gets(root, "OCProperties");
        return mupdf.mupdf.pdf_is_dict(properties) != 0 ? properties : null;
    }

    private static string Reference(PdfObj obj) =>
        $"{mupdf.mupdf.pdf_to_num(obj)} {mupdf.mupdf.pdf_to_gen(obj)} R";

    /// <summary>Группы массива по порядку; вложенные массивы /Order (подгруппы) раскрываются.</summary>
    private static void CollectGroups(PdfObj array, List<PdfObj> into, HashSet<string> seen, int depth = 0)
    {
        if (mupdf.mupdf.pdf_is_array(array) == 0 || depth > 16)
            return;
        var count = mupdf.mupdf.pdf_array_len(array);
        for (var i = 0; i < count; i++)
        {
            var item = mupdf.mupdf.pdf_array_get(array, i);
            if (mupdf.mupdf.pdf_is_array(item) != 0)
                CollectGroups(item, into, seen, depth + 1);
            else if (mupdf.mupdf.pdf_is_indirect(item) != 0 && mupdf.mupdf.pdf_is_dict(item) != 0
                     && seen.Add(Reference(item)))
                into.Add(item);
        }
    }

    private static HashSet<string> References(PdfObj array)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (mupdf.mupdf.pdf_is_array(array) == 0)
            return result;
        var count = mupdf.mupdf.pdf_array_len(array);
        for (var i = 0; i < count; i++)
        {
            var item = mupdf.mupdf.pdf_array_get(array, i);
            if (mupdf.mupdf.pdf_is_indirect(item) != 0)
                result.Add(Reference(item));
        }
        return result;
    }

    /// <summary>Все группы документа: сначала в порядке показа (/D /Order), затем не попавшие в него.</summary>
    private static List<PdfObj> AllGroups(PdfObj properties)
    {
        var groups = new List<PdfObj>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var declared = References(mupdf.mupdf.pdf_dict_gets(properties, "OCGs"));
        var config = mupdf.mupdf.pdf_dict_gets(properties, "D");
        var ordered = new List<PdfObj>();
        CollectGroups(mupdf.mupdf.pdf_dict_gets(config, "Order"), ordered, seen);
        // В /Order бывают и чужие объекты — показываются только объявленные группы.
        groups.AddRange(ordered.Where(g => declared.Contains(Reference(g))));
        // Группы вне /Order добавляются в конец, иначе слой нельзя было бы включить.
        CollectGroups(mupdf.mupdf.pdf_dict_gets(properties, "OCGs"), groups, seen);
        return groups;
    }

    internal static List<PdfLayer> ReadLayers(PdfDocument doc)
    {
        if (OcProperties(doc) is not { } properties)
            return [];
        var config = mupdf.mupdf.pdf_dict_gets(properties, "D");
        var baseOff = MuPdfInterop.NameOf(config, "BaseState") == "OFF";
        var on = References(mupdf.mupdf.pdf_dict_gets(config, "ON"));
        var off = References(mupdf.mupdf.pdf_dict_gets(config, "OFF"));

        return AllGroups(properties).Select(group =>
        {
            var reference = Reference(group);
            var name = MuPdfInterop.TextOf(group, "Name");
            var visible = baseOff ? on.Contains(reference) : !off.Contains(reference);
            // Безымянный слой показывается ссылкой, а не пустой строкой.
            return new PdfLayer(reference, name.Length > 0 ? name : reference, visible);
        }).ToList();
    }

    /// <summary>
    /// Видимость по умолчанию (/D /ON и /OFF) для каждой группы. Содержимое
    /// страниц не трогается: выключенный слой можно включить обратно.
    /// </summary>
    internal static void WriteDefaultVisibility(PdfDocument doc, IReadOnlyDictionary<string, bool> visibility)
    {
        if (OcProperties(doc) is not { } properties)
            throw new PdfEngineException("В документе нет слоёв.");
        var config = mupdf.mupdf.pdf_dict_gets(properties, "D");
        if (mupdf.mupdf.pdf_is_dict(config) == 0)
        {
            config = mupdf.mupdf.pdf_new_dict(doc, 4);
            mupdf.mupdf.pdf_dict_puts(properties, "D", config);
        }

        var current = ReadLayers(doc).ToDictionary(l => l.Reference, l => l.IsVisible, StringComparer.Ordinal);
        var on = mupdf.mupdf.pdf_new_array(doc, current.Count);
        var off = mupdf.mupdf.pdf_new_array(doc, current.Count);
        foreach (var group in AllGroups(properties))
        {
            var reference = Reference(group);
            var visible = visibility.TryGetValue(reference, out var wanted) ? wanted : current[reference];
            mupdf.mupdf.pdf_array_push(visible ? on : off,
                mupdf.mupdf.pdf_new_indirect(doc, mupdf.mupdf.pdf_to_num(group), mupdf.mupdf.pdf_to_gen(group)));
        }
        // Оба списка полные, поэтому /BaseState больше ни на что не влияет;
        // явный /ON — чтобы так же поняли программы, читающие только его.
        mupdf.mupdf.pdf_dict_puts(config, "BaseState", MuPdfInterop.Name("ON"));
        mupdf.mupdf.pdf_dict_puts(config, "ON", on);
        mupdf.mupdf.pdf_dict_puts(config, "OFF", off);
    }
}
