using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Infrastructure;

namespace NexusPdf.App.Desktop.Views;

public partial class ReadingMarksDialog : Window
{
    private sealed record Mark(string Title, int Page, double Zoom)
    {
        [JsonIgnore] public string Location => Loc.F("IxPosition", Page, Math.Round(Zoom * 100));
    }

    private readonly DocumentViewModel _document;
    private readonly string _path;
    private List<Mark> _items;

    public ReadingMarksDialog(DocumentViewModel document, string file)
    {
        InitializeComponent();
        _document = document;
        var id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(file).ToUpperInvariant())));
        _path = Path.Combine(AppPaths.Root, "Bookmarks", id + ".dat");
        _items = new List<Mark>();
        if (File.Exists(_path))
        {
            using var reader = new BinaryReader(File.OpenRead(_path));
            _items = JsonSerializer.Deserialize<List<Mark>>(UserBlocks.Read(reader)) ?? throw new InvalidDataException();
        }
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
            _document.CurrentPageNumber, _document.Zoom);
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
        _document.GoToPage(m.Page);
        Close();
    }

    private void Persist(List<Mark> next, int selected)
    {
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (next.Count == 0) File.Delete(_path);
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                using (var writer = new BinaryWriter(File.Create(temp)))
                    UserBlocks.Write(writer, JsonSerializer.SerializeToUtf8Bytes(next));
                File.Move(temp, _path, overwrite: true);
            }
            _items = next;
            Marks.ItemsSource = _items;
            Marks.SelectedIndex = selected;
            if (selected >= 0) Marks.ScrollIntoView(next[selected]);
        }
        catch (Exception ex) { ErrorDialog.Show(this, Loc.Get("IxMarks"), ex.Message, ex.ToString()); }
        finally { try { File.Delete(temp); } catch (IOException) { } }
    }
}
