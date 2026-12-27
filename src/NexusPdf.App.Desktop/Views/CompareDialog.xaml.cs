using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.Application;
using NexusPdf.Pdf.Abstractions;
using Serilog;

namespace NexusPdf.App.Desktop.Views;

/// <summary>
/// Визуальное сравнение двух PDF: список страниц со статусами и просмотр
/// пары с красной подсветкой отличий. Сводка считается сразу, растры пары —
/// по выбору страницы (память не растёт с размером документа).
/// </summary>
public partial class CompareDialog : Window
{
    private sealed record Row(PageCompareInfo Info, string Label, Brush Brush);

    private readonly IPdfRenderEngine _engine;
    private readonly CancellationTokenSource _closeCts = new();
    private string? _firstPath;
    private string? _secondPath;
    private CompareSession? _session;
    private bool _running;
    private int _imageRequestId;

    private CompareDialog(IPdfRenderEngine engine)
    {
        InitializeComponent();
        _engine = engine;
        UpdateRunAvailability();
    }

    public static void Run(Window? owner, IPdfRenderEngine engine, string? initialFirstPath)
    {
        var dialog = new CompareDialog(engine);
        if (owner is { IsLoaded: true })
            dialog.Owner = owner;
        if (initialFirstPath != null)
        {
            dialog._firstPath = initialFirstPath;
            dialog.FirstButton.Content = Path.GetFileName(initialFirstPath);
        }
        dialog.UpdateRunAvailability();
        dialog.ShowDialog();
    }

    private void OnPickFirst(object sender, RoutedEventArgs e) => Pick(isFirst: true);
    private void OnPickSecond(object sender, RoutedEventArgs e) => Pick(isFirst: false);

    private void Pick(bool isFirst)
    {
        var dialog = new OpenFileDialog { Filter = Loc.Get("PdfFilter") };
        if (dialog.ShowDialog(this) != true) return;
        if (isFirst)
        {
            _firstPath = dialog.FileName;
            FirstButton.Content = Path.GetFileName(dialog.FileName);
        }
        else
        {
            _secondPath = dialog.FileName;
            SecondButton.Content = Path.GetFileName(dialog.FileName);
        }
        UpdateRunAvailability();
    }

    private void UpdateRunAvailability() =>
        RunButton.IsEnabled = !_running && _firstPath != null && _secondPath != null;

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        if (_firstPath == null || _secondPath == null)
        {
            SummaryLabel.Text = Loc.Get("CompareNeedFiles");
            return;
        }

