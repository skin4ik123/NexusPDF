using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.Services.Ux;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Ux;

internal static partial class Program
{
    private static void Press(ButtonBase control)
    {
        Require(control.IsEnabled && control.IsVisible, $"Enabled control {control.Name} / {AutomationProperties.GetName(control)}");
        typeof(ButtonBase).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(control, null);
    }

    private static bool FitsWindow(Window window, FrameworkElement control)
    {
        var root = (FrameworkElement)window.Content;
        if (!control.IsVisible || control.ActualWidth <= 0 || control.ActualHeight <= 0) return false;
        var box = control.TransformToAncestor(root).TransformBounds(new Rect(control.RenderSize));
        return box.Left >= -1 && box.Top >= -1 && box.Right <= root.ActualWidth + 1 && box.Bottom <= root.ActualHeight + 1;
    }

    private static async Task VerifyLocalizedReadersAsync()
    {
        try
        {
            foreach (var language in new[] { "en", "uk" })
            {
                Loc.Load(language);
                var reader = WindowManager.OpenWindow(_services, null);
                try
                {
                    await reader.ViewModel.OpenFilesAsync([Path.Combine(_output, "fixture-source.pdf")]);
                    await AwaitCheck(() => reader.ViewModel.ActiveDocument?.Pages.FirstOrDefault()?.Image != null,
                        $"Reader paints its own first page in {language}");
                    var tabs = (Button)reader.FindName("TabPicker");
                    Require(Loc.CurrentLanguage == language && Loc.Get("V4Tabs") != "V4Tabs" &&
                        Equals(tabs.ToolTip, Loc.Get("V4Tabs")) && FitsWindow(reader, tabs),
                        $"The {language} tab picker is visible and translated");
                    Require(Descendants(reader).OfType<TextBlock>().Any(t => t.IsVisible && t.Text == Loc.Get("V4Menu")),
                        $"The primary menu is discoverable in {language}");
                    Capture(reader, "main-reader-" + language);
                }
                finally
                {
                    await reader.ViewModel.TryCloseAllAsync();
                    reader.Close();
                    await reader.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                }
            }
        }
        finally { Loc.Load("ru"); }
    }

    private static void VerifyPalettePins()
    {
        var hub = _main.ViewModel.Ux;
        var starting = _main.ViewModel.QuickPanel.Save();
        Exception? failure = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        bool verified = false;
        timer.Tick += (_, _) =>
        {
            if (Application.Current.Windows.OfType<CommandPaletteDialog>().FirstOrDefault() is not { } dialog) return;
            timer.Stop();
            try
            {
                var results = (ListBox)dialog.FindName("ResultList");
                Require(results.Items.Count == hub.Registry.All.Count, "Palette exposes the full registry without truncation");
                var rows = results.Items.Cast<PaletteRow>().ToArray();
                Require(rows.All(r => !string.IsNullOrWhiteSpace(r.Title)), "Every command has a visible name");
                Require(rows.Any(r => r.Id == CommandIds.ToggleFormMode && !r.IsAvailable && r.HasSubtitle),
                    "An ordinary PDF gives a reason why form mode is unavailable");
                var query = (TextBox)dialog.FindName("QueryBox");
                query.Text = Loc.Get("V4CompareView");
                var target = results.Items.Cast<PaletteRow>().Single(r => r.Id == CommandIds.SideBySide);
                results.ScrollIntoView(target);
                dialog.UpdateLayout();
                var pin = Descendants(results).OfType<Button>().Single(b =>
                    ReferenceEquals(b.DataContext, target) && Equals(b.ToolTip, Loc.Get("V4Pin")));
                Press(pin);
                Require(hub.IsPinned(target.Id), "Palette pins a command in the real toolbar");
                Capture(dialog, "workspace-palette-pinned");
                Press(pin);
                Require(!hub.IsPinned(target.Id) && starting.SequenceEqual(_main.ViewModel.QuickPanel.Save()),
                    "Unpin restores the exact original toolbar");
                verified = true;
            }
            catch (Exception ex) { failure = ex; }
            finally { dialog.Close(); }
        };
        timer.Start();
        try { CommandPaletteDialog.Pick(_main, hub, hub.Snapshot()); }
        finally { timer.Stop(); }
        if (failure != null) throw failure;
        Require(verified, "Command palette opened and accepted input");
    }

