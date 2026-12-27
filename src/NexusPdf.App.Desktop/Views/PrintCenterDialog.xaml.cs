using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.Application;
using NexusPdf.Printing;

namespace NexusPdf.App.Desktop.Views;

/// <summary>
/// Центр печати. Окно ничего не считает само: вся геометрия живёт в
/// <see cref="PrintCenterViewModel"/> и в ядре печати, а отсюда только
/// показывается и отправляется.
/// </summary>
public partial class PrintCenterDialog : Window
{
    private readonly PrintCenterViewModel _model;
    private readonly DocumentViewModel _document;
    private readonly AppServices _services;

    private PrintCenterDialog(
        DocumentViewModel document, AppServices services, IReadOnlyList<int>? preselectedPages)
    {
        InitializeComponent();
        _document = document;
        _services = services;
        _model = new PrintCenterViewModel(document, services, preselectedPages);
        DataContext = _model;
        _model.PropertyChanged += OnModelPropertyChanged;
        SizeChanged += (_, args) =>
        {
            if (!args.HeightChanged) return;
            bool compact = args.NewSize.Height < 620;
            PreviewNotes.MaxHeight = compact ? 70 : 116;
            SheetSurface.Margin = new Thickness(compact ? 8 : 18);
            SizePreview();
        };
        // Принтеры опрашиваются ПОСЛЕ показа окна: человек сразу видит
        // предпросмотр, а список и возможности приходят фоном.
        Loaded += async (_, _) => await _model.InitializeAsync();
    }

    /// <param name="preselectedPages">
    /// Логические номера страниц (с нуля), выбранные до открытия окна: печать
    /// из контекстного меню миниатюр сразу показывает именно их.
    /// </param>
    public static void Run(
        Window? owner, DocumentViewModel document, AppServices services,
        IReadOnlyList<int>? preselectedPages = null, bool focusCopies = false)
    {
        var dialog = new PrintCenterDialog(document, services, preselectedPages);
        if (owner is { IsLoaded: true })
            dialog.Owner = owner;
        if (focusCopies)
            dialog.ContentRendered += (_, _) => { dialog.CopiesBox.Focus(); dialog.CopiesBox.SelectAll(); };
        dialog.ShowDialog();
    }

    // Масштаб просмотра не меняет печатный масштаб документа.
    private static readonly double[] ZoomSteps = [1, 1.5, 2, 3];
    private int _zoomIndex;

    private void OnZoomIn(object sender, RoutedEventArgs e) => SetZoom(_zoomIndex + 1);
    private void OnZoomOut(object sender, RoutedEventArgs e) => SetZoom(_zoomIndex - 1);
    private void OnFit(object sender, RoutedEventArgs e) => SetZoom(0);

    private void SetZoom(int index)
    {
        _zoomIndex = Math.Clamp(index, 0, ZoomSteps.Length - 1);
        SizePreview();
    }

    private void OnPreviewAreaSizeChanged(object sender, SizeChangedEventArgs e) => SizePreview();

