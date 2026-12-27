using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Domain;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.App.Desktop.Views;

/// <summary>Review one rendered page at a time. Until Apply, only local placement decisions change.</summary>
public partial class SignatureGuideDialog : Window
{
    private sealed class Entry(int index) : INotifyPropertyChanged
    {
        public int Index { get; } = index;
        public SignatureBox? Box { get; set; }
        public bool? Accepted { get; private set; }
        public string Title => Loc.F(Accepted switch
        {
            true => "SigGuideAccepted", false => "SigGuideSkipped", null => "SigGuidePending"
        }, Index + 1);
        public event PropertyChangedEventHandler? PropertyChanged;
        public void Review(bool? accepted)
        {
            if (accepted == Accepted) return;
            Accepted = accepted;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        }
    }

    private readonly DocumentViewModel _doc;
    private readonly MarkOptions _options;
    private readonly long _revision;
    private Entry[] _entries = [];
    private Entry? Selected => Pages.SelectedItem as Entry;
    private CancellationTokenSource? _loading;
    private SignatureGuide? _guide;
    private int _spot = -1;
    private bool _changed = true;
    private Vector _grabOffset;
    private bool Stale => _doc.IsBusy || _doc.SnapshotRevision != _revision;

    public static void Configure(Window? owner, DocumentViewModel doc, MarkOptions options)
    {
        doc.CommitTextBlock();
        new SignatureGuideDialog(doc, options) { Owner = owner }.ShowDialog();
    }

