using System.Text;
using mupdf;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.Pdf.MuPdf.Engine;

/// <summary>
/// Заполнение гибридной формы (AcroForm + XFA). Поля заполняются как обычный
/// AcroForm, а при сохранении изменённые значения переносятся и в пакет XFA
/// datasets — его читает Adobe Reader (см. <see cref="XfaDataBinding"/>).
///
/// Что изменилось, определяется сравнением со снимком значений, сделанным при
/// включении заполнения: так не важно, чем поле поменяли — мышью, клавиатурой,
/// списком или скриптом, — а нетронутые поля в данных не переписываются вовсе.
///
/// Поля, которые делят один узел данных (одно и то же название в шапке каждой
/// страницы), в Adobe Reader всегда равны — правка одного переносится на
/// остальные, как это делает Acrobat. Поля без места в данных XFA (привязка
/// «none», поля мастер-страниц) заполнять нельзя: их значение увидели бы все
/// программы, кроме Adobe Reader. Все вызовы — на потоке движка.
/// </summary>
internal sealed class MuPdfXfaHybrid
{
    private const int MaxPackets = 256;
    private const int MaxPacketBytes = 16 * 1024 * 1024;

    private readonly MuPdfFormSession _session;
    private readonly XfaDataBinding _binding;
    private readonly string? _packetName;
    private readonly string? _wholeXdp;
    private readonly Dictionary<string, FieldState> _snapshot;
    private readonly HashSet<string> _locked;
    // Поле → все поля его общего узла данных (включая его самого).
    private readonly Dictionary<string, string[]> _peers = new(StringComparer.Ordinal);
    // Последнее согласованное значение каждого поля из общих узлов.
    private readonly Dictionary<string, FieldState> _peerLast = new(StringComparer.Ordinal);
    // Пароли, чей узел данных делит с ними обычное поле: узел хранит значение того поля.
    private readonly HashSet<string> _secretsBesideOpen = new(StringComparer.Ordinal);

    private MuPdfXfaHybrid(MuPdfFormSession session, XfaDataBinding binding, string? packetName, string? wholeXdp,
        Dictionary<string, FieldState> snapshot)
    {
        _session = session;
        _binding = binding;
        _packetName = packetName;
        _wholeXdp = wholeXdp;
        _snapshot = snapshot;
        _locked = new HashSet<string>(
            snapshot.Where(f => f.Value.Editable && !binding.CanWrite(f.Key)).Select(f => f.Key),
            StringComparer.Ordinal);
        foreach (var group in binding.SharedFields)
        {
            var known = group.Where(snapshot.ContainsKey).ToArray();
            if (known.Any(n => !snapshot[n].Secret))
                _secretsBesideOpen.UnionWith(known.Where(n => snapshot[n].Secret));
            // Пароль и обычное поле значениями не обмениваются, даже на одном
            // узле данных: набранный пароль встал бы буквами в соседнее поле
            // и с ним ушёл бы в файл.
            foreach (var alike in known.Where(n => !_locked.Contains(n)).GroupBy(n => snapshot[n].Secret))
            {
                var present = alike.ToArray();
                if (present.Length < 2) continue;
                foreach (var name in present)
                {
                    _peers[name] = present;
                    _peerLast[name] = snapshot[name];
                }
            }
        }
    }

    /// <summary>Поля, которые нельзя заполнять: им нет места в данных XFA.</summary>
    public IReadOnlyCollection<string> LockedFields => _locked;

    public bool IsLocked(string fieldName) => _locked.Contains(fieldName);

    /// <summary>
    /// Разбор XFA-части и снимок значений. null — XFA-часть не читается
    /// (нет шаблона, испорченный XML): заполнять такую форму нельзя, иначе
    /// Adobe Reader показал бы прежние данные.
    /// </summary>
    /// <param name="parsed">XFA-часть, разобранная заранее (<see cref="Parse"/>); null — разобрать сейчас.</param>
    public static MuPdfXfaHybrid? TryCreate(MuPdfFormSession session, Parsed? parsed, out string? failure)
    {
        failure = null;
        try
        {
            parsed ??= Parse(ReadPackets(session.Document));
            return new MuPdfXfaHybrid(session, parsed.Binding, parsed.PacketName, parsed.WholeXdp, ReadStates(session, null));
        }
        catch (FormatException ex)
        {
            failure = ex.Message;
            return null;
        }
    }

    /// <summary>Разобранная XFA-часть. От документа не зависит: готовится и на другом потоке.</summary>
    internal sealed record Parsed(XfaDataBinding Binding, string? PacketName, string? WholeXdp);

