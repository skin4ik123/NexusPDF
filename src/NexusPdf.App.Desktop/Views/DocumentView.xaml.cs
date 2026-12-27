using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.ViewModels;

namespace NexusPdf.App.Desktop.Views;

public partial class DocumentView : UserControl
{
    private ScrollViewer? _scroller;
    private DocumentViewModel? _vm;
    private bool _syncingThumbSelection;

    public DocumentView()
    {
        InitializeComponent();
        TextPanelFamily.FamilyChanged += OnTextPanelFamilyChanged;
        Loaded += (_, _) =>
        {
            HookScroller();
            // Открылось модальное окно (или ушли в другую программу) — правку
            // на месте надо завершить. Само поле этого не заметит: оно живёт
            // отдельным окном поверх страницы и продолжало бы висеть поверх
            // того, что открылось.
            if (Window.GetWindow(this) is { } window)
            {
                window.Deactivated -= OnOwnerDeactivated;
                window.Deactivated += OnOwnerDeactivated;
            }
        };
    }

    private void OnOwnerDeactivated(object? sender, EventArgs e)
    {
        CloseInlineEditor();
        _vm?.CommitTextBlock();
    }

    private void OnDock(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ButtonBase { Tag: string key } && Window.GetWindow(this) is MainWindow w)
            w.ViewModel.SelectDock(key);
    }
    private void InvokeSelected(string id)
    {
        if (Window.GetWindow(this) is not MainWindow w || _vm == null || !_vm.HasOrganizeSelection) return;
        var hub = w.ViewModel.Ux;
        var pages = _vm.OrganizeSelectedPages.ToArray();
        hub.Invoke(id, new Services.Ux.UxTarget { Context = hub.Snapshot(NexusPdf.Ux.SelectionKind.Page, pages), Document = _vm, Pages = pages });
    }
    private void OnPrintSelection(object sender, RoutedEventArgs e) => InvokeSelected(NexusPdf.Ux.CommandIds.PrintSelectedPages);
    private void OnSendSelection(object sender, RoutedEventArgs e) => InvokeSelected(NexusPdf.Ux.CommandIds.SendPagesToDocument);
    private void UpdatePin(Button b)
    {
        if (b.DataContext is not Services.Ux.QuickPanelItem item || Window.GetWindow(this) is not MainWindow w) return;
        b.Visibility = Services.Ux.UxCommandHub.CanPin(item.Id) ? Visibility.Visible : Visibility.Collapsed;
        b.Content = w.ViewModel.Ux.IsPinned(item.Id) ? "★" : "☆";
    }
    private void OnPinReady(object sender, RoutedEventArgs e) => UpdatePin((Button)sender);
    private void OnPinChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdatePin((Button)sender);
    private void OnPinClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: Services.Ux.QuickPanelItem item } b && Window.GetWindow(this) is MainWindow w)
        {
            w.ViewModel.Ux.Pin(item.Id);
            UpdatePin(b);
            e.Handled = true;
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.ScrollToPageRequested -= OnScrollToPage;
            _vm.PropertyChanged -= OnVmPropertyChanged;
            _vm.FormComboRequested -= OnFormComboRequested;
            _vm.FormFocusMoved -= OnFormFocusMoved;
            _vm.RevealMatch -= RevealPageArea;
            _vm.ExternalLinkRequested -= OnExternalLinkRequested;
            _vm.FormScriptMessageRequested -= OnFormScriptMessage;
            _vm.InlineEditRequested -= OnInlineEditRequested;
            _vm.TextBlockEditStarted -= OnTextBlockEditStarted;
            _vm.TextBlockEditEnded -= OnTextBlockEditEnded;
            _vm.TextEditorFocusRequested -= OnTextEditorFocusRequested;
            _vm.CommitTextBlock();
            _vm.CalibrationRequested -= OnCalibrationRequested;
            _vm.PagesRebuilding -= OnPagesRebuilding;
            _vm.PagesRebuilt -= OnPagesRebuilt;
            _vm.RotationChanged -= OnRotationChanged;
        }
        CloseComboPopup();
        _pendingRotation = 0;
        _vm = e.NewValue as DocumentViewModel;
        if (_vm != null)
        {
            _vm.ScrollToPageRequested += OnScrollToPage;
            _vm.PropertyChanged += OnVmPropertyChanged;
            _vm.FormComboRequested += OnFormComboRequested;
            _vm.FormFocusMoved += OnFormFocusMoved;
            _vm.RevealMatch += RevealPageArea;
            _vm.ExternalLinkRequested += OnExternalLinkRequested;
            _vm.FormScriptMessageRequested += OnFormScriptMessage;
            _vm.InlineEditRequested += OnInlineEditRequested;
            _vm.TextBlockEditStarted += OnTextBlockEditStarted;
            _vm.TextBlockEditEnded += OnTextBlockEditEnded;
            _vm.TextEditorFocusRequested += OnTextEditorFocusRequested;
            _vm.CalibrationRequested += OnCalibrationRequested;
            _vm.PagesRebuilding += OnPagesRebuilding;
            _vm.PagesRebuilt += OnPagesRebuilt;
            _vm.RotationChanged += OnRotationChanged;
            UpdatePlacementCursor();
            // Оглавление читается сразу: без него не видно, есть ли у документа
            // вкладка «Оглавление» вообще.
            _ = _vm.EnsureBookmarksAsync();
            PrepareReader(_vm);
        }
    }

    /// <summary>Выбор узла оглавления — переход на его страницу.</summary>
    private void OnBookmarkSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_vm == null) return;
        if (e.NewValue is ViewModels.BookmarkViewModel bookmark)
            _vm.GoToBookmark(bookmark);
    }

    /// <summary>
    /// Внешний адрес из документа открывается ТОЛЬКО после подтверждения и с
    /// показом полного адреса: документ — недоверенный источник.
    /// </summary>
    private readonly Queue<string> _formMessages = new();
    private bool _showingFormMessage;

    /// <summary>
    /// Сообщения скрипта формы — по одному, как в Acrobat: следующее после
    /// того, как закрыто предыдущее, а не стопкой окон друг на друге.
    /// </summary>
    private void OnFormScriptMessage(object? sender, string message)
    {
        // Очередь короткая: форма, которая сыплет сообщениями, не держит человека в окнах.
        if (_formMessages.Count >= 3) return;
        _formMessages.Enqueue(message);
        if (_showingFormMessage) return;
        _showingFormMessage = true;
        try
        {
            while (_formMessages.Count > 0)
                InfoDialog.Show(Window.GetWindow(this), Loc.Get("FormScriptMessageTitle"), _formMessages.Dequeue());
        }
        finally
        {
            _showingFormMessage = false;
        }
    }

    private void OnExternalLinkRequested(object? sender, string uri)
    {
        var safe = Uri.TryCreate(uri, UriKind.Absolute, out var parsed) &&
                   (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps ||
                    parsed.Scheme == Uri.UriSchemeMailto);
        if (!safe)
        {
            ErrorDialog.Show(Window.GetWindow(this), Loc.Get("LinkTitle"),
                Loc.Get("LinkUnsupportedScheme"), uri);
            return;
        }

        if (!ConfirmDialog.Ask(Window.GetWindow(this), Loc.Get("LinkTitle"),
                Loc.Get("LinkConfirmQuestion"), uri, Loc.Get("LinkOpen")))
            return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(parsed!.AbsoluteUri)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Не удалось открыть ссылку");
            ErrorDialog.Show(Window.GetWindow(this), Loc.Get("LinkTitle"), ex.Message, uri);
        }
    }

    // ----- Собственный попап выпадающего списка формы -----

    private System.Windows.Controls.Primitives.Popup? _comboPopup;
    private bool _comboPopupEditable; // в список можно вписать своё: набор закрывает подсказку

    /// <summary>
    /// Фокус перешёл к полю по Tab. Если поле видно не целиком — оно ниже,
    /// выше или на другой странице, — документ прокручивается к нему.
    /// </summary>
    private void OnFormFocusMoved(object? sender, DocumentViewModel.FormFocusMove move)
    {
        var scale = move.Page.DisplayScale;
        RevealPageArea(move.Page, new Rect(move.Area.XPt * scale, move.Area.YPt * scale,
            move.Area.WidthPt * scale, move.Area.HeightPt * scale));
    }

    private void RevealPageArea(PageViewModel page, Rect field)
    {
        HookScroller();
        if (_vm == null || _scroller == null || _vm.IsOrganizeMode) return;
        if (FindPageElement(page) is not { } element) return;
        Rect shown;
        try
        {
            shown = element.TransformToAncestor(_scroller).TransformBounds(field);
        }
        catch (InvalidOperationException)
        {
            return; // страница уже не на экране: список пересобрался
        }
        const double margin = 24;
        var down = Shift(shown.Top, shown.Bottom, _scroller.ViewportHeight);
        var right = Shift(shown.Left, shown.Right, _scroller.ViewportWidth);
        if (down != 0)
        {
            _explicitScrolls++;
            _scroller.ScrollToVerticalOffset(_scroller.VerticalOffset + down);
        }
        if (right != 0)
            _scroller.ScrollToHorizontalOffset(_scroller.HorizontalOffset + right);

        // На сколько прокрутить, чтобы отрезок оказался в окне с отступом;
        // отрезок длиннее окна показывается с начала.
        static double Shift(double start, double end, double viewport)
        {
            if (start < margin) return start - margin;
            return end > viewport - margin ? Math.Min(start - margin, end - (viewport - margin)) : 0;
        }
    }

    private void OnFormComboRequested(object? sender, DocumentViewModel.FormComboRequest request)
    {
        CloseComboPopup();
        var vm = _vm;
        if (vm == null) return;
        _comboPopupEditable = request.Combo.IsEditable;

        var list = new ListBox
        {
            ItemsSource = request.Combo.Options,
            MaxHeight = 240,
            MinWidth = Math.Max(120, request.Combo.WidthPt * request.Page.DisplayScale),
        };
        list.SetResourceReference(BackgroundProperty, "InputBg");
        list.SetResourceReference(ForegroundProperty, "TextBrush");
        list.SelectedIndex = request.Combo.SelectedIndex; // ДО подписки: без ложного срабатывания
        list.SelectionChanged += async (_, _) =>
        {
            var index = list.SelectedIndex;
            CloseComboPopup();
            if (index >= 0)
                await vm.FormComboSelectAsync(request.Page, request.Combo, index, request.DpiScale);
        };

        var container = PagesList.ItemContainerGenerator.ContainerFromItem(request.Page) as FrameworkElement;
        var border = new Border
        {
            Child = list,
            BorderThickness = new Thickness(1),
        };
        border.SetResourceReference(Border.BorderBrushProperty, "PanelBorder");
        _comboPopup = new System.Windows.Controls.Primitives.Popup
        {
            PlacementTarget = container ?? PagesList,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Relative,
            HorizontalOffset = request.Combo.XPt * request.Page.DisplayScale,
            VerticalOffset = (request.Combo.YPt + request.Combo.HeightPt) * request.Page.DisplayScale,
            StaysOpen = false,
            Child = border,
            IsOpen = true,
        };
    }

    private void CloseComboPopup()
    {
        _comboPopupEditable = false;
        if (_comboPopup != null)
        {
            _comboPopup.IsOpen = false;
            _comboPopup = null;
        }
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // Поле правки на месте — отдельное окно поверх страницы, само оно не
        // закроется. Начали другое дело — правку надо завершить, иначе поле
        // висит поверх интерфейса и накрывает собой то, что открылось.
        if (e.PropertyName is nameof(DocumentViewModel.PendingOverlay)
            or nameof(DocumentViewModel.IsDrawing)
            or nameof(DocumentViewModel.IsFormMode)
            or nameof(DocumentViewModel.IsOrganizeMode)
            or nameof(DocumentViewModel.IsBusy))
        {
            CloseInlineEditor();
            _vm?.CommitTextBlock();
        }
        if (e.PropertyName == nameof(DocumentViewModel.IsTextTool))
            UpdatePlacementCursor();
        if (e.PropertyName == nameof(DocumentViewModel.TextFamily) && _vm != null && !TextPanelFamily.IsOpen)
            TextPanelFamily.ShowFamily(_vm.TextFamily);

        if (e.PropertyName == nameof(DocumentViewModel.PendingOverlay))
        {
            UpdatePlacementCursor();
            if (_vm?.PendingOverlay == null)
                ResetDrag(); // Esc/отмена посреди растягивания — рамка не должна залипнуть
        }
        else if (e.PropertyName == nameof(DocumentViewModel.IsDrawing))
        {
            UpdatePlacementCursor();
            if (_vm?.IsDrawing != true)
                ResetDrag(); // инструмент выключили посреди штриха
        }
    }

    private void ResetDrag()
    {
        // Захват отобрали (Alt+Tab, чужое окно) — рука не должна остаться
        // «зажатой»: страница поехала бы за курсором без нажатой кнопки.
        _panning = false;
        if (_dragPage != null)
            _dragPage.DragPreviewRect = null;
        _dragPage = null;
        _dragElement = null;
        _formDragPage = null;
        _formDragElement = null;
        // Незаконченный штрих не должен остаться висеть поверх страницы.
        if (_drawPage != null)
        {
            _drawPage.DrawPreview = null;
            _vm?.CancelStroke(_drawPage);
            _drawPage = null;
            _drawElement = null;
        }
        if (PagesList.IsMouseCaptured)
            PagesList.ReleaseMouseCapture();
    }

    private PageViewModel? _drawPage;
    private FrameworkElement? _drawElement;

    // Протяжка выделения в поле формы: страница, её элемент, точка нажатия
    // и последняя ещё не отправленная точка (мышь быстрее движка — лишние
    // промежуточные точки пропускаются).
    private PageViewModel? _formDragPage;
    private FrameworkElement? _formDragElement;
    private Point _formDragStart;
    private bool _formDragMoved;
    private Point? _formDragNext;
    private bool _formDragBusy;

    private void OnPagesLostCapture(object sender, MouseEventArgs e) => ResetDrag();

    private void EndFormDrag()
    {
        _formDragPage = null;
        _formDragElement = null;
        if (PagesList.IsMouseCaptured)
            PagesList.ReleaseMouseCapture();
    }

    /// <summary>Точка протяжки — в поле; пока прежняя в работе, ждёт только последняя.</summary>
    private async Task SendFormDragAsync(Point pt)
    {
        _formDragNext = pt;
        if (_formDragBusy) return;
        _formDragBusy = true;
        try
        {
            while (_formDragNext is { } next && _formDragPage is { } page && _vm != null)
            {
                _formDragNext = null;
                await _vm.FormSelectToAsync(page, next.X, next.Y, VisualTreeHelper.GetDpi(this).DpiScaleX);
            }
        }
        finally
        {
            _formDragBusy = false;
            _formDragNext = null;
        }
    }

    private void UpdatePlacementCursor() =>
        PagesList.Cursor = _vm?.PendingOverlay != null || _vm?.IsDrawing == true
            ? Cursors.Cross
            : _vm?.IsTextTool == true ? Cursors.IBeam
            : null;

    private PageViewModel? _dragPage;
    private FrameworkElement? _dragElement;
    private Point _dragStartPt;

    /// <summary>
    /// Клик пришёлся на полосу прокрутки, а не на документ.
    ///
    /// Полосы — часть шаблона того же списка, и по ним <see cref="FindPageAt"/>
    /// не находит страницы. Без этой проверки такой клик считался «полем вокруг
    /// страницы», программа брала документ рукой и захватывала мышь — ползунки
    /// переставали работать вовсе, а под курсором появлялась рука.
    /// </summary>
    private static bool IsOnScrollBar(object originalSource)
    {
        if (originalSource is not DependencyObject source) return false;
        for (DependencyObject? node = source; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is System.Windows.Controls.Primitives.ScrollBar) return true;
            if (node is Border { DataContext: PageViewModel }) return false; // дошли до страницы
        }
        return false;
    }

    /// <summary>Ссылка кнопки формы под щелчком (точки — для поля, DIU — для ссылки); null — там не кнопка-переход.</summary>
    private NexusPdf.Pdf.Abstractions.PdfPageLink? IsButtonLink(PageViewModel page, double xPt, double yPt, Point position) =>
        _vm!.FormFieldAt(page, xPt, yPt) is { Kind: NexusPdf.Pdf.Abstractions.PdfFormFieldKind.PushButton }
            ? _vm.LinkAt(page, position.X, position.Y)
            : null;

    private (PageViewModel Page, FrameworkElement Element)? FindPageAt(object originalSource)
    {
        if (originalSource is not DependencyObject source) return null;
        for (DependencyObject? node = source; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Border { DataContext: PageViewModel page } border)
                return (page, border);
            if (node is ListBox)
                break;
        }
        return null;
    }

    // ----- Правка текста прямо на странице -----

    private InlineTextEditor? _inlineEditor;

    /// <summary>
    /// Двойной клик по тексту открывает его на месте. Это основной путь правки:
    /// отдельный инструмент и модальное окно остались, но нужны теперь только
    /// когда в строку не попасть мышью.
    /// </summary>
    private bool TryBeginInlineEdit(MouseButtonEventArgs e)
    {
        if (_vm == null || _vm.IsBusy || _vm.IsFormMode || _vm.IsDrawing) return false;
        if (_vm.PendingOverlay != null) return false;

        var hit = FindPageAt(e.OriginalSource);
        if (hit == null) return false;
        var (page, element) = hit.Value;
        var scale = page.DisplayScale;
        if (scale <= 0) return false;

        var position = e.GetPosition(element);
        Serilog.Log.Debug("Правка на месте: страница {Page}, точка {X:0.#};{Y:0.#} пт, масштаб {Scale:0.###}",
            page.LogicalIndex + 1, position.X / scale, position.Y / scale, scale);
        _ = BeginInlineEditAsync(page, element, position.X / scale, position.Y / scale, scale);
        return true;
    }

    /// <summary>
    /// Просьба открыть правку от команды или контекстного меню — без мыши.
    /// Путь дальше тот же, что у двойного клика: одна правка текста, одна
    /// реализация.
    /// </summary>
    private void OnInlineEditRequested(object? sender, DocumentViewModel.InlineEditRequest request)
    {
        var element = FindPageElement(request.Page);
        if (element == null)
        {
            Serilog.Log.Warning("Правка на месте: страница {Page} не найдена на экране",
                request.Page.LogicalIndex + 1);
            return;
        }
        var scale = request.Page.DisplayScale;
        if (scale <= 0) return;
        _ = BeginInlineEditAsync(request.Page, element, request.XPt, request.YPt, scale, request.Explicit);
    }

    /// <summary>
    /// Рамка страницы на экране. Страница может быть за пределами видимой
    /// части списка — тогда её контейнера ещё нет, и его надо создать
    /// прокруткой, иначе поле ввода открывать не над чем.
    /// </summary>
    private FrameworkElement? FindPageElement(PageViewModel page)
    {
        var container = PagesList.ItemContainerGenerator.ContainerFromItem(page) as FrameworkElement;
        if (container == null)
        {
            PagesList.ScrollIntoView(page);
            PagesList.UpdateLayout();
            container = PagesList.ItemContainerGenerator.ContainerFromItem(page) as FrameworkElement;
        }
        return container == null ? null : FindPageBorder(container, page);
    }

    private static FrameworkElement? FindPageBorder(DependencyObject node, PageViewModel page)
    {
        if (node is Border { DataContext: PageViewModel found } border && ReferenceEquals(found, page))
            return border;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            if (FindPageBorder(VisualTreeHelper.GetChild(node, i), page) is { } hit)
                return hit;
        }
        return null;
    }

    private async Task BeginInlineEditAsync(
        PageViewModel page, FrameworkElement element, double xPt, double yPt, double scale,
        bool explicitRequest = false)
    {
        if (_vm == null) return;
        CloseInlineEditor();

        // Текстовый блок (черновик или сохранённый) открывается своим
        // редактором; правка строкой — для остального текста.
        if (await _vm.EditTextBlockAsync(page, xPt, yPt))
            return;

        DocumentViewModel.InlineTextTarget? target;
        try
        {
            target = await _vm.FindInlineTextAsync(page, xPt, yPt, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "Поиск текста для правки на месте");
            return;
        }
        if (target == null)
        {
            Serilog.Log.Debug("Правка на месте: в точке {X:0.#};{Y:0.#} пт текста нет", xPt, yPt);
            // Двойной клик по пустому месту — обычное дело, ругаться не за что
            // (выделение слова при этом уже отработало). А вот когда правку
            // попросили кнопкой, промолчать нельзя: человек ждёт либо поля
            // ввода, либо объяснения, почему его нет.
            if (explicitRequest)
                _vm.ExplainNothingToEdit?.Invoke(page, false);
            return;
        }
        Serilog.Log.Debug("Правка на месте: найдено «{Text}», рамка {R}", target.Text, target.RectPt);

        // Под курсором скрытый слой распознавания: буквы на странице — часть
        // изображения, и правка невидимой строки на ней ничего бы не изменила.
        // Поле ввода, после которого страница выглядит по-прежнему, читалось
        // бы как поломка — поэтому объясняем и предлагаем то, что поможет.
        if (target.Hidden)
        {
            if (explicitRequest)
                _vm.ExplainNothingToEdit?.Invoke(page, true);
            else
                _vm.StatusText = Loc.Get("TextEditHiddenLayer");
            return;
        }

        // Строку внутри вложенного объекта иначе не изменить, и цена у такой
        // правки заметная — страница станет изображением. Решает человек, и
        // спросить надо ДО того, как он наберёт текст, а не после.
        if (target.NeedsRasterErase &&
            !ConfirmDialog.Ask(Window.GetWindow(this), Loc.Get("TextEditTitle"),
                Loc.Get("TextEditRasterNeeded"), Loc.Get("TextEditRasterNeededHint"),
                Loc.Get("TextEditRasterAccept")))
        {
            return;
        }

        // Рамка строки — в пунктах; на экране она в единицах WPF и масштабе страницы.
        var rect = new Rect(
            target.RectPt.X * scale, target.RectPt.Y * scale,
            target.RectPt.Width * scale, target.RectPt.Height * scale);

        var editor = InlineTextEditor.Open(
            element, rect, target.Text, target.FontName, target.Bold, target.Italic, target.FontSizePt,
            target.ColorArgb, scale, FontContext());
        if (editor == null) return;
        _inlineEditor = editor;

        var captured = target;
        var owner = _vm!;
        var edit = PendingInlineEdits.Register(owner, editor);
        editor.Finished += (_, result) =>
        {
            if (ReferenceEquals(_inlineEditor, editor)) _inlineEditor = null;
            edit.Finish(editor, () => ApplyResultAsync(result));
        };

        async Task ApplyResultAsync(InlineTextResult? result)
        {
            if (result == null) return;
            if (result.Text == captured.Text && !result.StyleChanged) return;

            // Шрифт строки оставили — а нужных букв в нём может не быть: у
            // встроенного подмножества есть только те, что уже стоят в
            // документе. Отказывать незачем: запись сама напишет строку
            // установленным шрифтом той же гарнитуры. Но сказать об этом надо,
            // иначе чуть изменившийся вид строки останется без объяснения.
            // Когда гарнитуру или начертание меняют, рисует уже новый шрифт, а
            // строка внутри вложенного объекта всегда пишется шрифтом каталога.
            var keepsFont = result.Style.FontFamily.Length == 0 && result.Style.Bold == null &&
                            result.Style.Italic == null && !captured.NeedsRasterErase;
            var substituted = false;
            if (keepsFont)
            {
                try
                {
                    substituted = !await owner.CanRenderInlineAsync(
                        page, captured, result.Text, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "Проверка шрифта при правке на месте");
                }
            }

            owner.ApplyInlineText(page, captured, result.Text, result.Style,
                VisualTreeHelper.GetDpi(this).DpiScaleX,
                substituted ? "TextEditFontSubstituted" : null);
        }
    }

    /// <summary>
    /// Клик мимо строки ПРИМЕНЯЕТ правку, а не выбрасывает её: так ведут себя
    /// все поля правки на месте, и терять набранное из-за случайного клика
    /// человек не обязан. Отказаться можно клавишей Esc.
    /// </summary>
    private void CloseInlineEditor()
    {
        var editor = _inlineEditor;
        _inlineEditor = null;
        editor?.CommitFromOutside();
    }

    private void OnPagesPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null) return;

        // Полосы прокрутки — не документ. Ни один наш обработчик их не касается,
        // иначе мышь достанется руке, а не ползунку.
        if (IsOnScrollBar(e.OriginalSource)) return;

        // Щелчок по странице мимо редактора блока заканчивает ввод (сам
        // редактор — отдельное окно, его щелчки сюда не приходят).
        _vm.CommitTextBlock();

        // Двойной клик обрабатывается ДО выделения текста: иначе второй щелчок
        // уходил бы в выделение слова и правка не начиналась бы никогда.
        if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2 && !_vm.IsMeasuring && TryBeginInlineEdit(e))
        {
            e.Handled = true;
            return;
        }

        // Режим заполнения формы: щелчок по полю уходит в поле PDF. Мимо полей
        // документ ведёт себя как при чтении — выделяется текст, работают
        // ссылки и рука, — а набранное в поле фиксируется. Раньше любой
        // щелчок в этом режиме уходил в движок PDF, и выделить текст или
        // подвинуть страницу было нельзя, пока не найдёшь, как выйти.
        if (_vm.IsFormMode && _vm.PendingOverlay == null &&
            e.ChangedButton == MouseButton.Left && FindPageAt(e.OriginalSource) is { } formHit)
        {
            var (formPage, formElement) = formHit;
            var formScale = formPage.DisplayScale;
            if (formScale > 0)
            {
                var formPos = e.GetPosition(formElement);
                var xPt = formPos.X / formScale;
                var yPt = formPos.Y / formScale;
                var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                // Кнопка с переходом («Далее», «На сайт») — ссылка и в этом режиме.
                if (IsButtonLink(formPage, xPt, yPt, formPos) is { } buttonLink)
                {
                    _vm.ActivateLink(buttonLink);
                    e.Handled = true;
                    return;
                }
                // Пока поля страницы не прочитаны, решает движок: так первый
                // щелчок после включения режима не промахивается.
                if (!formPage.FormAreasLoaded || _vm.FormFieldAt(formPage, xPt, yPt) != null)
                {
                    _ = _vm.EnsureFormAreasAsync(formPage);
                    // Двойной щелчок по слову поля выделяет слово, щелчок с
                    // Shift тянет выделение от курсора, протяжка мышью — тоже.
                    if (e.ClickCount == 2)
                        _ = _vm.FormDoubleClickAsync(formPage, xPt, yPt, dpi);
                    else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                        _ = _vm.FormShiftClickAsync(formPage, xPt, yPt, dpi);
                    else
                        _ = _vm.FormClickAsync(formPage, xPt, yPt, dpi);
                    if (e.ClickCount == 1 &&
                        _vm.FormFieldAt(formPage, xPt, yPt) is { Kind: NexusPdf.Pdf.Abstractions.PdfFormFieldKind.Text })
                    {
                        _formDragPage = formPage;
                        _formDragElement = formElement;
                        _formDragStart = formPos;
                        _formDragMoved = false;
                        PagesList.CaptureMouse();
                    }
                    PagesList.Focus(); // клавиатура должна идти в поле
                    e.Handled = true;
                    return;
                }
                if (_vm.HasActiveFormPage)
                    _ = _vm.ReleaseFormFieldAsync(dpi);
            }
        }

        // Измерение: каждый щелчок — точка; двойной щелчок заканчивает ломаную.
        // Мимо страницы — обычное поведение (рука), чтобы можно было подвинуть лист.
        if (_vm.IsMeasuring && _vm.PendingOverlay == null && e.ChangedButton == MouseButton.Left &&
            FindPageAt(e.OriginalSource) is { } measureHit)
        {
            var (measurePage, measureElement) = measureHit;
            var measureScale = measurePage.DisplayScale;
            if (measureScale <= 0) return;
            var measurePos = e.GetPosition(measureElement);
            if (e.ClickCount >= 2)
            {
                _vm.FinishMeasurement();
            }
            else
            {
                _vm.MeasureClick(measurePage, measurePos.X / measureScale, measurePos.Y / measureScale,
                    (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift,
                    (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt);
            }
            PagesList.Focus(); // Enter, Backspace и Esc должны дойти до измерения
            e.Handled = true;
            return;
        }

        // Инструмент «Текст»: щелчок — блок, растущий вправо, протянутая
        // рамка — блок заданной ширины; щелчок по блоку — снова писать в нём.
        if (_vm.IsTextTool && _vm.PendingOverlay == null && e.ChangedButton == MouseButton.Left &&
            FindPageAt(e.OriginalSource) is { } textHit)
        {
            _vm.CommitTextBlock();
            var (textPage, textElement) = textHit;
            var textScale = textPage.DisplayScale;
            if (textScale <= 0) return;
            var textPos = e.GetPosition(textElement);
            _dragPage = textPage;
            _dragElement = textElement;
            _dragStartPt = new Point(textPos.X / textScale, textPos.Y / textScale);
            _textToolDrag = true;
            _vm.ClearTextHover();
            PagesList.CaptureMouse();
            PagesList.Focus();
            e.Handled = true;
            return;
        }

        // Режим рисования: мышь ведёт штрих и не выделяет текст.
        if (_vm.IsDrawing && _vm.PendingOverlay == null)
        {
            var drawHit = FindPageAt(e.OriginalSource);
            if (drawHit == null) return;
            var (drawPage, drawElement) = drawHit.Value;
            var drawScale = drawPage.DisplayScale;
            if (drawScale <= 0) return;
            var drawPos = e.GetPosition(drawElement);
            _drawPage = drawPage;
            _drawElement = drawElement;
            _vm.BeginStroke(drawPage, drawPos.X / drawScale, drawPos.Y / drawScale);
            PagesList.CaptureMouse();
            PagesList.Focus();
            e.Handled = true;
            return;
        }

        if (_vm.PendingOverlay == null)
        {
            // Обычный просмотр: клик по ссылке — переход, иначе начало выделения текста.
            var readHit = FindPageAt(e.OriginalSource);
            if (readHit == null)
            {
                // Мимо страницы — поле вокруг неё. Тащить оттуда можно только
                // сам документ, и это ровно то, чего от пустого места и ждут.
                if (BeginPan(e)) e.Handled = true;
                return;
            }
            var (readPage, readElement) = readHit.Value;
            var readScale = readPage.DisplayScale;
            if (readScale <= 0) return;
            var readPos = e.GetPosition(readElement);
            var readPt = new Point(readPos.X / readScale, readPos.Y / readScale);

            // Выбранный объект перехватывает клик первым: иначе его нельзя
            // ни подвинуть, ни растянуть — рамка была бы украшением.
            var handle = _vm.HitObjectHandle(readPage, readPt.X, readPt.Y);
            if (handle != NexusPdf.Ux.ResizeHandle.None)
            {
                _objectPage = readPage;
                _objectElement = readElement;
                _objectStartPt = readPt;
                _vm.BeginObjectDrag(handle, readPt.X, readPt.Y);
                PagesList.CaptureMouse();
                e.Handled = true;
                return;
            }

            if (_vm.SelectObjectAt(readPage, readPt.X, readPt.Y))
            {
                _objectPage = readPage;
                _objectElement = readElement;
                _objectStartPt = readPt;
                _vm.BeginObjectDrag(NexusPdf.Ux.ResizeHandle.Move, readPt.X, readPt.Y);
                PagesList.CaptureMouse();
                PagesList.Focus();      // Delete и стрелки должны дойти до документа
                e.Handled = true;
                return;
            }

            // Клик мимо объектов снимает выделение: рамка не должна висеть
            // на объекте, о котором пользователь уже забыл.
            _vm.ClearObjectSelection();

            // Поле формы: заполнение включается само, и этот же щелчок ставит
            // курсор в поле. Отдельно включать режим больше не нужно. Кнопка
            // с переходом — ссылка: по ней переходят, а не начинают заполнять.
            if (_vm.FormFieldAt(readPage, readPt.X, readPt.Y) != null && IsButtonLink(readPage, readPt.X, readPt.Y, readPos) == null)
            {
                _ = _vm.FillFieldAtAsync(readPage, readPt.X, readPt.Y, VisualTreeHelper.GetDpi(this).DpiScaleX);
                PagesList.Focus(); // клавиатура должна идти в поле
                e.Handled = true;
                return;
            }

            if (_vm.LinkAt(readPage, readPos.X, readPos.Y) is { } link)
            {
                _vm.ActivateLink(link);
                e.Handled = true;
                return;
            }

            // Пустое место страницы: там нечего выделять, зато есть что
            // подвинуть. Проверка по тому же кэшу, что и курсор, — рука не
            // может обещать одно, а нажатие делать другое.
            _ = _vm.EnsureTextAreasAsync(readPage);
            if (!_vm.HasTextAt(readPage, readPos.X, readPos.Y) && BeginPan(e))
            {
                e.Handled = true;
                return;
            }

            _selectionPage = readPage;
            _selectionElement = readElement;
            _selectionStarted = false;
            _ = BeginSelectionAsync(readPage, readPos.X / readScale, readPos.Y / readScale);
            PagesList.Focus(); // Ctrl+C должен дойти до документа
            return;
        }

        var hit = FindPageAt(e.OriginalSource);
        if (hit == null) return;
        var (page, element) = hit.Value;
        var scale = page.DisplayScale;
        if (scale <= 0) return;
        var position = e.GetPosition(element);

        if (_vm.PendingOverlay.RectFactory != null)
        {
            // Начало растягивания рамки.
            _dragPage = page;
            _dragElement = element;
            _dragStartPt = new Point(position.X / scale, position.Y / scale);
            PagesList.CaptureMouse();
        }
        else
        {
            _vm.PlacePendingOverlay(page, position.X / scale, position.Y / scale);
        }
        e.Handled = true;
    }

    // ----- Выделение текста и ссылки -----

    private PageViewModel? _selectionPage;
    private FrameworkElement? _selectionElement;
    private bool _selectionStarted;

    private async Task BeginSelectionAsync(PageViewModel page, double xPt, double yPt)
    {
        if (_vm == null) return;
        _selectionStarted = await _vm.BeginTextSelectionAsync(page, xPt, yPt);
        if (!_selectionStarted)
            _vm.ClearTextSelection(); // клик по пустому месту снимает прежнее выделение
    }

    // Перетаскивание выбранного объекта
    private PageViewModel? _objectPage;
    private FrameworkElement? _objectElement;
    private Point _objectStartPt;

    // ----- Перестановка разделов правой панели -----

    private Services.Ux.ToolGroup? _groupDrag;
    private FrameworkElement? _groupGrip;

    /// <summary>
    /// Перестановка разделов сделана своими руками, а не библиотекой
    /// перетаскивания: та вешает обработчики на элемент-источник, а внутри
    /// заголовка Expander мышь захватывает его ToggleButton, и события до
    /// источника уже не доходят. Здесь захват берётся сразу на ручке, поэтому
    /// движение отслеживается до самого отпускания.
    /// </summary>
    private void OnGroupGripDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: Services.Ux.ToolGroup group } grip) return;
        _groupDrag = group;
        _groupGrip = grip;
        grip.Opacity = 1.0;
        grip.CaptureMouse();
        e.Handled = true;
    }

    private void OnGroupGripMove(object sender, MouseEventArgs e)
    {
        if (_groupDrag == null || _groupGrip == null) return;
        if (e.LeftButton != MouseButtonState.Pressed)
            ReleaseGroupGrip();
    }

    private void OnGroupGripUp(object sender, MouseButtonEventArgs e)
    {
        if (_groupDrag == null) return;
        var group = _groupDrag;
        var index = GroupIndexAt(e.GetPosition(ToolGroups));
        ReleaseGroupGrip();
        if (Window.GetWindow(this) is MainWindow window)
            window.ViewModel.Tools.MoveGroup(group, index);
        e.Handled = true;
    }

    private void OnGroupGripLost(object sender, MouseEventArgs e) => ReleaseGroupGrip();

    private void ReleaseGroupGrip()
    {
        if (_groupGrip != null)
        {
            _groupGrip.Opacity = 0.5;
            if (_groupGrip.IsMouseCaptured)
                _groupGrip.ReleaseMouseCapture();
        }
        _groupDrag = null;
        _groupGrip = null;
    }

    /// <summary>
    /// Куда встанет раздел, если отпустить здесь. Считается по серединам
    /// заголовков: пока курсор выше середины раздела, вставка идёт ПЕРЕД ним.
    /// </summary>
    private int GroupIndexAt(Point position)
    {
        for (var i = 0; i < ToolGroups.Items.Count; i++)
        {
            if (ToolGroups.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
                continue;
            var top = container.TranslatePoint(new Point(0, 0), ToolGroups).Y;
            if (position.Y < top + container.ActualHeight / 2)
                return i;
        }
        return ToolGroups.Items.Count;
    }

    // ----- Ведение страницы рукой -----

    private bool _panning;
    private Point _panStart;
    private Point _panOffset;

    /// <summary>
    /// Есть ли куда двигать. Рука над страницей, которая и так помещается
    /// целиком, обманывает: нажмёшь — ничего не произойдёт.
    /// </summary>
    private bool CanPan()
    {
        HookScroller();
        if (_scroller == null || _vm == null) return false;
        if (_vm.IsOrganizeMode || _vm.IsFormMode || _vm.IsDrawing || _vm.PendingOverlay != null)
            return false;
        return _scroller.ExtentHeight > _scroller.ViewportHeight + 1 ||
               _scroller.ExtentWidth > _scroller.ViewportWidth + 1;
    }

    private bool BeginPan(MouseButtonEventArgs e)
    {
        if (!CanPan() || _scroller == null) return false;
        _panning = true;
        _panStart = e.GetPosition(PagesList);
        _panOffset = new Point(_scroller.HorizontalOffset, _scroller.VerticalOffset);
        PagesList.Cursor = HandCursors.Grab;
        PagesList.CaptureMouse();
        PagesList.Focus();
        return true;
    }

    private void EndPan()
    {
        if (!_panning) return;
        _panning = false;
        if (PagesList.IsMouseCaptured)
            PagesList.ReleaseMouseCapture();
        PagesList.Cursor = CanPan() ? HandCursors.Open : Cursors.Arrow;
    }

    private void OnPagesPreviewMouseMove(object sender, MouseEventArgs e)
    {
        // Перетаскивание выбранного объекта — раньше всего остального:
        // мышь захвачена именно им.
        if (_objectPage != null && _objectElement != null && _vm != null)
        {
            if (e.LeftButton != MouseButtonState.Pressed || !PagesList.IsMouseCaptured)
            {
                EndObjectDrag(e, commit: false);
                return;
            }
            var scale = _objectPage.DisplayScale;
            if (scale > 0)
            {
                var pos = e.GetPosition(_objectElement);
                _vm.UpdateObjectDrag(pos.X / scale - _objectStartPt.X, pos.Y / scale - _objectStartPt.Y);
            }
            e.Handled = true;
            return;
        }

        // Протяжка выделения в поле формы: точка за точкой, не чаще, чем
        // движок успевает. Пока мышь не сдвинулась дальше дрожания руки —
        // это щелчок, а не протяжка.
        if (_formDragPage != null && _formDragElement != null && _vm != null)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndFormDrag();
                return;
            }
            var formPos = e.GetPosition(_formDragElement);
            _formDragMoved |= Math.Abs(formPos.X - _formDragStart.X) >= SystemParameters.MinimumHorizontalDragDistance ||
                              Math.Abs(formPos.Y - _formDragStart.Y) >= SystemParameters.MinimumVerticalDragDistance;
            var formScale = _formDragPage.DisplayScale;
            if (_formDragMoved && formScale > 0)
                _ = SendFormDragAsync(new Point(formPos.X / formScale, formPos.Y / formScale));
            e.Handled = true;
            return;
        }

        // Протяжка выделения текста.
        if (_selectionPage != null && _selectionElement != null && _vm != null)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                _selectionPage = null;
                _selectionElement = null;
            }
            else if (_selectionStarted)
            {
                var scale = _selectionPage.DisplayScale;
                if (scale > 0)
                {
                    var pos = e.GetPosition(_selectionElement);
                    _ = _vm.UpdateTextSelectionAsync(_selectionPage, pos.X / scale, pos.Y / scale);
                }
                e.Handled = true;
                return;
            }
        }

        // Ведение штриха.
        if (_drawPage != null && _drawElement != null && _vm != null)
        {
            if (e.LeftButton != MouseButtonState.Pressed || !PagesList.IsMouseCaptured)
            {
                ResetDrag();
                return;
            }
            var drawScale = _drawPage.DisplayScale;
            if (drawScale > 0)
            {
                var pos = e.GetPosition(_drawElement);
                _vm.ContinueStroke(_drawPage, pos.X / drawScale, pos.Y / drawScale,
                    (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
            }
            e.Handled = true;
            return;
        }

        // Ведение страницы рукой.
        if (_panning)
        {
            if (e.LeftButton != MouseButtonState.Pressed || !PagesList.IsMouseCaptured)
            {
                EndPan();
                return;
            }
            var now = e.GetPosition(PagesList);
            _scroller!.ScrollToHorizontalOffset(_panOffset.X - (now.X - _panStart.X));
            _scroller.ScrollToVerticalOffset(_panOffset.Y - (now.Y - _panStart.Y));
            e.Handled = true;
            return;
        }

        // Измерение: точка под курсором (с привязкой) и живая величина.
        if (_vm is { IsMeasuring: true } && _dragPage == null)
        {
            if (FindPageAt(e.OriginalSource) is { } measureHit)
            {
                var (measurePage, measureElement) = measureHit;
                var measureScale = measurePage.DisplayScale;
                if (measureScale > 0)
                {
                    var measurePos = e.GetPosition(measureElement);
                    _vm.MeasureHover(measurePage, measurePos.X / measureScale, measurePos.Y / measureScale,
                        (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift,
                        (Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt);
                }
            }
            else
            {
                _vm.MeasureHoverLeave();
            }
            if (PagesList.Cursor != Cursors.Cross)
                PagesList.Cursor = Cursors.Cross;
            return;
        }

        // Курсор-рука над ссылкой (попадание проверяется по кэшу, без вызовов движка).
        if (_vm != null && _dragPage == null)
        {
            Cursor wanted;
            if (IsOnScrollBar(e.OriginalSource))
            {
                // Курсор задаётся всему списку и наследуется полосами прокрутки.
                // Над ними он обязан быть обычным: рука там обещает то, чего
                // не будет, — документ за полосу не тащится.
                wanted = Cursors.Arrow;
            }
            else if (FindPageAt(e.OriginalSource) is { } hoverHit)
            {
                var (hoverPage, hoverElement) = hoverHit;
                _ = _vm.EnsureLinksAsync(hoverPage);
                var hoverPos = e.GetPosition(hoverElement);
                _ = _vm.EnsureTextAreasAsync(hoverPage);
                _ = _vm.EnsureFormAreasAsync(hoverPage);
                _ = _vm.EnsureStoredTextBlocksAsync(hoverPage);
                var overLink = _vm.LinkAt(hoverPage, hoverPos.X, hoverPos.Y) != null;
                var hoverScale = hoverPage.DisplayScale;
                // Инструмент «Текст» подсвечивает, куда ляжет текст: блок, клетку, строку.
                if (_vm.IsTextTool && hoverScale > 0)
                    _vm.UpdateTextHover(hoverPage, hoverPos.X / hoverScale, hoverPos.Y / hoverScale);
                var field = _vm.PendingOverlay == null && hoverScale > 0
                    ? _vm.FormFieldAt(hoverPage, hoverPos.X / hoverScale, hoverPos.Y / hoverScale)
                    : null;
                // Текстовый курсор — ТОЛЬКО над текстом. Раньше он стоял над всей
                // страницей, и программа выглядела так, будто везде можно печатать.
                // Над полем формы курсор говорит, что туда можно писать или нажать.
                wanted = field != null
                        ? field.Kind is NexusPdf.Pdf.Abstractions.PdfFormFieldKind.Text ? Cursors.IBeam : Cursors.Hand
                    : overLink ? Cursors.Hand
                    : _vm.PendingOverlay != null ? Cursors.Cross
                    : _vm.IsTextTool ? Cursors.IBeam
                    : _vm.HasTextAt(hoverPage, hoverPos.X, hoverPos.Y) ? Cursors.IBeam
                    // Пустое место страницы, которая не влезла в окно: отсюда
                    // её можно взять рукой и подвинуть.
                    : CanPan() ? HandCursors.Open
                    : Cursors.Arrow;
            }
            else
            {
                _vm.ClearTextHover();
                // Поле вокруг страницы: там ни текста, ни ссылок — только рука.
                wanted = _vm.PendingOverlay != null ? Cursors.Cross
                    : CanPan() ? HandCursors.Open
                    : Cursors.Arrow;
            }
            if (PagesList.Cursor != wanted)
                PagesList.Cursor = wanted;
        }

        if (_dragPage == null || _dragElement == null) return;
        // Кнопку отпустили вне окна / capture отобран системой — сбрасываем,
        // иначе устаревший _dragStartPt породил бы ложную аннотацию.
        if (e.LeftButton != MouseButtonState.Pressed || !PagesList.IsMouseCaptured)
        {
            ResetDrag();
            return;
        }
        _dragPage.DragPreviewRect = DragRectPt(e);
    }

    private void OnPagesPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_formDragPage != null)
        {
            EndFormDrag();
            e.Handled = true;
            return;
        }

        if (_panning)
        {
            EndPan();
            e.Handled = true;
            return;
        }

        if (_objectPage != null)
        {
            EndObjectDrag(e, commit: true);
            e.Handled = true;
            return;
        }

        if (_drawPage != null && _vm != null)
        {
            var strokePage = _drawPage;
            _drawPage = null;
            _drawElement = null;
            if (PagesList.IsMouseCaptured)
                PagesList.ReleaseMouseCapture();
            _vm.EndStroke(strokePage);
            e.Handled = true;
            return;
        }

        if (_selectionPage != null)
        {
            _selectionPage = null;
            _selectionElement = null;
            // Выделение остаётся на экране до следующего клика — его можно копировать.
        }
        if (_dragPage == null || _dragElement == null) return;
        var page = _dragPage;
        var rect = DragRectPt(e);
        page.DragPreviewRect = null;
        _dragPage = null;
        _dragElement = null;
        PagesList.ReleaseMouseCapture();
        if (_textToolDrag)
        {
            _textToolDrag = false;
            // Меньше 8 пт — это щелчок, а не рамка: рука дрогнула.
            if (rect.Width < MinimumTextFrameDragPt && rect.Height < MinimumTextFrameDragPt)
                _ = TextToolClickAsync(page, _dragStartPt);
            else if (_vm != null)
                _ = _vm.BeginTextBlockInRectAsync(page,
                    new NexusPdf.Pdf.Abstractions.OverlayBox(rect.X, rect.Y, rect.Width, rect.Height));
            e.Handled = true;
            return;
        }
        _vm?.PlacePendingRect(page, rect);
        e.Handled = true;
    }

    // ----- Текстовые блоки -----

    private const double MinimumTextFrameDragPt = 8;
    private bool _textToolDrag;
    private Text.TextBlockHost? _textHost;

    private async Task TextToolClickAsync(PageViewModel page, Point pointPt)
    {
        if (_vm == null) return;
        await _vm.TextToolClickAsync(page, pointPt.X, pointPt.Y);
    }

    private void OnTextBlockEditStarted(object? sender, DocumentViewModel.TextBlockEdit edit)
    {
        CloseInlineEditor();
        _textHost?.Close();
        _textHost = null;
        if (PageElementOf(edit.Page) is not { } element)
        {
            _vm?.CommitTextBlock();
            return;
        }
        if (_vm == null) return;
        var host = new Text.TextBlockHost(element, edit.Page, edit, _vm, FontContext());
        host.Canvas.CommitRequested += (_, _) => _vm?.CommitTextBlock();
        host.Canvas.TabRequested += OnEditorTab;
        host.Canvas.InputRejected += (_, key) =>
        {
            if (_vm != null) _vm.StatusText = Loc.Get(key);
        };
        _textHost = host;
        host.Open();
        TextPanelFamily.Configure(null, _vm.TextFamily, FontContext());
    }

    private void OnTextEditorFocusRequested(object? sender, EventArgs e) => _textHost?.FocusEditor();

    /// <summary>Tab в блоке-клетке — следующая клетка; нет её — обычный Tab в тексте.</summary>
    private async void OnEditorTab(object? sender, Text.TabRequestedEventArgs e)
    {
        if (_vm == null || sender is not Text.TextBlockCanvas canvas) return;
        if (!await _vm.MoveToNextCellAsync(e.Backwards))
            canvas.InsertTab();
    }

    private void OnTextPanelFamilyChanged(object? sender, EventArgs e) => _vm?.SetTextFamily(TextPanelFamily.Family);

    private void OnTextBlockEditEnded(object? sender, EventArgs e)
    {
        var host = _textHost;
        _textHost = null;
        host?.Close();
        if (host != null)
            PagesList.Focus();
    }

    /// <summary>Элемент страницы на экране (рамка с её изображением) по модели страницы.</summary>
    private FrameworkElement? PageElementOf(PageViewModel page)
    {
        if (PagesList.ItemContainerGenerator.ContainerFromItem(page) is not DependencyObject container)
            return null;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(container);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is Border { DataContext: PageViewModel found } border && ReferenceEquals(found, page))
                return border;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                queue.Enqueue(VisualTreeHelper.GetChild(node, i));
        }
        return null;
    }

    /// <summary>
    /// Завершение перетаскивания объекта. Правка применяется ОДНОЙ операцией
    /// на отпускание кнопки: применять её на каждое движение мыши значило бы
    /// перерисовывать страницу движком по десять раз в секунду и заваливать
    /// историю отмены.
    /// </summary>
    private void EndObjectDrag(MouseEventArgs e, bool commit)
    {
        var page = _objectPage;
        var element = _objectElement;
        _objectPage = null;
        _objectElement = null;
        if (PagesList.IsMouseCaptured)
            PagesList.ReleaseMouseCapture();
        if (_vm == null || page == null || element == null) return;

        if (!commit)
        {
            _vm.CancelObjectDrag();
            return;
        }

        var scale = page.DisplayScale;
        if (scale <= 0)
        {
            _vm.CancelObjectDrag();
            return;
        }
        var pos = e.GetPosition(element);
        _vm.CommitObjectDrag(pos.X / scale - _objectStartPt.X, pos.Y / scale - _objectStartPt.Y);
    }

    private Rect DragRectPt(MouseEventArgs e)
    {
        var scale = _dragPage!.DisplayScale;
        var position = e.GetPosition(_dragElement);
        var current = new Point(
            Math.Clamp(position.X / scale, 0, _dragPage.SizePt.WidthPoints),
            Math.Clamp(position.Y / scale, 0, _dragPage.SizePt.HeightPoints));
        return new Rect(_dragStartPt, current);
    }

    private void PrepareReader(DocumentViewModel document)
    {
        // При первом измерении WPF ещё не знает ширину боковых панелей.
        // Карточки должны пройти раскладку и начать рендер, но показывать их
        // в исходных 100 % до первой подгонки нельзя.
        var opening = document.ViewportWidth <= 50 && !document.IsOrganizeMode &&
                      document.FitMode != DocumentViewModel.ZoomFit.Manual;
        PagesList.Opacity = opening ? 0 : 1;
        HookScroller();
        FitToViewport();
        if (!opening) return;

        _ = Dispatcher.InvokeAsync(() =>
        {
            // За время раскладки пользователь мог уже перейти на другую вкладку.
            if (!ReferenceEquals(_vm, document)) return;
            HookScroller(); // шаблон списка мог появиться только при измерении
            FitToViewport();
            PagesList.Opacity = 1;
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void HookScroller()
    {
        if (_scroller != null) return;
        _scroller = FindDescendant<ScrollViewer>(PagesList);
        if (_scroller == null) return;
        _scroller.ScrollChanged += (_, args) =>
        {
            if (_vm == null) return;
            // Редактор блока — отдельное окно поверх страницы: за прокруткой и
            // масштабом он следует сам по этому сигналу.
            _textHost?.Sync();
            // Prefer the next screenful in the direction of travel. At high
            // memory pressure realize only the visible items.
            if (Math.Abs(args.VerticalChange) > 0.1)
            {
                var mem = GC.GetGCMemoryInfo();
                bool pressure = mem.HighMemoryLoadThresholdBytes > 0 &&
                    mem.MemoryLoadBytes >= mem.HighMemoryLoadThresholdBytes * 0.90;
                var window = pressure ? new VirtualizationCacheLength(0, 0)
                    : args.VerticalChange > 0 ? new VirtualizationCacheLength(0.25, 1)
                    : new VirtualizationCacheLength(1, 0.25);
                if (VirtualizingPanel.GetCacheLength(PagesList) != window)
                    VirtualizingPanel.SetCacheLength(PagesList, window);
            }
            if (_pendingRotation == 0 || _pendingRotation != _explicitScrolls)
                _vm.UpdateCurrentPage(args.VerticalOffset, args.ViewportHeight);
            // На каждое изменение размера области: открылась панель справа —
            // документ обязан вписаться в остаток окна сам, а не уехать под неё.
            // Вертикальная полоса прокрутки у списка страниц ПОСТОЯННАЯ (не
            // Auto) намеренно: автоматическая появлялась после первой подгонки
            // по ширине, съедала 17 px, и первый же жест прокрутки пересчитывал
            // масштаб — на 1366×768 документ заметно «дёргался», прежде чем
            // поехать.
            _vm.ApplyViewport(args.ViewportWidth, args.ViewportHeight);
        };
        FitToViewport();
    }

    /// <summary>
    /// Подгонка по ТЕКУЩЕМУ размеру области просмотра, не дожидаясь события
    /// прокрутки. Раньше первая подгонка жила только в ScrollChanged, а оно при
    /// открытии успевало отработать ДО подписки (раскладка завершается раньше
    /// Loaded): документ показывался в 100 %, и подгонка срабатывала на первом
    /// движении колеса — это и был «скачок масштаба при прокрутке». Если
    /// область ещё не разложена, подписка выше поймает её первое измерение.
    /// </summary>
    private void FitToViewport()
    {
        if (_vm == null || _scroller == null) return;
        _vm.SetDpiScale(VisualTreeHelper.GetDpi(this).DpiScaleX);
        if (_scroller.ViewportWidth > 0)
            _vm.ApplyViewport(_scroller.ViewportWidth, _scroller.ViewportHeight);
    }

    /// <summary>Окно переехало на монитор с другой плотностью — растры нужны в его пикселях.</summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _vm?.SetDpiScale(newDpi.DpiScaleX);
    }

    // ----- Пересборка страниц: прокрутка и фокус остаются на месте -----

    private double _organizeOffsetBeforeRebuild = -1;
    private double _readingOffsetBeforeRebuild = -1;
    private bool _organizeHadFocus;
    private int _explicitScrolls;

    /// <summary>
    /// Любая правка пересобирает карточки страниц. Список при этом мог
    /// отпрыгнуть к началу, а фокус клавиатуры — пропасть вместе с карточкой,
    /// и после поворота страницы переставали слушаться Delete и стрелки.
    /// Здесь запоминается, где были, а после пересборки — возвращается.
    /// </summary>
    private void OnPagesRebuilding(object? sender, EventArgs e)
    {
        _vm?.CommitTextBlock();
        // A hidden organizer has no position to restore. In particular its
        // zero offset must not override a jump made just after switching modes.
        _organizeOffsetBeforeRebuild = OrganizeList.IsVisible
            ? FindDescendant<ScrollViewer>(OrganizeList)?.VerticalOffset ?? -1 : -1;
        _readingOffsetBeforeRebuild = _scroller?.VerticalOffset ?? -1;
        _organizeHadFocus = OrganizeList.IsKeyboardFocusWithin;
    }

    private void OnPagesRebuilt(object? sender, EventArgs e)
    {
        var document = _vm;
        var organizeOffset = _organizeOffsetBeforeRebuild;
        var readingOffset = _readingOffsetBeforeRebuild;
        var hadFocus = _organizeHadFocus;
        var scrollsBefore = _explicitScrolls;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (_vm == null || _vm != document) return;
            if (organizeOffset >= 0 && scrollsBefore == _explicitScrolls && OrganizeList.IsVisible &&
                FindDescendant<ScrollViewer>(OrganizeList) is { } organizeScroller &&
                Math.Abs(organizeScroller.VerticalOffset - organizeOffset) > 0.5)
                organizeScroller.ScrollToVerticalOffset(organizeOffset);
            // Команда, которая сама перевела к странице, важнее прежнего места.
            if (scrollsBefore == _explicitScrolls && readingOffset >= 0 && _scroller != null &&
                Math.Abs(_scroller.VerticalOffset - readingOffset) > 0.5)
                _scroller.ScrollToVerticalOffset(readingOffset);
            if (hadFocus && scrollsBefore == _explicitScrolls && _vm.IsOrganizeMode)
                FocusOrganizer();
        }));
    }

    /// <summary>Фокус — на первую выбранную карточку, чтобы стрелки шли от неё; иначе на список.</summary>
    private void FocusOrganizer()
    {
        var first = _vm?.OrganizeSelectedPages.FirstOrDefault();
        if (first != null && OrganizeList.ItemContainerGenerator.ContainerFromItem(first) is ListBoxItem item)
            item.Focus();
        else
            OrganizeList.Focus();
    }

    private int _pendingRotation;

    private void OnRotationChanged(object? sender, EventArgs e)
    {
        if (_vm is not { IsOrganizeMode: false } document) return;
        var page = document.CurrentPageNumber;
        var offset = document.ReadingOffset;
        var request = _pendingRotation = ++_explicitScrolls;
        // Let the virtualising panel measure the new card extents first. Ignore
        // intermediate offsets and never override a newer navigation request.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (_pendingRotation != request) return;
            _pendingRotation = 0;
            if (_vm != document || request != _explicitScrolls || document.IsOrganizeMode ||
                page < 1 || page > document.PageCount) return;
            HookScroller();
            FitToViewport();
            _scroller?.ScrollToHorizontalOffset(0);
            // Keep the reading marker (one third down the viewport) on this
            // page when a wide and a tall sheet trade places in the layout.
            var height = Math.Max(1, document.Pages[page - 1].ViewHeightDiu);
            var marker = document.ViewportHeight / 3;
            var anchored = Math.Clamp(offset * height, 1 - marker, height - marker);
            document.GoToPage(page, anchored / height);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnScrollToPage(object? sender, int pageIndex)
    {
        _explicitScrolls++;
        HookScroller();
        if (_vm == null || _scroller == null) return;
        if (_vm.IsOrganizeMode)
        {
            OrganizeList.ScrollIntoView(_vm.Pages[Math.Clamp(pageIndex, 0, _vm.Pages.Count - 1)]);
            return;
        }
        _scroller.ScrollToVerticalOffset(Math.Max(0, _vm.GetPageTop(pageIndex) + _vm.JumpOffset));
    }

    private void OnPagesMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_vm == null || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        if (e.Delta != 0) _vm.SetZoom(NexusPdf.Ux.ZoomSteps.Next(_vm.Zoom, e.Delta > 0, 1.10));
        e.Handled = true;
    }

    private void OnThumbSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm == null || _syncingThumbSelection) return;
        // Реагируем только на выбор пользователем (мышь/клавиатура внутри списка).
        if (!ThumbList.IsKeyboardFocusWithin && !ThumbList.IsMouseOver) return;
        if (ThumbList.SelectedIndex >= 0)
        {
            _syncingThumbSelection = true;
            try
            {
                _vm.GoToPage(ThumbList.SelectedIndex + 1);
            }
            finally
            {
                _syncingThumbSelection = false;
            }
        }
    }

    // ----- Контекстные меню -----

    /// <summary>
    /// Меню собирается из реестра команд, поэтому названия, значки и
    /// доступность совпадают с панелями. Окно ищется вверх по дереву: вкладку
    /// можно открепить в отдельное окно, и там своя модель.
    /// </summary>
    /// <summary>Недавние шрифты, шрифты документа и запоминание выбора для списка шрифтов.</summary>
    private Text.FontPickerContext? FontContext()
    {
        var services = (Window.GetWindow(this) as MainWindow)?.ViewModel.Shared;
        var document = _vm?.Document;
        if (services == null || document == null)
            return null;
        return new Text.FontPickerContext(
            services.Settings.RecentFonts.ToList(),
            () => document.PrimaryHandle.GetDocumentFontNamesAsync(30, CancellationToken.None),
            family =>
            {
                services.Settings.TouchRecentFont(family);
                services.SaveSettings();
            });
    }

    private Services.Ux.UxCommandHub? Hub =>
        (Window.GetWindow(this) as MainWindow)?.ViewModel.Ux;

    private void OnPagesRightClick(object sender, MouseButtonEventArgs e)
    {
        // Правая кнопка посреди измерения заканчивает ломаную, как в чертёжных
        // программах; меню здесь только мешало бы.
        if (_vm is { IsMeasuring: true, HasMeasureInProgress: true })
        {
            _vm.FinishMeasurement();
            e.Handled = true;
            return;
        }
        if (ShowPageContextMenu(e.GetPosition(PagesList)))
            e.Handled = true;
    }

    /// <summary>
    /// Калибровка: человек указал отрезок, теперь называет его настоящую длину.
    /// Число можно ввести с единицей («22080 мм», «22,08 m»); без неё берётся
    /// единица, выбранная на панели.
    /// </summary>
    private void OnCalibrationRequested(object? sender, DocumentViewModel.CalibrationRequest request)
    {
        if (_vm == null) return;
        var paperMm = request.PaperLengthPt * NexusPdf.Pdf.Abstractions.MeasurementMath.PtToMm;
        var answer = TextPromptDialog.Ask(Window.GetWindow(this),
            Loc.Get("MeasureCalibrateTitle"),
            Loc.F("MeasureCalibratePrompt", paperMm.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture),
                DocumentViewModel.UnitSymbol(_vm.MeasureUnit)),
            "");
        if (answer == null)
        {
            _vm.CancelCalibration();
            return;
        }
        if (!NexusPdf.Pdf.Abstractions.MeasurementMath.TryParseLength(answer, _vm.MeasureUnit, out var value, out var unit) || value <= 0)
        {
            ErrorDialog.Show(Window.GetWindow(this), Loc.Get("MeasureCalibrateTitle"),
                Loc.Get("MeasureCalibrateBadNumber"), answer);
            _vm.CancelCalibration();
            return;
        }
        _vm.ApplyCalibration(request.PaperLengthPt, value, unit);
    }

    /// <summary>
    /// Меню страницы в точке. Точка, а не источник события: то же меню
    /// открывается долгим удержанием пальца и кнопкой пера, где никакого
    /// «источника клика» нет.
    /// </summary>
    private bool ShowPageContextMenu(Point pointInList)
    {
        if (_vm == null || Hub is not { } hub) return false;
        var hit = FindPageAt(PagesList.InputHitTest(pointInList) as DependencyObject
                             ?? (object)PagesList);
        if (hit == null) return false;
        var (page, element) = hit.Value;
        var position = PagesList.TranslatePoint(pointInList, element);

        // Правая кнопка НЕ снимает выделение текста: иначе к моменту показа
        // меню размечать было бы уже нечего.
        var kind = NexusPdf.Ux.SelectionKind.Nothing;
        NexusPdf.Pdf.Abstractions.PdfPageLink? link = null;

        var scale = page.DisplayScale;
        if (scale > 0 && _vm.SelectObjectAt(page, position.X / scale, position.Y / scale))
        {
            // Щелчок по объекту сначала выбирает его: меню обязано относиться
            // к тому, по чему щёлкнули, а не к прошлому выделению.
            kind = _vm.SelectedObjectKind;
        }
        else if (_vm.LinkAt(page, position.X, position.Y) is { } hitLink)
        {
            kind = NexusPdf.Ux.SelectionKind.Link;
            link = hitLink;
        }
        else if (_vm.HasSelection && ReferenceEquals(_vm.SelectionPage, page) &&
                 // Рамка строки на мелком масштабе высотой всего несколько
                 // точек: требовать попадания в неё пиксель в пиксель — значит
                 // отдавать пользователю меню страницы вместо меню выделения.
                 page.SelectionRects.Any(r => Rect.Inflate(r, 6, 4).Contains(position)))
        {
            kind = NexusPdf.Ux.SelectionKind.Text;
        }

        var target = new Services.Ux.UxTarget
        {
            Context = hub.Snapshot(kind, new[] { page }),
            Document = _vm,
            Pages = new[] { page },
            Link = link,
        };
        return UxContextMenu.Show(hub, target, PagesList, pointInList);
    }

    private void OnThumbRightClick(object sender, MouseButtonEventArgs e) =>
        ShowPageMenu(ThumbList, e);

    private void OnOrganizeRightClick(object sender, MouseButtonEventArgs e) =>
        ShowPageMenu(OrganizeList, e);

    /// <summary>
    /// Меню страниц для списка миниатюр. Щелчок по странице вне выделения
    /// делает её единственной выбранной — иначе команда молча применилась бы
    /// не к той странице, по которой щёлкнули.
    /// </summary>
    private void ShowPageMenu(ListBox list, MouseButtonEventArgs e)
    {
        if (_vm == null || Hub is not { } hub) return;
        if (FindItemAt<PageViewModel>(e.OriginalSource) is not { } page) return;

        var selected = list.SelectedItems.OfType<PageViewModel>().ToList();
        if (!selected.Contains(page))
        {
            // У панели миниатюр выделение одиночное, и трогать там
            // SelectedItems запрещено самим WPF — отсюда и разные ветки.
            if (list.SelectionMode == SelectionMode.Single)
            {
                list.SelectedItem = page;
            }
            else
            {
                list.SelectedItems.Clear();
                list.SelectedItems.Add(page);
            }
            selected = new List<PageViewModel> { page };
        }

        var target = new Services.Ux.UxTarget
        {
            Context = hub.Snapshot(NexusPdf.Ux.SelectionKind.Page, selected),
            Document = _vm,
            Pages = selected,
        };
        if (UxContextMenu.Show(hub, target, list))
            e.Handled = true;
    }

    private void OnBookmarkRightClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm == null || Hub is not { } hub) return;
        if (FindItemAt<BookmarkViewModel>(e.OriginalSource) is not { } bookmark) return;

        var target = new Services.Ux.UxTarget
        {
            Context = hub.Snapshot(NexusPdf.Ux.SelectionKind.Bookmark),
            Document = _vm,
            Bookmark = bookmark,
        };
        if (sender is FrameworkElement element && UxContextMenu.Show(hub, target, element))
            e.Handled = true;
    }

    // ----- Сенсорный ввод и перо -----

    private System.Windows.Threading.DispatcherTimer? _longPressTimer;
    private Point _touchStart;
    private bool _touchMoved;

    /// <summary>
    /// Щипок и протяжка. WPF умеет прокручивать список пальцем сам, но тогда
    /// он же и съедает манипуляцию, и щипок не доходит: поэтому прокрутка и
    /// масштаб считаются здесь вместе.
    /// </summary>
    private void OnPagesManipulationStarting(object sender, ManipulationStartingEventArgs e)
    {
        e.ManipulationContainer = PagesList;
        e.Mode = ManipulationModes.Scale | ManipulationModes.Translate;
        e.Handled = true;
    }

    private void OnPagesManipulationDelta(object sender, ManipulationDeltaEventArgs e)
    {
        if (_vm == null) return;
        HookScroller();
        if (_scroller == null) return;

        var scale = (e.DeltaManipulation.Scale.X + e.DeltaManipulation.Scale.Y) / 2;
        if (Math.Abs(scale - 1.0) > NexusPdf.Ux.TouchGestures.ZoomDeadZone)
        {
            // Щипок: масштаб идёт через ту же модель, что колесо и кнопки, —
            // иначе появились бы два разных «масштаба» с разными границами.
            _vm.SetZoom(NexusPdf.Ux.TouchGestures.ApplyZoom(_vm.Zoom, scale));
        }
        else
        {
            var translation = e.DeltaManipulation.Translation;
            _scroller.ScrollToVerticalOffset(_scroller.VerticalOffset - translation.Y);
            _scroller.ScrollToHorizontalOffset(_scroller.HorizontalOffset - translation.X);
        }
        e.Handled = true;
    }

    /// <summary>Инерция после броска: без неё прокрутка пальцем ощущается «залипшей».</summary>
    private void OnPagesInertiaStarting(object sender, ManipulationInertiaStartingEventArgs e)
    {
        e.TranslationBehavior.DesiredDeceleration = 0.0016; // ≈ 1000 точек за 800 мс
        e.ExpansionBehavior.DesiredDeceleration = 0.0008;
        e.Handled = true;
    }

    private void OnPagesTouchDown(object sender, TouchEventArgs e)
    {
        _touchStart = e.GetTouchPoint(PagesList).Position;
        _touchMoved = false;
        StopLongPress();

        // Второй палец — это уже щипок, а не удержание.
        if (PagesList.TouchesOver.Count() > 1) return;

        _longPressTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(NexusPdf.Ux.TouchGestures.LongPressMs),
        };
        _longPressTimer.Tick += (_, _) =>
        {
            StopLongPress();
            if (!_touchMoved)
                ShowPageContextMenu(_touchStart);
        };
        _longPressTimer.Start();
    }

    private void OnPagesTouchMove(object sender, TouchEventArgs e)
    {
        var point = e.GetTouchPoint(PagesList).Position;
        var moved = Math.Abs(point.X - _touchStart.X) + Math.Abs(point.Y - _touchStart.Y);
        if (moved > NexusPdf.Ux.TouchGestures.MoveToleranceDip)
        {
            _touchMoved = true;
            StopLongPress();
        }
    }

    private void OnPagesTouchUp(object sender, TouchEventArgs e) => StopLongPress();

    private void StopLongPress()
    {
        _longPressTimer?.Stop();
        _longPressTimer = null;
    }

    /// <summary>
    /// Кнопка на пере — правая кнопка мыши. У пера её ищут именно там, где она
    /// есть физически, поэтому меню открывается в точке пера, а не у курсора.
    /// </summary>
    private void OnPagesStylusButtonDown(object sender, StylusButtonEventArgs e)
    {
        if (e.StylusButton.Guid != StylusPointProperties.BarrelButton.Id) return;
        if (ShowPageContextMenu(e.GetPosition(PagesList)))
            e.Handled = true;
    }

    /// <summary>
    /// Enter в поле свойств применяет значение. Без этого число применялось бы
    /// только при уходе фокуса, и было бы непонятно, приняли его или нет.
    /// </summary>
    private void OnObjectFieldKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || sender is not TextBox box) return;
        box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        e.Handled = true;
    }

    // ----- Изменение ширины панелей -----

    private double _resizeStartX;
    private double _resizeStartWidth;

    private void OnPanelResizeStart(
        object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Primitives.Thumb { Tag: string name }) return;
        if ((Window.GetWindow(this) as MainWindow)?.ViewModel is not { } main) return;
        _resizeStartX = Mouse.GetPosition(this).X;
        _resizeStartWidth = main.PanelWidth(name);
    }

    /// <summary>
    /// Тянем край панели. Отсчёт идёт от положения мыши в самом окне, а не от
    /// сдвига ручки: ручка едет вместе с краем панели, и её собственный сдвиг
    /// на следующем шаге считается уже от нового места — панель от этого
    /// дёргается и ползёт не туда.
    /// </summary>
    private void OnPanelResize(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        if (sender is not System.Windows.Controls.Primitives.Thumb { Tag: string name }) return;
        if ((Window.GetWindow(this) as MainWindow)?.ViewModel is not { } main) return;
        var offset = Mouse.GetPosition(this).X - _resizeStartX;
        main.SetPanelWidth(name, _resizeStartWidth, offset);
    }

    /// <summary>Ширина записывается по окончании перетаскивания, а не на каждый пиксель.</summary>
    private void OnPanelResizeDone(
        object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) =>
        (Window.GetWindow(this) as MainWindow)?.ViewModel.SavePanelWidths();

    /// <summary>Esc в строке поиска очищает её, а не закрывает окно.</summary>
    private void OnToolsSearchKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Escape) return;
        ClearToolsSearch();
        e.Handled = true;
    }

    private void OnToolsSearchClear(object sender, RoutedEventArgs e) => ClearToolsSearch();

    private void ClearToolsSearch()
    {
        if (Window.GetWindow(this) is MainWindow main)
            main.ViewModel.Tools.Filter = "";
        ToolsSearch.Clear();
    }

    // Файлы из Проводника принимает та же библиотека перетаскивания, что и
    // страницы (DocumentViewModel как IDropTarget): она первой получает
    // событие и помечает его обработанным, так что собственные обработчики
    // списка до файлов не дотягивались, и место вставки она рисует сама.

    // ----- Выделение рамкой в режиме систематизации -----

    private MarqueeAdorner? _marquee;
    private Point _marqueeStart;
    private List<PageViewModel>? _marqueeBase;

    /// <summary>
    /// Рамка начинается ТОЛЬКО с пустого места: нажатие на саму страницу — это
    /// перетаскивание, и подменять его выделением нельзя.
    /// </summary>
    private void OnOrganizeMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (FindItemAt<PageViewModel>(e.OriginalSource) != null) return;
        if (e.OriginalSource is DependencyObject source &&
            FindAncestor<System.Windows.Controls.Primitives.ScrollBar>(source) != null)
            return;

        _marqueeStart = e.GetPosition(OrganizeList);
        // Ctrl и Shift означают «добавить к выбранному», поэтому прежний выбор
        // запоминается; без них рамка начинает с чистого листа.
        var additive = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0;
        _marqueeBase = additive
            ? OrganizeList.SelectedItems.OfType<PageViewModel>().ToList()
            : new List<PageViewModel>();
        if (!additive)
            OrganizeList.SelectedItems.Clear();

        var layer = AdornerLayer.GetAdornerLayer(OrganizeList);
        if (layer == null) return;
        _marquee = new MarqueeAdorner(OrganizeList);
        layer.Add(_marquee);
        OrganizeList.CaptureMouse();
        e.Handled = true;
    }

    private void OnOrganizeMouseMove(object sender, MouseEventArgs e)
    {
        if (_marquee == null) return;
        if (e.LeftButton != MouseButtonState.Pressed || !OrganizeList.IsMouseCaptured)
        {
            EndMarquee();
            return;
        }

        var current = e.GetPosition(OrganizeList);
        var rect = new Rect(_marqueeStart, current);
        _marquee.Rect = rect;
        ApplyMarqueeSelection(rect);
    }

    private void OnOrganizeMouseUp(object sender, MouseButtonEventArgs e) => EndMarquee();

    /// <summary>Ctrl+колесо над организатором меняет размер миниатюр; без Ctrl — обычная прокрутка.</summary>
    private void OnOrganizeMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_vm == null || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        _vm.OrganizeThumbWidth = NexusPdf.Ux.ThumbnailSizing.Clamp(
            _vm.OrganizeThumbWidth * (e.Delta > 0 ? 1.1 : 1 / 1.1));
        e.Handled = true;
    }

    /// <summary>Страницы, задетые рамкой, попадают в выбор; остальные — нет.</summary>
    private void ApplyMarqueeSelection(Rect rect)
    {
        if (_marqueeBase == null) return;
        var chosen = new HashSet<PageViewModel>(_marqueeBase);
        foreach (var item in OrganizeList.Items.OfType<PageViewModel>())
        {
            if (OrganizeList.ItemContainerGenerator.ContainerFromItem(item) is not FrameworkElement container)
                continue;
            if (!container.IsVisible) continue;
            var origin = container.TransformToAncestor(OrganizeList).Transform(new Point(0, 0));
            var bounds = new Rect(origin, new Size(container.ActualWidth, container.ActualHeight));
            if (rect.IntersectsWith(bounds))
                chosen.Add(item);
        }

        // Список правится по разнице, а не пересобирается: замена целиком
        // сбрасывала бы прокрутку и мигала выделением на каждый пиксель.
        foreach (var item in OrganizeList.SelectedItems.OfType<PageViewModel>().ToList())
            if (!chosen.Contains(item))
                OrganizeList.SelectedItems.Remove(item);
        foreach (var item in chosen)
            if (!OrganizeList.SelectedItems.Contains(item))
                OrganizeList.SelectedItems.Add(item);
    }

    private void EndMarquee()
    {
        if (_marquee != null)
        {
            AdornerLayer.GetAdornerLayer(OrganizeList)?.Remove(_marquee);
            _marquee = null;
        }
        _marqueeBase = null;
        if (OrganizeList.IsMouseCaptured)
            OrganizeList.ReleaseMouseCapture();
    }

    private static T? FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        for (DependencyObject? current = node; current != null; current = VisualTreeHelper.GetParent(current))
            if (current is T match) return match;
        return null;
    }

    /// <summary>Элемент списка под курсором по его DataContext.</summary>
    private static T? FindItemAt<T>(object originalSource) where T : class
    {
        if (originalSource is not DependencyObject source) return null;
        for (DependencyObject? node = source; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is FrameworkElement { DataContext: T item })
                return item;
        }
        return null;
    }

    private void OnFindBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        if (e.Key == Key.Enter)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
                _vm.FindPreviousCommand.Execute(null);
            else
                _vm.FindNextCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _vm.ToggleFindCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnPagesTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_vm is not { IsFormMode: true, HasActiveFormPage: true }) return;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        // Вписывают своё в редактируемый список — подсказка с пунктами больше не нужна.
        if (_comboPopupEditable)
            CloseComboPopup();
        foreach (var c in e.Text)
        {
            if (!char.IsControl(c))
                _ = _vm.FormCharAsync(c, dpi);
        }
        e.Handled = true;
    }

    private void OnPagesKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;

        // В поле с курсором Ctrl+A, Ctrl+C и Ctrl+X — для текста поля; если в
        // поле ничего не выделено, Ctrl+C копирует выделенное на странице.
        if (_vm is { IsFormMode: true, HasActiveFormPage: true } && Keyboard.Modifiers == ModifierKeys.Control &&
            e.Key is Key.A or Key.C or Key.X)
        {
            var formDpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            _ = e.Key == Key.A ? _vm.FormSelectAllAsync(formDpi) : _vm.FormCopyAsync(e.Key == Key.X, formDpi);
            e.Handled = true;
            return;
        }

        // Копирование и выделение всей страницы работают в обычном просмотре.
        if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (_vm.CopySelectionCommand.CanExecute(null))
            {
                _vm.CopySelectionCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control && !_vm.IsFormMode)
        {
            _vm.SelectAllOnPageCommand.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _vm.HasSelection)
        {
            _vm.ClearTextSelection();
            e.Handled = true;
            return;
        }

        // Измерение: Enter заканчивает ломаную, Backspace убирает точку, Esc
        // отменяет начатое, а без начатого — убирает линейку из рук.
        if (_vm.IsMeasuring)
        {
            switch (e.Key)
            {
                case Key.Enter:
                    _vm.FinishMeasurement();
                    e.Handled = true;
                    return;
                case Key.Back:
                    _vm.UndoMeasurePoint();
                    e.Handled = true;
                    return;
                case Key.Escape:
                    if (_vm.HasMeasureInProgress)
                        _vm.CancelMeasurement();
                    else
                        _vm.StopMeasurement();
                    e.Handled = true;
                    return;
            }
        }

        // Esc без начатого блока убирает инструмент «Текст» из рук.
        if (_vm.IsTextTool && e.Key == Key.Escape && !_vm.HasObjectSelection)
        {
            _vm.ToggleTextTool();
            e.Handled = true;
            return;
        }

        // Выбранный объект: Delete удаляет, Esc снимает выделение, стрелки
        // двигают точнее мыши (с Ctrl — по одному пункту).
        if (_vm.HasObjectSelection)
        {
            var step = (Keyboard.Modifiers & ModifierKeys.Control) != 0 ? 1.0 : 5.0;
            switch (e.Key)
            {
                case Key.Delete or Key.Back:
                    _vm.DeleteSelectedObject();
                    e.Handled = true;
                    return;
                case Key.Escape:
                    _vm.ClearObjectSelection();
                    e.Handled = true;
                    return;
                case Key.Left:
                    e.Handled = _vm.NudgeSelectedObject(-step, 0);
                    return;
                case Key.Right:
                    e.Handled = _vm.NudgeSelectedObject(step, 0);
                    return;
                case Key.Up:
                    e.Handled = _vm.NudgeSelectedObject(0, -step);
                    return;
                case Key.Down:
                    e.Handled = _vm.NudgeSelectedObject(0, step);
                    return;
            }
        }

        // Esc при заполнении: сначала отпускается поле, второй Esc выключает
        // заполнение — так же, как у линейки.
        if (_vm.IsFormMode && e.Key == Key.Escape)
        {
            CloseComboPopup();
            _ = _vm.EscapeFormAsync(VisualTreeHelper.GetDpi(this).DpiScaleX);
            e.Handled = true;
            return;
        }

        // Дальше — ввод в поля формы; до первого клика в поле клавиатура
        // остаётся у прокрутки и навигации.
        if (_vm is not { IsFormMode: true, HasActiveFormPage: true }) return;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (_comboPopupEditable && e.Key is Key.Back or Key.Delete)
            CloseComboPopup();
        // Shift со стрелками, Home и End выделяет текст поля.
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        // Вставка из буфера обмена: Ctrl+V и Shift+Insert.
        if ((e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control) ||
            (e.Key == Key.Insert && Keyboard.Modifiers == ModifierKeys.Shift))
        {
            if (ClipboardText() is { Length: > 0 } text)
            {
                if (_comboPopupEditable)
                    CloseComboPopup();
                _ = _vm.FormPasteAsync(text, dpi);
            }
            e.Handled = true;
            return;
        }
        switch (e.Key)
        {
            case Key.Enter:
                // В поле из нескольких строк Enter начинает новую строку; в
                // поле из одной строки ему делать нечего.
                _ = _vm.FormCharAsync('\r', dpi);
                e.Handled = true;
                break;
            case Key.Up:
                _ = _vm.FormKeyAsync(0x26, dpi, shift);
                e.Handled = true;
                break;
            case Key.Down:
                _ = _vm.FormKeyAsync(0x28, dpi, shift);
                e.Handled = true;
                break;
            case Key.Tab when (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0:
                // Tab — к следующему полю, Shift+Tab — к предыдущему, как в
                // любой анкете. Без перехвата WPF увёл бы фокус из документа.
                _ = _vm.FormKeyAsync(0x09, dpi, shift);
                e.Handled = true;
                break;
            case Key.Back:
                _ = _vm.FormCharAsync((char)8, dpi);
                e.Handled = true;
                break;
            case Key.Delete:
                _ = _vm.FormKeyAsync(0x2E, dpi);
                e.Handled = true;
                break;
            case Key.Left:
                _ = _vm.FormKeyAsync(0x25, dpi, shift);
                e.Handled = true;
                break;
            case Key.Right:
                _ = _vm.FormKeyAsync(0x27, dpi, shift);
                e.Handled = true;
                break;
            case Key.Home:
                _ = _vm.FormKeyAsync(0x24, dpi, shift);
                e.Handled = true;
                break;
            case Key.End:
                _ = _vm.FormKeyAsync(0x23, dpi, shift);
                e.Handled = true;
                break;
        }
    }

    /// <summary>Текст из буфера обмена; null — текста там нет или буфер занят другой программой.</summary>
    private static string? ClipboardText()
    {
        try
        {
            return System.Windows.Clipboard.ContainsText(TextDataFormat.UnicodeText)
                ? System.Windows.Clipboard.GetText(TextDataFormat.UnicodeText)
                : null;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Serilog.Log.Debug(ex, "Буфер обмена не прочитался");
            return null;
        }
    }

    /// <summary>
    /// Клавиши организатора: Delete — удалить, Ctrl+R / Ctrl+L — повернуть
    /// вправо / влево, Ctrl+D — дублировать, Esc — снять выбор. Ctrl+A и
    /// стрелки с Shift выбирают страницы средствами самого списка.
    /// </summary>
    private void OnOrganizeKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        System.Windows.Input.ICommand? command = e.Key switch
        {
            Key.Delete when Keyboard.Modifiers == ModifierKeys.None => _vm.DeleteSelectedCommand,
            Key.R when ctrl => _vm.RotateSelectedCommand,
            Key.L when ctrl => _vm.RotateSelectedLeftCommand,
            Key.D when ctrl => _vm.DuplicateSelectedCommand,
            _ => null,
        };
        if (command != null)
        {
            if (command.CanExecute(null))
                command.Execute(null);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && _vm.HasOrganizeSelection)
        {
            _vm.SelectOrganizePages(Array.Empty<int>());
            e.Handled = true;
        }
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
