using System.Globalization;
using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.MuPdf.Engine;

namespace NexusPdf.Pdf.MuPdf;

/// <summary>
/// Скрипты и устройство формы из файла: поля, их виджеты на страницах,
/// действия (формат, проверка, расчёт, щелчки), порядок расчёта (/CO) и
/// скрипты документа: структура читается прямо из объектов файла, а
/// текущие значения полей берёт сессия документа.
///
/// Объекты берутся из документа, который уже открыт движком: файл заново не
/// открывается. Каждый объект печатается MuPDF в текст одним вызовом и
/// разбирается здесь — это быстрее, чем обходить его по частям через
/// обёртку MuPDF.NET (там на каждое значение свой вызов).
/// </summary>
public sealed class MuPdfFormScriptSource : IFormScriptSource
{
    // Флаги поля (/Ff).
    private const long FlagReadOnly = 1, FlagRequired = 2;
    private const long FlagMultiline = 1 << 12, FlagPassword = 1 << 13, FlagComb = 1 << 24;
    private const long FlagRadio = 1 << 15, FlagPushButton = 1 << 16;
    private const long FlagCombo = 1 << 17, FlagMultiSelect = 1 << 21, FlagCommitOnSelChange = 1 << 26;

    private static readonly Dictionary<string, string> FieldEvents = new(StringComparer.Ordinal)
    {
        ["K"] = "Keystroke", ["F"] = "Format", ["V"] = "Validate", ["C"] = "Calculate",
    };

    private static readonly Dictionary<string, string> WidgetEvents = new(StringComparer.Ordinal)
    {
        ["E"] = "Mouse Enter", ["X"] = "Mouse Exit", ["D"] = "Mouse Down", ["U"] = "Mouse Up",
        ["Fo"] = "Focus", ["Bl"] = "Blur", ["PO"] = "PageOpen", ["PC"] = "PageClose",
        ["PV"] = "PageVisible", ["PI"] = "PageInvisible",
    };

    private static readonly Dictionary<string, string> DocumentEvents = new(StringComparer.Ordinal)
    {
        ["WC"] = "WillClose", ["WS"] = "WillSave", ["DS"] = "DidSave", ["WP"] = "WillPrint", ["DP"] = "DidPrint",
    };

    public FormScriptDocument? Read(string path, string? password)
    {
        try
        {
            using var source = MuPdfSource.Open(path, password);
            return new Reader(source.Pdf).Read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Скрипты формы не прочитаны: " + ex.Message);
            return null;
        }
    }

    /// <summary>Скрипты формы из документа, открытого движком (на его потоке).</summary>
    internal static FormScriptDocument? Read(PdfDocument doc)
    {
        try
        {
            return new Reader(doc).Read();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Скрипты формы не прочитаны: " + ex.Message);
            return null;
        }
    }

    /// <summary>Глубже вложенность полей не бывает; больше полей — не форма, а нагрузка.</summary>
    private const int MaxDepth = 64, MaxFields = 50_000;

    private sealed class Reader(PdfDocument doc)
    {
        private readonly Dictionary<int, PdfValue?> _cache = new();
        private readonly Dictionary<int, (int Page, int Index)> _widgetPlaces = new();
        private readonly List<FormScriptObject> _objects = new();
        // Объект поля → номер, под которым его знает песочница (первый виджет или контейнер).
        private readonly Dictionary<int, string> _fieldIds = new();
        private readonly HashSet<int> _visited = new();

        public FormScriptDocument? Read()
        {
            if (Resolve(Reference(mupdf.mupdf.pdf_to_num(mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(doc), "Root")))) is not PdfDictionary catalog)
                return null;
            if (Resolve(catalog["AcroForm"]) is not PdfDictionary form || Resolve(form["Fields"]) is not PdfArray fields)
                return null;

            var pageCount = mupdf.mupdf.pdf_count_pages(doc);
            for (var page = 0; page < pageCount; page++)
            {
                if (Resolve(Reference(mupdf.mupdf.pdf_to_num(mupdf.mupdf.pdf_lookup_page_obj(doc, page)))) is PdfDictionary pageDict &&
                    Resolve(pageDict["Annots"]) is PdfArray annots)
                {
                    for (var i = 0; i < annots.Items.Count; i++)
                    {
                        if (ObjectNumber(annots.Items[i]) is { } number)
                            _widgetPlaces.TryAdd(number, (page, i));
                    }
                }
            }

            foreach (var field in fields.Items)
                Walk(field, "", Inherited.Empty, 0);

