using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using NexusPdf.Ux;

namespace NexusPdf.UnitTests;

/// <summary>
/// Независимый список из NexusPDF 3.1.0 (7d445de). Должен заметить потерю
/// команды, даже если запись, меню и обработчик удалены одновременно.
/// Новые команды добавляются без изменения исходных ожиданий.
/// </summary>
public sealed class CommandCompatibilityTests
{
    private const string Baseline = """
        bookmark.goTo comments.addNote comments.arrow comments.ellipse comments.highlight
        comments.line comments.pencil comments.rect comments.restoreStroke comments.strikeout
        comments.underline content.addText content.bringForward content.editImageInPaint
        content.editPageInPaint content.editRegionInPaint content.editText content.headerFooter
        content.insertImage content.insertSignature content.sendBackward content.watermark
        convert.batch convert.capture-region convert.compare convert.exportExcel convert.exportImages
        convert.exportWord convert.extractText convert.fromImages convert.improve-scans convert.merge
        convert.optimize-document convert.workspace document.attachments document.layers
        document.reading-marks edit.copy edit.delete edit.duplicate edit.duplicateObject
        edit.objectProperties edit.redo edit.selectAllOnPage edit.undo file.closeTab file.open
        file.properties file.save file.saveAs forms.toggleMode help.about help.support
        link.copyAddress link.open measure.area measure.calibrate measure.distance measure.perimeter
        ocr.recognize pages.delete pages.extract pages.printCurrent pages.printSelected
        pages.properties pages.rotate180 pages.rotateLeft pages.rotateRight pages.sendToDocument
        print.batch print.open print.queue security.protect security.redact security.sign
        security.verify view.find view.findSelection view.fitPage view.fitWidth view.zoomActual
        view.zoomIn view.zoomOut window.commandPalette window.detachTab window.new window.nextTab
        window.previousTab window.toggleComments window.toggleOrganize window.toggleOutline
        """;

    private const string OriginalMenu = """
        comments.addNote comments.arrow comments.ellipse comments.highlight comments.line
        comments.pencil comments.rect comments.strikeout comments.underline content.addText
        content.editImageInPaint content.editPageInPaint content.editRegionInPaint content.editText
        content.headerFooter content.insertImage content.insertSignature content.watermark
        convert.batch convert.capture-region convert.compare convert.exportExcel convert.exportImages
        convert.exportWord convert.extractText convert.fromImages convert.improve-scans convert.merge
        convert.optimize-document convert.workspace document.attachments document.layers
        document.reading-marks edit.copy edit.duplicate edit.redo edit.selectAllOnPage edit.undo
        file.closeTab file.open file.properties file.save file.saveAs forms.toggleMode measure.area
        measure.calibrate measure.distance measure.perimeter ocr.recognize pages.delete pages.extract
        pages.properties pages.rotate180 pages.rotateLeft pages.rotateRight pages.sendToDocument
        print.batch print.open print.queue security.protect security.redact security.sign
        security.verify view.find window.commandPalette window.detachTab window.new
        window.toggleComments window.toggleOrganize window.toggleOutline
        """;

    private static readonly CommandRegistry Registry = AppCommands.Build();