    private static void VerifyTabBrandIcon()
    {
        static bool IsVector(Drawing drawing) => drawing is GeometryDrawing ||
            drawing is DrawingGroup group && group.Children.All(IsVector);

        var icon = _main.FindName("TabBrandIcon") as Image ?? throw new InvalidOperationException("Missing tab bar logo");
        Require(FitsWindow(_main, icon) && icon.Width == 23 && icon.Height == 23,
            "The tab bar logo is visible in its original 23 DIP slot");
        Require(icon.Source is DrawingImage { Drawing: { } drawing } && IsVector(drawing),
            "The tab bar logo uses vector paths instead of a scaled bitmap");

        // Use the measured icon at the origin, without its offset in the window.
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawImage(icon.Source, new Rect(icon.RenderSize));
        foreach (var percent in new[] { 100, 125, 150, 175, 200 })
        {
            var scale = percent / 100d;
            int width = (int)Math.Ceiling(icon.ActualWidth * scale), height = (int)Math.Ceiling(icon.ActualHeight * scale);
            var bitmap = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(bitmap));
            using (var file = File.Create(Path.Combine(_output, $"tab-logo-{percent}.png"))) png.Save(file);

            var pixels = new byte[width * height * 4];
            bitmap.CopyPixels(pixels, width * 4, 0);
            int blue = 0, paper = 0, edges = 0;
            for (int i = 0; i < pixels.Length; i += 4)
            {
                if (pixels[i + 3] is > 0 and < 255) edges++;
                else if (pixels[i] > pixels[i + 2] + 70) blue++;
                else if (pixels[i + 2] > 220) paper++;
            }
            Require(blue > width * height / 5 && paper > width * height / 10 && edges > 0,
                $"Tab logo at {percent}% contains a blue tile, white page and antialiased outline");
        }
    }

    private static async Task VerifyWorkspaceNavigationAsync()
    {
        VerifyTabBrandIcon();
        var main = _main.ViewModel;
        var hub = main.Ux;
        var contextOnly = new[] { CommandIds.OpenLink, CommandIds.CopyLinkAddress, CommandIds.GoToBookmark };
        Require(main.QuickPanel.Available().Select(c => c.Id).ToHashSet().SetEquals(
            hub.Registry.All.Select(c => c.Id).Except(contextOnly)), "Only context-bound commands are excluded from pinning");
        VerifyPalettePins();
        var (width, height, state, panels) = (_main.Width, _main.Height, _main.WindowState, main.Panels);
        try
        {
            _main.WindowState = WindowState.Normal;
            _main.Width = Math.Max(_main.MinWidth, 910);
            _main.Height = Math.Max(_main.MinHeight, 512);
            main.SelectDock("Tools");
            await AwaitCheck(() => main.ShowDockTabs && main.ShowToolsPanel, "Narrow workspace shows tool tabs");
            foreach (var key in new[] { "Properties", "Comments", "Tools" })
            {
                await Task.Delay(120);
                _main.UpdateLayout();
                var toggle = Descendants(_main).OfType<ToggleButton>().Single(b => b.IsVisible && Equals(b.Tag, key));
                Require(FitsWindow(_main, toggle), key + " tab fits the narrow workspace");
                Press(toggle);
                await AwaitCheck(() => key switch
                {
                    "Tools" => main.ShowToolsPanel,
                    "Properties" => main.ShowPropertyPanel,
                    _ => main.ShowCommentsDock,
                }, "Showing " + key);
                Require(new[] { main.ShowToolsPanel, main.ShowPropertyPanel, main.ShowCommentsDock }.Count(v => v) == 1,
                    "Only one right-hand panel occupies the narrow workspace");
                Capture(_main, "workspace-narrow-" + key);
            }
            if (_document.IsCommentsVisible) main.TogglePanel(UiPanel.Comments);
            main.Panels = PanelLayout.PageOnly;
            var operation = _document.Busy;
            var token = operation.Start(new string('W', 160), canCancel: true, determinate: true);
            try
            {
                operation.Report(.5, new string('D', 200));
                await Task.Delay(100);
                _main.UpdateLayout();
                var cancel = Descendants(_main).OfType<Button>().Single(button =>
                    ReferenceEquals(button.Command, operation.CancelCommand));
                Require(FitsWindow(_main, cancel), "Cancel remains visible with a long status and hidden panels");
                Capture(_main, "workspace-busy-cancel");
                Press(cancel);
                Require(token.IsCancellationRequested, "Cancel reaches the active operation");
            }
            finally { operation.Finish(); }
        }
        finally
        {
            main.Panels = panels;
            _main.Width = width;
            _main.Height = height;
            _main.WindowState = state;
        }

        _document.IsOrganizeMode = true;
        await Task.Delay(180);
        foreach (var page in _document.Pages) page.IsOrganizeSelected = page.PageNumber is 1 or 3;
        Require(hub.Snapshot().SelectedCount == 2, "Toolbar sees the organizer multi-selection");
        hub.Pin(CommandIds.RotateRight);
        try
        {
            await Task.Delay(120);
            var rotate = Descendants((ScrollViewer)_main.FindName("QuickPanelScroll")).OfType<Button>().Single(button =>
                button.DataContext is QuickPanelItem { Id: CommandIds.RotateRight });
            Press(rotate);
            Require(_document.Pages.Select(p => p.RotationDegrees).SequenceEqual(new[] {90, 0, 90}),
                "Pinned rotation changes only pages 1 and 3");
            _document.Document.Session.Undo();
            Require(!_document.IsDirty && _document.Pages.All(p => p.RotationDegrees == 0), "Multi-page rotation undoes in one action");
        }
        finally
        {
            hub.Pin(CommandIds.RotateRight);
            _document.IsOrganizeMode = false;
        }
        await WaitForReaderAsync();
        main.ToggleTwin();
        var twin = _main.OwnedWindows.Cast<Window>().Single(w => w.GetType().Name == "TwinWindow");
        await AwaitCheck(() => ((Image)twin.FindName("Picture")).Source != null, "Second view renders the same session");
        Press((CheckBox)twin.FindName("Link"));
        var first = _document.CurrentPageNumber;
        Press((Button)twin.FindName(first < _document.PageCount ? "Next" : "Prev"));
        await AwaitCheck(() => ((Image)twin.FindName("Picture")).Source != null, "Independent view renders a different page");
        Require(_document.CurrentPageNumber == first && ((TextBox)twin.FindName("PageBox")).Text != first.ToString(),
            "Unlinked view preserves the primary reading position");
        Capture(twin, "workspace-second-view");
        Press((CheckBox)twin.FindName("Link"));
        Require(((TextBox)twin.FindName("PageBox")).Text == first.ToString(), "Relinking follows primary page");
        main.ToggleTwin();
        Require(!twin.IsVisible && !_document.IsDirty, "Closing the second view keeps the primary session clean");
        _document.GoToPage(1);
        await WaitForReaderAsync();
    }
}
