using System.Windows.Media.Imaging;
using NexusPdf.App.Desktop.Services;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class MainViewModel
{
    public BitmapSource? OpeningPreview { get; private set; }
    private int _previewGeneration;

    private Task<InitialDocument>? _openingAttempt;

    internal void TryShowReadyPreview(Task<InitialDocument> attempt)
    {
        if (!IsOpeningFiles || _openingAttempt == attempt) return;
        var image = attempt.IsCompletedSuccessfully && attempt.Result.Preview.IsCompletedSuccessfully
            ? attempt.Result.Preview.Result
            : InitialDocument.PreviewFor(attempt) is { IsCompletedSuccessfully: true } early ? early.Result : null;
        if (image == null) return;
        try
        {
            ShowOpeningPreview(BitmapFactory.ToBitmapSource(image));
            _openingAttempt = attempt;
        }
        catch (Exception ex) { Serilog.Log.Debug(ex, "Opening preview unavailable"); }
    }

    private async Task<InitialDocument> AwaitWithOpeningPreviewAsync(Task<InitialDocument> attempt)
    {
        var generation = ++_previewGeneration;
        if (_openingAttempt != attempt)
        {
            ShowOpeningPreview(null);
            _openingAttempt = null;
        }
        try
        {
            if (!IsOpeningFiles) return await attempt;
            if (!attempt.IsCompleted && InitialDocument.PreviewFor(attempt) is { } early)
                await Task.WhenAny(early, attempt);
            if (generation == _previewGeneration)
            {
                TryShowReadyPreview(attempt);
                // Allow the real page to paint before constructing the document
                // view and its panels, including when opening already finished.
                if (_openingAttempt == attempt && attempt.IsCompletedSuccessfully)
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Loaded);
            }
            return await attempt;
        }
        finally
        {
            if (generation == _previewGeneration)
            {
                ShowOpeningPreview(null);
                _openingAttempt = null;
            }
        }
    }

    private void ShowOpeningPreview(BitmapSource? bitmap)
    {
        if (ReferenceEquals(OpeningPreview, bitmap)) return;
        OpeningPreview = bitmap;
        OnPropertyChanged(nameof(OpeningPreview));
    }
}