    private static string Desktop
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d != null && !File.Exists(Path.Combine(d.FullName, "NexusPdf.slnx"))) d = d.Parent;
            return Path.Combine(d!.FullName, "src", "NexusPdf.App.Desktop");
        }
    }

    [Fact]
    public void All_original_ids_still_reach_handlers_and_are_in_the_palette()
    {
        var original = Baseline.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(91, original.Distinct().Count());
        var palette = Registry.Search("", new SelectionContext(), key => key)
            .Select(match => match.Command.Id).ToHashSet(StringComparer.Ordinal);
        var source = File.ReadAllText(Path.Combine(Desktop, "Services", "Ux", "UxCommandHub.cs"));
        var handlers = Regex.Matches(source, @"\[\s*CommandIds\.(\w+)\s*\]\s*=")
            .Select(match => typeof(CommandIds).GetField(match.Groups[1].Value,
                BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue() as string)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var id in original)
        {
            Assert.Contains(id, palette);
            Assert.Contains(id, handlers);
        }
        var menuIds = AppMenuTree.Sections.SelectMany(section => section.CommandIds).ToHashSet(StringComparer.Ordinal);
        foreach (var id in OriginalMenu.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            Assert.Contains(id, menuIds);
    }

    [Theory]
    [InlineData("Ctrl+O", "{Binding OpenCommand}")]
    [InlineData("Ctrl+S", "{Binding SaveCommand}")]
    [InlineData("Ctrl+Shift+S", "{Binding SaveAsCommand}")]
    [InlineData("Ctrl+P", "{Binding PrintActiveCommand}")]
    [InlineData("Ctrl+F", "{Binding ToggleFindActiveCommand}")]
    [InlineData("Ctrl+W", "{Binding CloseActiveTabCommand}")]
    [InlineData("Ctrl+Z", "{Binding UndoActiveCommand}")]
    [InlineData("Ctrl+Y", "{Binding RedoActiveCommand}")]
    [InlineData("Ctrl+OemPlus", "{Binding ZoomInActiveCommand}")]
    [InlineData("Ctrl+Add", "{Binding ZoomInActiveCommand}")]
    [InlineData("Ctrl+OemMinus", "{Binding ZoomOutActiveCommand}")]
    [InlineData("Ctrl+Subtract", "{Binding ZoomOutActiveCommand}")]
    [InlineData("Ctrl+D1", "{Binding ZoomActualActiveCommand}")]
    [InlineData("Ctrl+D0", "{Binding FitPageActiveCommand}")]
    [InlineData("Ctrl+Tab", "{Binding NextTabCommand}")]
    [InlineData("Ctrl+Shift+Tab", "{Binding PreviousTabCommand}")]
    [InlineData("Ctrl+F11", "{Binding TogglePageOnlyCommand}")]
    [InlineData("F11", "{x:Static views:MainWindow.ToggleFullScreenCommand}")]
    public void Global_gestures_keep_their_original_action(string gesture, string command)
    {
        var view = XDocument.Load(Path.Combine(Desktop, "Views", "MainWindow.xaml"));
        var keys = view.Descendants().Where(e => e.Name.LocalName == "KeyBinding");
        var binding = Assert.Single(keys, e =>
            (e.Attribute("Modifiers") is { } mods ? mods.Value + "+" : "") + e.Attribute("Key")?.Value == gesture);
        Assert.Equal(command, binding.Attribute("Command")?.Value);
    }

    [Theory]
    [InlineData("OemPlus", nameof(CommandIds.RotateRight))]
    [InlineData("Add", nameof(CommandIds.RotateRight))]
    [InlineData("OemMinus", nameof(CommandIds.RotateLeft))]
    [InlineData("Subtract", nameof(CommandIds.RotateLeft))]
    public void Rotation_shortcuts_invoke_the_page_edit_in_the_command_registry(string key, string commandName)
    {
        var view = XDocument.Load(Path.Combine(Desktop, "Views", "MainWindow.xaml"));
        var binding = Assert.Single(view.Descendants(), e => e.Name.LocalName == "KeyBinding" &&
            e.Attribute("Modifiers")?.Value == "Ctrl+Shift" && e.Attribute("Key")?.Value == key);
        Assert.Equal("{Binding RunUxCommand}", binding.Attribute("Command")?.Value);
        Assert.Equal("{x:Static ux:CommandIds." + commandName + "}", binding.Attribute("CommandParameter")?.Value);
    }

    [Theory]
    [InlineData("MainWindow", "OnPreviewKeyDown", "Key.K", "OpenCommandPalette()")]
    [InlineData("DocumentView", "OnPagesKeyDown", "Key.C", "CopySelectionCommand")]
    [InlineData("DocumentView", "OnPagesKeyDown", "Key.A", "SelectAllOnPageCommand")]
    [InlineData("DocumentView", "OnPagesKeyDown", "Key.Enter", "FinishMeasurement()")]
    [InlineData("DocumentView", "OnPagesKeyDown", "Key.Back", "UndoMeasurePoint()")]
    [InlineData("DocumentView", "OnPagesKeyDown", "Key.Delete", "DeleteSelectedObject()")]
    [InlineData("DocumentView", "OnOrganizeKeyDown", "Key.R", "RotateSelectedCommand")]
    [InlineData("DocumentView", "OnOrganizeKeyDown", "Key.L", "RotateSelectedLeftCommand")]
    [InlineData("DocumentView", "OnOrganizeKeyDown", "Key.D", "DuplicateSelectedCommand")]
    [InlineData("DocumentView", "OnOrganizeKeyDown", "Key.Delete", "DeleteSelectedCommand")]
    [InlineData("DocumentView", "OnFindBoxKeyDown", "Key.Enter", "FindPreviousCommand")]
    [InlineData("DocumentView", "OnFindBoxKeyDown", "Key.Enter", "FindNextCommand")]
    [InlineData("PrintCenterDialog", "OnKeyDown", "Key.F5", "RefreshPrintersCommand")]
    [InlineData("PrintCenterDialog", "OnKeyDown", "Key.PageDown", "NextSheetCommand")]
    [InlineData("PrintCenterDialog", "OnKeyDown", "Key.PageUp", "PreviousSheetCommand")]
    [InlineData("PrintCenterDialog", "OnCopiesKeyDown", "Key.Up", "IncreaseCopiesCommand")]
    [InlineData("PrintCenterDialog", "OnCopiesKeyDown", "Key.Down", "DecreaseCopiesCommand")]
    public void Manual_gestures_keep_their_event_wiring(string view, string handler, string key, string action)
    {
        var path = Path.Combine(Desktop, "Views", view + ".xaml");
        var code = File.ReadAllText(path + ".cs");
        var xaml = XDocument.Load(path);
        Assert.True(xaml.Root!.DescendantsAndSelf().Attributes()
                        .Any(a => a.Name.LocalName.EndsWith("KeyDown") && a.Value == handler)
                    || code.Contains("KeyDown += " + handler, StringComparison.Ordinal));
        var start = code.IndexOf("void " + handler + "(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = code.IndexOf("\n    }", start, StringComparison.Ordinal);
        var body = code[start..end];
        Assert.Contains(key, body);
        Assert.Contains(action, body);
    }

    [Theory]
    [InlineData("ru", "убрать фон")]
    [InlineData("en", "remove background")]
    [InlineData("uk", "прибрати фон")]
    public void An_inserted_picture_or_signature_can_be_adjusted_from_the_menu_and_palette(string language, string query)
    {
        var translations = JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Combine(Desktop, "Resources", "i18n", language + ".json")))!;
        var selected = new SelectionContext { Kind = SelectionKind.Image, HasDocument = true, PageCount = 3 };
        var menu = new ContextMenuComposer(Registry).Compose(selected);
        var panel = XDocument.Load(Path.Combine(Desktop, "Views", "DocumentView.xaml"));
        foreach (var id in new[] { CommandIds.AdjustImage, CommandIds.RepeatImage })
        {
            var item = Assert.Single(menu, m => m.Command.Id == id);
            Assert.True(item.Availability.IsAvailable);
            Assert.False(string.IsNullOrWhiteSpace(translations[item.Command.TitleKey]));
            Assert.False(string.IsNullOrWhiteSpace(translations[item.Command.DescriptionKey]));
            Assert.False(item.Command.Evaluate(selected with { IsBusy = true }).IsAvailable);
            Assert.False(item.Command.Evaluate(selected with { AllowsEditing = false }).IsAvailable);
            Assert.False(item.Command.Evaluate(selected with { Kind = SelectionKind.Nothing }).IsAvailable);
            var command = id == CommandIds.AdjustImage ? "AdjustImageCommand" : "RepeatImageCommand";
            Assert.Contains(panel.Descendants(), node =>
                node.Attribute("Command")?.Value == "{Binding " + command + "}" &&
                node.Attribute("Content")?.Value == "{l:Loc " + item.Command.TitleKey + "}");
        }
        Assert.False(Registry.Require(CommandIds.RepeatImage).Evaluate(selected with { PageCount = 1 }).IsAvailable);
        var palette = selected with { Kind = SelectionKind.Nothing, HasSelectedImage = true };
        Assert.Equal(CommandIds.AdjustImage, Registry.Search(query, palette, key => translations[key])[0].Command.Id);
    }
}