    private void OnModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PrintCenterViewModel.PreviewImage)) SizePreview();
    }

    private void SizePreview()
    {
        double sheetMargins = SheetSurface.Margin.Left + SheetSurface.Margin.Right;
        var width = (PreviewArea.ActualWidth - sheetMargins) * ZoomSteps[_zoomIndex];
        var height = (PreviewArea.ActualHeight - sheetMargins) * ZoomSteps[_zoomIndex];
        if (width < 1 || height < 1) return;
        ZoomOutButton.IsEnabled = _zoomIndex > 0;
        ZoomInButton.IsEnabled = _zoomIndex < ZoomSteps.Length - 1;
        if (_model.PreviewImage is { Width: > 0, Height: > 0 } image)
        {
            var scale = Math.Min(width / image.Width, height / image.Height);
            SheetSurface.Width = Math.Floor(image.Width * scale);
            SheetSurface.Height = Math.Floor(image.Height * scale);
            HardMarginBand.BorderThickness = _model.HardMarginGuide(SheetSurface.Width, SheetSurface.Height);
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        // Give small text enough samples at fit-to-sheet. Stop oversampling
        // at one megapixel and keep zoomed or high-DPI previews at native size.
        double w = width * dpi.DpiScaleX, h = height * dpi.DpiScaleY;
        double oversample = Math.Clamp(Math.Sqrt(1_000_000 / (w * h)), 1, 1.5);
        _model.SetPreviewArea(w * oversample, h * oversample);
    }

    private void OnPageBoxFocus(object sender, KeyboardFocusChangedEventArgs e) => CurrentPageBox.SelectAll();

    private void OnPageBoxPressed(object sender, MouseButtonEventArgs e)
    {
        _model.Scope = PageScope.CurrentPage;
        if (CurrentPageBox.IsKeyboardFocusWithin) return;
        CurrentPageBox.Focus();
        CurrentPageBox.SelectAll();
        e.Handled = true;
    }

    private void OnPageBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        if (e.Key == Key.Enter)
        {
            _model.Scope = PageScope.CurrentPage;
            CurrentPageBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (e.Key is not (Key.Up or Key.Down)) return;
        var command = e.Key == Key.Up ? _model.NextPageCommand : _model.PreviousPageCommand;
        if (command.CanExecute(null)) command.Execute(null);
        CurrentPageBox.SelectAll();
        e.Handled = true;
    }

    private void OnCopiesKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Up or Key.Down)) return;
        var command = e.Key == Key.Up ? _model.IncreaseCopiesCommand : _model.DecreaseCopiesCommand;
        if (command.CanExecute(null)) command.Execute(null);
        CopiesBox.SelectAll();
        e.Handled = true;
    }

    /// <summary>
    /// Горячие клавиши окна. Enter намеренно НЕ отправляет задание: кнопка
    /// «Печать» не назначена IsDefault, чтобы случайное нажатие в поле ввода
    /// не отправило на принтер сотню листов.
    /// </summary>
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.G or Key.L && !_model.IsSubmitting)
        {
            _model.Scope = e.Key == Key.G ? PageScope.CurrentPage : PageScope.Range;
            var field = e.Key == Key.G ? CurrentPageBox : RangeBox;
            field.Focus();
            field.SelectAll();
            field.BringIntoView();
            e.Handled = true;
        }
        else if (e.Key == Key.F5 || (e.Key == Key.R && Keyboard.Modifiers == ModifierKeys.Control))
        {
            _model.RefreshPrintersCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.PageDown)
        {
            if (_model.CanGoForward) _model.NextSheetCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.PageUp)
        {
            if (_model.CanGoBack) _model.PreviousSheetCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>
    /// Сводка комментариев отдельным файлом. Исходный документ не меняется —
    /// поэтому сводка и делается отдельным PDF, а не вставкой страниц.
    /// </summary>
    private async void OnCommentSummary(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = Loc.Get("PrintCommentSummary"),
            Filter = Loc.Get("PdfFilter"),
            FileName = Path.GetFileNameWithoutExtension(_document.Title) + "-comments.pdf",
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        using var output = OutputReservation.TryAcquire(this, dialog.FileName);
        if (output == null) return;

        var ct = _model.BeginSubmit(Loc.Get("PrintCommentSummary"));
        try
        {
            var result = await new CommentSummaryService(_services.Engine).BuildAsync(
                _document.Document, dialog.FileName, new CommentSummarySettings(),
                _document.Title, ct);

            InfoDialog.Show(this, Loc.Get("PrintCommentSummary"),
                Loc.F("PrintCommentSummaryDone", result.CommentCount, result.PageCount));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Не удалось построить сводку комментариев");
            ErrorDialog.Show(this, Loc.Get("ErrorTitle"), Loc.Get("PrintFailed"), ex.ToString());
        }
        finally
        {
            _model.EndSubmit();
        }
    }

    /// <summary>Щелчок в поле диапазона — это выбор «Диапазона», как в окне печати Windows.</summary>
    private void OnRangeBoxPressed(object sender, MouseButtonEventArgs e) =>
        _model.Scope = PageScope.Range;

    private void OnSaveProfile(object sender, RoutedEventArgs e)
    {
        var name = TextPromptDialog.Ask(this,
            Loc.Get("PrintProfileSave"), Loc.Get("PrintProfileName"),
            _model.SelectedProfile is { IsBuiltIn: false } p ? p.Name : "");
        if (string.IsNullOrWhiteSpace(name)) return;
        _model.SaveProfile(name.Trim());
    }

    private async void OnSaveToFile(object sender, RoutedEventArgs e)
    {
        if (!_model.CanSaveToFile || _model.Plan is not { } plan) return;

        var dialog = new SaveFileDialog
        {
            Title = Loc.Get("PrintSaveToFile"),
            Filter = Loc.Get("PdfFilter"),
            FileName = Path.GetFileNameWithoutExtension(_document.Title) + "-print.pdf",
            OverwritePrompt = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        using var output = OutputReservation.TryAcquire(this, dialog.FileName);
        if (output == null) return;

        var ct = _model.BeginSubmit(Loc.Get("PrintSaveToFile"));
        try
        {
            var progress = new Progress<(int Done, int Total)>(p => _model.ReportSubmit(p.Done, p.Total));
            var result = await new PrintToFileService(_services.Engine)
                .SaveAsync(_document.Document, plan, dialog.FileName, plan.OutputDpi, progress, ct);

            var raster = result.SheetsWritten - result.VectorSheets;
            var message = raster == 0
                ? Loc.F("PrintSavedToFileVector", result.SheetsWritten)
                : result.VectorSheets == 0
                    ? Loc.F("PrintSavedToFile", result.SheetsWritten, Math.Round(result.EffectiveDpi))
                    : Loc.F("PrintSavedToFileMixed", result.SheetsWritten, result.VectorSheets,
                        Math.Round(result.EffectiveDpi), raster);
            InfoDialog.Show(this, Loc.Get("PrintSaveToFile"), message);
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            // Остановка — не ошибка: окно остаётся открытым, чтобы можно было
            // поправить настройки и попробовать снова. Файл при этом не создан:
            // запись идёт через временный файл.
            InfoDialog.Show(this, Loc.Get("PrintSaveToFile"), Loc.Get("PrintToFileCancelled"));
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Не удалось сохранить печатную раскладку");
            ErrorDialog.Show(this, Loc.Get("ErrorTitle"),
                Loc.F("PrintToFileFailed", PrintCenterViewModel.DescribeSubmitFailure(ex)), ex.ToString());
        }
        finally
        {
            _model.EndSubmit();
        }
    }

    private async void OnPrint(object sender, RoutedEventArgs e)
    {
        if (!_model.CanPrint || _model.Plan is not { } plan) return;

        // Ручной дуплекс идёт своим путём: два задания с остановкой между ними.
        if (plan.Duplex == DuplexMode.Manual)
        {
            if (ManualDuplexDialog.Run(this, _document, _services, plan))
            {
                _model.RememberPrinterUsed();
                DialogResult = true;
            }
            return;
        }

        var ct = _model.BeginSubmit(Loc.Get("Printing"));
        try
        {
            var progress = new Progress<Services.Printing.PrintProgress>(
                p => _model.ReportSubmit(p.SheetsDone, p.SheetsTotal));
            var job = await _services.PrintJobs.SubmitAsync(_document.Document, plan, progress, ct);
            _services.PrintQueue.Track(job.PrinterName, job.JobIds, _document.Title);
            _model.RememberPrinterUsed();

            InfoDialog.Show(this, Loc.Get("Print"),
                Loc.F("PrintJobQueued", job.SheetsSent, plan.PrinterName));
            DialogResult = true;
        }
        catch (Services.Printing.PrintCancelledException cancelled)
        {
            // Часть листов уже могла уйти в очередь — говорим об этом прямо,
            // и ушедшие части остаются в очереди программы, где их можно отменить.
            if (cancelled.JobIds.Count > 0)
                _services.PrintQueue.Track(cancelled.PrinterName, cancelled.JobIds, _document.Title);
            InfoDialog.Show(this, Loc.Get("Print"), cancelled.SheetsSent > 0
                ? Loc.F("PrintCancelled", cancelled.SheetsSent)
                : Loc.Get("PrintCancelledNothingSent"));
        }
        catch (OperationCanceledException)
        {
            InfoDialog.Show(this, Loc.Get("Print"), Loc.Get("PrintCancelledNothingSent"));
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Ошибка отправки задания печати");
            ErrorDialog.Show(this, Loc.Get("ErrorTitle"),
                Loc.F("PrintFailedReason", PrintCenterViewModel.DescribeSubmitFailure(ex)), ex.ToString());
        }
        finally
        {
            _model.EndSubmit();
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_model.IsSubmitting || DialogResult == true) return;
        e.Cancel = true;
        _model.CancelSubmitCommand.Execute(null);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _model.PropertyChanged -= OnModelPropertyChanged;
        _model.Dispose();
    }
}
