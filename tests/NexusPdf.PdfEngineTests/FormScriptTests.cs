using System.Text;
using NexusPdf.Application;
using NexusPdf.FormScripts;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.MuPdf;
using MuDocument = MuPDF.NET.Document;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Скрипты формы — то, что в бланке «считается само»: фильтр ввода, формат
/// чисел и дат, проверки с исправлением значения, расчёт по /CO, функции
/// уровня документа, флажок, который прячет поле, действие перед
/// сохранением. Форма собрана здесь же; всё проверяется через ввод мышью и
/// клавиатурой, как у человека, и по сохранённому файлу.
/// </summary>
public sealed class FormScriptTests : IAsyncLifetime
{
    private IPdfRenderEngine _engine = null!;

    public Task InitializeAsync()
    {
        _engine = Engine(enabled: true);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _engine.DisposeAsync();

    private static IPdfRenderEngine Engine(bool enabled) =>
        TestEngine.CreateFull(new JintFormScriptRuntimeFactory(() => enabled));

    // Поля: имя, рамка (PDF-координаты), действия. Точка щелчка — центр рамки.
    private static readonly Field Qty = new("qty", 300, "/K (AFNumber_Keystroke\\(0, 1, 0, 0, \"\", true\\);) /F (AFNumber_Format\\(0, 1, 0, 0, \"\", true\\);)", "1");
    private static readonly Field Price = new("price", 260, "/K (AFNumber_Keystroke\\(2, 0, 0, 0, \"\", true\\);) /F (AFNumber_Format\\(2, 0, 0, 0, \"$\", true\\);)", "2.5");
    private static readonly Field Total = new("total", 220, "/C (AFSimple_Calculate\\(\"PRD\", new Array\\(\"qty\", \"price\"\\)\\);) /F (AFNumber_Format\\(2, 0, 0, 0, \"$\", true\\);)", "", readOnly: true);
    private static readonly Field Twice = new("twice", 180, "/C (event.value = twice\\(this.getField\\(\"qty\"\\).value\\);)", "", readOnly: true);
    private static readonly Field Date = new("date", 140, "/K (AFDate_KeystrokeEx\\(\"dd/mm/yyyy\"\\);) /F (AFDate_FormatEx\\(\"dd-mmm-yyyy\"\\);)", "");
    private static readonly Field Capacity = new("capacity", 100, "/V (if \\(event.value > 100\\) { app.alert\\(\"Must be 100 or less\"\\); event.value = 100; })", "");
    private static readonly Field Upper = new("upper", 60, "/K (if \\(!event.willCommit\\) event.change = event.change.toUpperCase\\(\\);)", "");
    private static readonly Field Stamp = new("stamp", 20, "", "");

    // Флажок, список и поля, которыми они управляют (правая колонка страницы).
    private const string FlagRect = "400 700 420 720";
    private const string UnitRect = "400 650 500 670";
    private const string NoteRect = "400 600 560 620";
    private const string UnitCopyRect = "400 550 560 570";
    private static (double X, double Y) Center(string rect)
    {
        var v = rect.Split(' ').Select(double.Parse).ToArray();
        return ((v[0] + v[2]) / 2, 792 - (v[1] + v[3]) / 2);
    }

    private sealed record Field(string Name, double Bottom, string Actions, string Value, bool readOnly = false)
    {
        public (double X, double Y) At => (200, 792 - (Bottom + 10));
    }

    [Fact]
    public async Task Typing_A_Quantity_Recalculates_And_Formats_The_Total()
    {
        var path = BuildForm();
        await using var doc = await Open(path);
        await Type(doc, Qty, "4");
        await Commit(doc);

        var values = await Values(doc);
        Assert.Equal("$10.00", values["total"]);   // 4 × 2.5, формат «$»
        Assert.Equal("8", values["twice"]);        // функция из скрипта документа
    }

    [Fact]
    public async Task Scripts_Also_Work_When_Filling_Starts_Without_Detecting_The_Form()
    {
        var path = BuildForm();
        await using var doc = await Open(path, detectFirst: false);
        await Type(doc, Qty, "4");
        await Commit(doc);

        var values = await Values(doc);
        Assert.Equal("$10.00", values["total"]);
        Assert.Equal("8", values["twice"]);
    }

    [Fact]
    public async Task Letters_In_A_Number_Field_Are_Not_Accepted()
    {
        await using var doc = await Open(BuildForm());
        await Type(doc, Qty, "1a2b");
        await Commit(doc);
        Assert.Equal("12", (await Values(doc))["qty"]);
    }

    [Fact]
    public async Task Date_Is_Shown_Formatted_And_Saved_As_Typed()
    {
        var path = BuildForm();
        var target = Path.Combine(Path.GetDirectoryName(path)!, "dated.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var doc = document.PrimaryHandle;
            Assert.True(await doc.InitFormsAsync(CancellationToken.None));
            await Type(doc, Date, "5/12/2026");
            await Commit(doc);
            Assert.Equal("05-Dec-2026", (await Values(doc))["date"]);
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }

        // Как у Acrobat: в /V — введённое, показывается — отформатированное.
        using var mu = new MuDocument(target);
        var widget = WidgetXref(mu, "date");
        Assert.Equal(("string", "5/12/2026"), mu.XrefGetKey(widget, "V"));
        var appearance = int.Parse(mu.XrefGetKey(widget, "AP/N").value.Split(' ')[0]);
        Assert.Contains("05-Dec-2026", Encoding.Latin1.GetString(mu.XrefStream(appearance)));
    }

    [Fact]
    public async Task Validation_Script_Corrects_The_Value_And_Tells_Why()
    {
        await using var doc = await Open(BuildForm());
        var messages = new List<string>();
        doc.FormScriptMessage += (_, m) => messages.Add(m);
        await Type(doc, Capacity, "150");
        await Commit(doc);
        Assert.Equal("100", (await Values(doc))["capacity"]);
        Assert.Contains("Must be 100 or less", messages);
    }

    [Fact]
    public async Task Keystroke_Script_Can_Change_What_Is_Typed()
    {
        await using var doc = await Open(BuildForm());
        await Type(doc, Upper, "ship");
        await Commit(doc);
        Assert.Equal("SHIP", (await Values(doc))["upper"]);
    }

    [Fact]
    public async Task Will_Save_Action_Runs_Before_Writing()
    {
        var path = BuildForm(willSave: "this.getField\\(\"stamp\"\\).value = \"saved\";");
        var target = Path.Combine(Path.GetDirectoryName(path)!, "stamped.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var doc = document.PrimaryHandle;
            Assert.True(await doc.InitFormsAsync(CancellationToken.None));
            await Type(doc, Qty, "2");
            await Commit(doc);
            var result = await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
            // Правка из «перед сохранением» — часть сохранения, а не правка во время него.
            Assert.True(result.Reopened);
        }
        await using var reopened = await _engine.OpenAsync(target, null, CancellationToken.None);
        var values = await Values(reopened);
        Assert.Equal("saved", values["stamp"]);
        // В файле — значение без формата: 2 × 2.5.
        Assert.Equal("5", values["total"]);
    }

    [Fact]
    public async Task Calculated_Value_Is_Saved_Unformatted_So_Acrobat_Can_Keep_Counting()
    {
        var path = BuildForm();
        var target = Path.Combine(Path.GetDirectoryName(path)!, "total.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var doc = document.PrimaryHandle;
            Assert.True(await doc.InitFormsAsync(CancellationToken.None));
            await Type(doc, Qty, "1000");
            await Commit(doc);
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }
        using var mu = new MuDocument(target);
        // Значение — число без «$» и разделителей: по нему считают другие поля.
        Assert.Equal(("string", "2500"), mu.XrefGetKey(WidgetXref(mu, "total"), "V"));
    }

    [Fact]
    public async Task Endless_Script_Is_Stopped_And_The_Form_Stays_Fillable()
    {
        var path = BuildForm(capacityValidate: "while \\(true\\) {}");
        await using var doc = await Open(path);
        var messages = new List<string>();
        doc.FormScriptMessage += (_, m) => messages.Add(m);
        await Type(doc, Capacity, "5");
        await Commit(doc);
        Assert.Contains(messages, m => m.Contains("остановлены", StringComparison.Ordinal));

        // Скрипты стоят, ввод — нет.
        await Type(doc, Upper, "abc");
        await Commit(doc);
        Assert.Equal("abc", (await Values(doc))["upper"]);
    }

    [Fact]
    public async Task Checkbox_Action_Hides_Another_Field()
    {
        var path = BuildForm();
        var target = Path.Combine(Path.GetDirectoryName(path)!, "hidden.pdf");
        var document = await OpenedDocument.OpenAsync(_engine, path, null, CancellationToken.None);
        await using (document)
        {
            var doc = document.PrimaryHandle;
            Assert.True(await doc.InitFormsAsync(CancellationToken.None));
            var before = (await doc.GetFormFieldAreasAsync(0, 0, CancellationToken.None)).Count;
            var (x, y) = Center(FlagRect);
            await doc.FormClickAsync(0, 0, x, y, CancellationToken.None);
            // Скрытое поле не предлагается для заполнения.
            Assert.Equal(before - 1, (await doc.GetFormFieldAreasAsync(0, 0, CancellationToken.None)).Count);
            await new SaveService(_engine).SaveAsAsync(document, target, keepBackup: false, CancellationToken.None);
        }
        using var mu = new MuDocument(target);
        var flags = int.Parse(mu.XrefGetKey(WidgetXref(mu, "note"), "F").value);
        Assert.Equal(2, flags & 2); // Hidden
    }

    [Fact]
    public async Task Choosing_A_List_Item_Runs_Its_Validation_Script()
    {
        await using var doc = await Open(BuildForm());
        var (x, y) = Center(UnitRect);
        await doc.SetFormComboSelectionAsync(0, 0, x, y, 2, CancellationToken.None);
        await Commit(doc);
        var values = await Values(doc);
        Assert.Equal("gal", values["unit"]);
        Assert.Equal("gal", values["unitcopy"]);
    }

    [Fact]
    public async Task Scripts_Can_Be_Turned_Off()
    {
        await using var engine = Engine(enabled: false);
        await using var doc = await engine.OpenAsync(BuildForm(), null, CancellationToken.None);
        Assert.True(await doc.InitFormsAsync(CancellationToken.None));
        await Type(doc, Qty, "4");
        await Commit(doc);
        Assert.Equal("", (await Values(doc))["total"]);
    }

    [Fact]
    public async Task Script_Has_No_Way_Out_Of_The_Sandbox()
    {
        // Ни .NET, ни файлов, ни сети: попытки дают ошибку внутри песочницы.
        // И ни одного служебного имени самой песочницы: иначе скрипт сам
        // порождал бы события и сообщения.
        var probe = "var r = [typeof System, typeof importNamespace, typeof require, typeof XMLHttpRequest, typeof fetch, " +
                    "typeof __nexusSandbox, typeof pdfjsScripting, typeof callExternalFunction].join\\(','\\); " +
                    "this.getField\\(\"stamp\"\\).value = r;";
        var path = BuildForm(capacityValidate: probe);
        await using var doc = await Open(path);
        await Type(doc, Capacity, "1");
        await Commit(doc);
        Assert.Equal(string.Join(",", Enumerable.Repeat("undefined", 8)), (await Values(doc))["stamp"]);
    }

    [Fact]
    public void Absurdly_Deep_Form_Is_Read_Without_Crashing()
    {
        // 5000 вложенных полей и значение из 1000 вложенных массивов: переполнение
        // стека в .NET не перехватить, поэтому у чтения есть пределы.
        const int depth = 5000;
        var objects = new List<string>
        {
            "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [4 0 R] >> >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [{4 + depth} 0 R] >>",
        };
        for (var i = 0; i < depth; i++)
            objects.Add($"<< /T (n{i}) /Kids [{5 + i} 0 R] /AA << /K << /S /JavaScript /JS (1;) >> >> >>");
        objects.Add("<< /Type /Annot /Subtype /Widget /FT /Tx /T (leaf) /Rect [0 0 10 10] /V " +
                    new string('[', 1000) + new string(']', 1000) + " >>");
        var buffer = new MemoryStream();
        void WriteRaw(string s) => buffer.Write(Encoding.Latin1.GetBytes(s));
        WriteRaw("%PDF-1.7\n");
        var offsets = new long[objects.Count + 1];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = buffer.Position;
            WriteRaw($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = buffer.Position;
        WriteRaw($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++)
            WriteRaw($"{offsets[i]:0000000000} 00000 n \n");
        WriteRaw($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "deep.pdf");
        File.WriteAllBytes(path, buffer.ToArray());

        var read = new MuPdfFormScriptSource().Read(path, null);
        Assert.NotNull(read);
    }

    // ----- Вспомогательное -----

    private async Task<IPdfDocumentHandle> Open(string path, bool detectFirst = true)
    {
        var doc = await _engine.OpenAsync(path, null, CancellationToken.None);
        // Как в программе: тип формы узнаётся при открытии, и с этого момента
        // скрипты готовятся в фоне. Без этого шага они читаются при входе.
        if (detectFirst)
            Assert.Equal(1, await doc.GetFormTypeAsync(CancellationToken.None));
        Assert.True(await doc.InitFormsAsync(CancellationToken.None));
        return doc;
    }

    private static async Task Type(IPdfDocumentHandle doc, Field field, string text)
    {
        await doc.FormClickAsync(0, 0, field.At.X, field.At.Y, CancellationToken.None);
        // Прежнее значение стирается: курсор — в конец, затем Backspace.
        await doc.FormKeyDownAsync(0x23 /* End */, false, CancellationToken.None);
        for (var i = 0; i < 20; i++)
            await doc.FormCharAsync('\b', CancellationToken.None);
        foreach (var c in text)
            await doc.FormCharAsync(c, CancellationToken.None);
    }

    private static Task Commit(IPdfDocumentHandle doc) => doc.FormKillFocusAsync(CancellationToken.None);

    private static async Task<Dictionary<string, string>> Values(IPdfDocumentHandle doc) =>
        (await doc.GetAnnotationsAsync(0, CancellationToken.None))
            .Where(a => a.Subtype == 20 && a.Author.Length > 0)
            .GroupBy(a => a.Author)
            .ToDictionary(g => g.Key, g => g.First().Value);

    private static int WidgetXref(MuDocument mu, string name)
    {
        for (var xref = 1; xref < mu.XrefLength; xref++)
        {
            try
            {
                if (mu.XrefGetKey(xref, "T") is ("string", var t) && t == name) return xref;
            }
            catch (Exception)
            {
                // свободный номер
            }
        }
        throw new InvalidOperationException("Поле не найдено: " + name);
    }

    private static string BuildForm(string? willSave = null, string? capacityValidate = null)
    {
        var fields = new[] { Qty, Price, Total, Twice, Date, Capacity, Upper, Stamp };
        var objects = new List<string>();
        // 1 каталог, 2 страницы, 3 страница, 4 шрифт, 5 скрипт документа, 6.. текстовые поля,
        // за ними флажок, список, два поля для них и внешний вид флажка.
        var first = 6 + fields.Length;
        var (flag, unit, note, unitCopy, yes, off) = (first, first + 1, first + 2, first + 3, first + 4, first + 5);
        var refs = string.Join(" ", fields.Select((_, i) => $"{6 + i} 0 R")
            .Concat(new[] { flag, unit, note, unitCopy }.Select(n => $"{n} 0 R")));
        var aa = willSave != null ? $" /AA << /WS << /S /JavaScript /JS ({willSave}) >> >>" : "";
        objects.Add($"<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [{refs}] /CO [{6 + 2} 0 R {6 + 3} 0 R] " +
                    "/DA (/Helv 0 Tf 0 g) /DR << /Font << /Helv 4 0 R >> >> >> " +
                    "/Names << /JavaScript << /Names [(lib) 5 0 R] >> >>" + aa + " >>");
        objects.Add("<< /Type /Pages /Kids [3 0 R] /Count 1 >>");
        objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Annots [{refs}] /Resources << /Font << /Helv 4 0 R >> >> >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        objects.Add("<< /S /JavaScript /JS (function twice\\(x\\) { return x * 2; }) >>");
        foreach (var f in fields)
        {
            var actions = f.Name == "capacity" && capacityValidate != null ? $"/V ({capacityValidate})" : f.Actions;
            var aaDict = actions.Length > 0 ? $" /AA << {Js(actions)} >>" : "";
            var flags = f.readOnly ? " /Ff 1" : "";
            objects.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T ({f.Name}) /V ({f.Value}){flags} /F 4 " +
                        $"/Rect [100 {f.Bottom} 300 {f.Bottom + 20}] /DA (/Helv 10 Tf 0 g){aaDict} >>");
        }

        objects.Add("<< /Type /Annot /Subtype /Widget /FT /Btn /T (flag) /V /Off /AS /Off /F 4 " +
                    $"/Rect [{FlagRect}] /MK << /CA (4) >> /DA (/ZaDb 0 Tf 0 g) /AP << /N << /Yes {yes} 0 R /Off {off} 0 R >> >> " +
                    "/A << /S /JavaScript /JS (this.getField\\(\"note\"\\).display = this.getField\\(\"flag\"\\).value == \"Yes\" ? display.hidden : display.visible;) >> >>");
        objects.Add("<< /Type /Annot /Subtype /Widget /FT /Ch /Ff 131072 /T (unit) /V (m3) /Opt [(m3) (t) (gal)] /F 4 " +
                    $"/Rect [{UnitRect}] /DA (/Helv 10 Tf 0 g) " +
                    "/AA << /V << /S /JavaScript /JS (this.getField\\(\"unitcopy\"\\).value = event.value;) >> >> >>");
        objects.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (note) /V (visible) /F 4 /Rect [{NoteRect}] /DA (/Helv 10 Tf 0 g) >>");
        objects.Add($"<< /Type /Annot /Subtype /Widget /FT /Tx /T (unitcopy) /V () /F 4 /Rect [{UnitCopyRect}] /DA (/Helv 10 Tf 0 g) >>");
        objects.Add("<< /Type /XObject /Subtype /Form /BBox [0 0 20 20] /Length 23 >>\nstream\n0 g 4 4 12 12 re f\nendstream");
        objects.Add("<< /Type /XObject /Subtype /Form /BBox [0 0 20 20] /Length 0 >>\nstream\n\nendstream");

        var buffer = new MemoryStream();
        void WriteRaw(string s) => buffer.Write(Encoding.Latin1.GetBytes(s));
        WriteRaw("%PDF-1.7\n");
        var offsets = new long[objects.Count + 1];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i + 1] = buffer.Position;
            WriteRaw($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = buffer.Position;
        WriteRaw($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        for (var i = 1; i <= objects.Count; i++)
            WriteRaw($"{offsets[i]:0000000000} 00000 n \n");
        WriteRaw($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");

        var dir = Path.Combine(Path.GetTempPath(), "NexusPdfTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "scripted.pdf");
        File.WriteAllBytes(path, buffer.ToArray());
        return path;
    }

    /// <summary>«/K (код) /F (код)» → «/K &lt;&lt; /S /JavaScript /JS (код) &gt;&gt; …».</summary>
    private static string Js(string actions)
    {
        var result = new StringBuilder();
        var i = 0;
        while (i < actions.Length)
        {
            var slash = actions.IndexOf('/', i);
            if (slash < 0) break;
            var open = actions.IndexOf('(', slash);
            var key = actions[slash..open].Trim();
            // Конец литерала — первая неэкранированная «)» на нулевой глубине.
            var depth = 0;
            var end = open;
            for (; end < actions.Length; end++)
            {
                if (actions[end] == '\\') { end++; continue; }
                if (actions[end] == '(') depth++;
                if (actions[end] == ')' && --depth == 0) break;
            }
            result.Append(key).Append(" << /S /JavaScript /JS ").Append(actions[open..(end + 1)]).Append(" >> ");
            i = end + 1;
        }
        return result.ToString();
    }
}
