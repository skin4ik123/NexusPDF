using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Infrastructure;
using NexusPdf.Domain;

namespace NexusPdf.App.Desktop.Views;

public partial class ReadingMarksDialog : Window
{
    private sealed record Mark(string Title, int Page, double Zoom, ReadingAnchor? Anchor = null, double Offset = 0)
    {
        [JsonIgnore] public string Location => Page <= 0 ? Loc.Get("V4MissingMark")
            : Loc.F("IxPosition", Page, Math.Round(Zoom * 100));
    }

    private static string SourceKey(string file) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(file).ToUpperInvariant())));

    private static string Storage(string id) => Path.Combine(AppPaths.Root, "Bookmarks", id + ".dat");

    private static List<Mark> Read(string path, string originalId, ReadingAnchorMap map)
    {
        if (!File.Exists(path)) return new();
        using var reader = new BinaryReader(File.OpenRead(path));
        var saved = JsonSerializer.Deserialize<List<Mark>>(UserBlocks.Read(reader)) ?? throw new InvalidDataException();
        return saved.Select(mark =>
        {
            // Pre-v4 records contained only the logical number in the original PDF.
            if (mark.Anchor == null && mark.Page <= 0) return mark;
            var anchor = mark.Anchor ?? new ReadingAnchor(originalId, mark.Page - 1);
            return mark with { Anchor = anchor, Page = map.Find(anchor) };
        }).OrderBy(mark => mark.Page <= 0 ? int.MaxValue : mark.Page).ToList();
    }

    internal static void Rebase(string original, string savedPath, DocumentModel model)
    {
        try
        {
            var originalId = SourceKey(original);
            var outputId = SourceKey(savedPath);
            var input = Storage(originalId);
            var output = Storage(outputId);
            if (!File.Exists(input) || (originalId != outputId && File.Exists(output))) return;
            var items = Read(input, originalId, new ReadingAnchorMap(model, SourceKey));
            // A deleted page must never silently retarget another page after saving.
            var rebased = items.Select(mark => mark with
            {
                Anchor = mark.Page <= 0 ? null : new ReadingAnchor(outputId, mark.Page - 1),
            }).ToList();
            if (rebased.Count > 0) Write(output, rebased, originalId == outputId);
        }
        catch (Exception ex)
        {
            // Failure of local, per-user metadata must not turn a successful PDF save into a failure.
            Serilog.Log.Warning(ex, "Could not update personal bookmarks");
        }
    }

    private readonly ReadingAnchorMap _map;

    private readonly DocumentViewModel _document;
    private readonly string _path;
    private List<Mark> _items;

    public ReadingMarksDialog(DocumentViewModel document, string file)
    {
        InitializeComponent();
        _document = document;
        var id = SourceKey(file);
        _path = Storage(id);
        _map = new ReadingAnchorMap(document.Document.Session.Model, SourceKey);
        _items = Read(_path, id, _map);
        Marks.ItemsSource = _items;
        if (_items.Count != 0) Marks.SelectedIndex = 0;
        Caption.Text = document.PageOfText;
        Caption.SelectAll();
        Caption.KeyDown += (s, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            e.Handled = true;
            AddMark(s, e);
        };
    }

    private void SelectMark(object sender, RoutedEventArgs e)
    {
        Forget.IsEnabled = Marks.SelectedIndex >= 0;
        Jump.IsEnabled = Marks.SelectedItem is Mark m && m.Page >= 1 && m.Page <= _document.PageCount;
    }

    private void AddMark(object sender, RoutedEventArgs e)
    {
        var label = Caption.Text.Trim();
        var newMark = new Mark(label.Length == 0 ? _document.PageOfText : label,
            _document.CurrentPageNumber, _document.Zoom, _map.At(_document.CurrentPageNumber),
            _document.IsOrganizeMode ? 0 : _document.ReadingOffset);
        var next = _items.Where(m => m != newMark).Append(newMark).OrderBy(m => m.Page).ToList();
        Persist(next, next.IndexOf(newMark));
    }

    private void DeleteMark(object sender, RoutedEventArgs e)
    {
        int i = Marks.SelectedIndex;
        if (i < 0) return;
        var next = _items.ToList();
        next.RemoveAt(i);
        Persist(next, Math.Min(i, next.Count - 1));
    }

    private void OpenMark(object sender, RoutedEventArgs e)
    {
        if (Marks.SelectedItem is not Mark m || !Jump.IsEnabled) return;
        _document.SetZoom(m.Zoom);
        _document.GoToPage(m.Page, m.Offset);
        Close();
    }

    private void Persist(List<Mark> next, int selected)
    {
        try
        {
            Write(_path, next, true);
            _items = next;
            Marks.ItemsSource = _items;
            Marks.SelectedIndex = selected;
            if (selected >= 0) Marks.ScrollIntoView(next[selected]);
        }
        catch (Exception ex) { ErrorDialog.Show(this, Loc.Get("IxMarks"), ex.Message, ex.ToString()); }
    }

    private static void Write(string path, List<Mark> items, bool overwrite)
    {
        if (items.Count == 0) { File.Delete(path); return; }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var writer = new BinaryWriter(File.Create(temp)))
                UserBlocks.Write(writer, JsonSerializer.SerializeToUtf8Bytes(items));
            File.Move(temp, path, overwrite);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }
}