    /// <summary>Разбор пакетов XFA. FormatException — нет шаблона или испорченный XML.</summary>
    internal static Parsed Parse(IReadOnlyList<Packet> packets)
    {
        if (packets.Count == 1 && packets[0].Name.Length == 0)
        {
            var wholeXdp = packets[0].Content ?? "";
            var (template, datasets) = XfaDataBinding.SplitXdp(wholeXdp);
            return new Parsed(XfaDataBinding.Create(template ?? throw NoTemplate(), datasets), null, wholeXdp);
        }
        var templatePacket = packets.FirstOrDefault(p => p.Name == "template").Content ?? throw NoTemplate();
        var datasetsPacket = packets.FirstOrDefault(p => p.Name == "datasets").Content;
        return new Parsed(XfaDataBinding.Create(templatePacket, datasetsPacket), "datasets", null);

        static FormatException NoTemplate() => new("в XFA нет шаблона");
    }

    /// <summary>
    /// Изменённые значения — в пакет XFA копии, которая уйдёт в файл. Ни одно
    /// поле не менялось — копия не трогается. Общие поля к этому времени уже
    /// согласованы (<see cref="MuPdfFormSession.SyncAllPeers"/> — до снятия
    /// копии): в файл уходят одинаковые значения.
    ///
    /// Пароль в данные не идёт, как и в само поле: его узел в файле пуст —
    /// иначе Adobe Reader показал бы то, чего в поле уже нет. Узел, который
    /// пароль делит с обычным полем, пароль не трогает вовсе.
    /// </summary>
    public void WriteUpdate(PdfDocument copy)
    {
        var current = ReadStates(_session, null);
        var typed = _session.TypedPasswords;
        var changed = current
            .Where(f => typed.Contains(f.Key) || !_snapshot.TryGetValue(f.Key, out var before) || !SameValue(before, f.Value))
            .Where(f => !f.Value.Secret || !_secretsBesideOpen.Contains(f.Key))
            .Select(f => new XfaFieldValue(f.Key, f.Value.Secret ? "" : f.Value.Value, f.Value.CheckedControl, f.Value.CheckedExport))
            .ToList();
        if (changed.Count == 0)
            return;

        var datasets = _binding.Apply(changed, out _);
        var content = _packetName == null ? XfaDataBinding.ReplaceDatasetsInXdp(_wholeXdp!, datasets) : datasets;
        WritePacket(copy, _packetName, new UTF8Encoding(false).GetBytes(content));
    }

    /// <summary>
    /// Перенос значения на поля того же узла данных. <paramref name="candidate"/>
    /// — поле, которое могли только что изменить (проверяется лишь его группа);
    /// null — проверить все.
    /// </summary>
    public void SyncPeers(string? candidate)
    {
        if (_peers.Count == 0) return;
        List<string[]> groups;
        if (candidate == null)
            groups = _peers.Values.Distinct().ToList();
        else if (_peers.TryGetValue(candidate, out var group))
            groups = [group];
        else
            return;

        foreach (var group in groups)
        {
            var watched = candidate != null ? new[] { candidate } : group;
            var states = ReadStates(_session, watched.ToHashSet(StringComparer.Ordinal));
            var source = watched.FirstOrDefault(n =>
                states.TryGetValue(n, out var now) && !SameValue(now, _peerLast[n]));
            if (source == null) continue;
            var value = states[source];
            var others = group.Where(n => n != source).ToArray();
            var current = ReadStates(_session, others.ToHashSet(StringComparer.Ordinal));
            foreach (var other in others)
            {
                if (current.TryGetValue(other, out var state) && !SameValue(state, value))
                    Assign(other, state, value);
            }
            foreach (var member in group)
                _peerLast[member] = value;
        }
    }

    private static bool SameValue(FieldState a, FieldState b) =>
        a.Value == b.Value && a.CheckedControl == b.CheckedControl;

