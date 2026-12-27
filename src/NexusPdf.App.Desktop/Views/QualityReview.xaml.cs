using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.Pdf.Abstractions;

namespace NexusPdf.App.Desktop.Views;

public partial class QualityReview : Window
{
    public QualityReview()
    {
        InitializeComponent();
        DpiChanged += (_, _) => SizeImages(Actual.IsChecked == true);
    }

    private void SizeImages(bool actual)
    {
        ImageEncoder.SizePreview(LeftImage, actual);
        ImageEncoder.SizePreview(RightImage, actual);
    }

    private void Scale(object sender, RoutedEventArgs e)
    {
        bool actual = Actual.IsChecked == true;
        Frame.HorizontalScrollBarVisibility = Frame.VerticalScrollBarVisibility =
            actual ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        SizeImages(actual);
    }

    private void MoveCut(object sender, RoutedEventArgs e)
    {
        if (LeftImage == null || Divider == null || Cut == null) return;
        var x = Paper.ActualWidth * Divider.Value / 100;
        LeftImage.Clip = new RectangleGeometry(new Rect(0, 0, x, Paper.ActualHeight));
        Canvas.SetLeft(Cut, x);
        Cut.Height = Paper.ActualHeight;
    }

    private void Approve(object sender, RoutedEventArgs e) => DialogResult = true;

    internal static async Task<bool> ReviewAsync(IPdfRenderEngine engine, string before, string after,
        int page, Func<Window?> owner, CancellationToken ct)
    {
        async Task<BitmapSource> Read(string path)
        {
            await using var input = await engine.OpenAsync(path, null, ct).ConfigureAwait(false);
            var size = input.Info.Pages[page - 1];
            double k = Math.Min(3, 2700 / Math.Max(1, Math.Max(size.WidthPoints, size.HeightPoints)));
            var image = await input.RenderPageAsync(page - 1, Math.Max(1, (int)(size.WidthPoints * k)),
                Math.Max(1, (int)(size.HeightPoints * k)), 0, ct).ConfigureAwait(false);
            return ImageEncoder.ToBitmap(image.Bgra, image.PixelWidth, image.PixelHeight);
        }
        var first = await Read(before).ConfigureAwait(false);
        var last = await Read(after).ConfigureAwait(false);
        long a = new FileInfo(before).Length, b = new FileInfo(after).Length;
        return await System.Windows.Application.Current.Dispatcher.InvokeAsync(() =>
        {
            if (ct.IsCancellationRequested || owner() is not { IsLoaded: true } host) return false;
            var view = new QualityReview { Owner = host };
            view.LeftImage.Source = first;
            view.RightImage.Source = last;
            view.Detail.Text = Loc.F("V4QualitySizes", page, a.ToString("N0"), b.ToString("N0"));
            using var stop = ct.Register(() => view.Dispatcher.InvokeAsync(() => { if (view.IsVisible) view.Close(); }));
            return view.ShowDialog() == true;
        });
    }
}