        _running = true;
        RunButton.IsEnabled = AlignPages.IsEnabled = ReportButton.IsEnabled = false;
        FirstButton.IsEnabled = false;
        SecondButton.IsEnabled = false;
        PageList.ItemsSource = null;
        // Висящий запрос картинок старой пары не должен дорисоваться под
        // именами новых файлов.
        _imageRequestId++;
        ClearImages();
        try
        {
            if (_session != null)
            {
                await _session.DisposeAsync();
                _session = null;
            }
            try
            {
                _session = await CompareSession.OpenAsync(
                    _engine, _firstPath, null, _secondPath, null, _closeCts.Token);
            }
            catch (PdfPasswordRequiredException)
            {
                SummaryLabel.Text = Loc.Get("CompareProtected");
                return;
            }

            FirstLabel.Text = Path.GetFileName(_firstPath);
            SecondLabel.Text = Path.GetFileName(_secondPath);
            var progress = new Progress<(int Done, int Total)>(p =>
                SummaryLabel.Text = Loc.F("CompareProgress", p.Done, p.Total));
            var summary = await _session.AnalyzeAsync(progress, _closeCts.Token, AlignPages.IsChecked == true);
            ReportButton.IsEnabled = true;

            var rows = summary.Pages.Select(info => new Row(
                info,
                Loc.F("ComparePageLabel", info.PairLabel, StatusText(info)),
                info.IsDifferent ? Brushes.IndianRed : Brushes.SeaGreen)).ToList();
            PageList.ItemsSource = rows;
            SummaryLabel.Text = summary.DifferentPages == 0
                ? Loc.Get("CompareIdentical")
                : Loc.F("CompareSummary", summary.DifferentPages, summary.Pages.Count);

            var firstDiff = rows.FirstOrDefault(r => r.Info.IsDifferent) ?? rows.FirstOrDefault();
            if (firstDiff != null)
                PageList.SelectedItem = firstDiff;
        }
        catch (OperationCanceledException)
        {
            // Окно закрыли во время сравнения — молча выходим.
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка сравнения документов");
            SummaryLabel.Text = Loc.Get("CompareError") + " " + ex.Message;
        }
        finally
        {
            _running = false;
            UpdateRunAvailability();
            FirstButton.IsEnabled = true;
            SecondButton.IsEnabled = AlignPages.IsEnabled = true;
            // Окно закрылось, пока шло сравнение: сессию освобождаем здесь —
            // OnClosing не имел права дисозить её под работающим анализом.
            if (_closeCts.IsCancellationRequested && _session is { } orphan)
            {
                _session = null;
                await orphan.DisposeAsync();
            }
        }
    }

    private static string StatusText(PageCompareInfo info) =>
        info.Moved ? Loc.Get("MovedPage") + (info.SizeMismatch || info.DiffPixels > PageCompareInfo.DiffPixelThreshold
            ? " · " + StatusText(info with { Moved = false }) : "") : info switch
    {
        { OnlyInFirst: true } => Loc.Get("CompareOnlyFirst"),
        { OnlyInSecond: true } => Loc.Get("CompareOnlySecond"),
        { SizeMismatch: true } => Loc.F("CompareSizeMismatch", info.DiffPercent.ToString("0.#")),
        { IsDifferent: true } => Loc.F("CompareDiffPercent", info.DiffPercent.ToString("0.#")),
        _ => Loc.Get("CompareSame"),
    };

    private async void OnPageSelected(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (PageList.SelectedItem is not Row row || _session == null) return;
        var session = _session;
        var requestId = ++_imageRequestId;
        try
        {
            var images = await session.GetPageImagesAsync(row.Info.PageIndex, CancellationToken.None);
            if (requestId != _imageRequestId) return; // выбрали другую страницу
            FirstImage.Source = ToBitmap(images.First);
            SecondImage.Source = ToBitmap(images.Second);
            var diff = ToDiffOverlay(images);
            FirstDiff.Source = diff;
            SecondDiff.Source = diff;

            var fragments = await session.GetPageTextDiffAsync(row.Info.PageIndex, CancellationToken.None);
            if (requestId != _imageRequestId) return;
            ShowTextDiff(fragments);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Не удалось показать пару страниц {Page}", row.Info.PageIndex);
            ClearImages();
        }
    }

    private void ShowTextDiff(IReadOnlyList<TextDiffFragment> fragments)
    {
        TextDiffBlock.Inlines.Clear();
        var hasChanges = fragments.Any(f => f.Kind is TextDiffKind.Added or TextDiffKind.Removed);
        if (fragments.Count == 1 && fragments[0].Kind == TextDiffKind.TooLong)
        {
            TextDiffBlock.Inlines.Add(new System.Windows.Documents.Run(Loc.Get("CompareTextTooLong")));
            TextDiffPanel.Visibility = Visibility.Visible;
            return;
        }
        if (!hasChanges)
        {
            TextDiffPanel.Visibility = Visibility.Collapsed;
            return;
        }
        foreach (var fragment in fragments)
        {
            var run = new System.Windows.Documents.Run(fragment.Text + " ");
            if (fragment.Kind is TextDiffKind.Added or TextDiffKind.Removed && fragment.Text.Any(char.IsDigit))
            {
                run.FontWeight = FontWeights.Bold;
                run.Background = new SolidColorBrush(Color.FromArgb(60, 255, 186, 0));
            }
            switch (fragment.Kind)
            {
                case TextDiffKind.Removed:
                    run.Foreground = Brushes.IndianRed;
                    run.TextDecorations = TextDecorations.Strikethrough;
                    break;
                case TextDiffKind.Added:
                    run.Foreground = Brushes.SeaGreen;
                    run.FontWeight = FontWeights.SemiBold;
                    break;
            }
            TextDiffBlock.Inlines.Add(run);
        }
        TextDiffPanel.Visibility = Visibility.Visible;
    }

    private async void OnReport(object sender, RoutedEventArgs e)
    {
        if (_running || _session is not { } session || PageList.ItemsSource is not List<Row> rows) return;
        var picker = new SaveFileDialog { Filter = "HTML|*.html", FileName = "NexusPDF.html" };
        if (picker.ShowDialog(this) != true) return;
        if ((!picker.FileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) &&
             !picker.FileName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(session.FirstPath, picker.FileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(session.SecondPath, picker.FileName, StringComparison.OrdinalIgnoreCase))
        {
            SummaryLabel.Text = Loc.Get("CompareHtmlPath");
            return;
        }
        static string E(string s) => System.Net.WebUtility.HtmlEncode(s);
        var tmp = picker.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        _running = true;
        RunButton.IsEnabled = ReportButton.IsEnabled = FirstButton.IsEnabled = SecondButton.IsEnabled = false;
        try
        {
            await using (var writer = new StreamWriter(new FileStream(tmp, FileMode.CreateNew, FileAccess.Write)))
            {
                await writer.WriteLineAsync("<!doctype html><meta charset=utf-8><style>body{max-width:58rem;margin:auto;font:16px/1.6 system-ui;color:#1e293b}h2{border-top:1px solid #ddd;font-size:18px;padding-top:12px}del{background:#ffe3e3}ins{background:#daf7e6}</style>");
                await writer.WriteLineAsync($"<h1>{E(Loc.Get("CompareTitle"))}</h1><p>{E(Path.GetFileName(session.FirstPath))} → {E(Path.GetFileName(session.SecondPath))}</p><p>{E(SummaryLabel.Text)}</p>");
                foreach (var row in rows.Where(r => r.Info.IsDifferent))
                {
                    _closeCts.Token.ThrowIfCancellationRequested();
                    await writer.WriteLineAsync($"<h2>{E(row.Label)}</h2>");
                    foreach (var f in await session.GetPageTextDiffAsync(row.Info.PageIndex, _closeCts.Token))
                    {
                        var word = E(f.Text);
                        await writer.WriteAsync(f.Kind switch
                        {
                            TextDiffKind.Added => $"<ins>{word}</ins> ",
                            TextDiffKind.Removed => $"<del>{word}</del> ",
                            TextDiffKind.TooLong => E(Loc.Get("CompareTextTooLong")),
                            _ => word + " "
                        });
                    }
                }
            }
            _closeCts.Token.ThrowIfCancellationRequested();
            File.Move(tmp, picker.FileName, true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { SummaryLabel.Text = ex.Message; }
        finally
        {
            try { File.Delete(tmp); } catch (IOException) { }
            _running = false;
            RunButton.IsEnabled = ReportButton.IsEnabled = FirstButton.IsEnabled = SecondButton.IsEnabled = true;
            if (_closeCts.IsCancellationRequested) { _session = null; await session.DisposeAsync(); }
        }
    }

    private void ClearImages()
    {
        FirstImage.Source = null;
        SecondImage.Source = null;
        FirstDiff.Source = null;
        SecondDiff.Source = null;
        FirstLabel.Text = "";
        SecondLabel.Text = "";
        TextDiffPanel.Visibility = Visibility.Collapsed;
        TextDiffBlock.Inlines.Clear();
    }

    private static BitmapSource? ToBitmap(RenderedPageImage? image)
    {
        if (image == null) return null;
        var bitmap = BitmapSource.Create(
            image.PixelWidth, image.PixelHeight, 96, 96,
            PixelFormats.Bgra32, null, image.Bgra, image.Stride);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>Полупрозрачный красный слой в местах отличий.</summary>
    private static BitmapSource? ToDiffOverlay(PageCompareImages images)
    {
        if (images.DiffMask is not { } mask) return null;
        var overlay = new byte[mask.Length * 4];
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0) continue;
            var o = i * 4;
            overlay[o + 2] = 0xE5; // R
            overlay[o + 3] = 0x8C; // A ≈ 55%
        }
        var bitmap = BitmapSource.Create(
            images.Width, images.Height, 96, 96,
            PixelFormats.Bgra32, null, overlay, images.Width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _closeCts.Cancel();
        _imageRequestId++;
        // Пока идёт открытие/анализ, сессию освободит finally в OnRun —
        // дисозить её под работающим AnalyzeAsync нельзя.
        if (!_running && _session is { } session)
        {
            _session = null;
            await session.DisposeAsync();
        }
    }
}
