using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Слои документа (необязательные группы содержимого, OCG) прямо из объектов
/// PDF: список — из /OCProperties каталога, видимость по умолчанию — из его
/// конфигурации /D. MuPDF при открытии применяет ту же конфигурацию к показу,
/// поиску и печати, поэтому записанная видимость и есть то, что увидят везде.
///
/// Видимость в открытом документе меняется на лету (pdf_enable_layer). Файл
/// при этом не меняется.
/// </summary>
internal sealed partial class MuPdfDocumentHandle
{
    public Task<IReadOnlyList<PdfLayer>> GetLayersAsync(CancellationToken ct) =>
        Run<IReadOnlyList<PdfLayer>>(() =>
        {
            var live = LiveVisibility();
            return ReadLayers(Pdf)
                .Select(l => live.TryGetValue(l.Reference, out var on) ? l with { IsVisible = on } : l)
                .ToList();
        }, ct);

    public Task SetLayerVisibilityAsync(IReadOnlyDictionary<string, bool> visibility, CancellationToken ct) =>
        Run(() =>
        {
            if (OcProperties(Pdf) is null)
                throw new PdfEngineException("В документе нет слоёв.");
            foreach (var (reference, indices) in LayerIndices())
            {
                if (!visibility.TryGetValue(reference, out var visible))
                    continue;
                foreach (var index in indices)
                    mupdf.mupdf.pdf_enable_layer(Pdf, index, visible ? 1 : 0);
            }
            // Текст страницы читается с учётом слоёв: прежний разбор уже не тот.
            InvalidateTextCache();
        }, ct);

    /// <summary>Видимость групп, с которой MuPDF рисует документ сейчас (ключ — ссылка на группу).</summary>
    private Dictionary<string, bool> LiveVisibility() =>
        LayerIndices().ToDictionary(
            pair => pair.Key,
            pair => mupdf.mupdf.pdf_layer_is_enabled(Pdf, pair.Value[0]) != 0,
            StringComparer.Ordinal);

    /// <summary>
    /// Номера слоёв MuPDF для каждой группы (ключ — ссылка на группу).
    /// MuPDF держит группы из /OCGs отсортированными по номеру объекта по
    /// убыванию (pdf-layer.c, ocgcmp) — номер слоя не совпадает с местом в
    /// /OCGs. Соответствие проверяется по имени; если сортировка в новой
    /// версии MuPDF станет другой, слои с уникальными именами находятся по
    /// имени, а не переключаются наугад.
    /// </summary>
    private Dictionary<string, List<int>> LayerIndices()
    {
        var result = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        if (OcProperties(Pdf) is not { } properties)
            return result;
        var array = mupdf.mupdf.pdf_dict_gets(properties, "OCGs");
        var groups = new List<PdfObj>();
        for (var i = 0; i < mupdf.mupdf.pdf_array_len(array); i++)
            groups.Add(mupdf.mupdf.pdf_array_get(array, i));
        var count = mupdf.mupdf.pdf_count_layers(Pdf);
        if (count != groups.Count)
            return result;
        var sorted = groups.OrderByDescending(g => mupdf.mupdf.pdf_to_num(g)).ToList();
        var names = Enumerable.Range(0, count).Select(i => mupdf.mupdf.pdf_layer_name(Pdf, i) ?? "").ToList();
        string NameOf(PdfObj group) => MuPdfInterop.TextOf(group, "Name");
        var matches = Enumerable.Range(0, count).All(i => NameOf(sorted[i]) == names[i]);
        for (var i = 0; i < count; i++)
        {
            int index;
            if (matches)
                index = i;
            else
            {
                // Запасной путь: имя группы встречается среди слоёв ровно один раз.
                var name = NameOf(groups[i]);
                var found = names.Select((n, k) => (n, k)).Where(p => p.n == name).Select(p => p.k).ToList();
                if (found.Count != 1)
                    continue;
                index = found[0];
            }
            var group = matches ? sorted[i] : groups[i];
            if (mupdf.mupdf.pdf_is_indirect(group) == 0)
                continue;
            var reference = Reference(group);
            if (!result.TryGetValue(reference, out var list))
                result[reference] = list = [];
            list.Add(index);
        }
        return result;
    }

    /// <summary>
    /// Слои этого документа — в документ, куда перенесены его страницы
    /// (<paramref name="graft"/> копирует объект туда так же, как перенос
    /// страниц, — группа на странице и в списке слоёв остаётся одним объектом).
    /// live — видимость, с которой документ показывается сейчас (страница с
    /// несохранёнными правками рисуется из такой копии); иначе — видимость по
    /// умолчанию из файла (новый файл из страниц). Без этого у копии нет
    /// /OCProperties, а без них скрытых слоёв не бывает: выключенный слой
    /// проступал на странице с правками и в извлечённых страницах.
    /// Группы нескольких источников складываются в один список.
    /// </summary>
    internal void CopyLayersTo(PdfDocument target, Func<PdfObj, PdfObj> graft, bool live)
    {
        if (OcProperties(Pdf) is not { } properties)
            return;
        var visibility = live
            ? LiveVisibility()
            : ReadLayers(Pdf).ToDictionary(l => l.Reference, l => l.IsVisible, StringComparer.Ordinal);
        if (visibility.Count == 0)
            return;

        var root = mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(target), "Root");
        var targetProperties = mupdf.mupdf.pdf_dict_gets(root, "OCProperties");
        if (mupdf.mupdf.pdf_is_dict(targetProperties) == 0)
        {
            targetProperties = mupdf.mupdf.pdf_new_dict(target, 2);
            mupdf.mupdf.pdf_dict_puts(root, "OCProperties", targetProperties);
        }
        var ocgs = ArrayIn(target, targetProperties, "OCGs");
        var config = mupdf.mupdf.pdf_dict_gets(targetProperties, "D");
        if (mupdf.mupdf.pdf_is_dict(config) == 0)
        {
            config = mupdf.mupdf.pdf_new_dict(target, 4);
            mupdf.mupdf.pdf_dict_puts(targetProperties, "D", config);
        }
        mupdf.mupdf.pdf_dict_puts(config, "BaseState", MuPdfInterop.Name("ON"));
        var on = ArrayIn(target, config, "ON");
        var off = ArrayIn(target, config, "OFF");
        var order = ArrayIn(target, config, "Order");
        foreach (var group in AllGroups(properties))
        {
            var copy = graft(group);
            if (MuPdfInterop.IsNull(copy))
                continue;
            mupdf.mupdf.pdf_array_push(ocgs, copy);
            mupdf.mupdf.pdf_array_push(order, copy);
            var visible = !visibility.TryGetValue(Reference(group), out var state) || state;
            mupdf.mupdf.pdf_array_push(visible ? on : off, copy);
        }
    }

    private static PdfObj ArrayIn(PdfDocument doc, PdfObj dict, string key)
    {
        var array = mupdf.mupdf.pdf_dict_gets(dict, key);
        if (mupdf.mupdf.pdf_is_array(array) != 0)
            return array;
        array = mupdf.mupdf.pdf_new_array(doc, 8);
        mupdf.mupdf.pdf_dict_puts(dict, key, array);
        return array;
    }

    public Task SaveWithLayerVisibilityAsync(
        IReadOnlyDictionary<string, bool> visibility, string targetPath, CancellationToken ct) =>
        Run(() =>
        {
            // Копия файла, каким он открыт: правки сессии сюда не идут, как и
            // раньше, — меняется только конфигурация слоёв.
            using var copy = Source.Reopen(Password);
            copy.Settle();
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
