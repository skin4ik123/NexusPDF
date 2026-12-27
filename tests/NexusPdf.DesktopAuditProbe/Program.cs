using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Collections.Specialized;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.Services.Ux;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Application;
using NexusPdf.Domain;
using NexusPdf.Export;
using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;
using NexusPdf.Pdf.Abstractions.TextBlocks;
using NexusPdf.Printing;
using NexusPdf.Ux;

internal static partial class Program
{
    private static readonly List<object> Results = new();
    private static readonly List<string> BindingErrors = new();
    private static string _output = "";
    private static AppServices _services = null!;
    private static MainWindow _main = null!;
    private static DocumentViewModel _document = null!;
    private static BitmapSource _bitmap = null!;
    private static byte[] _pixels = null!;
    private static string _imagePath = "";
    private static ExternalImageEditor _editor = null!;
    private static bool _verify;

    [STAThread]
    private static int Main(string[] args)
    {
        _output = Path.GetFullPath(args.FirstOrDefault() ?? "artifacts/ui-audit");
        _verify = args.Contains("--verify");
        Directory.CreateDirectory(_output);
        var app = new ProbeApp();
        foreach (var theme in new[] { "Light", "Styles" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri("/NexusPdf;component/Themes/" + theme + ".xaml", UriKind.Relative) });
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        Loc.Load("ru");
        WindowScreenFit.HookAllWindows();
        CrispRendering.HookAllWindows();
        PresentationTraceSources.DataBindingSource.Listeners.Add(new BindingListener());
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        app.DispatcherUnhandledException += (_, e) =>
        {
            Results.Add(new { Kind = "unhandled", Error = e.Exception.ToString() });
            e.Handled = true;
        };
        var exitCode = 0;
        app.Dispatcher.InvokeAsync(async () =>
        {
            try { await AuditAsync(args.Contains("--print-only"), args.Contains("--workspace-only")); }
            catch (Exception e)
            {
                exitCode = 1;
                Results.Add(new { Kind = "fatal", Error = e.ToString() });
                Console.Error.WriteLine(e);
            }
            finally
            {
                File.WriteAllText(Path.Combine(_output, "audit.json"), JsonSerializer.Serialize(
                    new { Results, BindingErrors }, new JsonSerializerOptions { WriteIndented = true }));
                app.Shutdown();
            }
        });
        app.Run();
        return exitCode;
    }

    private static async Task OpenReaderFixtureAsync(string target)
    {
        // Observe the first presented page, not intermediate values during measure.
        double? firstWidth = null;
        bool separatePreview = false;
        int frames = 0;
        void CheckFrame(object? sender, EventArgs args)
        {
            frames++;
            if (firstWidth != null) return;
            if (_main.ViewModel.IsOpeningFiles)
            {
                separatePreview |= Descendants(_main).OfType<Image>().Any(image =>
                    image.IsVisible && image.Source != null && image.ActualWidth > 128 && image.ActualHeight > 128);
                return;
            }
            var reader = Descendants(_main).OfType<ListBox>().FirstOrDefault(list =>
                list.Name == "PagesList" && list.IsVisible && list.Opacity > 0);
            if (reader == null) return;
            var card = Descendants(reader).OfType<Grid>().FirstOrDefault(grid =>
                ViewBehaviors.GetRenderFullPage(grid) && grid.DataContext is PageViewModel { LogicalIndex: 0 });
            if (card is { ActualWidth: > 0 }) firstWidth = card.ActualWidth;
        }

        if (_verify) CompositionTarget.Rendering += CheckFrame;
        try
        {
            await _main.ViewModel.OpenFilesAsync(new[] { target });
            _document = _main.ViewModel.ActiveDocument ?? throw new Exception("Fixture did not open");
            if (_verify)
            {
                var started = System.Diagnostics.Stopwatch.StartNew();
                while (firstWidth == null && started.Elapsed < TimeSpan.FromSeconds(20))
                    await Task.Delay(50);
                await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
            await Task.Delay(800);
        }
        finally
        {
            if (_verify) CompositionTarget.Rendering -= CheckFrame;
        }
        if (!_verify) return;
        Require(!separatePreview, "Opening does not flash a separately scaled preview");
        var page = _document.Pages[0];
        var fitted = ZoomFitting.ByWidth(_document.ViewportWidth, page.SizePt.WidthPoints, 24);
        Require(_document.ViewportWidth > 50 && Math.Abs(_document.Zoom - fitted) < 0.0001 &&
                firstWidth.HasValue && Math.Abs(firstWidth.Value - page.WidthDiu) <= 1,
            $"First reader frame keeps its fitted page width ({firstWidth:F1} to {page.WidthDiu:F1} DIP, {frames} frames, viewport {_document.ViewportWidth:F1}, zoom {_document.Zoom:F4}, fit {fitted:F4})");
    }

    private static async Task AuditAsync(bool printOnly, bool workspaceOnly)
    {
        var settings = new AppSettings { Language = "ru", Theme = "light", SingleInstance = false };
        _services = new AppServices(new NexusPdf.Pdf.MuPdf.Engine.MuPdfRenderEngine(), settings,
            new JsonSettingsStore(Path.Combine(_output, "settings.json")));
        _main = WindowManager.OpenWindow(_services, null);
        await Task.Delay(350);
        Capture(_main, "main-empty");
        VerifyMainWindowFitsScreen();
        VerifyIconFont();
        ThemeManager.Apply("dark");
        await Task.Delay(200);
        Capture(_main, "main-empty-dark");
        ThemeManager.Apply("light");
        await CaptureAppMenuAsync("menu");

        const int width = 600, height = 800;
        _pixels = Enumerable.Repeat((byte)255, width * height * 4).ToArray();
        for (var y = 100; y < 370; y++)
        for (var x = 70; x < 520; x++)
        {
            var p = (y * width + x) * 4;
            _pixels[p] = 215; _pixels[p + 1] = 185; _pixels[p + 2] = 55;
        }
        var spec = new ImagePageSpec(_pixels, width, height, 450, 600);
        var source = Path.Combine(_output, "fixture-source.pdf");
        await _services.Engine.CreateImageDocumentAsync(new[] { spec, spec, spec }, source, CancellationToken.None);
        var target = Path.Combine(_output, "fixture.pdf");
        await using (var handle = await _services.Engine.OpenAsync(source, null, CancellationToken.None))
        {
            var pages = Enumerable.Range(0, 3).Select(i => new ComposedPage(handle, i, 0,
                new PageOverlay[] { new TextOverlay("NexusPDF — проверка документа " + (i + 1),
                    30, 35, 16, 0xFF1E293B, 0) })).ToArray();
            await _services.Engine.ComposeAsync(pages, target, CancellationToken.None);
        }
        await OpenReaderFixtureAsync(target);
        Capture(_main, "main-reader");
        if (_verify && !printOnly)
        {
            await VerifyWorkspaceSearchAsync();
            await VerifyRulersAsync();
            await VerifyReaderZoomAsync();
            await VerifyReaderRotationAsync();
            await VerifySignatureGuideAsync();
        }
        if (workspaceOnly)
        {
            if (_verify) await VerifyWorkspaceNavigationAsync();
            await ExerciseWorkspaceAsync();
            if (_verify) await VerifyLocalizedReadersAsync();
            if (_verify) await VerifyReviewsAsync();
            await _main.ViewModel.TryCloseAllAsync();
            _main.Close();
            await _services.DisposeAsync();
            Require(!Results.Any(r => JsonSerializer.SerializeToElement(r).GetProperty("Kind").GetString() == "unhandled"),
                "No unhandled errors in the workspace");
            Require(BindingErrors.Count == 0, "Workspace controls have valid WPF bindings");
            return;
        }
        if (printOnly)
        {
            await InspectDialogAsync(typeof(PrintCenterDialog));
            ThemeManager.Apply("dark");
            await InspectDialogAsync(typeof(PrintCenterDialog), suffix: "-dark");
            if (_verify)
            {
                ThemeManager.Apply("light");
                try
                {
                    foreach (var language in new[] { "en", "uk" })
                    {
                        Loc.Load(language);
                        await InspectDialogAsync(typeof(PrintCenterDialog), suffix: "-" + language);
                    }
                }
                finally { Loc.Load("ru"); }
            }
            await _main.ViewModel.TryCloseAllAsync();
            _main.Close();
            await _services.DisposeAsync();
            Require(!Results.Any(r => JsonSerializer.SerializeToElement(r).GetProperty("Kind").GetString() == "unhandled"),
                "Printing raised no unhandled errors");
            Require(BindingErrors.Count == 0, "Print controls have valid WPF bindings");
            return;
        }
        _document.IsOrganizeMode = true;
        await Task.Delay(400);
        Capture(_main, "main-organizer");
        _document.IsOrganizeMode = false;
        _main.ViewModel.Panels = _main.ViewModel.Panels with { Tools = true, Properties = true };
        await Task.Delay(250);
        Capture(_main, "main-tools");
        _main.ViewModel.Panels = PanelLayout.Default;
        ThemeManager.Apply("dark");
        await Task.Delay(200);
        Capture(_main, "main-dark");
        await CaptureAppMenuAsync("menu-dark");
        ThemeManager.Apply("light");

        // Каждая группа рельса: строка инструментов с подписями не должна
        // обрезаться и наезжать на соседей ни в светлой, ни в тёмной теме.
        foreach (var group in new[] { "Comment", "Edit", "Measure", "Protect" })
        {
            await _main.ViewModel.SelectToolGroupCommand.ExecuteAsync(group);
            await Task.Delay(250);
            Require(_main.ViewModel.HasToolGroup, $"Группа {group} открывается с рельса");
            Capture(_main, "group-" + group.ToLowerInvariant());
            if (group == "Comment")
            {
                ThemeManager.Apply("dark");
                await Task.Delay(200);
                Capture(_main, "group-comment-dark");
                ThemeManager.Apply("light");
            }
            await _main.ViewModel.SelectToolGroupCommand.ExecuteAsync(group);
            await Task.Delay(150);
        }
        _main.ViewModel.Panels = _main.ViewModel.Panels with { Tools = true };
        await Task.Delay(200);
        Require(_main.ViewModel.ShowToolsPanel, "«Все инструменты» на рельсе открывают каталог");
        _main.ViewModel.Panels = PanelLayout.Default;

        _bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, _pixels, width * 4);
        _bitmap.Freeze();
        _imagePath = Path.Combine(_output, "fixture.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(_bitmap));
        using (var stream = File.Create(_imagePath)) encoder.Save(stream);
        _editor = new ExternalImageEditor(_imagePath); // Watch a fixture; never launch an editor.

        foreach (var type in typeof(MainWindow).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(MainWindow).Namespace && t.IsSubclassOf(typeof(Window)))
            .OrderBy(t => t.Name))
        {
            if (type == typeof(MainWindow)) continue;
            Console.WriteLine("INSPECT " + type.Name);
            try { await InspectDialogAsync(type); }
            catch (Exception e)
            {
                var cause = e is TargetInvocationException { InnerException: not null } tie ? tie.InnerException : e;
                Results.Add(new { Kind = "dialog-error", Window = type.Name, Error = cause!.ToString() });
                Console.WriteLine("DIALOG ERROR " + type.Name + ": " + cause.Message);
            }
        }
        if (_verify)
        {
            await InspectDialogAsync(typeof(ExportDocumentDialog), excel: true);
            ThemeManager.Apply("dark");
            foreach (var type in new[] { typeof(AboutDialog), typeof(ExportImagesDialog), typeof(OptimizeDocumentDialog), typeof(PrintCenterDialog), typeof(BatchDialog) })
                await InspectDialogAsync(type, suffix: "-dark");
            ThemeManager.Apply("light");
            await VerifyWorkflowsAsync();
        }
        _editor.Dispose();
        // Несохранённая вкладка остановила бы закрытие на диалоге — лучше явная ошибка, чем зависание.
        Require(_main.ViewModel.Documents.All(d => !d.IsDirty), "No tab is left with unsaved changes before closing");
        await _main.ViewModel.TryCloseAllAsync();
        _main.Close();
        await _services.DisposeAsync();
        Require(!Results.Any(r => JsonSerializer.SerializeToElement(r).GetProperty("Kind").GetString()
            is "unhandled" or "dialog-error"), "Every production window opens without an exception");
        Require(BindingErrors.Count == 0, "All visible controls have valid WPF bindings");
        Console.WriteLine("UI audit completed; " + Results.Count + " reports, " + BindingErrors.Count + " binding errors.");
    }