    private void Assign(string name, FieldState current, FieldState value)
    {
        var widgets = _session.WidgetsOf(name);
        if (widgets.Count == 0) return;
        var first = widgets[0];
        switch (first.Kind)
        {
            case PdfFormFieldKind.Text:
                _session.SetFieldValue(first, value.Value);
                break;
            case PdfFormFieldKind.ComboBox or PdfFormFieldKind.ListBox:
            {
                var exports = MuPdfFormFields.OptionExports(first.Obj);
                var labels = MuPdfFormFields.OptionLabels(first.Obj);
                var index = exports.IndexOf(value.Value);
                if (index < 0) index = labels.IndexOf(value.Value);
                if (index >= 0)
                    _session.SetFieldValue(first, exports[index]);
                else if (first.Kind == PdfFormFieldKind.ComboBox)
                    _session.SetFieldValue(first, value.Value); // свой текст в редактируемом списке
                break;
            }
            case PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton:
            {
                // Включить — тот виджет, что должен быть отмечен; выключить — отмеченный сейчас.
                var wanted = value.CheckedControl >= 0 ? value.CheckedControl : current.CheckedControl;
                if (wanted < 0) return;
                var target = widgets.FirstOrDefault(w => ControlIndex(w.Obj) == wanted) ?? first;
                _session.SetChecked(target, value.CheckedControl >= 0);
                break;
            }
        }
    }

    // ----- Значения полей -----

    /// <summary>Состояние поля: значение и отмеченный виджет (у флажков и переключателей).</summary>
    /// <param name="Secret">Поле-пароль: его значение не покидает открытый документ.</param>
    private readonly record struct FieldState(string Value, int CheckedControl, string CheckedExport, bool Editable, bool Secret);

    /// <param name="names">Какие поля читать; null — все.</param>
    private static Dictionary<string, FieldState> ReadStates(MuPdfFormSession session, ISet<string>? names)
    {
        var states = new Dictionary<string, FieldState>(StringComparer.Ordinal);
        foreach (var widget in MuPdfFormFields.AllWidgets(session.Document))
        {
            var name = widget.Name;
            if (name.Length == 0 || (names != null && !names.Contains(name))) continue;
            var kind = widget.Kind;
            if (!states.TryGetValue(name, out var state))
            {
                state = new FieldState(MuPdfFormFields.Value(widget.Obj), -1, "",
                    kind is not (PdfFormFieldKind.Unknown or PdfFormFieldKind.Signature or PdfFormFieldKind.PushButton),
                    MuPdfFormFields.IsPassword(widget.Obj));
            }
            if (kind is PdfFormFieldKind.CheckBox or PdfFormFieldKind.RadioButton && MuPdfFormFields.IsChecked(widget.Obj))
            {
                state = state with
                {
                    CheckedControl = ControlIndex(widget.Obj),
                    CheckedExport = MuPdfFormFields.OnState(widget.Obj),
                };
            }
            states[name] = state;
        }
        return states;
    }

    /// <summary>
    /// Номер виджета среди виджетов его поля — в порядке /Kids, как его
    /// считают Acrobat и PDFium. Виджет, слитый с полем, — единственный (0).
    /// </summary>
    internal static int ControlIndex(PdfObj widget)
    {
        if (!MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(widget, "T")))
            return 0;
        var field = mupdf.mupdf.pdf_dict_gets(widget, "Parent");
        if (mupdf.mupdf.pdf_is_dict(field) == 0)
            return 0;
        var target = mupdf.mupdf.pdf_to_num(widget);
        var index = 0;
        return Find(field, 0) ? index : 0;