            var order = new List<string>();
            if (Resolve(form["CO"]) is PdfArray calculation)
            {
                foreach (var item in calculation.Items)
                {
                    if (ObjectNumber(item) is { } number && _fieldIds.TryGetValue(number, out var id))
                        order.Add(id);
                }
            }

            var title = Resolve(Reference(-1)) is PdfDictionary trailer &&
                        Resolve(trailer["Info"]) is PdfDictionary info
                ? Text(info["Title"])
                : null;
            return new FormScriptDocument(_objects, order, DocumentActions(catalog), pageCount, title);
        }

        /// <summary>Наследуемые свойства поля (FT, Ff, V, DV, MaxLen, Opt) и его действия.</summary>
        private sealed record Inherited(
            string? Type, long Flags, PdfValue? Value, PdfValue? Default, int MaxLength, PdfValue? Options)
        {
            public static readonly Inherited Empty = new(null, 0, null, null, 0, null);
        }

        private void Walk(PdfValue reference, string parentName, Inherited inherited, int depth)
        {
            // Предел глубины: переполнение стека в .NET не перехватить — файл
            // с бесконечно вложенными полями иначе обрушил бы программу.
            if (depth > MaxDepth || _visited.Count >= MaxFields)
                return;
            if (ObjectNumber(reference) is not { } number || !_visited.Add(number))
                return;
            if (Resolve(reference) is not PdfDictionary dict)
                return;

            var part = Text(dict["T"]);
            var name = part == null ? parentName : parentName.Length == 0 ? part : parentName + "." + part;
            var here = inherited with
            {
                Type = Name(dict["FT"]) ?? inherited.Type,
                Flags = dict["Ff"] is PdfScalar ff && long.TryParse(ff.Canonical, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var flags) ? flags : inherited.Flags,
                Value = dict["V"] ?? inherited.Value,
                Default = dict["DV"] ?? inherited.Default,
                MaxLength = dict["MaxLen"] is PdfScalar max && int.TryParse(max.Canonical, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var length) ? length : inherited.MaxLength,
                Options = dict["Opt"] ?? inherited.Options,
            };

            var kids = Resolve(dict["Kids"]) is PdfArray array ? array.Items : [];
            var childFields = kids.Where(k => Resolve(k) is PdfDictionary d && d["T"] != null).ToList();
            if (childFields.Count > 0)
            {
                // Узел с дочерними полями: контейнер (getField("tank00") в скриптах).
                foreach (var kid in childFields)
                    Walk(kid, name, here, depth + 1);
                var kidIds = childFields
                    .Select(k => ObjectNumber(k) is { } n && _fieldIds.TryGetValue(n, out var id) ? id : null)
                    .OfType<string>()
                    .ToList();
                var containerId = "c" + number.ToString(CultureInfo.InvariantCulture);
                _fieldIds[number] = containerId;
                _objects.Add(new FormScriptObject(containerId, name, "", -1, -1, FieldActions(dict))
                {
                    KidIds = kidIds,
                });
                return;
            }

            // Конечное поле: виджеты — дети без /T или само поле, если оно и есть виджет.
            var widgets = kids.Count > 0 ? kids.ToList() : new List<PdfValue> { reference };
            var fieldActions = FieldActions(dict);
            string? firstId = null;
            foreach (var widgetRef in widgets)
            {
                if (ObjectNumber(widgetRef) is not { } widgetNumber || Resolve(widgetRef) is not PdfDictionary widget)
                    continue;
                var (page, index) = _widgetPlaces.TryGetValue(widgetNumber, out var place) ? place : (-1, -1);
                var id = page >= 0
                    ? string.Create(CultureInfo.InvariantCulture, $"p{page}a{index}")
                    : "w" + widgetNumber.ToString(CultureInfo.InvariantCulture);
                firstId ??= id;
                _objects.Add(Widget(id, name, page, index, here, widget, fieldActions));
            }
            if (firstId != null)
                _fieldIds[number] = firstId;
        }

