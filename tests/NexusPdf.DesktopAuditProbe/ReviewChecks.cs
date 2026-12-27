using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Export;
using NexusPdf.Pdf.Abstractions;

internal static partial class Program
{
    private static T CreateDialog<T>(params object[] parameters) where T : Window =>
        (T)Activator.CreateInstance(typeof(T), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null, parameters, null)!;

    private static async Task VerifyReviewsAsync()
    {
        static T Control<T>(Window w, string key) where T : FrameworkElement => (T)w.FindName(key);
        var source = Path.Combine(_output, "fixture-source.pdf");
        var path = Path.Combine(_output, "fixture.pdf");
        var status = new CheckCopyDialog(_services.Engine, path, true) { Owner = _main };
        status.Show();
        try
        {
            await AwaitCheck(() => Control<ItemsControl>(status, "Results").Items.Count > 0,
                "Check copy reopens and checks the on-disk PDF");
            Require(Control<TextBlock>(status, "Status").Text == Loc.F("CheckCopyValid", 3),
                "Copy verification reports all three pages");
            status.UpdateLayout();
            Capture(status, "check-copy");
        }
        finally { status.Close(); }

        var columns = new List<ExcelColumnReview> { new(new(0, 0, 2), "Total", "1,234", 1.234, 1234, 8) };
        var workbook = CreateDialog<ExcelReviewDialog>(columns);
        workbook.Owner = _main;
        workbook.Show();
        try
        {
            await Task.Delay(250);
            workbook.UpdateLayout();
            Require(Control<ItemsControl>(workbook, "Rows").Items.Count == 1, "Review one ambiguous Excel column");
            Capture(workbook, "excel-columns");
        }
        finally { workbook.Close(); }

        var changed = Path.Combine(_output, "invoice-after.pdf");
        var initial = Path.Combine(_output, "invoice-before.pdf");
        await using (var handle = await _services.Engine.OpenAsync(source, null, default))
        {
            foreach (var (file, amount) in new[] { (initial, "1280.00"), (changed, "1820.00") })
            {
                var composed = new ComposedPage(handle, 0, 0, new PageOverlay[] {
                    new TextOverlay("Invoice 728   Total " + amount, 24, 34, 16, 0xFF1E293B, 0) });
                await _services.Engine.ComposeAsync([composed], file, default);
            }
        }

        var compare = CreateDialog<CompareDialog>(_services.Engine);
        compare.Owner = _main;
        compare.Show();
        try
        {
            foreach (var (field, button, file) in new[] { ("_firstPath","FirstButton",initial), ("_secondPath","SecondButton",changed) })
            {
                typeof(CompareDialog).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(compare, file);
                Control<Button>(compare, button).Content = Path.GetFileName(file);
            }
            typeof(CompareDialog).GetMethod("UpdateRunAvailability", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(compare, null);
            compare.UpdateLayout();
            Press(Control<Button>(compare, "RunButton"));
            await AwaitCheck(() => Control<Button>(compare, "ValueToggle").IsVisible, "Comparison offers numeric review");
            Press(Control<Button>(compare, "ValueToggle"));
            await AwaitCheck(() => Control<ListBox>(compare, "ValueList").IsVisible, "Open numeric review");
            await AwaitCheck(() => Descendants(Control<ListBox>(compare, "ValueList")).OfType<ComboBox>().Any(),
                "Numeric review renders a decision selector");
            var choices = Descendants(Control<ListBox>(compare, "ValueList")).OfType<ComboBox>().First();
            choices.SelectedIndex = 1;
            await Task.Delay(450);
            Require(choices.SelectedIndex == 1, "Mark a numeric change as checked");
            Capture(compare, "numbers");
        }
        finally { compare.Close(); }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        Exception? error = null;
        timer.Tick += (_, _) =>
        {
            if (Application.Current.Windows.OfType<QualityReview>().FirstOrDefault() is not { } dialog) return;
            if (!dialog.IsVisible || !dialog.IsLoaded || Control<Image>(dialog, "LeftImage").ActualWidth < 1) return;
            timer.Stop();
            try
            {
                var divider = Control<Slider>(dialog, "Divider");
                divider.Value = 35;
                var left = Control<Image>(dialog, "LeftImage");
                var right = Control<Image>(dialog, "RightImage");
                Require(left.Source != null && right.Source != null && left.Clip.Bounds.Width > 0 &&
                    Math.Abs(left.Clip.Bounds.Width - left.ActualWidth * .35) <= 1,
                    "Quality check clips both actual PDF renders at the selected position");
                Capture(dialog, "quality-review");
            }
            catch (Exception ex) { error = ex; }
            finally { dialog.Close(); }
        };
        timer.Start();
        try
        {
            var review = typeof(QualityReview).GetMethod("ReviewAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
            var answer = (Task<bool>)review.Invoke(null, new object[] { _services.Engine, initial, changed, 1,
                (Func<Window?>)(() => _main), CancellationToken.None })!;
            Require(!await answer, "Closing the quality review rejects the proposed change");
            if (error != null) throw error;
        }
        finally { timer.Stop(); }
    }
}