        bool Find(PdfObj node, int depth)
        {
            var kids = mupdf.mupdf.pdf_dict_gets(node, "Kids");
            if (depth > 16 || mupdf.mupdf.pdf_is_array(kids) == 0)
                return false;
            var count = mupdf.mupdf.pdf_array_len(kids);
            for (var i = 0; i < count; i++)
            {
                var kid = mupdf.mupdf.pdf_array_get(kids, i);
                if (!MuPdfInterop.IsNull(mupdf.mupdf.pdf_dict_gets(kid, "T")))
                    continue; // вложенное поле — уже другое поле
                if (mupdf.mupdf.pdf_is_array(mupdf.mupdf.pdf_dict_gets(kid, "Kids")) != 0)
                {
                    if (Find(kid, depth + 1)) return true;
                    continue;
                }
                if (target != 0 && mupdf.mupdf.pdf_to_num(kid) == target)
                    return true;
                index++;
            }
            return false;
        }
    }

    // ----- Пакеты XFA -----

    internal readonly record struct Packet(string Name, string? Content);

    private static PdfObj XfaEntry(PdfDocument doc) =>
        mupdf.mupdf.pdf_dict_getp(mupdf.mupdf.pdf_dict_gets(mupdf.mupdf.pdf_trailer(doc), "Root"), "AcroForm/XFA");

    /// <summary>
    /// Пакеты XFA. Содержимое читается только у нужных — шаблона и данных
    /// (или у единственного потока со всем XDP): остальные не нужны, а их
    /// объём не должен расходовать память.
    /// </summary>
    internal static List<Packet> ReadPackets(PdfDocument doc)
    {
        var xfa = XfaEntry(doc);
        if (mupdf.mupdf.pdf_is_stream(xfa) != 0)
            return [new Packet("", ReadText(xfa))];
        if (mupdf.mupdf.pdf_is_array(xfa) == 0)
            throw new FormatException("XFA-часть формы не читается.");
        var length = mupdf.mupdf.pdf_array_len(xfa);
        if (length / 2 > MaxPackets)
            throw new FormatException("В XFA слишком много пакетов.");
        var result = new List<Packet>(length / 2);
        long total = 0;
        for (var i = 0; i + 1 < length; i += 2)
        {
            var name = mupdf.mupdf.pdf_to_text_string(mupdf.mupdf.pdf_array_get(xfa, i)) ?? "";
            string? content = null;
            if (name is "template" or "datasets")
            {
                content = ReadText(mupdf.mupdf.pdf_array_get(xfa, i + 1));
                total += content?.Length ?? 0;
                if (total > 2L * MaxPacketBytes)
                    throw new FormatException("Пакеты XFA слишком велики.");
            }
            result.Add(new Packet(name, content));
        }
        return result;
    }

    /// <summary>
    /// Текст пакета. Разобранный XML занимает в памяти на порядок больше
    /// текста; бланки весят единицы мегабайт, больше — не форма, а мусор
    /// или атака (поток, распаковывающийся в гигабайты).
    /// </summary>
    private static string? ReadText(PdfObj stream)
    {
        if (mupdf.mupdf.pdf_is_stream(stream) == 0)
            return null;
        byte[] bytes;
        try
        {
            using var input = mupdf.mupdf.pdf_open_stream(stream);
            using var buffer = mupdf.mupdf.fz_read_best(input, 0, null, MaxPacketBytes);
            bytes = MuPdfInterop.Bytes(buffer);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new FormatException("Пакет XFA не читается: " + ex.Message);
        }
        if (bytes.Length > MaxPacketBytes)
            throw new FormatException("Пакет XFA слишком велик.");
        // Кодировку задаёт метка порядка байтов; без неё XFA — UTF-8.
        using var reader = new StreamReader(new MemoryStream(bytes), new UTF8Encoding(false),
            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Пакет <paramref name="packetName"/> получает содержимое; если такого
    /// пакета нет, он добавляется перед закрывающим (XDP собирается склейкой
    /// пакетов по порядку). null — XFA одним потоком, заменяется весь XDP.
    /// </summary>
    internal static void WritePacket(PdfDocument doc, string? packetName, byte[] content)
    {
        var xfa = XfaEntry(doc);
        if (mupdf.mupdf.pdf_is_stream(xfa) != 0)
        {
            if (packetName != null)
                throw new PdfEngineException("XFA этой формы хранится одним потоком, а не пакетами.");
            MuPdfContent.UpdateFlateStream(doc, xfa, content);
            return;
        }
        if (mupdf.mupdf.pdf_is_array(xfa) == 0)
            throw new PdfEngineException("В документе нет XFA-части формы.");
        if (packetName == null)
            throw new PdfEngineException("XFA этой формы хранится пакетами, а не одним потоком.");

        var length = mupdf.mupdf.pdf_array_len(xfa);
        var closing = -1;
        for (var i = 0; i + 1 < length; i += 2)
        {
            var name = mupdf.mupdf.pdf_to_text_string(mupdf.mupdf.pdf_array_get(xfa, i)) ?? "";
            if (name == packetName)
            {
                var existing = mupdf.mupdf.pdf_array_get(xfa, i + 1);
                if (mupdf.mupdf.pdf_is_stream(existing) == 0)
                    throw new PdfEngineException("Пакет XFA не является потоком.");
                MuPdfContent.UpdateFlateStream(doc, existing, content);
                return;
            }
            if (name == "postamble" || name.StartsWith("</", StringComparison.Ordinal))
                closing = i;
        }
        var created = MuPdfContent.AddFlateStream(doc, null, content);
        var position = closing >= 0 && closing == length - 2 ? closing : length;
        var label = mupdf.mupdf.pdf_new_text_string(packetName);
        mupdf.mupdf.pdf_array_insert(xfa, created, position);
        mupdf.mupdf.pdf_array_insert(xfa, label, position);
    }
}