        private FormScriptObject Widget(string id, string name, int page, int index, Inherited field,
            PdfDictionary widget, Dictionary<string, IReadOnlyList<string>> fieldActions)
        {
            var actions = new Dictionary<string, IReadOnlyList<string>>(fieldActions, StringComparer.Ordinal);
            if (Resolve(widget["AA"]) is PdfDictionary aa)
            {
                foreach (var (key, value) in aa.Entries)
                {
                    if (WidgetEvents.TryGetValue(key, out var eventName) && Scripts(value) is { Count: > 0 } scripts)
                        actions[eventName] = scripts;
                }
            }
            if (Scripts(widget["A"]) is { Count: > 0 } click)
                actions["Action"] = click;

            var flags = field.Flags;
            var type = field.Type switch
            {
                "Tx" => "text",
                "Btn" when (flags & FlagPushButton) != 0 => "button",
                "Btn" when (flags & FlagRadio) != 0 => "radiobutton",
                "Btn" => "checkbox",
                "Ch" when (flags & FlagCombo) != 0 => "combobox",
                "Ch" => "listbox",
                "Sig" => "signature",
                _ => "text",
            };
            var rect = Resolve(widget["Rect"]) is PdfArray r && r.Items.Count == 4
                ? r.Items.Select(i => double.TryParse(i.Canonical, NumberStyles.Float, CultureInfo.InvariantCulture,
                    out var v) ? v : 0).ToArray()
                : [0d, 0, 0, 0];
            var annotFlags = widget["F"] is PdfScalar f && int.TryParse(f.Canonical, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var af) ? af : 0;

            return new FormScriptObject(id, name, type, page, index, actions)
            {
                Value = Scalar(field.Value) ?? (type is "checkbox" or "radiobutton" ? "Off" : ""),
                DefaultValue = Scalar(field.Default) ?? "",
                ExportValue = type is "checkbox" or "radiobutton" ? OnState(widget) : null,
                Rect = rect,
                ReadOnly = (flags & FlagReadOnly) != 0,
                Required = (flags & FlagRequired) != 0,
                Hidden = (annotFlags & 2) != 0,
                Multiline = (flags & FlagMultiline) != 0,
                Password = (flags & FlagPassword) != 0,
                Comb = (flags & FlagComb) != 0,
                CharLimit = field.MaxLength,
                Items = type is "combobox" or "listbox" ? Items(field.Options) : null,
                MultipleSelection = (flags & FlagMultiSelect) != 0,
                CommitOnSelChange = (flags & FlagCommitOnSelChange) != 0,
            };
        }

        private Dictionary<string, IReadOnlyList<string>> FieldActions(PdfDictionary dict)
        {
            var actions = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (Resolve(dict["AA"]) is PdfDictionary aa)
            {
                foreach (var (key, value) in aa.Entries)
                {
                    if (FieldEvents.TryGetValue(key, out var eventName) && Scripts(value) is { Count: > 0 } scripts)
                        actions[eventName] = scripts;
                }
            }
            return actions;
        }

        private Dictionary<string, IReadOnlyList<string>> DocumentActions(PdfDictionary catalog)
        {
            var actions = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            // Скрипты уровня документа — дерево имён /Names /JavaScript.
            if (Resolve(catalog["Names"]) is PdfDictionary names && Resolve(names["JavaScript"]) is PdfDictionary tree)
            {
                foreach (var (key, action) in NameTree(tree, 0))
                {
                    if (Scripts(action) is { Count: > 0 } scripts)
                        actions[actions.ContainsKey(key) ? key + "#" + actions.Count : key] = scripts;
                }
            }
            if (Resolve(catalog["AA"]) is PdfDictionary aa)
            {
                foreach (var (key, value) in aa.Entries)
                {
                    if (DocumentEvents.TryGetValue(key, out var eventName) && Scripts(value) is { Count: > 0 } scripts)
                        actions[eventName] = scripts;
                }
            }
            if (Scripts(catalog["OpenAction"]) is { Count: > 0 } open)
                actions["OpenAction"] = open;
            return actions;
        }

        private IEnumerable<(string Key, PdfValue Value)> NameTree(PdfDictionary node, int depth)
        {
            if (depth > 32)
                yield break;
            if (Resolve(node["Names"]) is PdfArray pairs)
            {
                for (var i = 0; i + 1 < pairs.Items.Count; i += 2)
                    yield return (Text(pairs.Items[i]) ?? "", pairs.Items[i + 1]);
            }
            if (Resolve(node["Kids"]) is PdfArray kids)
            {
                foreach (var kid in kids.Items)
                {
                    if (Resolve(kid) is PdfDictionary child)
                    {
                        foreach (var entry in NameTree(child, depth + 1))
                            yield return entry;
                    }
                }
            }
        }