    public SignatureGuideDialog(DocumentViewModel doc, MarkOptions options)
    {
        _doc = doc;
        _options = options;
        _revision = doc.SnapshotRevision;
        InitializeComponent();
        MaxWidth = Math.Max(MinWidth, SystemParameters.WorkArea.Width);
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height);
        Ink.Source = ImageLoader.Preview(options.Image);
        Ink.Opacity = options.Opacity / 255d;
        RangeBox.Text = Math.Clamp(doc.CurrentPageNumber, 1, Math.Max(1, doc.PageCount)).ToString();
        Loaded += (_, _) => ReviewRange();
        Closed += (_, _) => CancelPage();
    }

    private void RangeChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        _changed = true;
        CancelPage();
        Pages.IsEnabled = Sheet.IsEnabled = Accept.IsEnabled = Cycle.IsEnabled = Skip.IsEnabled = ApplyMarks.IsEnabled = false;
        Alert.Text = Suggestion.Text = "";
        Progress.Text = Loc.Get("SigGuideStart");
    }

    private void RangeKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ReviewRange();
    }

    private void AllPages(object sender, RoutedEventArgs e)
    {
        RangeBox.Text = $"1-{_doc.PageCount}";
        ReviewRange();
    }

    private void BeginReview(object sender, RoutedEventArgs e) => ReviewRange();

    private void ReviewRange()
    {
        if (Stale) { Progress.Text = Loc.Get("SigGuideStale"); return; }
        if (!NexusPdf.Domain.PageRange.TryParse(RangeBox.Text, _doc.PageCount, out var pages, out _) || pages.Count == 0)
        {
            Progress.Text = Loc.F("ExportRangeHint", _doc.PageCount);
            RangeBox.Focus();
            return;
        }
        var previous = _entries.ToDictionary(x => x.Index);
        _entries = pages.Distinct().Select(i => previous.TryGetValue(i, out var row) ? row : new Entry(i)).ToArray();
        _changed = false;
        Pages.IsEnabled = true;
        // An edited range cancels its preview, but can reuse the same first entry.
        // Clear selection before rebinding so that FocusPage always restarts loading.
        Pages.SelectedIndex = -1;
        Pages.ItemsSource = _entries;
        FocusPage(_entries.FirstOrDefault(p => p.Accepted == null) ?? _entries[0]);
        UpdateProgress();
    }

    private void FocusPage(Entry page)
    {
        Pages.SelectedItem = page;
        Pages.ScrollIntoView(page);
    }

    private void CancelPage()
    {
        _loading?.Cancel();
        _loading = null;
        _guide = null;
        Sheet.ReleaseMouseCapture();
        Marker.Visibility = Visibility.Collapsed;
        Preview.Source = null;
        Sheet.Visibility = Visibility.Hidden;
    }

    private async void SelectPage(object sender, SelectionChangedEventArgs e)
    {
        CancelPage();
        if (Selected is not { } item || _changed) return;
        _spot = -1;
        Alert.Text = "";
        Suggestion.Text = Loc.Get("PrintPreviewLoading");
        Sheet.IsEnabled = Cycle.IsEnabled = Accept.IsEnabled = false;
        Skip.IsEnabled = true;
        using var request = new CancellationTokenSource();
        _loading = request;
        var token = request.Token;
        try
        {
            if (Stale) { Suggestion.Text = Loc.Get("SigGuideStale"); return; }
            var doc = _doc.Document;
            // This is a change to page contents, even when the guide found a form field.
            const uint changeContent = 1u << 3, copyText = 1u << 4;
            var primary = doc.PrimaryHandle;
            var source = doc.Handles[_doc.Pages[item.Index].PageRef.SourceId];
            uint rights = await primary.GetPermissionsAsync(token);
            if (source != primary) rights &= await source.GetPermissionsAsync(token);
            token.ThrowIfCancellationRequested();
            if ((rights & changeContent) == 0)
            {
                item.Review(null);
                UpdateProgress();
                Suggestion.Text = Loc.Get("UxEditForbidden");
                return;
            }
            var size = doc.GetLogicalPageSize(item.Index);
            var scale = 1180 / Math.Max(size.WidthPoints, size.HeightPoints);
            int width = Math.Max(1, (int)Math.Round(size.WidthPoints * scale));
            int height = Math.Max(1, (int)Math.Round(size.HeightPoints * scale));
            var page = await doc.RenderLogicalPageAsync(item.Index, width, height, token);
            token.ThrowIfCancellationRequested();
            var picture = await BitmapFactory.PrepareAsync(page, token);

            // Scans or unavailable text objects still use the rendered ink detector.
            IReadOnlyList<PdfTextWord> words = [];
            IReadOnlyList<PdfFormFieldArea> fields = [];
            int turns = _doc.Pages[item.Index].PageRef.RotationOffset;
            try
            {
                await using var lease = await doc.AcquireTextPageAsync(item.Index, token);
                turns = lease.ExtraRotation;
                var blanks = await lease.Handle.GetUnsignedSignatureAreasAsync(lease.PageIndex, turns, token);
                fields = blanks;
                if (_doc.HasAcroForm || source != primary)
                {
                    var other = await lease.Handle.GetFormFieldAreasAsync(lease.PageIndex, turns, token);
                    fields = [.. blanks, .. other];
                }
                if ((rights & copyText) != 0)
                    words = await lease.Handle.GetTextWordsAsync(lease.PageIndex, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Serilog.Log.Debug(ex, "Signature guide uses visible content on page {Number}", item.Index + 1);
            }
            var guide = await Task.Run(() => new SignatureGuide(size, page, _options.WidthPercent,
                _options.Image.Aspect, turns, words, fields, token), token);
            if (request != _loading || token.IsCancellationRequested) return;
            if (Stale) { Suggestion.Text = Loc.Get("SigGuideStale"); return; }
            _guide = guide;
            Sheet.Width = Preview.Width = size.WidthPoints;
            Sheet.Height = Preview.Height = size.HeightPoints;
            Sheet.IsEnabled = true;
            Sheet.Visibility = Visibility.Visible;
            Preview.Source = picture;
            Cycle.IsEnabled = guide.Suggestions.Count > 0;
            if (item.Box == null && guide.Suggestions.Count != 0)
            {
                _spot = 0;
                item.Box = guide.Suggestions[0].Box;
            }
            Draw();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (_loading != request) return;
            Serilog.Log.Warning(ex, "Could not preview signature on page {Number}", item.Index + 1);
            Suggestion.Text = Loc.Get("SigGuideUnavailable");
        }
        finally { if (_loading == request) _loading = null; }
    }

    private void Draw()
    {
        if (_guide == null || Selected is not { } item) return;
        Accept.IsEnabled = item.Box.HasValue && !_changed;
        if (item.Box is not { } box)
        {
            Suggestion.Text = Loc.Get("SigGuideUnknown");
            return;
        }
        Marker.Visibility = Visibility.Visible;
        Ink.Width = Marker.Width = Frame.Width = box.Width;
        Ink.Height = Marker.Height = Frame.Height = box.Height;
        Canvas.SetLeft(Marker, box.X);
        Canvas.SetTop(Marker, box.Y);
        bool overlap = _guide.OverlapsInk(box);
        Frame.Stroke = overlap ? Brushes.Firebrick : Brushes.RoyalBlue;
        Suggestion.Text = _spot < 0 ? Loc.Get("SigGuideManual") :
            Loc.F(_guide.Suggestions[_spot].IsField ? "SigGuideField" : "SigGuideLine",
                _spot + 1, _guide.Suggestions.Count);
        Alert.Text = string.Join(" ", new[]
        {
            overlap ? Loc.Get("SigGuideOverlap") : "",
            _guide.OverlapsWidget(box) ? Loc.Get("SigGuideWidget") : "",
            _options.Layer == ImageLayer.BehindPage ? Loc.Get("SigGuideBack") : ""
        }.Where(x => x.Length != 0));
    }

    private void NextSpot(object sender, RoutedEventArgs e)
    {
        if (_guide == null || _guide.Suggestions.Count == 0 || Selected is not { } item) return;
        _spot = (_spot + 1) % _guide.Suggestions.Count;
        item.Box = _guide.Suggestions[_spot].Box;
        Revise(item);
    }

    private void Revise(Entry item)
    {
        if (item.Accepted != null)
        {
            item.Review(null);
            UpdateProgress();
        }
        Draw();
    }

    public void MoveMarkTo(double xPt, double yPt)
    {
        if (_guide == null || Selected is not { } item || !double.IsFinite(xPt) || !double.IsFinite(yPt)) return;
        item.Box = _guide.At(xPt, yPt, item.Box);
        _spot = -1;
        Revise(item);
    }

    private void Place(object sender, MouseButtonEventArgs e)
    {
        if (_guide == null) return;
        Sheet.Focus();
        var p = e.GetPosition(Sheet);
        _grabOffset = default;
        if (Selected?.Box is { } b && p.X >= b.X && p.X <= b.Right && p.Y >= b.Y && p.Y <= b.Bottom)
            _grabOffset = p - new Point(b.X + b.Width / 2, b.Y + b.Height / 2);
        else
            MoveMarkTo(p.X, p.Y);
        Sheet.CaptureMouse();
        e.Handled = true;
    }

    private void Drag(object sender, MouseEventArgs e)
    {
        if (!Sheet.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(Sheet) - _grabOffset;
        MoveMarkTo(p.X, p.Y);
    }

    private void Release(object sender, MouseButtonEventArgs e) => Sheet.ReleaseMouseCapture();

    private void Nudge(object sender, KeyEventArgs e)
    {
        if (_guide == null) return;
        double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? 8 : 1;
        double dx = e.Key switch { Key.Left => -step, Key.Right => step, _ => 0 };
        double dy = e.Key switch { Key.Up => -step, Key.Down => step, _ => 0 };
        if (dx == 0 && dy == 0) return;
        var b = Selected?.Box;
        MoveMarkTo(b?.X + b?.Width / 2 + dx ?? Sheet.Width / 2, b?.Y + b?.Height / 2 + dy ?? Sheet.Height / 2);
        e.Handled = true;
    }

    private void ConfirmPage(object sender, RoutedEventArgs e) => Decide(true);
    private void SkipPage(object sender, RoutedEventArgs e) => Decide(false);

    private void Decide(bool accept)
    {
        if (_changed || Selected is not { } item || (accept && (item.Box == null || _guide == null))) return;
        item.Review(accept);
        UpdateProgress();
        var next = _entries.FirstOrDefault(x => x.Accepted == null);
        if (next != null) FocusPage(next);
        else if (ApplyMarks.IsEnabled) ApplyMarks.Focus();
    }

    private void UpdateProgress()
    {
        int accepted = _entries.Count(x => x.Accepted == true);
        int pending = _entries.Count(x => x.Accepted == null);
        Progress.Text = Stale ? Loc.Get("SigGuideStale") :
            Loc.F("SigGuideProgress", accepted, _entries.Length - pending - accepted, pending);
        ApplyMarks.IsEnabled = !Stale && !_changed && pending == 0 && accepted != 0;
    }

    private void ApplyAll(object sender, RoutedEventArgs e)
    {
        if (_changed) return;
        UpdateProgress();
        if (!ApplyMarks.IsEnabled) return;
        var image = _options.Image;
        var marks = new List<(int, ImageOverlay, int)>();
        foreach (var item in _entries)
        {
            if (item.Accepted != true || item.Box is not { } b) continue;
            var mark = new ImageOverlay(image.Bgra, image.PixelWidth, image.PixelHeight,
                b.X, b.Y, b.Width, b.Height, image.EncodedJpeg) { Layer = _options.Layer, Opacity = _options.Opacity };
            // Placement is already in the current logical page's orientation.
            marks.Add((item.Index, mark, 0));
        }
        _doc.CancelPlacement();
        _doc.Document.Session.Apply(new RepeatImageOperation(marks));
        _doc.StatusText = Loc.F("SigGuideDone", marks.Count);
        Close();
    }
}
