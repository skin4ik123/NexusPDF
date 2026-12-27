using NexusPdf.FormScripts;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.PdfEngineTests;

/// <summary>
/// Песочница скриптов форм сама по себе, без движка PDF: что она отвечает на
/// события и что не выпускает наружу.
/// </summary>
public sealed class FormScriptRuntimeTests
{
    private static Dictionary<string, IReadOnlyList<string>> Actions(params (string Event, string Code)[] actions) =>
        actions.ToDictionary(a => a.Event, a => (IReadOnlyList<string>)new[] { a.Code });

    private static FormScriptObject Text(string id, string name, string value = "",
        params (string Event, string Code)[] actions) =>
        new(id, name, "text", 0, 0, Actions(actions)) { Value = value };

    private static JintFormScriptRuntime Runtime(params FormScriptObject[] objects) =>
        new(new FormScriptDocument(objects, objects.Where(o => o.Actions.ContainsKey("Calculate")).Select(o => o.Id).ToList(),
            new Dictionary<string, IReadOnlyList<string>>(), 1, null));

    [Fact]
    public void Number_Keystroke_Rejects_A_Letter_And_Accepts_A_Digit()
    {
        using var runtime = Runtime(Text("p0a0", "qty", "12", ("Keystroke", "AFNumber_Keystroke(0, 1, 0, 0, \"\", true);")));
        var letter = runtime.Dispatch(new FormScriptEvent("p0a0", "Keystroke") { Value = "12", Change = "x", SelStart = 2, SelEnd = 2 });
        Assert.Equal("12", Assert.Single(letter.Updates).Value);
        var digit = runtime.Dispatch(new FormScriptEvent("p0a0", "Keystroke") { Value = "12", Change = "3", SelStart = 2, SelEnd = 2 });
        Assert.Equal("123", Assert.Single(digit.Updates).Value);
    }

    [Fact]
    public void Commit_Runs_Validation_Calculation_And_Format()
    {
        using var runtime = Runtime(
            Text("p0a0", "a", "1"),
            Text("p0a1", "b", "2"),
            Text("p0a2", "sum", "", ("Calculate", "AFSimple_Calculate(\"SUM\", new Array(\"a\", \"b\"));"),
                ("Format", "AFNumber_Format(2, 0, 0, 0, \"\", false);")));
        var outcome = runtime.Dispatch(new FormScriptEvent("p0a0", "Keystroke") { Value = "40", WillCommit = true });
        var sum = Assert.Single(outcome.Updates, u => u.Id == "p0a2");
        Assert.Equal("42", sum.Value);
        Assert.Equal("42.00", sum.FormattedValue);
    }

    [Fact]
    public void Checkbox_Action_Changes_Another_Fields_Visibility()
    {
        var flag = new FormScriptObject("p0a0", "flag", "checkbox", 0, 0,
            Actions(("Action", "this.getField(\"note\").display = this.getField(\"flag\").value == \"Yes\" ? display.hidden : display.visible;")))
        {
            Value = "Off", ExportValue = "Yes",
        };
        using var runtime = Runtime(flag, Text("p0a1", "note", "visible"));
        runtime.Dispatch(new FormScriptEvent("p0a0", "Validate") { Value = "Yes" });
        var outcome = runtime.Dispatch(new FormScriptEvent("p0a0", "Action") { Value = "Yes" });
        var note = Assert.Single(outcome.Updates, u => u.Id == "p0a1");
        Assert.True(note.Display == 1 || note.Hidden == true,
            string.Join("; ", outcome.Updates.Select(u => $"{u.Id} display={u.Display} hidden={u.Hidden} value={u.Value}")));
    }

    [Fact]
    public void Alert_Becomes_A_Message_And_Questions_Are_Answered_No()
    {
        using var runtime = Runtime(
            Text("p0a0", "x", "", ("Validate", "app.alert(\"Check the value\");")),
            Text("p0a1", "q", "", ("Validate", "this.getField(\"y\").value = String(app.alert(\"Continue?\", 2, 2));")),
            Text("p0a2", "y"));
        Assert.Contains("Check the value", runtime.Dispatch(new FormScriptEvent("p0a0", "Validate") { Value = "1" }).Messages);
        // Вопрос «да/нет» посреди ввода задать некому: ответ — «Нет» (3), окна нет.
        var question = runtime.Dispatch(new FormScriptEvent("p0a1", "Validate") { Value = "1" });
        Assert.Empty(question.Messages);
        Assert.Contains(question.Updates, u => u.Id == "p0a2" && u.Value == "3");
    }

    [Fact]
    public void One_Message_Per_Action_Like_Firefox()
    {
        // Защита от потока окон: второе сообщение того же действия не показывается.
        using var runtime = Runtime(Text("p0a0", "x", "", ("Validate", "app.alert(\"one\"); app.alert(\"two\");")));
        Assert.Equal(["one"], runtime.Dispatch(new FormScriptEvent("p0a0", "Validate") { Value = "1" }).Messages);
    }

    [Fact]
    public void Endless_Loop_Stops_The_Sandbox_Quickly()
    {
        // Initialise the embedded library and JIT before testing the 300 ms
        // per-event limit. A timeout during startup would skip Dispatch entirely.
        using (var warm = Runtime(Text("p0a0", "x")))
            Assert.False(warm.IsStopped, warm.StopReason);
        var runtime = new JintFormScriptRuntime(
            new FormScriptDocument([Text("p0a0", "x", "", ("Validate", "for (;;) {}"))], [],
                new Dictionary<string, IReadOnlyList<string>>(), 1, null),
            new JintFormScriptRuntime.Limits(TimeSpan.FromMilliseconds(300), 50_000_000, 256L << 20, 200));
        using (runtime)
        {
            Assert.False(runtime.IsStopped, runtime.StopReason);
            var started = System.Diagnostics.Stopwatch.StartNew();
            var outcome = runtime.Dispatch(new FormScriptEvent("p0a0", "Validate") { Value = "1" });
            Assert.True(started.Elapsed < TimeSpan.FromSeconds(5));
            Assert.NotNull(outcome.Failure);
            Assert.True(runtime.IsStopped);
            Assert.Same(FormScriptOutcome.Empty, runtime.Dispatch(new FormScriptEvent("p0a0", "Validate") { Value = "2" }));
        }
    }

    [Fact]
    public void Memory_Hog_Stops_The_Sandbox()
    {
        var runtime = new JintFormScriptRuntime(
            new FormScriptDocument([Text("p0a0", "x", "", ("Validate", "var a = []; for (;;) a.push(new Array(100000).join('x'));"))], [],
                new Dictionary<string, IReadOnlyList<string>>(), 1, null),
            new JintFormScriptRuntime.Limits(TimeSpan.FromSeconds(20), 500_000_000, 64L << 20, 200));
        using (runtime)
        {
            var outcome = runtime.Dispatch(new FormScriptEvent("p0a0", "Validate") { Value = "1" });
            Assert.NotNull(outcome.Failure);
        }
    }
}