        /// <summary>Тексты JavaScript действия и цепочки /Next.</summary>
        private List<string>? Scripts(PdfValue? action, int depth = 0)
        {
            if (depth > 16 || Resolve(action) is not { } value)
                return null;
            var result = new List<string>();
            if (value is PdfArray list)
            {
                foreach (var item in list.Items)
                    result.AddRange(Scripts(item, depth + 1) ?? []);
                return result;
            }
            if (value is not PdfDictionary dict)
                return null;
            if (Name(dict["S"]) == "JavaScript" && Script(dict["JS"]) is { } code)
                result.Add(code);
            if (dict["Next"] is { } next)
                result.AddRange(Scripts(next, depth + 1) ?? []);
            return result;
        }

        private string? Script(PdfValue? js)
        {
            if (js is PdfScalar s && PdfObjectText.StringBytes(s) is { } bytes)
                return PdfObjectText.DecodeTextString(bytes);
            if (ObjectNumber(js) is { } number && mupdf.mupdf.pdf_obj_num_is_stream(doc, number) != 0)
                return PdfObjectText.DecodeTextString(MuPdfInterop.Bytes(mupdf.mupdf.pdf_load_stream_number(doc, number)));
            return null;
        }

        private List<FormScriptItem>? Items(PdfValue? options)
        {
            if (Resolve(options) is not PdfArray array)
                return [];
            var items = new List<FormScriptItem>();
            foreach (var option in array.Items)
            {
                if (Resolve(option) is PdfArray pair && pair.Items.Count >= 2)
                    items.Add(new FormScriptItem(Text(pair.Items[0]) ?? "", Text(pair.Items[1]) ?? ""));
                else if (Text(option) is { } text)
                    items.Add(new FormScriptItem(text, text));
            }
            return items;
        }

        /// <summary>Имя «включённого» состояния флажка: ключ /AP /N, отличный от Off.</summary>
        private string? OnState(PdfDictionary widget)
        {
            if (Resolve(widget["AP"]) is PdfDictionary ap && Resolve(ap["N"]) is PdfDictionary normal)
                return normal.Entries.Select(e => e.Key).FirstOrDefault(k => k != "Off");
            return null;
        }

        private string? Scalar(PdfValue? value) => Resolve(value) switch
        {
            PdfScalar s when s.Canonical.StartsWith('/') => s.Canonical[1..],
            PdfScalar s when s.Canonical.StartsWith("S:", StringComparison.Ordinal) => Text(s),
            PdfScalar { IsNull: true } => null,
            PdfScalar s => s.Canonical,
            PdfArray a => a.Items.Select(Scalar).FirstOrDefault(),
            _ => null,
        };

        private string? Text(PdfValue? value) =>
            Resolve(value) is PdfScalar s && PdfObjectText.StringBytes(s) is { } bytes
                ? PdfObjectText.DecodeTextString(bytes)
                : null;

        private string? Name(PdfValue? value) =>
            Resolve(value) is PdfScalar s && s.Canonical.StartsWith('/') ? s.Canonical[1..] : null;

        private static int? ObjectNumber(PdfValue? value) =>
            value is PdfScalar s && s.Canonical.StartsWith("R:", StringComparison.Ordinal) &&
            int.TryParse(s.Canonical.AsSpan(2, s.Canonical.IndexOf(' ') - 2), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var number)
                ? number
                : null;

        private static PdfScalar Reference(int number) =>
            new(number.ToString(CultureInfo.InvariantCulture) + " 0 R",
                "R:" + number.ToString(CultureInfo.InvariantCulture) + " 0");

        /// <summary>Текст объекта, как его печатает MuPDF (строки — только ASCII-записью).</summary>
        private static string Print(PdfObj obj)
        {
            var buffer = mupdf.mupdf.fz_new_buffer(256);
            using (var output = new FzOutput(buffer))
            {
                mupdf.mupdf.pdf_print_obj(output, obj, 0, 1);
                output.fz_close_output();
            }
            return Encoding.Latin1.GetString(MuPdfInterop.Bytes(buffer));
        }

        /// <summary>Значение по ссылке (с кэшем); прямое значение — как есть. -1 — трейлер.</summary>
        private PdfValue? Resolve(PdfValue? value)
        {
            if (ObjectNumber(value) is not { } number)
                return value is PdfScalar { IsNull: true } ? null : value;
            if (_cache.TryGetValue(number, out var cached))
                return cached;
            PdfValue? parsed;
            try
            {
                parsed = PdfObjectText.Parse(Print(number < 0 ? mupdf.mupdf.pdf_trailer(doc) : mupdf.mupdf.pdf_load_object(doc, number)));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                parsed = null;
            }
            _cache[number] = parsed;
            return parsed;
        }
    }
}
