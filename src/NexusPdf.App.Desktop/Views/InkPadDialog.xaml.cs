using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NexusPdf.App.Desktop.Views;

public partial class InkPadDialog : Window
{
    public byte[]? Png { get; private set; }
    public string Label => MarkName.Text.Trim();

    public InkPadDialog()
    {
        InitializeComponent();
        Pad.Strokes.StrokesChanged += (_,_) => Keep.IsEnabled = Pad.Strokes.Count > 0;
        UpdatePen();
    }

    private void UpdatePen()
    {
        if (Pad == null || Tip == null) return;
        Pad.DefaultDrawingAttributes = new DrawingAttributes
        {
            FitToCurve = false, Width = Tip.Value, Height = Tip.Value,
            Color = Pen.SelectedIndex switch
            {
                1 => Colors.Black, 2 => Color.FromRgb(174,29,53), _ => Color.FromRgb(20,60,153)
            }
        };
    }
    private void SelectInk(object sender, SelectionChangedEventArgs e) => UpdatePen();
    private void ChangeTip(object sender, RoutedPropertyChangedEventArgs<double> e) => UpdatePen();
    private void ClearStrokes(object sender, RoutedEventArgs e) => Pad.Strokes.Clear();
    private void UndoStroke(object sender, RoutedEventArgs e)
    {
        if (Pad.Strokes.Count > 0) Pad.Strokes.RemoveAt(Pad.Strokes.Count - 1);
    }
    public static byte[] Encode(StrokeCollection strokes)
    {
        var box = strokes.GetBounds();
        if (box.IsEmpty) throw new ArgumentException(nameof(strokes));
        box.Inflate(5,5);
        var scale = Math.Min(4d, 4000/Math.Max(box.Width,box.Height));
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-box.X,-box.Y));
            strokes.Draw(dc);
            dc.Pop();
        }
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(box.Width*scale),
            (int)Math.Ceiling(box.Height*scale), scale*96, scale*96, PixelFormats.Pbgra32);
        bmp.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bmp));
        using var buffer = new MemoryStream();
        encoder.Save(buffer);
        return buffer.ToArray();
    }
    private void Save(object sender, RoutedEventArgs e)
    {
        if (Pad.Strokes.Count == 0) return;
        if (Label.Length == 0) { MarkName.Focus(); return; }
        try { Png = Encode(Pad.Strokes); DialogResult = true; }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, Title); }
    }
}
