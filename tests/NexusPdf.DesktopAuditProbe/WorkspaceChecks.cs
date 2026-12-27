using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Domain;
using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;

internal static partial class Program
{
    private static async Task AwaitCheck(Func<bool> check, string message, int seconds = 60)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed.TotalSeconds < seconds && !check()) await Task.Delay(100);
        Require(check(), message);
    }

    private static void VerifyLongDocumentScrollBar(ListBox list)
    {
        list.UpdateLayout();
        var bar = Descendants(list).OfType<ScrollBar>().First(b =>
            b.Orientation == Orientation.Vertical && b.IsVisible && b.Maximum > 0);
        var track = (Track)bar.Template.FindName("PART_Track", bar);
        var thumb = track.Thumb;
        var slot = System.Windows.Controls.Primitives.LayoutInformation.GetLayoutSlot(thumb);
        Require(slot.Height >= 35 && slot.Height < track.ActualHeight / 2 &&
                thumb.ActualHeight <= slot.Height + 1,
            list.Name + " has a usable thumb and travel on a 10,000-page document");
        Require(thumb.InputHitTest(new Point(1, thumb.ActualHeight / 2)) != null,
            list.Name + " thumb can be grabbed at its outer edge");
        Require(Math.Abs(track.ValueFromPoint(new Point(track.ActualWidth / 2, 0)) - bar.Minimum) < 0.01 &&
                Math.Abs(track.ValueFromPoint(new Point(track.ActualWidth / 2, track.ActualHeight)) - bar.Maximum) < 0.01,
            list.Name + " scroll track reaches both ends");
    }

    private static async Task ExerciseWorkspaceAsync()
    {
        _services.Settings.AutoVersions = false;
        _document.SetZoom(4);
        await AwaitCheck(() => Descendants(_main).OfType<VisiblePageLayer>().Any(l =>
            l.IsVisible && VisualTreeHelper.GetDrawing(l)?.Children.Count > 0), "Reader draws visible tiles at 400%");
        Require(_document.Pages[0].Image == null || (long)_document.Pages[0].Image!.PixelWidth *
            _document.Pages[0].Image!.PixelHeight <= 1_500_000, "Bounded preview at 400%");
        Capture(_main, "workspace-zoom");
        _document.SetZoom(1);

        int count = 10000;
        var refs = _document.Document.Session.Model.Pages.ToArray();
        var watch = Stopwatch.StartNew();
        _document.Document.Session.Apply(new InsertPagesOperation(3,
            Enumerable.Range(0, count - 3).Select(i => refs[i % refs.Length]).ToArray()));
        _document.IsOrganizeMode = true;
        await AwaitCheck(() => Descendants(_main).OfType<PageGridPanel>().Any(p=>p.IsVisible && p.Children.Count > 0),
            "Organizer displays a 10,000-page composition");
        var panel = Descendants(_main).OfType<PageGridPanel>().First(p=>p.IsVisible);
        var list = (ListBox)ItemsControl.GetItemsOwner(panel);
        VerifyLongDocumentScrollBar(list);
        Require(panel.Children.Count < 120, "Only visible rows have containers");
        list.ScrollIntoView(list.Items[count-1]);
        await AwaitCheck(() => list.ItemContainerGenerator.ContainerFromIndex(count-1) != null,
            "Last page reachable in virtualized organizer");
        Require(list.ItemContainerGenerator.ContainerFromIndex(0) == null, "Old containers released");
        Require(panel.Children.Count < 120, "Jump to end stays virtualized");
        Results.Add(new {Kind="performance", Pages=count, Cards=panel.Children.Count, Ms=watch.Elapsed.TotalMilliseconds,
            WorkingSet=Process.GetCurrentProcess().WorkingSet64, Tier=RenderCapability.Tier >> 16});
        await AwaitCheck(() => _document.Pages.Skip(count - 10).All(p => p.ThumbImage != null),
            "Final ten thumbnails finish painting after a jump");
        await Task.Delay(200);
        Capture(_main, "workspace-grid");
        _document.GoToPage(1);
        await AwaitCheck(() => list.ItemContainerGenerator.ContainerFromIndex(0) != null,
            "Return to the beginning after a jump");
        _document.GoToPage(count);
        await AwaitCheck(() => list.ItemContainerGenerator.ContainerFromIndex(count - 1) != null,
            "Page command reaches the last row");
        _document.IsOrganizeMode = false;
        await AwaitCheck(() => Descendants(_main).OfType<ListBox>().Any(l =>
            l.IsVisible && l.Name == "PagesList" && l.Items.Count == count), "Return to the long document");
        VerifyLongDocumentScrollBar(Descendants(_main).OfType<ListBox>().First(l => l.IsVisible && l.Name == "PagesList"));
        _document.Document.Session.Undo();
        Require(_document.PageCount == 3 && !_document.IsDirty, "Large composition undoes");

        var win = new WorkspaceWindow(_main.ViewModel) { Owner = _main };
        win.Show();
        await Task.Delay(500);
        Capture(win, "workspace-queue");
        T Find<T>(string name) where T : FrameworkElement => (T)win.FindName(name);
        void Invoke(string name) => Find<Button>(name).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        async Task Finish(string what)
        {
            await AwaitCheck(() => !win.IsWorking, what + " returns", 150);
            string status = Find<TextBlock>("Status").Text;
            Require(status == NexusPdf.App.Desktop.Localization.Loc.Get("WsDone"), what + " · " + status);
        }

        var output = Path.Combine(_output, "batch-" + Guid.NewGuid().ToString("N"));
        Find<TextBox>("Output").Text = output;
        Find<CheckBox>("Inspect").IsChecked = true;
        Invoke("ActionButton");
        await Finish("Remote worker");
        Require(File.Exists(Path.Combine(output,"fixture.pdf")), "Batch made a copy");
        win.SelectTab(1);
        Require(Find<ListBox>("Results").Items.Count == 0, "Archive opens without processing events");
        Find<TextBox>("Folder").Text = output;
        Invoke("IndexButton");
        await Finish("Local index");
        Find<TextBox>("Query").Text = "NexusPDF";
        Invoke("ActionButton");
        await Finish("Search");
        Require(Find<ListBox>("Results").Items.Count == 4, "Three page hits and summary");
        void CheckArchiveInput()
        {
            win.UpdateLayout();
            var card = Find<Border>("SearchPanel");
            var query = Find<TextBox>("Query");
            var bounds = query.TransformToAncestor(card).TransformBounds(new Rect(query.RenderSize));
            Require(query.Text == "NexusPDF" && query.IsEnabled && FitsWindow(win, query) &&
                bounds.Top >= card.Padding.Top - 1 && bounds.Bottom <= card.ActualHeight - card.Padding.Bottom + 1 &&
                bounds.Left >= 0 && bounds.Right <= card.ActualWidth + 1 && query.ActualHeight >= query.MinHeight - 1,
                "Archive query stays fully readable and editable after results appear");
        }
        CheckArchiveInput();
        Capture(win, "workspace-search");
        var originalSize = (win.Width, win.Height);
        try
        {
            win.Width = win.MinWidth;
            win.Height = win.MinHeight;
            await win.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            CheckArchiveInput();
            Capture(win, "workspace-search-small");
        }
        finally
        {
            win.Width = originalSize.Width;
            win.Height = originalSize.Height;
        }

        win.SelectTab(2);
        Require(!Find<ListBox>("Results").IsVisible, "No unrelated results in history");
        await Task.Delay(350);
        _document.Document.Session.Apply(new AddOverlayOperation(0, new NoteAnnotationDraft(40,90,"Snapshot","NexusPDF")));
        var before = LocalVersions.List().Select(v=>v.Path).ToHashSet();
        _services.Settings.AutoVersions = true;
        await AwaitCheck(() => !_document.IsBusy && LocalVersions.List().Any(v => v.Automatic && !before.Contains(v.Path)),
            "Idle timer captured an edited PDF");
        _services.Settings.AutoVersions = false;
        var automatic = LocalVersions.List().First(v => v.Automatic && !before.Contains(v.Path));
        Require(_document.IsDirty, "Idle capture preserves unsaved state");
        File.Delete(automatic.Path);
        Invoke("SnapshotButton");
        await Finish("Version snapshot");
        Require(_document.IsDirty, "Snapshot preserves unsaved state");
        var version = LocalVersions.List().First(v=>!before.Contains(v.Path));
        Capture(win, "workspace-versions");
        var restored = Path.Combine(_output, "restored-" + Guid.NewGuid().ToString("N") + ".pdf");
        LocalVersions.Restore(version, restored);
        await using (var doc = await _services.Engine.OpenAsync(restored, null, default))
        {
            Require(doc.Info.PageCount == 3, "Snapshot restores a new readable file");
            Require((await doc.GetAnnotationsAsync(0, default)).Any(a => a.Contents == "Snapshot"),
                "Recovered note matches the unsaved edit");
        }
        try
        {
            LocalVersions.Restore(version, restored);
            Require(false, "Restore must refuse to overwrite a file");
        }
        catch (IOException) { Require(File.Exists(restored), "Restore leaves existing files intact"); }
        File.Delete(version.Path);
        _document.Document.Session.Undo();
        Require(!_document.IsDirty, "Snapshot did not consume undo");
        ThemeManager.Apply("dark");
        win.SelectTab(0);
        Require(Find<ListBox>("Results").Items.Count == 1, "Processing report survives tab changes");
        await Task.Delay(300);
        Capture(win, "workspace-dark");
        win.Close();
        ThemeManager.Apply("light");
        await CheckReaderTools();
    }

    private static async Task CheckReaderTools()
    {
        static T Control<T>(Window w, string key) where T : FrameworkElement => (T)w.FindName(key);
        static void ClickButton(Window w, string name) =>
            Control<Button>(w, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var pad = new InkPadDialog { Owner = _main };
        pad.Show();
        var canvas = Control<InkCanvas>(pad, "Pad");
        var line = new System.Windows.Input.StylusPointCollection(new[]
        {
            new Point(70,100), new Point(140,145), new Point(250,40), new Point(327,136), new Point(450,56)
        });
        canvas.Strokes.Add(new System.Windows.Ink.Stroke(line, canvas.DefaultDrawingAttributes.Clone()));
        var ink = ImageLoader.FromBytes(InkPadDialog.Encode(canvas.Strokes));
        Require(ink.Bgra[3] == 0 && ink.Bgra.Any(p => p > 0), "Pen exports transparent PNG");
        await Task.Delay(160);
        Capture(pad, "draw");
        pad.Close();
        for (int i = 0; i < ink.Bgra.Length; i += 4)
        {
            if (ink.Bgra[i+3] == 0)
                ink.Bgra[i] = ink.Bgra[i+1] = ink.Bgra[i+2] = 233;
            ink.Bgra[i+3] = 255;
        }
        var edit = new ImagePlaceDialog(ink, true, null, 35) { Owner = _main };
        edit.Show();
        await AwaitCheck(() => Control<Image>(edit,"PreviewImage").Source != null, "Signature preview ready", 12);
        Require(Control<ComboBox>(edit, "Layer").SelectedIndex == 1 && Control<CheckBox>(edit,"Cut").IsChecked == true,
            "Signatures default to removing paper and Multiply");
        await Task.Delay(150);
        Capture(edit, "ink");
        var brush = Control<CheckBox>(edit, "BrushMode");
        var radius = Control<Slider>(edit, "Radius");
        var apply = Control<Button>(edit, "Next");
        var original = Control<CheckBox>(edit, "Original");
        Require(brush.IsVisible && !radius.IsVisible && apply.IsEnabled, "Brush starts collapsed on a usable signature");
        Press(brush);
        await AwaitCheck(() => radius.IsVisible && apply.IsEnabled &&
            Control<Image>(edit, "PreviewImage").Cursor == System.Windows.Input.Cursors.Cross, "Brush opens on the untrimmed signature", 12);
        Require(Control<RadioButton>(edit, "Erase").IsChecked == true && !Control<Button>(edit, "StepBack").IsEnabled,
            "Erase mode and empty stroke history");
        Press(Control<RadioButton>(edit, "ReturnInk"));
        radius.Value = 21;
        Require(Control<RadioButton>(edit, "ReturnInk").IsChecked == true && radius.Value == 21,
            "Recovery brush and radius are selectable");
        Capture(edit, "ink-brush");
        Press(original);
        Require(!apply.IsEnabled && Control<Image>(edit, "PreviewImage").Cursor == System.Windows.Input.Cursors.Arrow,
            "Inspection of the source cannot apply or paint the unfiltered image");
        Press(original);
        await AwaitCheck(() => apply.IsEnabled, "Return to filtered signature", 12);
        Press(brush);
        await AwaitCheck(() => !radius.IsVisible && apply.IsEnabled, "Closing brush restores placement mode", 12);
        Capture(edit, "ink-brush-off");
        edit.Close();

        _document.GoToPage(1);
        var s = _document.Document.Session;
        var a = new ImageOverlay(new byte[] { 231,40,30,255 }, 1, 1, 20, 30, 90, 35) { Layer = ImageLayer.Multiply };
        _document.BeginPlacement((_, _, _) => a);
        _document.PlacePendingOverlay(_document.Pages[0], 20, 30);
        Require(_document.ImageSelected, "Placed image remains selected");
        _document.SendObjectBackwardCommand.Execute(null);
        Require(s.Model.Pages[0].OverlayList.OfType<ImageOverlay>().Single().Layer == ImageLayer.BehindPage,
            "Send behind page");
        Require(_document.RepeatSelectedImage(new[]{0,1,2,2}) == 2, "Repeat skips source and duplicates");
        Require(s.Model.Pages.All(p => p.OverlayList.OfType<ImageOverlay>().Any(m => m.Layer == ImageLayer.BehindPage)),
            "Copies preserve the layer");
        s.Undo();
        Require(s.Model.Pages.Skip(1).All(p => p.OverlayList.Count == 0), "One undo removes all copies");
        s.Undo();
        s.Undo();
        Require(!_document.IsDirty, "Ink changes are reversible");

        _document.SetZoom(1.25);
        var marks = new ReadingMarksDialog(_document, _document.FilePath!) { Owner = _main };
        marks.Show();
        Control<TextBox>(marks,"Caption").Text = "NexusPDF";
        ClickButton(marks,"Keep");
        await Task.Delay(250);
        Capture(marks, "marks");
        marks.Close();
        _document.SetZoom(1);
        var reopened = new ReadingMarksDialog(_document, _document.FilePath!) { Owner = _main };
        reopened.Show();
        Require(Control<ListBox>(reopened,"Marks").Items.Count >= 1, "Bookmarks saved for Windows user");
        ClickButton(reopened,"Jump");
        Require(Math.Abs(_document.Zoom-1.25) < .0001, "Personal bookmark restores zoom");
        var cleanup = new ReadingMarksDialog(_document, _document.FilePath!) { Owner = _main };
        cleanup.Show();
        ClickButton(cleanup,"Forget");
        cleanup.Close();

        var area = await NexusPdf.Application.RegionCapture.ReadAsync(_document.Document,0,10,10,408,62,default);
        var dialog = new RegionDialog(area, _services) { Owner = _main };
        dialog.Show();
        Require(Control<Image>(dialog,"Picture").Source != null, "Region preview visible");
        if (_services.OcrEngine.IsAvailable)
        {
            ClickButton(dialog,"ReadButton");
            await AwaitCheck(() => Control<Button>(dialog,"ReadButton").IsEnabled, "Region OCR completed", 90);
            Require(!string.IsNullOrWhiteSpace(Control<TextBox>(dialog,"Recognized").Text), "Text found in selected area");
        }
        await Task.Delay(160);
        Capture(dialog, "region");
        var areaButton = Control<Button>(dialog, "PrintButton");
        Require(areaButton.IsVisible && areaButton.IsEnabled && Control<RadioButton>(dialog, "FitRegion").IsChecked == true,
            "The area preview offers printing with fit-to-sheet selected");
        foreach (var actual in new[] { false, true })
        {
            var choice = Control<RadioButton>(dialog, actual ? "ActualRegion" : "FitRegion");
            choice.IsChecked = true;
            _ = dialog.Dispatcher.InvokeAsync(() => ClickButton(dialog, "PrintButton"));
            await AwaitCheck(() => dialog.OwnedWindows.OfType<PrintCenterDialog>().Any(w => w.IsVisible),
                "A region opens the normal print center");
            var print = dialog.OwnedWindows.OfType<PrintCenterDialog>().Single(w => w.IsVisible);
            string? temporary = null;
            try
            {
                var model = (NexusPdf.App.Desktop.ViewModels.PrintCenterViewModel)print.DataContext;
                await AwaitCheck(() => model.PreviewImage != null && model.Plan?.Sheets.Count == 1,
                    "The region produces a single rendered sheet");
                var placed = model.Plan!.Sheets.Single().Pages.Single();
                var mode = actual ? NexusPdf.Printing.SizeMode.ActualSize : NexusPdf.Printing.SizeMode.Fit;
                Require(model.SizeMode == mode && placed.SourcePageIndex == 0 &&
                        Math.Abs(placed.SourceRectPt.WidthPt - area.WidthPoints) < .01 &&
                        Math.Abs(placed.SourceRectPt.HeightPt - area.HeightPoints) < .01,
                    $"Region print {mode} uses the cropped size, not the original page");
                var printedArea = placed.TargetRectPt.WidthPt * placed.TargetRectPt.HeightPt;
                var originalArea = area.WidthPoints * area.HeightPoints;
                Require(actual ? Math.Abs(printedArea - originalArea) < 1 : printedArea > originalArea,
                    $"Region print {mode} has the requested physical scale");
                temporary = Path.Combine(Path.GetTempPath(), model.DocumentTitle);
                Require(File.Exists(temporary), "The area file exists during preview");
                if (actual) Capture(print, "region-print");
            }
            finally { print.Close(); }
            await AwaitCheck(() => areaButton.IsEnabled && !File.Exists(temporary),
                "Closing print preview removes the area PDF and leaves the source available");
        }
        dialog.Close();

        var before = await _document.Document.RenderLogicalPageAsync(0,450,600,default);
        var probe = CheckClarity();
        OptimizeDocumentDialog.Show(_main, new ScanPreviewPage(before.Bgra,450,600,1),3,null,true,true);
        await probe;
        async Task CheckClarity()
        {
            await Task.Delay(1200);
            var view = Application.Current.Windows.OfType<OptimizeDocumentDialog>().Single();
            try
            {
                Require(Control<CheckBox>(view,"CompressBox").IsChecked == false &&
                    Control<Slider>(view,"SharpnessSlider").Value > 0, "Clarity preset does not compress");
                Control<TextBox>(view,"ScanPages").Text = "1,3";
                Require(Control<TextBlock>(view,"ScopeText").Text ==
                    NexusPdf.App.Desktop.Localization.Loc.Get("IxRangeOnly"), "Selected scan range is explicit");
                view.UpdateLayout();
                Capture(view, "clarity");
            }
            finally { view.Close(); }
        }
        Require(!_document.IsDirty, "Captures and reading marks do not edit the PDF");
    }
}