    private static async Task InspectDialogAsync(Type type, bool excel = false, string suffix = "")
    {
        // These windows are opened from document workflows without a static window factory.
        if (type == typeof(WorkspaceSearchWindow) || type == typeof(PrintCalibrationDialog) ||
            type == typeof(RegionDialog))
        {
            using var model = new PrintCenterViewModel(_document, _services);
            Window window = type == typeof(WorkspaceSearchWindow)
                ? new WorkspaceSearchWindow(_main.ViewModel, _services)
                : type == typeof(RegionDialog)
                    ? new RegionDialog(await RegionCapture.ReadAsync(_document.Document, 0, 10, 10, 408, 62, default), _services)
                    : new PrintCalibrationDialog(model, model.SelectedPaper!, PrinterCapabilities.Unknown(),
                        (_, _, _) => Task.FromResult(false));
            window.Owner = _main;
            try
            {
                window.Show();
                await Task.Delay(350);
                Capture(window, type.Name + suffix);
                if (_verify) VerifyDialogControls(window, type.Name + suffix);
            }
            finally { window.Close(); }
            return;
        }
        // Public factories configure the real window; close it after capturing.
        var factory = type.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.DeclaringType == type && !m.IsSpecialName)
            .OrderByDescending(m => m.Name is "Show" or "Run" or "ShowAsync" or "Choose" or "Edit" or "Pick" or "Configure")
            .FirstOrDefault();
        if (factory == null) throw new InvalidOperationException("No public dialog factory: " + type.Name);
        var parameters = factory.GetParameters().Select(Argument).ToArray();
        if (excel)
            parameters[Array.FindIndex(factory.GetParameters(), p => p.Name == "forWord")] = false;
        if (_verify && type == typeof(ExportImagesDialog))
            parameters[Array.FindIndex(factory.GetParameters(), p => p.Name == "selectedPages")] = new[] { 2, 0, 2 };
        var captured = false;
        Exception? captureError = null;
        var attempts = 0;
        var name = (excel ? "ExportExcelDialog" : type.Name) + suffix;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(
            type == typeof(OptimizeDocumentDialog) || type == typeof(PrintCenterDialog) ? 1800 : 500) };
        timer.Tick += (_, _) =>
        {
            if (System.Windows.Application.Current.Windows.OfType<Window>()
                .FirstOrDefault(w => w.GetType() == type && w.IsVisible) is { } window)
            {
                timer.Stop();
                try
                {
                    Capture(window, name);
                    captured = true;
                    if (_verify) VerifyDialogControls(window, name);
                }
                catch (Exception e) { captureError = e; }
                finally { window.Close(); }
            }
            else if (++attempts > 30)
            {
                timer.Stop();
                foreach (var remaining in System.Windows.Application.Current.Windows.OfType<Window>().ToArray())
                    if (remaining != _main) remaining.Close();
            }
        };
        timer.Start();
        try
        {
            var result = factory.Invoke(null, parameters);
            if (result is Task pending) await pending;
            if (captureError != null) throw captureError;
            if (!captured) throw new InvalidOperationException("Factory returned without a visible window");
            if (_verify && result is ExportImagesRequest images)
                Require(images.Pages!.SequenceEqual(new[] { 1, 2 }) && images.Jpeg && images.JpegQuality == 80,
                    name + " exports only the chosen pages with the chosen JPEG quality");
            if (_verify && result is ExportDocumentRequest document)
                Require(document.Pages!.SequenceEqual(new[] { 1, 2 }), name + " exports only the chosen pages");
        }
        finally { timer.Stop(); }
    }

    private static void VerifyDialogControls(Window window, string name)
    {
        if (window is PrintCenterDialog) VerifyPrintControls(window, name);
        if (window is ExportDocumentDialog or ExportImagesDialog)
        {
            var all = (RadioButton)window.FindName("ScopeAll");
            var current = (RadioButton)window.FindName("ScopeCurrent");
            var range = (RadioButton)window.FindName("ScopeRange");
            var box = (TextBox)window.FindName("RangeBox");
            var export = (Button)window.FindName("ExportButton");
            if (window is ExportImagesDialog)
                Require(range.IsChecked == true && box.Text == "1,3", name + " preselects organizer pages without duplicates");
            range.IsChecked = true;
            box.Text = "";
            Require(!export.IsEnabled, name + " rejects an empty range");
            box.Text = "99";
            Require(!export.IsEnabled, name + " rejects pages outside the document");
            current.IsChecked = true;
            Require(range.IsChecked == false && all.IsChecked == false && export.IsEnabled, name + " switches to the current page cleanly");
            all.IsChecked = true;
            Require(range.IsChecked == false && current.IsChecked == false && export.IsEnabled, name + " switches to all pages cleanly");
            range.IsChecked = true;
            box.Text = window is ExportImagesDialog ? "2-3,3" : "2-3";
            Require(export.IsEnabled && all.IsChecked == false && current.IsChecked == false, name + " accepts a valid range");
            if (window is ExportImagesDialog)
            {
                ((RadioButton)window.FindName("FormatJpeg")).IsChecked = true;
                var quality = (ComboBox)window.FindName("QualityCombo");
                quality.SelectedIndex = 0;
                window.UpdateLayout();
                Require(quality.IsVisible, name + " exposes JPEG quality only for JPEG");
            }
            Capture(window, name + "-configured");
            export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        if (window is BatchDialog)
            Require(!((Button)window.FindName("RunButton")).IsEnabled, name + " disables processing an empty batch");
        if (window is BatchPrintDialog)
            Require(!((Button)window.FindName("StartButton")).IsEnabled, name + " disables printing an empty batch");
        if (window is CompareDialog)
            Require(!((Button)window.FindName("RunButton")).IsEnabled, name + " waits for both comparison files");
        if (window is AboutDialog or SignatureLibraryDialog)
        {
            var root = (FrameworkElement)window.Content;
            root.UpdateLayout();
            Require(Descendants(root).OfType<Button>().Where(b => b.IsVisible).All(b =>
                b.TransformToAncestor(root).TransformBounds(new Rect(b.RenderSize)).Left >= -1),
                name + " keeps every action within the visible window");
        }
    }

    private static void VerifyPrintControls(Window window, string name)
    {
        var model = (PrintCenterViewModel)window.DataContext;
        var copies = (TextBox)window.FindName("CopiesBox");
        var profile = (ComboBox)window.FindName("CopyProfile");
        Require(copies.FontSize == profile.FontSize && copies.FontWeight == FontWeights.Normal,
            "Copies use the standard field size and regular weight");
        var up = (RepeatButton)window.FindName("IncreaseCopies");
        var down = (RepeatButton)window.FindName("DecreaseCopies");
        var print = (Button)window.FindName("PrintButton");
        var range = (TextBox)window.FindName("RangeBox");
        var sheets = (ComboBox)window.FindName("SheetBox");
        var pageBox = (TextBox)window.FindName("CurrentPageBox");
        var currentPage = (RadioButton)window.FindName("CurrentPageOption");
        bool OnlyPage(int number) => model.Plan is { Sheets.Count: 1 } job &&
            job.Sheets[0].Pages.Count == 1 && job.Sheets[0].Pages[0].SourcePageIndex == number - 1;
        Require(model.CurrentPageNumber == _document.CurrentPageNumber &&
                model.SelectedSheetIndex == model.CurrentPageNumber - 1,
            name + " opens the preview on the page being read");
        VerifySheetNavigator(window, name);
        using (var repeated = new PrintCenterViewModel(_document, _services))
        {
            repeated.Imposition = ImpositionMode.NUp;
            repeated.NUpColumns = 2;
            repeated.NUpRows = 1;
            repeated.RangeText = "1,1,2,3";
            repeated.SelectedSheetIndex = 0;
            repeated.TogglePreviewPagesCommand.Execute(null);
            Require(repeated.Plan is { Sheets.Count: 1 } duplicate &&
                    duplicate.Sheets[0].Pages.Select(p => p.SourcePageIndex).SequenceEqual(new[] { 0, 0 }) &&
                    repeated.OutputPages == 2 && repeated.PreviewAction == Loc.Get("PrintAll"),
                name + " preserves repeated pages on a two-up sheet");
        }
        using (var targeted = new PrintCenterViewModel(_document, _services, new[] { 2 }))
        {
            targeted.Scope = PageScope.CurrentPage;
            Require(targeted.CurrentPageNumber == 3 && targeted.Plan?.Sheets[0].Pages[0].SourcePageIndex == 2,
                name + " keeps the page targeted from a thumbnail or the organiser");
        }
        sheets.SelectedIndex = 2;
        Require(model.Scope == PageScope.All && pageBox.Text == "3" && model.Plan?.Sheets.Count == 3,
            name + " follows the preview without narrowing an all-pages job");
        var only = (Button)window.FindName("PreviewOnlyButton");
        Require(only.IsEnabled && model.PreviewPages == Loc.F("PrintPreviewPdfPages", "3", 3) &&
                model.Sheets[2].Caption.Contains("3/3"), name + " separates PDF page and physical sheet numbering");
        only.Command.Execute(null);
        Require(OnlyPage(3) && model.PreviewAction == Loc.Get("PrintAll"),
            name + " shortcut limits the job to PDF page three without submitting");
        only.Command.Execute(null);
        Require(model.Scope == PageScope.All && sheets.SelectedIndex == 2,
            name + " shortcut restores all pages without moving the preview");
        var originalOrientation = model.Orientation;
        model.Orientation = NexusPdf.Printing.OrientationMode.Landscape;
        model.Imposition = ImpositionMode.NUp;
        Require(model.CurrentPageNumber == 3 &&
                model.Plan!.Sheets[model.SelectedSheetIndex].Pages.Any(page => page.SourcePageIndex == 2),
            name + " keeps the chosen source page in view when multiple pages share one side");
        var rows = model.NUpRows;
        var columns = model.NUpColumns;
        model.NUpRows = 1;
        model.NUpColumns = 2;
        model.ReversePages = true;
        Require(model.SelectedSheetIndex == 0 && model.CurrentPageNumber == 3,
            name + " reversed imposition retains PDF page three");
        only.Command.Execute(null);
        Require(model.Scope == PageScope.Range && model.Plan is { Sheets.Count: 1 } subset &&
                subset.Sheets[0].Pages.Select(p => p.SourcePageIndex).SequenceEqual(new[] { 2, 1 }),
            name + " shortcut selects just the PDF pages on the reversed two-up side");
        only.Command.Execute(null);
        Require(model.Scope == PageScope.All && model.ReversePages,
            name + " all pages preserves sorting after a multi-page shortcut");
        model.ReversePages = false;
        model.NUpRows = rows;
        model.NUpColumns = columns;
        model.Imposition = ImpositionMode.Single;
        model.Orientation = originalOrientation;
        Require(model.CurrentPageNumber == 3 && sheets.SelectedIndex == 2,
            name + " returns to page three after changing paper layout");
        currentPage.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
        Require(model.Scope == PageScope.CurrentPage && OnlyPage(3) && pageBox.Text == "3",
            name + " Current page prints the chosen PDF page even though it becomes sheet one");
        model.Scope = PageScope.All;
        Require(sheets.SelectedIndex == 2, name + " returns to the same PDF page after printing one page");
        model.Parity = PageParity.OddOnly;
        pageBox.Text = "2";
        Require(OnlyPage(2) && currentPage.IsChecked == true && model.Parity == PageParity.All,
            name + " an explicitly typed page clears an incompatible previous filter");
        model.Parity = PageParity.OddOnly;
        Require(model.Plan == null && model.RangeError != null && model.Parity == PageParity.OddOnly,
            name + " an explicit filter conflict blocks printing instead of changing the user's page");
        model.Parity = PageParity.All;
        model.NextPageCommand.Execute(null);
        Require(OnlyPage(3) && !model.NextPageCommand.CanExecute(null),
            name + " page stepper reaches the last source page");
        model.PreviousPageCommand.Execute(null);
        Require(OnlyPage(2), name + " page stepper moves back one source page");
        foreach (var text in new[] { "", "0", "4", "99999999999999", "-1", "abc" })
        {
            pageBox.Text = text;
            Require(model.Plan == null && !model.CanPrint && !model.CanSaveToFile && model.RangeError != null,
                name + " rejects an invalid source page instead of falling back to page one [" + text + "]");
        }
        pageBox.Text = "1";
        Require(OnlyPage(1) && !model.PreviousPageCommand.CanExecute(null),
            name + " restores a valid page and stops at the first source page");
        model.Scope = PageScope.All;
        Require(!down.IsEnabled && up.IsEnabled && model.Plan?.Copies == 1 && !print.IsDefault,
            name + " starts with one copy and Enter cannot send a job");
        copies.Text = "12";
        Require(model.Plan?.Copies == 12, name + " applies a typed quantity immediately");
        up.Command.Execute(null);
        Require(model.Plan?.Copies == 13 && copies.Text == "13", name + " increments the typed quantity");
        down.Command.Execute(null);
        Require(model.Plan?.Copies == 12 && copies.Text == "12", name + " decrements the typed quantity");
        copies.Text = "999";
        Require(!up.IsEnabled, name + " stops repeating at the upper bound");
        foreach (var text in new[] { "", "abc", "0", "1000" })
        {
            copies.Text = text;
            Require(model.Plan == null && !print.IsEnabled && !model.CanSaveToFile && model.CopiesError != null,
                name + " blocks invalid copies [" + text + "]");
        }
        copies.Text = "2";
        range.Text = "1-3";
        Require(model.Plan?.Sheets.Count == 3 && sheets.SelectedIndex == 0, name + " selects the first preview side");
        model.NextSheetCommand.Execute(null);
        copies.Text = "3";
        Require(sheets.SelectedIndex == 1 && model.Plan?.SheetCount == 9, name + " preserves the preview when changing copies");
        range.Text = "2-3";
        Require(sheets.SelectedIndex == 1 && model.Plan?.SheetCount == 6 && !model.CanGoForward,
            name + " retains the current side across a new layout");
        Require(pageBox.Text == "3", name + " the second side of range 2-3 is PDF page 3");
        model.ReversePages = true;
        Require(pageBox.Text == "3" && sheets.SelectedIndex == 0,
            name + " sorting keeps PDF page three in view on its new side");
        model.NextSheetCommand.Execute(null);
        Require(pageBox.Text == "2", name + " the preview follows reversed source indices");
        model.Scope = PageScope.CurrentPage;
        Require(OnlyPage(2), name + " current selection uses the source index in a reversed range");
        model.ReversePages = false;
        range.Text = "500";
        Require(model.PreviewImage == null && model.Plan == null && !model.CanGoForward && !print.IsEnabled,
            name + " clears an invalid preview and prevents submission");
        range.Text = "2";
        Require(model.Plan?.Sheets.Count == 1 && sheets.SelectedIndex == 0, name + " recovers from a range error");
        Require(copies.FontFamily.Equals(profile.FontFamily), name + " matches the profile font family");
        range.Text = "1-3";
        model.Duplex = NexusPdf.Printing.DuplexMode.LongEdge;
        Require(model.Plan is { SheetCount: 6, SideCount: 9, Sheets.Count: 3 } &&
                model.Sheets.Count == 4 && model.SummaryText.Contains("3 × 2 = 6"),
            name + " three duplex sets have six sheets, nine printed sides and a preview-only back");
        var oldSize = new Size(window.Width, window.Height);
        window.Width = 800;
        window.Height = 500;
        window.UpdateLayout();
        var totals = (FrameworkElement)window.FindName("JobTotals");
        Require(FitsWindow(window, totals) && FitsWindow(window, print) &&
                Descendants(totals).OfType<TextBlock>().Any(t => t.Text == "6" && t.ActualWidth >= 8),
            name + " keeps the total number of sheets visible in a compact window");
        var filters = (UniformGrid)window.FindName("PageFilters");
        Require(filters.Children.OfType<RadioButton>().All(b => b.ActualWidth >= 56) &&
                ((FrameworkElement)window.FindName("PreviewArea")).ActualHeight >= 104,
            name + " separates parity options and leaves room for the compact preview");
        Capture(window, name + "-compact");
        window.Width = oldSize.Width;
        window.Height = oldSize.Height;
        window.UpdateLayout();
        model.SelectedSheetIndex = 3;
        Require(!model.CanGoForward && model.PreviewImage != null && model.PreviewStatus == Loc.Get("PrintBlankPreviewLabel") &&
                model.PaperPreviewNote.Contains(Loc.Get("PrintBlankReverse")),
            name + " shows a blank reverse without repeating page three");
        Require(pageBox.Text.Length == 0 && !model.TogglePreviewPagesCommand.CanExecute(null),
            name + " a blank reverse has no PDF page or print-only action");
        var current = model.Plan;
        model.ShowPaperGuides = false;
        Require(ReferenceEquals(model.Plan, current) && model.BindingGuide == new Thickness(),
            name + " preview guides do not change the print plan");
        model.ShowPaperGuides = true;
        Require(model.BindingGuide != new Thickness() && !string.IsNullOrWhiteSpace(model.MarginPreviewNote),
            name + " indicates the flip edge and margin availability");
        model.Duplex = NexusPdf.Printing.DuplexMode.Simplex;
        range.Text = "2";
    }

    private static object? Argument(ParameterInfo parameter)
    {
        var type = parameter.ParameterType;
        var name = parameter.Name ?? "";
        if (type == typeof(Window)) return _main;
        if (type == typeof(AppServices)) return _services;
        if (type == typeof(DocumentViewModel)) return _document;
        if (type == typeof(IPdfRenderEngine)) return _services.Engine;
        if (type == typeof(IPdfDocumentHandle)) return _document.Document.PrimaryHandle;
        if (type == typeof(BitmapSource)) return _bitmap;
        if (type == typeof(LoadedImage)) return new LoadedImage(_pixels, 600, 800);
        if (type == typeof(MarkOptions)) return new MarkOptions(
            new LoadedImage([190, 70, 30, 255, 190, 70, 30, 255], 2, 1), 25, ImageLayer.Multiply, 200);
        if (type == typeof(ExternalImageEditor)) return _editor;
        if (type == typeof(SignatureStore)) return _services.Signatures;
        if (type == typeof(UxCommandHub)) return _main.ViewModel.Ux;
        if (type == typeof(SelectionContext)) return _main.ViewModel.Ux.Snapshot();
        if (type == typeof(QuickPanel)) return _main.ViewModel.QuickPanel;
        if (type == typeof(NexusPdf.App.Desktop.Services.Printing.PrintQueueService)) return _services.PrintQueue;
        if (type == typeof(ScanPreviewPage)) return new ScanPreviewPage(_pixels, 600, 800, 1);
        if (type == typeof(DocumentImageProfile)) return DocumentImageProfile.Unknown;
        if (type == typeof(PrintJobPlan)) return ManualPlan();
        if (type == typeof(Func<string, Task<bool>>)) return new Func<string, Task<bool>>(_ => Task.FromResult(true));
        if (type == typeof(Func<int, Task<byte[]>>)) return new Func<int, Task<byte[]>>(_ => Task.FromResult(new byte[128]));
        if (type == typeof(Func<IReadOnlyDictionary<string, bool>, Task>)) return new Func<IReadOnlyDictionary<string, bool>, Task>(_ => Task.CompletedTask);
        if (type == typeof(IReadOnlyList<PdfAttachment>)) return new[] { new PdfAttachment(0, "Приложение.pdf", 81920, "Схема подключения к разделу 3 — подписанная версия для архива"), new PdfAttachment(1, "Таблица.xlsx", 15360) };
        if (type == typeof(IReadOnlyList<PdfLayer>)) return new[] { new PdfLayer("1 0 R", "Основной чертёж", true), new PdfLayer("2 0 R", "Размеры и примечания", true), new PdfLayer("3 0 R", "Дополнительный слой", false) };
        if (type == typeof(IReadOnlyList<DocumentViewModel>)) return new[] { _document };
        if (parameter.HasDefaultValue && parameter.DefaultValue == null) return null;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
            return Array.CreateInstance(type.GetGenericArguments()[0], 0);
        if (type == typeof(int)) return name.Contains("Count", StringComparison.OrdinalIgnoreCase) ? 3 : 0;
        if (type == typeof(double)) return 35.0;
        if (type == typeof(bool)) return !name.Contains("wrong", StringComparison.OrdinalIgnoreCase);
        if (type == typeof(string)) return name.Contains("Path", StringComparison.OrdinalIgnoreCase) ? Path.Combine(_output, "fixture.pdf")
            : name.Contains("ocr", StringComparison.OrdinalIgnoreCase) ? _services.Ocr.EngineName
            : name.Contains("title", StringComparison.OrdinalIgnoreCase) ? "Проверка NexusPDF"
            : name.Contains("file", StringComparison.OrdinalIgnoreCase) ? "Документ.pdf"
            : name.Contains("accept", StringComparison.OrdinalIgnoreCase) ? "Продолжить"
            : "Пример текста для проверки расположения элементов и удобства чтения.";
        if (parameter.HasDefaultValue) return parameter.DefaultValue;
        throw new NotSupportedException("Unsupported factory argument " + type.Name + " " + name);
    }

    private static PrintJobPlan ManualPlan()
    {
        var paper = new PaperSizeOption("A4", new SizePt(595.28, 841.89));
        var caps = new PrinterCapabilities { PrinterName = "Проверочный принтер", PaperSizes = new[] { paper },
            HardMarginsByPaper = new Dictionary<string, MarginsPt> { ["A4"] = MarginsPt.Zero } };
        var layout = new PrintLayoutEngine();
        var sheets = layout.BuildSheets(Enumerable.Range(0, 3).Select(i => new SourcePage("doc", i, paper.SizePt)).ToList(),
            new LayoutSettings { Duplex = DuplexMode.Manual }, paper, caps);
        return new PrintJobPlan { JobName = "Проверка", PrinterName = caps.PrinterName, Capabilities = caps,
            Sheets = layout.ApplyDuplexPairing(sheets, DuplexMode.Manual, new LayoutSettings().Imposition),
            Duplex = DuplexMode.Manual };
    }

    private static async Task VerifyWorkflowsAsync()
    {
        await VerifyPageRenderingAsync();
        var jpegPixels = new byte[600 * 800 * 4];
        new Random(42).NextBytes(jpegPixels);
        for (var i = 3; i < jpegPixels.Length; i += 4) jpegPixels[i] = 255;
        File.WriteAllBytes(Path.Combine(_output, "compressed-photo.jpg"), ImageEncoder.EncodeJpeg(jpegPixels, 600, 800, 10));
        var original = _document.Pages.ToArray();
        _document.IsFindVisible = true;
        _document.FindQuery = "NexusPDF";
        await _document.RunSearchAsync();
        Require(_document.Matches.Count == 3, "Search finds all fixture pages");
        _document.GoToPage(3);
        await WaitUntilAsync(() => _document.CurrentPageNumber == 3, "Page navigation scrolls to the third page");
        var actions = new List<NotifyCollectionChangedAction>();
        NotifyCollectionChangedEventHandler listener = (_, e) => actions.Add(e.Action);
        _document.Pages.CollectionChanged += listener;
        _document.Document.Session.Apply(new AddOverlayOperation(0, new NoteAnnotationDraft(40, 90, "Audit note", "NexusPDF")));
        Require(ReferenceEquals(original[1], _document.Pages[1]) && ReferenceEquals(original[2], _document.Pages[2]),
            "Unchanged page models and thumbnails survive a note");
        Require(actions.SequenceEqual(new[] { NotifyCollectionChangedAction.Replace }), "A note updates one page without resetting the document");
        await WaitUntilAsync(() => _document.Matches.Count == 3, "Search refreshes after an edit");
        Require(_document.CurrentPageNumber == 3, "Automatic search refresh preserves reading position");
        _document.IsBusy = true;
        _document.UndoCommand.Execute(null);
        Require(_document.Document.Session.Model.Pages[0].OverlayList.Count == 1, "Busy documents reject Ctrl+Z");
        _document.IsBusy = false;
        _document.UndoCommand.Execute(null);
        Require(!_document.IsDirty, "Undo restores the clean document");
        _document.Pages.CollectionChanged -= listener;
        _document.FindQuery = "";
        _document.IsFindVisible = false;
        Capture(_main, "verified-reader");

        var refs = _document.Document.Session.Model.Pages.ToArray();
        _document.Document.Session.Apply(new InsertPagesOperation(3,
            Enumerable.Range(0, 297).Select(i => refs[i % refs.Length]).ToArray()));
        var before = _document.Pages.ToArray();
        var watch = Stopwatch.StartNew();
        _document.Document.Session.Apply(new AddOverlayOperation(150, new NoteAnnotationDraft(40, 90, "Performance", "NexusPDF")));
        watch.Stop();
        var kept = before.Where((page, i) => ReferenceEquals(page, _document.Pages[i])).Count();
        Results.Add(new { Kind = "performance", Pages = 300, Reused = kept, Milliseconds = watch.Elapsed.TotalMilliseconds });
        Require(kept == 299, "Editing a 300-page document keeps the other 299 pages");
        _document.Document.Session.Undo();
        _document.Document.Session.Undo();
        Require(_document.PageCount == 3 && !_document.IsDirty, "Large-document edits undo without losing pages");

        var page = new TextOverlay("NEXUS PDF 12345", 30, 480, 36, 0xFF000000, 0);
        var textPdf = Path.Combine(_output, "ocr-text-source.pdf");
        await _services.Engine.ComposeAsync(new[] { new ComposedPage(_document.Document.PrimaryHandle, 0, 0,
            new PageOverlay[] { page }) }, textPdf, CancellationToken.None);
        RenderedPageImage raster;
        await using (var handle = await _services.Engine.OpenAsync(textPdf, null, CancellationToken.None))
            raster = await handle.RenderPageAsync(0, 900, 1200, 0, CancellationToken.None);
        var scanPath = Path.Combine(_output, "ocr-scan.pdf");
        await _services.Engine.CreateImageDocumentAsync(new[] { new ImagePageSpec(raster.Bgra, raster.PixelWidth, raster.PixelHeight, 450, 600) },
            scanPath, CancellationToken.None);
        await using var scan = await OpenedDocument.OpenAsync(_services.Engine, scanPath, null, CancellationToken.None);
        Require(string.IsNullOrWhiteSpace(await scan.PrimaryHandle.GetPageTextAsync(0, CancellationToken.None)), "OCR fixture has no native text");
        _services.ApplyOcrSettings("tesseract", "cyrillic");
        Require(_services.Ocr.IsAvailable && _services.OcrEngine.Id == "tesseract", "Changing the OCR engine takes effect");
        var target = Path.Combine(_output, "ocr-switch.docx");
        var summary = await _services.Convert.ExportToWordAsync(scan, target, null, new WordExportOptions(KeepImages: false),
            new PageAnalysisOptions(RecognizeScans: true), null, CancellationToken.None);
        using var word = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Open(target, false);
        Require(summary.RecognizedPages == 1 && word.MainDocumentPart!.Document!.InnerText.Contains("NEXUS", StringComparison.OrdinalIgnoreCase),
            "Word export recognizes scans after switching the OCR engine");
        await InspectReaderToolsAsync();
        await VerifyToolBarFitsNarrowWindowAsync();
        await VerifyQuickPanelFitsAsync();
        await VerifyTextBlocksAsync();
        await VerifyTextEditingAsync();
        // Сворачивание и чужое окно — последними: окно, вернувшееся без
        // клавиатурного фокуса, не должно ронять проверки набора текста.
        await VerifyMinimizedWindowComesBackAsync();
        await VerifyMaximizedWindowMinimumsFitAsync();
    }

    /// <summary>
    /// Инструмент «Текст» от начала до конца: блок в пустой клетке, набор,
    /// жирный, другой шрифт, ширина, сохранение, повторное открытие, правка
    /// сохранённого блока по двойному щелчку, кириллица без IME, блок с
    /// переносом по протянутой рамке.
    /// </summary>
    private static async Task VerifyTextBlocksAsync()
    {
        _document.CurrentPageNumber = 1;
        await WaitForVisiblePageAsync("Text block fixture page is shown");
        var page = _document.Pages[0];

        _document.ToggleTextTool();
        Require(_document.IsTextTool, "The Text tool turns on");
        // Щелчок инструментом: сначала поиск блока под точкой, потом новый блок.
        if (!await _document.EditTextBlockAsync(page, 110, 160))
            await _document.BeginTextBlockAtAsync(page, 110, 160);
        var editor = await FindTextEditorAsync("A click with the Text tool opens the on-page editor");
        Require(Keyboard.FocusedElement == editor, "The block editor takes the keyboard");
        Type(editor, "24 Oct 2026");
        Capture(_main, "text-block-typing");

        var model = _document.ActiveTextBlock ?? throw new InvalidOperationException("No active block");
        model.SelectAll();
        _document.TextBold = true;
        var family = FontCatalog.System.Families.FirstOrDefault(f => f.Embeddable && f.Supported && f.HasCyrillic && f.Name != _document.TextFamily)?.Name;
        if (family != null)
            _document.SetTextFamily(family);
        _document.TextBoxWMm = 80;
        Require(model.Block.WidthMode == TextBlockWidthMode.Fixed && Math.Abs(model.Block.WidthPt - 80 * 72 / 25.4) < 0.01,
            "Resizing the block fixes its width");
        _document.CommitTextBlock();
        var block = _document.Document.Session.Model.Pages[0].OverlayList.OfType<TextBlockOverlay>().LastOrDefault();
        Require(block != null && block.Paragraphs[0].Text == "24 Oct 2026" && block.Paragraphs[0].Runs.All(r => r.Style.Bold),
            "Finished typing becomes one bold text block");
        Require(family == null || block!.Paragraphs[0].Runs.All(r => r.Style.FontFamily == family), "The picked font reaches the block");

        var saved = Path.Combine(_output, "text-block.pdf");
        await _services.SaveService.SaveAsAsync(_document.Document, saved, keepBackup: false, CancellationToken.None);
        await _main.ViewModel.OpenFilesAsync(new[] { saved });
        var reopened = _main.ViewModel.ActiveDocument ?? throw new InvalidOperationException("Saved file did not open");
        // После «Сохранить как» вкладка переходит на записанный файл: источник
        // получает новый Id, и страницы пересобираются следующим проходом
        // диспетчера. Брать страницу надо уже из нового состава.
        await WaitUntilAsync(() => reopened.Pages.Count > 0 &&
            reopened.Document.Handles.ContainsKey(reopened.Pages[0].PageRef.SourceId),
            "The tab shows the saved file after Save As");
        var reopenedPage = reopened.Pages[0];
        await reopened.EnsureStoredTextBlocksAsync(reopenedPage);
        var opened = await reopened.EditTextBlockAsync(reopenedPage, block!.XPt + 4, block.YPt + 4);
        Require(opened, "A double click opens the saved block again" + (opened ? "" : $" (status: {reopened.StatusText})"));
        editor = await FindTextEditorAsync("The saved block opens in the editor");
        Require(reopened.ActiveTextBlock?.Block.Paragraphs[0].Text == "24 Oct 2026", "The saved block keeps its text");
        reopened.ActiveTextBlock!.MoveCaret(CaretMove.BlockEnd, extend: false);
        Type(editor, " — готово");
        reopened.CommitTextBlock();
        Require(reopened.Document.Session.Model.Pages[0].OverlayList.OfType<TextBlockReplacement>()
                .SingleOrDefault()?.BlockId == block.BlockId, "Editing a saved block replaces it under the same Id");

        var resaved = Path.Combine(_output, "text-block-edited.pdf");
        await _services.SaveService.SaveAsAsync(reopened.Document, resaved, keepBackup: false, CancellationToken.None);
        await using (var check = await _services.Engine.OpenAsync(resaved, null, CancellationToken.None))
        {
            var text = await check.GetPageTextAsync(0, CancellationToken.None);
            Require(text.Contains("24 Oct 2026 — готово", StringComparison.Ordinal), "The edited block text is in the file");
            var stored = await check.GetTextBlocksAsync(0, 0, CancellationToken.None);
            Require(stored.Count(b => b.Intact) == 1 && stored.Single(b => b.Intact).Id == block.BlockId,
                "The file holds exactly one intact block with the original Id");
        }
        // Второе «Сохранить как» снова перевело вкладку на новый файл: страницы
        // пересобраны, прежняя страница уже не на экране.
        reopenedPage = await CurrentPageAsync(reopened, "The tab shows the re-saved file");

        // Повторное открытие — та же вкладка (её перевело «Сохранить как»): инструмент
        // мог остаться включённым, поэтому состояние задаётся явно.
        if (!reopened.IsTextTool) reopened.ToggleTextTool();
        await reopened.BeginTextBlockInRectAsync(reopenedPage, new OverlayBox(60, 300, 120, 20));
        editor = await FindTextEditorAsync("A dragged frame opens a wrapping block");
        Type(editor, "Длинная строка текста переносится по словам внутри рамки заданной ширины");
        var wrapped = reopened.ActiveTextBlock!;
        Require(wrapped.Layout.Lines.Count > 1 && wrapped.Block.WidthMode == TextBlockWidthMode.Fixed,
            "Text in a dragged frame wraps by words");
        Capture(_main, "text-block-wrapped");
        reopened.CommitTextBlock();
        // Вкладка не остаётся с несохранённым: иначе закрытие в конце пробы
        // остановилось бы на вопросе «Сохранить изменения?».
        await _services.SaveService.SaveAsAsync(reopened.Document, Path.Combine(_output, "text-block-wrapped.pdf"),
            keepBackup: false, CancellationToken.None);
        Require(!reopened.IsDirty, "The wrapped block is saved and the tab has no unsaved changes");
        Require(reopened.IsTextTool, "The Text tool is on while blocks are written");
        reopened.ToggleTextTool();
        Require(!reopened.IsTextTool, "The Text tool turns off");
    }

    /// <summary>
    /// Один режим «Текст» на бланке: щелчок в клетку таблицы — блок в клетке,
    /// Tab — следующая клетка, ✓ — отметка по центру клетки, щелчок над
    /// строкой-подчёркиванием — текст на линии; щелчок по абзацу чужого текста —
    /// правка его блоком, рамку можно сдвинуть, не выходя из ввода. После
    /// сохранения абзац открывается снова как наш блок.
    /// </summary>
    private static async Task VerifyTextEditingAsync()
    {
        var formPath = Path.Combine(_output, "text-form.pdf");
        File.WriteAllBytes(formPath, FormFixture());
        await _main.ViewModel.OpenFilesAsync(new[] { formPath });
        var doc = _main.ViewModel.ActiveDocument ?? throw new InvalidOperationException("Form fixture did not open");
        var page = await CurrentPageAsync(doc, "The form fixture is shown");
        await doc.EnsurePageTextAsync(page);
        doc.ToggleTextTool();
        Require(doc.IsTextTool, "The Text tool turns on for the form");

        // Клетка (строка 0, колонка 0): 72…172 × 92…112 в отображаемых пунктах.
        await doc.TextToolClickAsync(page, 120, 102);
        var editor = await FindTextEditorAsync("A click in an empty cell opens a block in the cell");
        Type(editor, "Cell one");
        var first = doc.ActiveTextBlock!.Block;
        Require(first.VerticalAlign == TextVerticalAlign.Center && Math.Abs(first.WidthPt - 98) < 0.5 && first.ShrinkToFit,
            "The cell block fills the cell, centred by height, shrinking to fit");
        Require(await doc.MoveToNextCellAsync(backwards: false), "Tab goes to the next cell");
        editor = await FindTextEditorAsync("The next cell opens a block");
        Type(editor, "Cell two");
        Require(Math.Abs(doc.ActiveTextBlock!.Block.XPt - 173) < 0.5, "The second block sits in the second cell");
        doc.CommitTextBlock();
        var overlays = doc.Document.Session.Model.Pages[0].OverlayList;
        Require(overlays.OfType<TextBlockOverlay>().Count() == 2, "Two cells hold two blocks");

        await WaitUntilAsync(() => doc.ArmTextMarkCommand.CanExecute("✓"), "A font for ✓ is found");
        doc.ArmTextMarkCommand.Execute("✓");
        // Каждая правка заменяет модель страницы в списке — щелчки идут по текущей.
        page = doc.Pages[0];
        await doc.TextToolClickAsync(page, 320, 102);
        Require(doc.Document.Session.Model.Pages[0].OverlayList.OfType<TextBlockOverlay>()
                .Any(b => b.Paragraphs[0].Text == "✓" && b.VerticalAlign == TextVerticalAlign.Center),
            "The ✓ mark lands centred in the clicked cell");

        // Строка-подчёркивание y = 792 − 598 = 194: щелчок над ней.
        page = doc.Pages[0];
        await doc.TextToolClickAsync(page, 150, 188);
        editor = await FindTextEditorAsync("A click above an underline line opens a block on the line");
        Type(editor, "Captain");
        Require(doc.ActiveTextBlock!.Block.VerticalAlign == TextVerticalAlign.Bottom &&
                Math.Abs(doc.ActiveTextBlock.Block.YPt + doc.ActiveTextBlock.Block.HeightPt - 193) < 0.5,
            "The line block stands on the line");
        doc.CommitTextBlock();
        Capture(_main, "text-form-filled");

        // Абзац чужого текста: базовая линия 792 − 520 = 272.
        page = doc.Pages[0];
        await doc.TextToolClickAsync(page, 100, 268);
        editor = await FindTextEditorAsync("A click on a paragraph opens it as a block");
        Require(doc.ActiveTextEdit?.ParagraphObjects is { Count: > 0 }, "The paragraph's objects are listed for removal");
        var model = doc.ActiveTextBlock!;
        Require(model.Block.Paragraphs[0].Text.StartsWith("Existing paragraph to edit", StringComparison.Ordinal),
            "The paragraph's text is in the block");
        model.MoveCaret(CaretMove.BlockEnd, extend: false);
        Type(editor, " (edited)");
        // Перенос рамки за край — без выхода из ввода.
        var start = model.Block;
        var moved = BlockFrameDrag.Apply(start, FrameZone.Border, FrameHandle.None, 0, 30, 0, 0);
        model.SetFrame(moved.XPt, moved.YPt, moved.WidthPt, moved.HeightPt, moved.WidthMode, moved.AutoHeight,
            moved.ShrinkToFit, moved.RotationDegrees);
        Require(Math.Abs(model.Block.YPt - start.YPt - 30) < 0.01 && doc.ActiveTextBlock == model,
            "Dragging the frame border moves the block while typing goes on");
        doc.CommitTextBlock();
        var replacement = doc.Document.Session.Model.Pages[0].OverlayList.OfType<TextParagraphReplacement>().SingleOrDefault();
        Require(replacement?.NewBlock != null, "The edited paragraph becomes a pending replacement");
        Capture(_main, "text-paragraph-edited");

        var saved = Path.Combine(_output, "text-form-saved.pdf");
        await _services.SaveService.SaveAsAsync(doc.Document, saved, keepBackup: false, CancellationToken.None);
        await _main.ViewModel.OpenFilesAsync(new[] { saved });
        var reopened = _main.ViewModel.ActiveDocument ?? throw new InvalidOperationException("Saved form did not open");
        await CurrentPageAsync(reopened, "The tab shows the saved form after Save As");
        await using (var check = await _services.Engine.OpenAsync(saved, null, CancellationToken.None))
        {
            var text = System.Text.RegularExpressions.Regex.Replace(
                await check.GetPageTextAsync(0, CancellationToken.None), @"\s+", " ");
            foreach (var expected in new[] { "Cell one", "Cell two", "Captain", "(edited)" })
                Require(text.Contains(expected, StringComparison.Ordinal), "The saved form holds: " + expected);
            Require(System.Text.RegularExpressions.Regex.Matches(text, "with a second line").Count == 1,
                "The old paragraph is gone from the file, only its block remains");
        }
        var reopenedPage = await CurrentPageAsync(reopened, "The saved form's page is current");
        await reopened.EnsureStoredTextBlocksAsync(reopenedPage);
        var newBlock = replacement!.NewBlock!;
        Require(await reopened.EditTextBlockAsync(reopenedPage, newBlock.XPt + 4, newBlock.YPt + 4),
            "The edited paragraph opens again as a block");
        Require(reopened.ActiveTextEdit?.StoredId != null &&
                reopened.ActiveTextBlock!.Block.Paragraphs[0].Text.EndsWith("(edited)", StringComparison.Ordinal),
            "After saving, the paragraph is our block with the edited text");
        reopened.CommitTextBlock();
        if (reopened.IsTextTool) reopened.ToggleTextTool();
        Require(!reopened.IsDirty, "Opening a block without changes leaves the form tab saved");
    }

    /// <summary>
    /// Первая страница вкладки, когда она уже собрана из текущего основного
    /// файла документа: после «Сохранить как» источник получает новый Id, и
    /// страницы пересобираются не сразу.
    /// </summary>
    private static async Task<PageViewModel> CurrentPageAsync(DocumentViewModel doc, string description)
    {
        await WaitUntilAsync(() => doc.Pages.Count > 0 &&
            doc.Pages[0].PageRef.SourceId == doc.Document.PrimarySourceId &&
            doc.Document.Handles.ContainsKey(doc.Pages[0].PageRef.SourceId), description);
        return doc.Pages[0];
    }

    /// <summary>Бланк: таблица 3 × 2 из линий, строка «Name: ____» линией и абзац из двух строк.</summary>
    private static byte[] FormFixture()
    {
        var content = new System.Text.StringBuilder("0.8 w ");
        foreach (var y in new[] { 700, 680, 660 }) content.Append($"72 {y} m 372 {y} l S ");
        foreach (var x in new[] { 72, 172, 272, 372 }) content.Append($"{x} 660 m {x} 700 l S ");
        content.Append("BT /F1 11 Tf 72 600 Td (Name:) Tj ET 110 598 m 300 598 l S ");
        content.Append("BT /F1 12 Tf 72 520 Td (Existing paragraph to edit in place) Tj ET ");
        content.Append("BT /F1 12 Tf 72 506 Td (with a second line of text) Tj ET");
        var stream = content.ToString();
        var objects = new[]
        {
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {stream.Length} >>\nstream\n{stream}\nendstream",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
        };
        var pdf = new System.Text.StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(pdf.Length);
            pdf.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var xref = pdf.Length;
        pdf.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) pdf.Append($"{offset:D10} 00000 n \n");
        pdf.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return System.Text.Encoding.ASCII.GetBytes(pdf.ToString());
    }

    /// <summary>Редактор блока — отдельное окно поверх страницы: ищется среди всех окон по AutomationId.</summary>
    private static async Task<FrameworkElement> FindTextEditorAsync(string description)
    {
        FrameworkElement? found = null;
        for (var i = 0; i < 100 && found == null; i++)
        {
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Input);
            found = PresentationSource.CurrentSources.OfType<System.Windows.Interop.HwndSource>()
                .Where(source => source.RootVisual != null)
                .SelectMany(source => Descendants(source.RootVisual))
                .OfType<FrameworkElement>()
                .FirstOrDefault(e => e.IsVisible && System.Windows.Automation.AutomationProperties.GetAutomationId(e) == "TextBlockEditor");
            if (found == null) await Task.Delay(50);
        }
        Require(found != null, description);
        return found!;
    }

    /// <summary>
    /// Набор тем же путём, что и с клавиатуры без IME (событие TextInput у
    /// курсора); результат читается через UI Automation, как его прочтёт диктор.
    /// </summary>
    private static void Type(FrameworkElement editor, string text)
    {
        editor.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice,
            new TextComposition(InputManager.Current, editor, text))
        {
            RoutedEvent = TextCompositionManager.TextInputEvent,
        });
        var peer = System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(editor);
        var value = (System.Windows.Automation.Provider.IValueProvider)peer.GetPattern(
            System.Windows.Automation.Peers.PatternInterface.Value);
        Require(value.Value.EndsWith(text, StringComparison.Ordinal), "Typed text reaches the block: " + text);
    }

    /// <summary>
    /// Окно самой малой ширины (или маленький экран): все кнопки и поля каждой
    /// группы инструментов видны целиком — ряд переносится, а не уходит за
    /// правый край. Проверяется с самыми широкими наборами: рисование с
    /// палитрой и толщинами, «Текст» с отметками ✓ ✗ ●.
    /// </summary>
    private static async Task VerifyToolBarFitsNarrowWindowAsync()
    {
        var (width, height, state) = (_main.Width, _main.Height, _main.WindowState);
        _main.WindowState = WindowState.Normal;
        _main.Width = _main.MinWidth;
        _main.Height = _main.MinHeight;
        var bar = (FrameworkElement)_main.FindName("ToolGroupBar");
        var root = (FrameworkElement)_main.Content;
        try
        {
            foreach (var group in new[] { "Pages", "Comment", "Edit", "Measure", "Protect" })
            {
                await _main.ViewModel.SelectToolGroupCommand.ExecuteAsync(group);
                if (group == "Comment") _document.SelectDrawTool(DocumentViewModel.DrawTool.Pencil);
                if (group == "Edit" && !_document.IsTextTool) _document.ToggleTextTool();
                await Task.Delay(120);
                _main.UpdateLayout();
                await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                Require(Descendants(bar).OfType<ButtonBase>().Any(b => b.IsVisible), $"The {group} tools are shown");

                var outside = Descendants(bar).OfType<Control>()
                    .Where(c => c.IsVisible && c is ButtonBase or ComboBox or TextBox or CheckBox or Slider)
                    .Select(c => (Control: c, Bounds: c.TransformToAncestor(root).TransformBounds(new Rect(c.RenderSize))))
                    .Where(x => x.Bounds.Left < -0.5 || x.Bounds.Right > root.ActualWidth + 0.5)
                    .Select(x => System.Windows.Automation.AutomationProperties.GetName(x.Control) is { Length: > 0 } name
                        ? name : x.Control.GetType().Name)
                    .ToList();
                Capture(_main, "narrow-" + group.ToLowerInvariant());
                Require(outside.Count == 0, $"Every {group} tool fits a window of the smallest width" +
                    (outside.Count == 0 ? "" : ": cut off — " + string.Join(", ", outside)));

                if (group == "Comment") _document.SelectDrawTool(DocumentViewModel.DrawTool.None);
                if (group == "Edit" && _document.IsTextTool) _document.ToggleTextTool();
            }
        }
        finally
        {
            _main.ViewModel.ActiveToolGroup = MainViewModel.ToolGroup.None;
            _main.Width = width;
            _main.Height = height;
            _main.WindowState = state;
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// Верхняя быстрая панель с подписями («Оптимизация документа…» и др.) не
    /// уходит за край окна ни при какой ширине и ни при каком составе: где
    /// подписи не помещаются, остаются значки. И подписи возвращаются, когда
    /// места хватает. Проверяется перебором ширин с шагом в несколько точек —
    /// прикидка ширины по тексту ошибалась именно у самой границы.
    /// </summary>
    private static async Task VerifyQuickPanelFitsAsync()
    {
        var scroll = (ScrollViewer)_main.FindName("QuickPanelScroll");
        var items = _main.ViewModel.QuickPanel.Items;
        var original = items.ToList();
        var (width, height, state) = (_main.Width, _main.Height, _main.WindowState);
        var widest = Math.Min(SystemParameters.WorkArea.Width, 1600);
        var cut = new List<string>();
        var labelled = false;
        _main.WindowState = WindowState.Normal;
        // Рамка окна в Windows (8 точек с каждой стороны) шире, чем в Wine:
        // при той же ширине окна там меньше места внутри. Перебор начинается
        // с ширины, на которой место внутри то же, что у самого узкого окна
        // Windows, — иначе под Wine не видно нехватки в пару точек.
        await _main.Dispatcher.InvokeAsync(() => _main.UpdateLayout(), DispatcherPriority.Background);
        var frame = _main.ActualWidth - ((FrameworkElement)_main.Content).ActualWidth;
        var minWidth = _main.MinWidth;
        var narrowest = minWidth - Math.Max(0, 16 - frame);
        _main.MinWidth = narrowest;
        try
        {
            for (var keep = original.Count; keep >= 3; keep--)
            {
                while (items.Count > keep) items.RemoveAt(items.Count - 1);
                for (var w = narrowest; w <= widest; w += 6)
                {
                    _main.Width = w;
                    for (var pass = 0; pass < 3; pass++)
                        await _main.Dispatcher.InvokeAsync(() => _main.UpdateLayout(), DispatcherPriority.Background);
                    if (scroll.ScrollableWidth > 0.5)
                        cut.Add($"{keep} items at {w:0} wide ({(_main.ShowResponsiveQuickPanelLabels ? "labels" : "icons")}, {scroll.ScrollableWidth:0} px hidden)");
                    labelled |= _main.ShowResponsiveQuickPanelLabels;
                }
            }
        }
        finally
        {
            items.Clear();
            foreach (var item in original) items.Add(item);
            _main.MinWidth = minWidth;
            _main.Width = width;
            _main.Height = height;
            _main.WindowState = state;
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        Require(cut.Count == 0, "Quick panel buttons never go past the window edge" +
            (cut.Count == 0 ? "" : ": " + string.Join("; ", cut.Take(6))));
        Require(labelled, "Quick panel labels come back where they fit");
    }

    /// <summary>
    /// Файл, открытый из Проводника, пока окно свёрнуто, разворачивает окно — в
    /// прежнее состояние: развёрнутое на весь экран возвращается развёрнутым.
    /// </summary>
    private static async Task VerifyMinimizedWindowComesBackAsync()
    {
        var state = _main.WindowState;
        try
        {
            _main.WindowState = WindowState.Maximized;
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            _main.WindowState = WindowState.Minimized;
            await WaitUntilAsync(() => _main.WindowState == WindowState.Minimized, "The window is minimized");

            WindowManager.BringToFront(_main);

            await WaitUntilAsync(() => _main.WindowState == WindowState.Maximized,
                "A file handed over while minimized brings the window back maximized as it was");
        }
        finally
        {
            _main.WindowState = state;
            await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// Окно, открытое развёрнутым на маленьком экране (главное окно так
    /// открывается, если не помещается), после «Восстановить» обязано
    /// ужиматься до экрана: минимум больше рабочей области оставил бы кнопки
    /// за краем.
    /// </summary>
    private static async Task VerifyMaximizedWindowMinimumsFitAsync()
    {
        var work = SystemParameters.WorkArea;
        var window = new Window
        {
            Owner = _main,
            Width = 400,
            Height = 300,
            MinWidth = work.Width + 500,
            MinHeight = work.Height + 500,
            WindowState = WindowState.Maximized,
            ShowInTaskbar = false,
        };
        // WPF поднимает Loaded только там, где на него подписан хоть один
        // экземпляр; окна программы с содержимым его получают (большие диалоги
        // вписываются), а у пустого окна не сработал бы и обработчик класса —
        // при том что IsLoaded у него сразу true.
        var loaded = false;
        window.Loaded += (_, _) => loaded = true;
        try
        {
            window.Show();
            await WaitUntilAsync(() => loaded, "The maximized test window raises Loaded");
            Require(window.MinWidth <= work.Width && window.MinHeight <= work.Height,
                $"A maximized window's minimum size fits the screen ({window.MinWidth:0}x{window.MinHeight:0} vs {work.Width:0}x{work.Height:0})");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>
    /// Главное окно сразу после запуска: на маленьком экране оно открывается
    /// развёрнутым, и размер «после Восстановить» обязан помещаться на экран,
    /// как и минимум, — иначе восстановленное окно уходит за края.
    /// </summary>
    private static void VerifyMainWindowFitsScreen()
    {
        var work = SystemParameters.WorkArea;
        var bounds = _main.WindowState == WindowState.Normal
            ? new Rect(_main.Left, _main.Top, _main.ActualWidth, _main.ActualHeight)
            : _main.RestoreBounds;
        Require(bounds.Width <= work.Width + 0.5 && bounds.Height <= work.Height + 0.5,
            $"The main window's restored size fits the screen ({bounds.Width:0}x{bounds.Height:0} vs {work.Width:0}x{work.Height:0})");
        Require(_main.MinWidth <= work.Width && _main.MinHeight <= work.Height,
            $"The main window's minimum size fits the screen ({_main.MinWidth:0}x{_main.MinHeight:0})");
    }

    private static async Task InspectReaderToolsAsync()
    {
        _document.CurrentPageNumber = 1;
        foreach (var group in new[] { "Comment", "Edit", "Measure", "Protect" })
        {
            await _main.ViewModel.SelectToolGroupCommand.ExecuteAsync(group);
            await Task.Delay(120);
            Capture(_main, "main-" + group.ToLowerInvariant());
        }
        _main.ViewModel.ActiveToolGroup = MainViewModel.ToolGroup.None;
        _document.StopMeasurement();
        _document.IsFindVisible = true;
        _document.FindQuery = "NexusPDF";
        await _document.RunSearchAsync();
        Capture(_main, "main-search");
        _document.FindQuery = "";
        _document.IsFindVisible = false;

        _document.Document.Session.Apply(new AddOverlayOperation(0, new NoteAnnotationDraft(40, 90, "Заметка для проверки", "NexusPDF")));
        await _document.ToggleCommentsCommand.ExecuteAsync(null);
        await WaitForReaderAsync();
        Capture(_main, "main-comments-panel");
        _document.IsCommentsVisible = false;
        _document.Document.Session.Undo();

        var text = new TextOverlay("Текст для правки", 60, 410, 24, 0xFF000000, 0);
        _document.Document.Session.Apply(new AddOverlayOperation(0, text));
        var box = OverlayGeometry.BoundsOf(text)!.Value;
        Require(_document.SelectObjectAt(_document.Pages[0], box.XPt + box.WidthPt / 2, box.YPt + box.HeightPt / 2),
            "Added text can be selected and its properties inspected");
        await CheckPropertiesAsync("ObjectProperties");
        await WaitForReaderAsync();
        Capture(_main, "main-object-properties");
        _document.SelectedText = "NexusPDF";
        await CheckPropertiesAsync("ObjectProperties");
        _document.ClearObjectSelection();
        Require(_document.StatusText != Loc.Get("UxObjectSelected"), "Clearing an object removes its stale status hint");
        await CheckPropertiesAsync("TextProperties");
        Capture(_main, "main-text-properties");
        _document.ClearTextSelection();
        await CheckPropertiesAsync("PageProperties");
        _document.Document.Session.Undo();

        _main.ViewModel.Panels = _main.ViewModel.Panels with { Tools = true, Properties = false };
        foreach (var group in _main.ViewModel.Tools.Groups) group.IsExpanded = true;
        _main.UpdateLayout();
        var items = Descendants(_main).OfType<ItemsControl>().First(c => ReferenceEquals(c.ItemsSource, _main.ViewModel.Tools.Groups));
        DependencyObject parent = items;
        while (parent is not ScrollViewer) parent = VisualTreeHelper.GetParent(parent);
        var scroll = (ScrollViewer)parent;
        await WaitForReaderAsync();
        var frame = 1;
        for (var offset = 0.0; offset <= scroll.ScrollableHeight + 1; offset += Math.Max(100, scroll.ViewportHeight - 50))
        {
            scroll.ScrollToVerticalOffset(offset);
            await Task.Delay(80);
            Capture(_main, "main-all-tools-" + frame++);
        }
        scroll.ScrollToBottom();
        await Task.Delay(80);
        Capture(_main, "main-all-tools-last");
        foreach (var group in _main.ViewModel.Tools.Groups) group.IsExpanded = false;
        _main.ViewModel.Panels = PanelLayout.Default;

        var fixture = NexusPdf.PdfEngineTests.PdfFixture.WriteFormTrioToTemp("form-fixture.pdf");
        var formPath = Path.Combine(_output, "form-fixture.pdf");
        File.Copy(fixture, formPath);
        Directory.Delete(Path.GetDirectoryName(fixture)!, recursive: true);
        await _main.ViewModel.OpenFilesAsync(new[] { formPath });
        var form = _main.ViewModel.ActiveDocument!;
        await form.DetectFormsAsync();
        await ClickFormsButtonAsync("FormsRailButton");
        Require(form.IsFormMode && _main.ViewModel.IsGroupForms,
            "One click on Forms immediately enables actual AcroForm fields");
        _main.UpdateLayout();
        var done = (Button)_main.FindName("FormsDoneButton");
        var bounds = done.TransformToAncestor(_main).TransformBounds(new Rect(done.RenderSize));
        Require(done.IsVisible && bounds.Right <= _main.ActualWidth && bounds.Left >= 0,
            "The short form hint keeps Done visible within the window");
        await WaitForReaderAsync();
        Capture(_main, "main-forms-one-click");
        await form.FormClickAsync(form.Pages[0], 200, 72, 1);
        foreach (var character in "FORM VALUE") await form.FormCharAsync(character, 1);
        await form.FormKeyAsync(0x09, 1);
        foreach (var character in "NEXT") await form.FormCharAsync(character, 1);
        await form.FormKeyAsync(0x09, 1, shift: true);
        await form.FormKeyAsync(0x23, 1);
        await form.FormCharAsync('!', 1);
        await form.ReleaseFormFieldAsync(1);
        await WaitUntilAsync(() => form.CurrentPageTextInfo == Loc.F("PropFormFields", 3),
            "A form page is described as fields rather than a scan");
        await WaitForReaderAsync();
        Capture(_main, "main-filled-form");
        // The form session commits the edit buffer when focus leaves the field. Check
        // committed values without interrupting the actual Tab/Shift+Tab flow.
        var typedFields = await form.Document.PrimaryHandle.GetFormFieldValuesAsync(0, CancellationToken.None);
        Results.Add(new { Kind = "form-values", Fields = typedFields.Select(field => new { field.Name, field.Value }).ToArray() });
        Require(typedFields.Any(field => field.Name == "text2" && field.Value == "NEXT"), "Tab moves input to the next PDF field");
        Require(typedFields.Any(field => field.Name == "text1" && field.Value == "FORM VALUE!"), "Shift+Tab returns input to the previous PDF field");
        await ClickFormsButtonAsync("FormsDoneButton");
        Require(!form.IsFormMode && !_main.ViewModel.IsGroupForms && form.IsDirty,
            "Done exits filling and keeps edited field values unsaved until Save");
        await WaitForReaderAsync();
        Capture(_main, "main-forms-done");
        await _main.ViewModel.SaveCommand.ExecuteAsync(null);
        Require(!form.IsDirty, "Saving the filled form clears its unsaved state");
        await using var saved = await _services.Engine.OpenAsync(formPath, null, CancellationToken.None);
        var savedFields = await saved.GetFormFieldValuesAsync(0, CancellationToken.None);
        Require(savedFields.Any(field => field.Name == "text1" && field.Value == "FORM VALUE!") &&
            savedFields.Any(field => field.Name == "text2" && field.Value == "NEXT"),
            "Both filled fields retain their values after exiting and reopening the saved file");
        await form.DetectFormsAsync();
        await form.FillFieldAtAsync(form.Pages[0], 200, 72, 1);
        Require(form.IsFormMode && form.HasActiveFormPage && !_main.ViewModel.IsGroupForms && !form.IsDirty,
            "Clicking a field in the reader enables filling without a toolbar step or false unsaved state");
        await form.EscapeFormAsync(1);
        Require(form.IsFormMode && !form.HasActiveFormPage, "First Escape releases the field without disabling filling");
        await form.EscapeFormAsync(1);
        Require(!form.IsFormMode, "Second Escape exits filling");
        form.IsBusy = true;
        await ClickFormsButtonAsync("FormsRailButton");
        Require(!form.IsFormMode && !_main.ViewModel.IsGroupForms, "A busy document cannot enter filling or show a misleading Forms toolbar");
        form.IsBusy = false;

        // An editable list: the click places the caret and shows the items as hints;
        // the user's own text is kept.
        var comboFixture = NexusPdf.PdfEngineTests.PdfFixture.WriteComboFieldToTemp("combo.pdf", "city", editable: true, "One", "Two");
        var comboPath = Path.Combine(_output, "editable-combo.pdf");
        File.Copy(comboFixture, comboPath, overwrite: true);
        Directory.Delete(Path.GetDirectoryName(comboFixture)!, recursive: true);
        await _main.ViewModel.OpenFilesAsync(new[] { comboPath });
        var comboForm = _main.ViewModel.ActiveDocument!;
        await comboForm.DetectFormsAsync();
        DocumentViewModel.FormComboRequest? shownCombo = null;
        comboForm.FormComboRequested += (_, request) => shownCombo = request;
        await comboForm.FillFieldAtAsync(comboForm.Pages[0], 250, 172, 1);
        Require(shownCombo is { Combo.IsEditable: true } && comboForm.HasActiveFormPage,
            "Clicking an editable list shows its items and places the caret in it");
        await WaitForReaderAsync();
        Capture(_main, "main-editable-combo");
        foreach (var character in "Riga") await comboForm.FormCharAsync(character, 1);
        await comboForm.ReleaseFormFieldAsync(1);
        var comboValues = await comboForm.Document.PrimaryHandle.GetFormFieldValuesAsync(0, CancellationToken.None);
        Require(comboValues.Any(field => field.Name == "city" && field.Value == "Riga"),
            "An editable list takes the user's own text, not only its items");
        Require(comboForm.IsDirty, "Typing into an editable list marks the form as changed");
        await comboForm.EscapeFormAsync(1);
        Require(!comboForm.IsFormMode, "Escape after releasing the list exits filling");
        await _main.ViewModel.SaveCommand.ExecuteAsync(null);
        Require(!comboForm.IsDirty, "Saving the edited list clears its unsaved state");
        await using (var savedCombo = await _services.Engine.OpenAsync(comboPath, null, CancellationToken.None))
        {
            Require((await savedCombo.GetFormFieldValuesAsync(0, CancellationToken.None))
                .Any(field => field.Name == "city" && field.Value == "Riga"), "The typed list value is in the saved file");
        }
        _main.ViewModel.ActiveDocument = _document;
    }

    private static async Task ClickFormsButtonAsync(string name)
    {
        var button = (System.Windows.Controls.Primitives.ButtonBase)_main.FindName(name);
        _main.UpdateLayout();
        Require(button.IsVisible && button.IsEnabled, name + " is available as an actual WPF action");
        typeof(System.Windows.Controls.Primitives.ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(button, null);
        await (_main.ViewModel.SelectToolGroupCommand.ExecutionTask ?? Task.CompletedTask);
        await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
    }

    private static async Task CheckPropertiesAsync(string expected)
    {
        await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.DataBind);
        _main.UpdateLayout();
        foreach (var name in new[] { "ObjectProperties", "TextProperties", "PageProperties" })
        {
            var panel = Descendants(_main).OfType<FrameworkElement>().Single(e => e.Name == name && ReferenceEquals(e.DataContext, _document));
            Require(panel.IsVisible == (name == expected), expected + " displays without overlap from " + name);
        }
    }

    private static async Task WaitForReaderAsync()
    {
        await Task.Delay(250);
        var document = _main.ViewModel.ActiveDocument!;
        var page = document.Pages[Math.Clamp(document.CurrentPageNumber - 1, 0, document.Pages.Count - 1)];
        await WaitUntilAsync(() => page.Image != null && !page.IsRendering, "Reader finishes rendering before visual inspection");
        _main.UpdateLayout();
    }

    private static async Task VerifyPageRenderingAsync()
    {
        _document.GoToPage(1);
        await WaitUntilAsync(() => _document.CurrentPageNumber == 1, "Rendering regression starts on the first visible page");
        await WaitForVisiblePageAsync("Initial page renders automatically");
        Capture(_main, "render-before-edit");
        var original = _document.Pages.ToArray();
        var initialImage = original[0].Image;

        _document.Document.Session.Apply(new AddOverlayOperation(0, new NoteAnnotationDraft(40, 90, "Render regression", "NexusPDF")));
        await WaitForVisiblePageAsync("A note renders automatically after replacing the visible page model");
        Require(!ReferenceEquals(_document.Pages[0].Image, initialImage) &&
            ReferenceEquals(_document.Pages[1], original[1]) && ReferenceEquals(_document.Pages[2], original[2]),
            "Editing refreshes the affected raster and preserves the other page models");
        Capture(_main, "render-after-note");
        _document.Document.Session.Undo();
        await WaitForVisiblePageAsync("Undoing a note restores the page automatically");

        for (var i = 0; i < 3; i++)
        {
            _document.Document.Session.Apply(new RotatePagesOperation(new[] { 0 }, 1));
            await WaitForVisiblePageAsync("Rotation " + (i + 1) + " renders automatically");
            Require(_document.Pages[0].Image!.PixelWidth > _document.Pages[0].Image!.PixelHeight,
                "A rotated page displays the landscape raster");
            _document.UndoCommand.Execute(null);
            await WaitForVisiblePageAsync("Undo rotation " + (i + 1) + " renders automatically");
            _document.RedoCommand.Execute(null);
            await WaitForVisiblePageAsync("Redo rotation " + (i + 1) + " renders automatically");
            _document.UndoCommand.Execute(null);
            await WaitForVisiblePageAsync("Restoring rotation " + (i + 1) + " renders automatically");
        }

        var text = new TextOverlay("AUTOMATIC RENDER", 60, 300, 24, 0xFF000000, 0);
        _document.Document.Session.Apply(new AddOverlayOperation(0, text));
        await WaitForVisiblePageAsync("Adding text renders automatically");
        var draft = (TextOverlay)_document.Document.Session.Model.Pages[0].OverlayList[0];
        _document.Document.Session.Apply(new ReplaceOverlayOperation(0, draft, draft with { Text = "EDITED RENDER", ColorArgb = 0xFFCC0000 }));
        await WaitForVisiblePageAsync("Editing an existing text overlay renders automatically");
        _document.Document.Session.Apply(new RemoveOverlaysOperation(new[] { 0 }));
        await WaitForVisiblePageAsync("Removing overlays renders automatically");
        _document.UndoCommand.Execute(null);
        await WaitForVisiblePageAsync("Undoing overlay removal renders automatically");
        _document.UndoCommand.Execute(null);
        await WaitForVisiblePageAsync("Undoing text replacement renders automatically");
        _document.UndoCommand.Execute(null);
        await WaitForVisiblePageAsync("Removing added text by Undo renders automatically");
        _document.Document.Session.Apply(new DuplicatePagesOperation(new[] { 0 }));
        await WaitForVisiblePageAsync("Duplicating a page keeps the reader rendered");
        _document.UndoCommand.Execute(null);
        await WaitForVisiblePageAsync("Undoing page duplication keeps the reader rendered");
        _document.Document.Session.Apply(new DeletePagesOperation(new[] { 0 }));
        await WaitForVisiblePageAsync("Deleting the current page renders its replacement");
        _document.UndoCommand.Execute(null);
        await WaitForVisiblePageAsync("Undoing deletion renders the restored page");
        _document.Document.Session.Apply(new MovePagesOperation(new[] { 0 }, 3));
        await WaitForVisiblePageAsync("Moving the current page renders the new visible page");
        _document.UndoCommand.Execute(null);
        await WaitForVisiblePageAsync("Undoing a page move renders automatically");
        Require(!_document.IsDirty && _document.PageCount == 3, "Repeated render checks preserve the original document");
        Capture(_main, "render-after-repeated-actions");

        _document.IsOrganizeMode = true;
        await Task.Delay(200);
        _document.Document.Session.Apply(new AddOverlayOperation(1, new NoteAnnotationDraft(40, 90, "Thumbnail regression", "NexusPDF")));
        await WaitUntilAsync(() => _document.Pages[1].ThumbImage != null, "Editing a page in the organizer refreshes its thumbnail automatically");
        _document.UndoCommand.Execute(null);
        await WaitUntilAsync(() => _document.Pages[1].ThumbImage != null, "Undo refreshes the organizer thumbnail automatically");
        _document.IsOrganizeMode = false;
        await WaitForVisiblePageAsync("Returning from the organizer renders the reader automatically");

        var references = _document.Document.Session.Model.Pages.ToArray();
        _document.Document.Session.Apply(new InsertPagesOperation(3,
            Enumerable.Range(0, 297).Select(i => references[i % references.Length]).ToArray()));
        await WaitForVisiblePageAsync("A bulk insertion preserves rendering of reused page models");
        _document.GoToPage(150);
        await WaitUntilAsync(() => _document.CurrentPageNumber == 150, "Virtualized scrolling reaches page 150");
        await WaitForVisiblePageAsync("A recycled card renders page 150 automatically");
        _document.Document.Session.Apply(new AddOverlayOperation(149, new NoteAnnotationDraft(40, 90, "Page 150 edit", "NexusPDF")));
        await WaitForVisiblePageAsync("Editing page 150 renders automatically in a 300-page document");
        _document.UndoCommand.Execute(null);
        await WaitForVisiblePageAsync("Undo renders page 150 automatically");
        _document.GoToPage(1);
        await WaitUntilAsync(() => _document.CurrentPageNumber == 1, "Virtualized scrolling returns to the first page");
        _document.UndoCommand.Execute(null);
        await WaitForVisiblePageAsync("A bulk reset renders reused page models automatically");
        for (var i = 0; i < 8; i++)
        {
            _document.Document.Session.Apply(new RotatePagesOperation(new[] { 0 }, 1));
            _document.UndoCommand.Execute(null);
        }
        await WaitForVisiblePageAsync("A burst of sixteen page changes finishes rendering the final state");
        var zoom = _document.Zoom;
        _document.SetZoom(zoom * 1.2);
        _document.SetZoom(zoom);
        await WaitForVisiblePageAsync("Rapid zoom changes finish rendering the final scale");
        Require(!_document.IsDirty && _document.PageCount == 3, "Bulk, recycled and rapid render checks preserve all original pages");
        Capture(_main, "render-after-300-pages-and-rapid-actions");

        await VerifyRecycledThumbnailAsync();

        // All three calls happen on the same UI turn, before an awaited render
        // can resume: an already-cancelled request must not block a new one.
        var page = new PageViewModel(_document, 0, _document.Document.Session.Model.Pages[0], _document.Document.GetLogicalPageSize(0));
        _document.Cache.RemoveSource(page.PageRef.SourceId);
        page.Attach(_document.DpiScale);
        page.Detach();
        page.Attach(_document.DpiScale);
        await WaitUntilAsync(() => page.Image != null && !page.IsRendering,
            "A page detached and immediately reattached finishes rendering");
        page.Attach(_document.DpiScale);
        page.Detach();
        Require(page.Image != null, "Detaching one presenter keeps the page image used by another presenter");
        page.Detach();
        Require(page.Image == null && !page.IsRendering, "Detaching the last presenter releases its image and rendering state");
        page.CancelAll();
    }

    private static async Task VerifyRecycledThumbnailAsync()
    {
        var pages = Enumerable.Range(0, 3).Select(i => new PageViewModel(_document, i,
            _document.Document.Session.Model.Pages[i], _document.Document.GetLogicalPageSize(i))).ToArray();
        _document.Cache.RemoveSource(pages[0].PageRef.SourceId);
        var host = new Border { DataContext = pages[0] };
        ViewBehaviors.SetRenderThumbnail(host, true);
        var window = new Window { Owner = _main, Width = 180, Height = 240, Content = host, ShowInTaskbar = false };
        try
        {
            window.Show();
            await WaitUntilAsync(() => pages[0].ThumbImage != null, "A thumbnail-only presenter renders on loading");
            host.DataContext = pages[1];
            await WaitUntilAsync(() => pages[1].ThumbImage != null, "A loaded thumbnail-only presenter renders its replacement model");
            Require(pages[1].Image == null, "Thumbnail replacement does not depend on a full-page render request");
            ViewBehaviors.SetRenderThumbnail(host, false);
            host.DataContext = pages[2];
            await Task.Delay(100);
            Require(pages[2].ThumbImage == null, "Disabling thumbnail rendering removes the context listener");
            ViewBehaviors.SetRenderThumbnail(host, true);
            await WaitUntilAsync(() => pages[2].ThumbImage != null, "Enabling thumbnail rendering on an already-loaded presenter renders immediately");
        }
        finally
        {
            window.Close();
            foreach (var page in pages) page.CancelAll();
        }
    }

    private static async Task WaitForVisiblePageAsync(string description)
    {
        await _main.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        _main.UpdateLayout();
        var page = _document.Pages[Math.Clamp(_document.CurrentPageNumber - 1, 0, _document.Pages.Count - 1)];
        // Never call EnsureImage here: doing so hid a missing visual-lifecycle
        // request in the earlier audit while actual users saw "Rendering".
        for (var i = 0; i < 100 && (page.Image == null || page.IsRendering || page.ThumbImage == null); i++)
            await Task.Delay(50);
        if (page.Image == null || page.IsRendering || page.ThumbImage == null)
        {
            Results.Add(new { Kind = "render-state", Description = description, page.LogicalIndex, page.IsRendering,
                HasImage = page.Image != null, HasThumbnail = page.ThumbImage != null,
                IsAttached = typeof(PageViewModel).GetField("_shown", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page),
                VisibleCards = Descendants(_main).OfType<FrameworkElement>().Count(e =>
                    e.IsVisible && ViewBehaviors.GetRenderFullPage(e) && ReferenceEquals(e.DataContext, page)) });
            Capture(_main, "render-regression-failure");
        }
        Require(page.Image != null && !page.IsRendering && page.ThumbImage != null, description);
        var bitmap = page.Image!;
        var expected = await _document.Document.RenderLogicalPageAsync(page.LogicalIndex, bitmap.PixelWidth, bitmap.PixelHeight, CancellationToken.None);
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        Require(expected.Stride == bitmap.PixelWidth * 4 && pixels.AsSpan().SequenceEqual(expected.Bgra),
            description + ": the displayed pixels match the current PDF contents");
    }

    private static void Require(bool condition, string description)
    {
        Results.Add(new { Kind = "check", Description = description, Passed = condition });
        if (!condition) throw new InvalidOperationException(description);
        Console.WriteLine("PASS " + description);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string description)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        Require(condition(), description);
    }

    /// <summary>
    /// Все значки программы — из вшитого шрифта: у каждой константы Icons есть
    /// знак, иначе кнопка покажет пустой квадрат.
    /// </summary>
    private static void VerifyIconFont()
    {
        var face = new GlyphTypeface(new Uri("pack://application:,,,/NexusPdf;component/Assets/Fonts/NexusPdfIcons.ttf"));
        var missing = typeof(NexusPdf.Ux.Icons).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Where(f => f.IsLiteral && f.Name != nameof(NexusPdf.Ux.Icons.FontFamilyName))
            .Where(f => !face.CharacterToGlyphMap.ContainsKey(((string)f.GetRawConstantValue()!)[0]))
            .Select(f => f.Name).ToList();
        Require(missing.Count == 0, "Шрифт значков содержит все значки программы" +
            (missing.Count == 0 ? "" : ": нет " + string.Join(", ", missing)));
        var family = (FontFamily)System.Windows.Application.Current.FindResource("IconFont");
        Require(family.FamilyNames.Values.Concat(new[] { family.Source }).Any(n => n.Contains(NexusPdf.Ux.Icons.FontFamilyName)),
            "Значки берутся из вшитого шрифта «NexusPDF Icons»");
    }

    /// <summary>Меню программы — всплывающее окно; снимается само меню, а не окно под ним.</summary>
    private static async Task CaptureAppMenuAsync(string name)
    {
        var menu = AppMenuFactory.Build(_main.ViewModel);
        menu.PlacementTarget = _main;
        menu.IsOpen = true;
        await Task.Delay(300);
        menu.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(menu.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(menu.ActualHeight));
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(menu);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        using (var stream = File.Create(Path.Combine(_output, name + ".png"))) encoder.Save(stream);
        Require(width > 200 && height > 100, $"Меню программы раскрывается ({width}×{height})");
        menu.IsOpen = false;
        Console.WriteLine("CAPTURE " + name + " " + width + "x" + height);
    }

    private static void Capture(Window window, string name)
    {
        window.UpdateLayout();
        var width = Math.Max(1, (int)Math.Ceiling(window.ActualWidth));
        var height = Math.Max(1, (int)Math.Ceiling(window.ActualHeight));
        var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        target.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(target));
        using (var stream = File.Create(Path.Combine(_output, name + ".png"))) encoder.Save(stream);
        var controls = Descendants(window).OfType<FrameworkElement>().Where(e => e.IsVisible &&
            (e is Button || e is TextBox || e is ComboBox)).Select(e => new
            { Type = e.GetType().Name, e.Name, e.IsEnabled, e.ActualWidth, e.ActualHeight }).ToArray();
        Results.Add(new { Kind = "screenshot", Window = name, Width = width, Height = height, Controls = controls });
        File.WriteAllText(Path.Combine(_output, "audit-progress.json"), JsonSerializer.Serialize(
            new { Results, BindingErrors }, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine("CAPTURE " + name + " " + width + "x" + height);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private sealed class ProbeApp : System.Windows.Application
    {
        protected override void OnStartup(StartupEventArgs e) { }
        protected override void OnExit(ExitEventArgs e) { }
    }

    private sealed class BindingListener : TraceListener
    {
        public override void Write(string? message) { if (!string.IsNullOrWhiteSpace(message)) BindingErrors.Add(message); }
        public override void WriteLine(string? message) => Write(message);
    }
}
