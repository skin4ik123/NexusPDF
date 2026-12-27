using System.Collections;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using NexusPdf.App.Desktop.Localization;
using NexusPdf.App.Desktop.Services;
using NexusPdf.App.Desktop.Views;
using NexusPdf.Application;
using NexusPdf.Export;
using NexusPdf.Infrastructure;
using NexusPdf.Pdf.Abstractions;
using Serilog;

namespace NexusPdf.App.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly AppServices _services;

    public MainViewModel(AppServices services)
    {
        _services = services;
        ShowCrashRestoreBanner = services.Settings.PendingRecoveryFiles.Count > 0;
        RecentFiles = new ObservableCollection<string>(services.Settings.RecentFiles);
        Panels = NexusPdf.Ux.PanelLayout.FromSetting(services.Settings.Panels);
        LoadPanelWidths();
    }

    /// <summary>Окно, обслуживающее эту модель (для владения диалогами).</summary>
    public Window? OwnerWindow { get; set; }

    private Services.Ux.UxCommandHub? _ux;

    /// <summary>
    /// Единая точка исполнения команд: контекстные меню, палитра и горячие
    /// клавиши ходят сюда, а не дублируют вызовы у себя.
    /// </summary>
    /// <summary>Службы приложения — для частей окна, которым нужны настройки.</summary>
    public AppServices Shared => _services;

    public Services.Ux.UxCommandHub Ux => _ux ??= new Services.Ux.UxCommandHub(this, _services);

    // ----- Видимость панелей -----

    private NexusPdf.Ux.PanelLayout? _savedPanels;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowQuickPanel))]
    [NotifyPropertyChangedFor(nameof(ShowToolRail))]
    [NotifyPropertyChangedFor(nameof(ShowSidePanel))]
    [NotifyPropertyChangedFor(nameof(ShowToolsPanel))]
    [NotifyPropertyChangedFor(nameof(ShowPropertyPanel))]
    [NotifyPropertyChangedFor(nameof(ShowStatusBar))]
    [NotifyPropertyChangedFor(nameof(ShowCommentsDock))]
    [NotifyPropertyChangedFor(nameof(SideLimit))]
    [NotifyPropertyChangedFor(nameof(DockLimit))]
    private NexusPdf.Ux.PanelLayout _panels = NexusPdf.Ux.PanelLayout.Default;

    public bool ShowQuickPanel => Panels.QuickPanel;
    public bool ShowToolRail => Panels.ToolRail;
    public bool ShowSidePanel => Panels.SidePanel;
    public bool ShowToolsPanel => Panels.Tools && CanShowDock("Tools");
    public bool ShowPropertyPanel => Panels.Properties && CanShowDock("Properties");
    public bool ShowStatusBar => Panels.StatusBar;

    // ----- Ширина панелей -----

    /// <summary>
    /// Границы ширины панели. Уже 180 — в неё не помещается ни один список,
    /// шире 640 — панель начинает съедать документ, ради которого программа и
    /// открыта.
    /// </summary>
    private const double MinPanelWidth = 180;
    private const double MaxPanelWidth = 640;

    // Правые панели ужаты до того, что их содержимое ещё вмещает без обрезки:
    // на 1366 точках ширины каждый десяток пикселей — это документ.
    [ObservableProperty] private double _sidePanelWidth = 176;
    [ObservableProperty] private double _toolsPanelWidth = 240;
    [ObservableProperty] private double _commentsPanelWidth = 240;
    [ObservableProperty] private double _propertiesPanelWidth = 230;

    public double PanelWidth(string? name) => name switch
    {
        "SidePanel" => SidePanelWidth,
        "Tools" => ToolsPanelWidth,
        "Comments" => CommentsPanelWidth,
        "Properties" => PropertiesPanelWidth,
        _ => 0,
    };

    /// <summary>
    /// Новая ширина панели по сдвигу мыши от начала перетаскивания. Знак
    /// зависит от стороны: боковая панель растёт вправо, правые — влево.
    /// </summary>
    public void SetPanelWidth(string? name, double startWidth, double offset)
    {
        switch (name)
        {
            case "SidePanel":
                SidePanelWidth = Clamp(startWidth + offset);
                break;
            case "Tools":
                ToolsPanelWidth = Clamp(startWidth - offset);
                break;
            case "Comments":
                CommentsPanelWidth = Clamp(startWidth - offset);
                break;
            case "Properties":
                PropertiesPanelWidth = Clamp(startWidth - offset);
                break;
            default:
                return;
        }
        UpdateDock(OwnerWindow?.ActualWidth ?? 1040);
        _services.Settings.PanelWidths =
            $"{SidePanelWidth:F0},{ToolsPanelWidth:F0},{CommentsPanelWidth:F0},{PropertiesPanelWidth:F0}";
    }

    /// <summary>Ширины сохраняются по окончании перетаскивания, а не на каждый пиксель.</summary>
    public void SavePanelWidths() => _services.SaveSettings();

    private static double Clamp(double value) => Math.Clamp(value, MinPanelWidth, MaxPanelWidth);

    private void LoadPanelWidths()
    {
        var parts = (_services.Settings.PanelWidths ?? "").Split(',');
        if (parts.Length != 4) return;
        if (double.TryParse(parts[0], out var side)) SidePanelWidth = Clamp(side);
        if (double.TryParse(parts[1], out var tools)) ToolsPanelWidth = Clamp(tools);
        if (double.TryParse(parts[2], out var comments)) CommentsPanelWidth = Clamp(comments);
        if (double.TryParse(parts[3], out var props)) PropertiesPanelWidth = Clamp(props);
    }

    private Services.Ux.ToolsPanel? _tools;

    /// <summary>Панель инструментов: всё, что умеет программа, видно списком.</summary>
    public Services.Ux.ToolsPanel Tools => _tools ??= new Services.Ux.ToolsPanel(
        Ux, _services.Settings.ToolsLayout,
        layout =>
        {
            _services.Settings.ToolsLayout = layout;
            _services.SaveSettings();
        },
        _services.Settings.RecentCommands,
        recent =>
        {
            _services.Settings.RecentCommands = recent.ToList();
            _services.SaveSettings();
        },
        _services.Settings.ToolsExpandedGroups,
        expanded =>
        {
            _services.Settings.ToolsExpandedGroups = expanded;
            _services.SaveSettings();
        });

    /// <summary>
    /// Выполнить команду реестра по её идентификатору. Нужна кнопкам панелей:
    /// они не должны знать про обработчики, иначе панель и меню разъедутся.
    /// </summary>
    [RelayCommand]
    private void RunUx(string? commandId)
    {
        if (string.IsNullOrEmpty(commandId)) return;
        Ux.Invoke(commandId, new Services.Ux.UxTarget
        {
            Context = Ux.Snapshot(),
            Document = Ux.ActiveDocument,
        });
    }

    /// <summary>
    /// Перенос страниц в ДРУГОЙ открытый документ: пользователь тащит их из
    /// режима систематизации на вкладку соседа.
    ///
    /// Страницы копируются, а не изымаются: перетаскивание между документами
    /// чаще означает «возьми это и туда», а не «перенеси и убери отсюда», и
    /// потеря страниц в исходнике была бы неприятным сюрпризом. Удалить их
    /// можно тем же выделением, которое осталось на месте.
    /// </summary>
    /// <param name="insertIndex">
    /// Куда поставить. null — в конец: так работает бросок на саму вкладку,
    /// где места ещё не видно.
    /// </param>
    public async Task DropPagesOnDocumentAsync(
        DocumentViewModel target, DocumentViewModel source, IReadOnlyList<int> logicalIndices,
        int? insertIndex = null)
    {
        if (ReferenceEquals(target, source) || logicalIndices.Count == 0) return;
        if (target.IsBusy || source.IsBusy) return;

        target.IsBusy = true;
        try
        {
            var at = Math.Clamp(
                insertIndex ?? target.Document.Session.Model.Pages.Count,
                0, target.Document.Session.Model.Pages.Count);
            var inserted = await target.Document.InsertPagesFromAsync(
                _services.Engine, source.Document, logicalIndices, at, CancellationToken.None);
            // Принесённые страницы выбраны: видно, что и куда легло.
            target.SelectOrganizePages(Enumerable.Range(at, inserted));
            ActiveDocument = target;
            target.StatusText = Loc.F("DropPagesDone", inserted, source.Title);
            Log.Information("Перенос страниц: {Count} из {Source} в {Target}",
                inserted, source.Title, target.Title);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка переноса страниц между документами");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"), Loc.Get("DropPagesFailed"), ex.ToString());
        }
        finally
        {
            target.IsBusy = false;
        }
    }

    /// <summary>
    /// То же самое, но через меню: «Отправить в другой документ…».
    ///
    /// Перетаскивание на вкладку удобно, но требует и точного движения мышью,
    /// и открытого организатора у обоих документов. Меню работает всегда и,
    /// в отличие от броска на вкладку, позволяет назвать место сразу.
    /// </summary>
    [RelayCommand]
    private async Task SendPagesToDocument(IReadOnlyList<int>? logicalIndices)
    {
        if (ActiveDocument is not { } source || logicalIndices is not { Count: > 0 }) return;

        var targets = Documents.Where(d => !ReferenceEquals(d, source)).ToList();
        if (targets.Count == 0)
        {
            source.StatusText = Loc.Get("UxNeedsSecondDocument");
            return;
        }

        var request = SendPagesDialog.Show(OwnerWindow, targets, logicalIndices.Count);
        if (request == null) return;

        await DropPagesOnDocumentAsync(request.Target, source, logicalIndices, request.InsertIndex);
    }

    /// <summary>
    /// Вставка файлов, брошенных из Проводника, в режим систематизации.
    /// PDF отдают свои страницы, картинки становятся страницами; всё
    /// добавляется на ту позицию, где отпустили мышь, одной операцией — одно
    /// «Отменить» возвращает как было.
    /// </summary>
    public async Task InsertDroppedFilesAsync(
        DocumentViewModel doc, IReadOnlyList<string> files, int insertIndex)
    {
        if (doc.IsBusy || files.Count == 0) return;

        doc.IsBusy = true;
        var ct = doc.Busy.Start(Loc.Get("DropFilesStatus"), canCancel: true, determinate: true);
        var progress = new Progress<(int Done, int Total)>(p =>
            doc.Busy.Report(p.Total > 0 ? (double)p.Done / p.Total : 0,
                Loc.F("DropFilesProgress", p.Done, p.Total)));
        try
        {
            var result = await doc.Document.InsertFilesAsync(
                _services.Engine, files, insertIndex, ImageEncoder.DecodeAsPageSpec,
                NexusPdf.Infrastructure.AppPaths.DroppedFilesFolder, progress, ct,
                ConvertOfficeToPdfAsync);

            doc.StatusText = result.PagesAdded > 0
                ? Loc.F("DropFilesDone", result.PagesAdded, result.FilesUsed)
                : Loc.Get("DropFilesNothing");
            if (result.PagesAdded > 0)
                doc.SelectOrganizePages(Enumerable.Range(
                    Math.Clamp(insertIndex, 0, doc.PageCount), result.PagesAdded));
            if (result.Skipped.Count > 0)
            {
                // Пропущенное не прячем: молчание здесь читается как «всё
                // получилось», а половина файлов осталась за бортом.
                var details = string.Join("\n", result.Skipped.Select(x =>
                    $"{Path.GetFileName(x.File)} — {x.Reason}"));
                ErrorDialog.Show(OwnerWindow, Loc.Get("DropFilesSkippedTitle"),
                    Loc.F("DropFilesSkipped", result.Skipped.Count), details);
            }
            Log.Information("Вставка файлов: страниц {Pages}, файлов {Files}, пропущено {Skipped}",
                result.PagesAdded, result.FilesUsed, result.Skipped.Count);
        }
        catch (OperationCanceledException)
        {
            doc.StatusText = Loc.Get("BusyCancelled");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка вставки перетащенных файлов");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"), Loc.Get("DropFilesFailed"), ex.ToString());
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    /// <summary>
    /// Файлы, брошенные на окно, а не между карточками организатора. PDF
    /// открываются вкладками. Картинки и документы Office становятся
    /// страницами открытого документа — в конец, раз место не указано; когда
    /// открыть некуда, из них собирается новый PDF, как по команде «Создать из
    /// изображений». Раньше всё, кроме PDF, молча пропадало.
    /// </summary>
    public async Task DropFilesOnWindowAsync(IReadOnlyList<string> dropped)
    {
        var files = dropped.Where(File.Exists).ToList();
        var pdfs = files.Where(OpenedDocument.IsPdfFile).ToList();
        var pages = files.Where(f => !OpenedDocument.IsPdfFile(f) &&
            (OpenedDocument.IsImageFile(f) || NexusPdf.Office.OfficeToPdfConverter.IsOfficeFile(f))).ToList();

        // Цель для страниц — документ, который был открыт ДО броска: человек
        // смотрел на него, когда тащил картинки.
        var target = ActiveDocument;
        if (pdfs.Count > 0)
            await OpenFilesAsync(pdfs);
        if (pages.Count == 0) return;

        target ??= ActiveDocument;
        if (target != null)
            await InsertDroppedFilesAsync(target, pages, target.Pages.Count);
        else
            await CreatePdfFromDroppedAsync(pages);
    }

    /// <summary>
    /// Новый PDF из брошенных картинок и документов Office, когда вставлять
    /// их некуда. Порядок страниц — порядок файлов: подряд идущие картинки
    /// собираются в одну часть, каждый документ Office — в свою, части
    /// склеиваются.
    /// </summary>
    private async Task CreatePdfFromDroppedAsync(IReadOnlyList<string> files)
    {
        if (_convertBusy) return;
        var save = new SaveFileDialog
        {
            Filter = Loc.Get("PdfFilter"),
            FileName = Path.GetFileNameWithoutExtension(files[0]) + ".pdf",
            DefaultExt = ".pdf",
        };
        if (save.ShowDialog(OwnerWindow) != true) return;
        if (RejectIfTargetOpenAnywhere(save.FileName)) return;

        _convertBusy = true;
        var temporaryParts = new List<string>();
        try
        {
            var temp = NexusPdf.Infrastructure.AppPaths.DroppedFilesFolder;
            Directory.CreateDirectory(temp);
            var parts = temporaryParts;
            var run = new List<string>();

            async Task FlushImagesAsync()
            {
                if (run.Count == 0) return;
                var batch = run.ToList();
                run.Clear();
                var specs = await Task.Run(() => batch.Select(ImageEncoder.DecodeAsPageSpec).ToList());
                var part = Path.Combine(temp, $"images-{Guid.NewGuid():N}.pdf");
                parts.Add(part);
                await _services.Convert.CreateFromImagesAsync(specs, part, CancellationToken.None);
            }

            foreach (var file in files)
            {
                if (OpenedDocument.IsImageFile(file))
                {
                    run.Add(file);
                    continue;
                }
                await FlushImagesAsync();
                parts.Add(await ConvertOfficeToPdfAsync(file, temp, CancellationToken.None));
            }
            await FlushImagesAsync();

            if (parts.Count == 1)
                await SafeFileReplace.WriteAndReplaceAsync(save.FileName,
                    tmp => { File.Copy(parts[0], tmp); return Task.CompletedTask; },
                    _ => Task.CompletedTask, keepBackup: false, CancellationToken.None);
            else
                await _services.Convert.MergeAsync(parts, save.FileName, CancellationToken.None);

            Log.Information("Создан PDF из {Count} брошенных файлов: {Path}", files.Count, save.FileName);
            await OpenFilesAsync(new[] { save.FileName });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка сборки PDF из брошенных файлов");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"),
                Loc.F("ErrorSaveFile", Path.GetFileName(save.FileName)), ex.ToString());
        }
        finally
        {
            foreach (var part in temporaryParts) SafeFileReplace.TryDelete(part);
            _convertBusy = false;
        }
    }

    /// <summary>
    /// Документ Office → временный PDF рядом с прочими перетащенными файлами.
    /// Экспортом самого Office: ссылки, оглавление по заголовкам и теги
    /// структуры остаются живыми, чего печать в PDF-принтер не умеет.
    /// </summary>
    private async Task<string> ConvertOfficeToPdfAsync(string source, string tempFolder, CancellationToken ct)
    {
        if (!NexusPdf.Office.OfficeToPdfConverter.IsOfficeFile(source))
            throw new NotSupportedException(Loc.Get("OfficeNotSupported"));
        if (!NexusPdf.Office.OfficeToPdfConverter.CanConvert(source))
            throw new InvalidOperationException(
                NexusPdf.Office.OfficeToPdfConverter.UnavailableReason(source));

        Directory.CreateDirectory(tempFolder);
        var target = Path.Combine(tempFolder,
            $"{Path.GetFileNameWithoutExtension(source)}-{Guid.NewGuid():N}.pdf");
        var result = await _services.Office.ConvertAsync(source, target, ct);
        Log.Information("Office → PDF: {Source} через {App}", Path.GetFileName(source), result.Application);
        return result.TargetPath;
    }

    /// <summary>Отметить выполненную команду в разделе «Недавние».</summary>
    public void NoteCommandUsed(string commandId) => Tools.NoteUsed(commandId);

    /// <summary>Вернуть расположение инструментов к исходному.</summary>
    [RelayCommand]
    private void ResetToolsLayout()
    {
        Tools.Reset();
        if (ActiveDocument is { } doc)
            doc.StatusText = Loc.Get("PanelToolsReset");
    }

    /// <summary>Скрыть панель её собственной кнопкой «заехать».</summary>
    [RelayCommand]
    private void HidePanel(string? name)
    {
        if (Enum.TryParse<NexusPdf.Ux.UiPanel>(name, out var panel))
            TogglePanel(panel);
    }

    /// <summary>Показать панель значком с правого края.</summary>
    [RelayCommand]
    private void ShowPanel(string? name)
    {
        if (name == "Tools" && ActiveDocument?.IsOrganizeMode == true)
        {
            Ux.Invoke(NexusPdf.Ux.CommandIds.CommandPalette,
                new Services.Ux.UxTarget { Context = Ux.Snapshot(), Document = ActiveDocument });
            return;
        }
        if (Enum.TryParse<NexusPdf.Ux.UiPanel>(name, out var panel))
            TogglePanel(panel);
    }

    /// <summary>Скрыть или показать одну панель.</summary>
    public void TogglePanel(NexusPdf.Ux.UiPanel panel)
    {
        // Панель комментариев принадлежит документу — у неё своё состояние.
        if (panel is NexusPdf.Ux.UiPanel.Comments or NexusPdf.Ux.UiPanel.Tools or NexusPdf.Ux.UiPanel.Properties)
        {
            var key = panel.ToString();
            bool reveal = Panels.IsVisible(panel) && !CanShowDock(key);
            _dock = key;
            if (reveal) { NotifyDock(); return; }
        }
        if (panel == NexusPdf.Ux.UiPanel.Comments)
        {
            if (ActiveDocument is { } commentsDoc)
                commentsDoc.IsCommentsVisible = !commentsDoc.IsCommentsVisible;
            Panels = Panels.With(panel, ActiveDocument?.IsCommentsVisible ?? false);
            SavePanels();
            return;
        }

        Panels = Panels.Toggle(panel);
        SavePanels();
    }

    /// <summary>
    /// «Только страница» и обратно. Возврат восстанавливает ТУ раскладку,
    /// которая была до скрытия, а не набор по умолчанию: иначе пользователь
    /// теряет свои настройки каждый раз, когда захотел увидеть страницу целиком.
    /// </summary>
    [RelayCommand]
    private void TogglePageOnly()
    {
        var (layout, saved) = Panels.TogglePageOnly(_savedPanels);
        _savedPanels = saved;
        Panels = layout;
        if (ActiveDocument is { } doc)
        {
            doc.IsCommentsVisible = layout.Comments;
            doc.StatusText = Loc.Get(layout.IsPageOnly ? "PanelOnlyPageOn" : "PanelOnlyPageOff");
        }
        SavePanels();
    }

    private void SavePanels()
    {
        _services.Settings.Panels = (Panels.IsPageOnly && _savedPanels != null ? _savedPanels : Panels).ToSetting();
        _services.SaveSettings();
    }

    public string CurrentWorkspace => _services.Settings.Workspace;
    public string CurrentDensity => _services.Settings.UiDensity;
    public string CurrentTheme => _services.Settings.Theme;

    private IReadOnlyList<Services.Ux.QuickPanelItem>? _startActions;

    /// <summary>
    /// Плитки стартового экрана — из того же реестра, что меню и палитра:
    /// названия, значки, подсказки и доступность у них общие.
    /// </summary>
    public IReadOnlyList<Services.Ux.QuickPanelItem> StartActions => _startActions ??=
        NexusPdf.Ux.StartScreenLayout.Actions.Select(id => new Services.Ux.QuickPanelItem(Ux, id)).ToList();

    private Services.Ux.QuickPanel? _quickPanel;

    /// <summary>Быстрая панель: состав задаёт пользователь, содержимое — реестр команд.</summary>
    public Services.Ux.QuickPanel QuickPanel
    {
        get
        {
            if (_quickPanel == null)
            {
                _quickPanel = new Services.Ux.QuickPanel(Ux);
                // Кнопки, добавленные в панель после того, как её настраивали,
                // доливаются один раз — иначе новая команда не появилась бы
                // никогда, а сброс к умолчанию стёр бы настройку человека.
                var (ids, generation) = NexusPdf.Ux.QuickPanelLayout.Upgrade(
                    _services.Settings.QuickCommands, _services.Settings.QuickCommandsGeneration);
                _quickPanel.Load(ids);
                if (generation != _services.Settings.QuickCommandsGeneration)
                {
                    _services.Settings.QuickCommandsGeneration = generation;
                    if (_services.Settings.QuickCommands.Count > 0)
                        _services.Settings.QuickCommands = _quickPanel.Save();
                    _services.SaveSettings();
                }
            }
            return _quickPanel;
        }
    }

    /// <summary>Показывать ли подписи рядом со значками быстрой панели.</summary>
    public bool ShowQuickPanelLabels
    {
        get => _services.Settings.QuickPanelLabels;
        set
        {
            if (_services.Settings.QuickPanelLabels == value) return;
            _services.Settings.QuickPanelLabels = value;
            _services.SaveSettings();
            OnPropertyChanged();
        }
    }

    /// <summary>Настройка состава быстрой панели.</summary>
    public void ChangePinned(string id)
    {
        var commands = QuickPanel.Save();
        if (commands.Contains(id)) commands.RemoveAll(s => s == id);
        else commands.Add(id);
        QuickPanel.Load(commands);
        _services.Settings.QuickCommands = QuickPanel.Save();
        _services.Settings.QuickCommandsGeneration = NexusPdf.Ux.QuickPanelLayout.Generation;
        _services.SaveSettings();
        if (!ShowQuickPanel) TogglePanel(NexusPdf.Ux.UiPanel.QuickPanel);
    }

    [RelayCommand]
    private void ConfigureQuickPanel()
    {
        var result = QuickPanelDialog.Configure(OwnerWindow, QuickPanel, ShowQuickPanelLabels);
        if (result == null) return;

        QuickPanel.Load(result.Commands);
        ShowQuickPanelLabels = result.ShowLabels;
        _services.Settings.QuickCommands = QuickPanel.Save();
        // Настроил вручную — значит панель дотянута до нынешнего поколения, и
        // убранное сейчас обновление обратно не вернёт.
        _services.Settings.QuickCommandsGeneration = NexusPdf.Ux.QuickPanelLayout.Generation;
        _services.SaveSettings();
    }

    public ObservableCollection<DocumentViewModel> Documents { get; } = new();
    public ObservableCollection<string> RecentFiles { get; }

    public string EngineName => _services.Engine.EngineName;
    public bool HasRecentFiles => RecentFiles.Count > 0;
    public bool HasLastSession => _services.Settings.LastSessionFiles.Count > 0 ||
                                  _services.Settings.PendingRecoveryFiles.Count > 0;
    private int _openingBatches;

    /// <summary>Функции qpdf (пароль, оптимизация) видимы только при наличии движка.</summary>
    public bool HasPdfTools => _services.Tools.IsAvailable;

    /// <summary>OCR видим только при наличии языковых моделей tessdata.</summary>
    public bool HasOcr => _services.Ocr.IsAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDocuments))]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private DocumentViewModel? _activeDocument;

    [ObservableProperty]
    private bool _showCrashRestoreBanner;

    public bool HasDocuments => Documents.Count > 0;

    /// <summary>
    /// Сколько файлов открывается прямо сейчас. Пока их открывают, стартовый
    /// экран не показывается: приглашать открыть файл в тот момент, когда файл
    /// уже открывается, — значит мигать пользователю ненужным экраном.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpeningFiles))]
    [NotifyPropertyChangedFor(nameof(ShowStartScreen))]
    private int _pendingOpens;

    /// <summary>
    /// Показывать ли «открываю…». Как только первый документ готов, надпись
    /// убирается, даже если следом открываются ещё файлы: показывать заставку
    /// поверх готового документа — значит прятать то, ради чего программу и
    /// запустили.
    /// </summary>
    public bool IsOpeningFiles => PendingOpens > 0 && !HasDocuments;

    /// <summary>Стартовый экран — только когда открывать действительно нечего.</summary>
    public bool ShowStartScreen => !HasDocuments && PendingOpens == 0;

    public string WindowTitle => ActiveDocument is { } doc
        ? Loc.F("WindowTitle", doc.Title)
        : Loc.Get("AppName");

    // ----- Открытие -----

    [RelayCommand]
    private async Task Open()
    {
        var dialog = new OpenFileDialog
        {
            Filter = Loc.Get("PdfFilter") + "|" + Loc.Get("AllFilter"),
            Multiselect = true,
        };
        if (dialog.ShowDialog(OwnerWindow) == true)
            await OpenFilesAsync(dialog.FileNames);
    }

    public Task OpenFilesAsync(IEnumerable<string> paths) => OpenFilesAsync(paths, null);

    internal async Task OpenFilesAsync(IEnumerable<string> paths, Task<InitialDocument>? first)
    {
        var list = paths as IReadOnlyList<string> ?? paths.ToList();
        if (list.Count == 0) return;
        if (ClosingWindow)
        {
            var next = WindowManager.OpenWindow(_services, null, pendingFiles: list.Count);
            await next.ViewModel.OpenFilesAsync(list, first);
            return;
        }

        // Место могло быть занято заранее — при создании окна под файлы из
        // проводника. Тогда занимать его второй раз не нужно.
        if (_openingBatches++ == 0) PendingOpens = Math.Max(PendingOpens, list.Count);
        else PendingOpens += list.Count;
        try
        {
            foreach (var path in list)
            {
                await OpenSingleAsync(path, first);
                first = null;
            }
        }
        finally
        {
            PendingOpens = --_openingBatches == 0 ? 0 : Math.Max(1, PendingOpens - list.Count);
        }
    }

    private async Task OpenSingleAsync(string path, Task<InitialDocument>? prepared = null)
    {
        var existing = Documents.FirstOrDefault(d =>
            string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            ActiveDocument = existing;
            if (prepared != null)
            {
                try { await (await prepared).Document.DisposeAsync(); }
                catch (Exception ex) { Log.Debug(ex, "Повторное открытие файла отменено"); }
            }
            return;
        }

        string? password = null;
        var wrongAttempt = false;
        while (true)
        {
            try
            {
                var attempt = prepared ?? InitialDocument.OpenAsync(_services.Engine, path, password);
                prepared = null; // при повторной попытке уже нужен пароль
                var initial = await attempt;
                var opened = initial.Document;
                var concurrent = Documents.FirstOrDefault(d => SafeFileReplace.SamePath(d.FilePath, path));
                if (concurrent != null || OutputReservation.IsWriting(path))
                {
                    await opened.DisposeAsync();
                    if (concurrent != null) ActiveDocument = concurrent;
                    else InfoDialog.Show(OwnerWindow, Loc.Get("Open"), Loc.Get("WsBusy"));
                    return;
                }
                SaveService.RememberSource(opened, path, FileRevision.Read(path));
                var vm = new DocumentViewModel(opened, _services.Cache);
                if (vm.Pages.Count > 0) vm.Pages[0].PrepareThumbnail(initial.Preview);
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName is nameof(DocumentViewModel.Title) or nameof(DocumentViewModel.IsDirty))
                        OnPropertyChanged(nameof(WindowTitle));
                    if (e.PropertyName is nameof(DocumentViewModel.IsOrganizeMode)
                            or nameof(DocumentViewModel.IsFormMode)
                            or nameof(DocumentViewModel.IsMeasuring)
                        && ReferenceEquals(vm, ActiveDocument))
                        SyncRailWithDocument(vm);
                };
                // Страницы, принесённые из другого документа и брошенные между
                // карточками: место указано человеком, туда и ставим.
                vm.PagesDroppedFromOtherDocument += (_, drop) =>
                    _ = DropPagesOnDocumentAsync(vm, drop.Source, drop.Indices, drop.InsertIndex);
                // Файлы из Проводника, брошенные между карточками организатора.
                vm.FilesDropped += (_, drop) =>
                    _ = InsertDroppedFilesAsync(vm, drop.Files, drop.InsertIndex);
                ConnectMeasureSettings(vm);
                ConnectOrganizeSettings(vm);
                // Страницы, утащенные в Проводник, уезжают готовым PDF-файлом.
                vm.DragFileFactory = indices => BuildDragFile(vm, indices);
                // Диалоги и запуск распознавания живут здесь, а промах по тексту
                // ловит представление — отдаём ему объяснение как обработчик.
                vm.ExplainNothingToEdit = (page, hiddenText) => ExplainNothingToEdit(vm, page, hiddenText);
                vm.TextDefaults = TextDefaults;
                vm.RememberTextDefaults = RememberTextDefaults;
                Documents.Add(vm);
                ActiveDocument = vm;
                OnPropertyChanged(nameof(HasDocuments));
        OnPropertyChanged(nameof(ShowStartScreen));
        OnPropertyChanged(nameof(IsOpeningFiles));
                _ = vm.DetectFormsAsync();       // кнопка «Формы» появится, если есть AcroForm
                _ = vm.LoadSignaturesAsync();    // значок статуса подписей в статус-баре
                _ = vm.CheckActiveContentAsync(); // предупреждение о JS/вложениях/Launch
                _ = vm.LoadPermissionsAsync();   // запрет печати обязан быть виден до попытки печатать
                RestoreWorkspace();              // панели те же, что в прошлый раз

                _services.Settings.TouchRecent(path);
                SyncRecent();
                UpdateSessionSnapshot(); // включает SaveSettings
                Log.Information("Открыт документ: {Path}, страниц: {Pages}", path, vm.PageCount);
                return;
            }
            catch (PdfPasswordRequiredException)
            {
                password = PasswordDialog.Show(OwnerWindow, Path.GetFileName(path), wrongAttempt);
                if (password == null)
                    return; // пользователь отказался
                wrongAttempt = true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Не удалось открыть {Path}", path);
                ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"),
                    Loc.F("ErrorOpenFile", Path.GetFileName(path)), ex.ToString());
                return;
            }
        }
    }

    [RelayCommand]
    private Task OpenRecent(string path) => OpenFilesAsync([path]);

    [RelayCommand]
    private async Task RestoreSession()
    {
        var settings = _services.Settings;
        if (settings.PendingRecoveryFiles.Count == 0) settings.QueueSessionForRecovery();
        var requested = settings.PendingRecoveryFiles.ToList();
        _services.SaveSettings();
        var pending = requested.Except(WindowManager.CollectOpenFiles(), StringComparer.OrdinalIgnoreCase).ToList();
        var available = await Task.Run(() => pending.Where(File.Exists).ToList());
        await OpenFilesAsync(available);
        settings.FinishSessionRecovery(WindowManager.CollectOpenFiles());
        RefreshRecovery();
        if (settings.PendingRecoveryFiles.Count > 0)
            InfoDialog.Show(OwnerWindow, Loc.Get("RestoreSession"),
                Loc.F("RestoreRemaining", settings.PendingRecoveryFiles.Count));
    }

    [RelayCommand]
    private void DismissRecovery()
    {
        _services.Settings.PendingRecoveryFiles.Clear();
        RefreshRecovery();
    }

    private void RefreshRecovery()
    {
        foreach (var vm in WindowManager.AllViewModels())
        {
            vm.ShowCrashRestoreBanner = _services.Settings.PendingRecoveryFiles.Count > 0;
            vm.OnPropertyChanged(nameof(HasLastSession));
        }
        _services.SaveSettings();
    }

    private void SyncRecent()
    {
        RecentFiles.Clear();
        foreach (var file in _services.Settings.RecentFiles)
            RecentFiles.Add(file);
        OnPropertyChanged(nameof(HasRecentFiles));
    }

    /// <summary>
    /// Актуальный список открытых файлов пишется в настройки при каждом
    /// открытии/закрытии: только так восстановление после краха работает —
    /// при аварийном завершении OnExit не выполняется вовсе.
    /// </summary>
    public void UpdateSessionSnapshot()
    {
        _services.Settings.LastSessionFiles = WindowManager.CollectOpenFiles().ToList();
        foreach (var vm in WindowManager.AllViewModels())
            vm.OnPropertyChanged(nameof(HasLastSession));
        _services.SaveSettings();
    }

    /// <summary>Снимок для «восстановить прошлую сессию» перед закрытием последнего окна.</summary>
    public void SnapshotBeforeExit()
    {
        var files = WindowManager.CollectOpenFiles().ToList();
        if (files.Count > 0)
        {
            _services.Settings.LastSessionFiles = files;
            _services.SaveSettings();
        }
    }

    [RelayCommand]
    private async Task Save()
    {
        if (ActiveDocument is { } doc) await SaveCoreAsync(doc, doc.FilePath);
    }

    [RelayCommand]
    private async Task SaveAs()
    {
        if (ActiveDocument is { } doc) await SaveCoreAsync(doc, null);
    }

    private string? ChooseSavePath(DocumentViewModel doc, bool copy = false)
    {
        var dialog = new SaveFileDialog
        {
            Filter = Loc.Get("PdfFilter"),
            FileName = copy ? Path.GetFileNameWithoutExtension(doc.Title) + "-copy.pdf" : doc.Title,
            DefaultExt = ".pdf",
            OverwritePrompt = true,
        };
        return dialog.ShowDialog(OwnerWindow) == true ? dialog.FileName : null;
    }

    private async Task<bool> CommitEditorsAsync(DocumentViewModel doc)
    {
        try
        {
            await PendingInlineEdits.FlushAsync(doc);
            doc.CommitTextBlock();
            if (doc.IsFormMode)
                await doc.ReleaseFormFieldAsync(OwnerWindow == null ? 1 :
                    System.Windows.Media.VisualTreeHelper.GetDpi(OwnerWindow).DpiScaleX);
            return Documents.Contains(doc) && !PendingInlineEdits.HasPending(doc);
        }
        catch (Exception ex)
        {
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"), Loc.F("ErrorSaveFile", doc.Title), ex.ToString());
            return false;
        }
    }

    private static bool HasChanges(DocumentViewModel doc) => doc.IsDirty ||
        doc.Document.Handles.Values.Any(handle => handle.HasUnsavedFormChanges);

    private readonly HashSet<DocumentViewModel> _pendingSaves = new();

    private async Task<bool> SaveCoreAsync(DocumentViewModel doc, string? targetPath)
    {
        if (doc.IsBusy || !Documents.Contains(doc) || !_pendingSaves.Add(doc)) return false;
        // ApplyInlineText deliberately ignores input while busy, so commit before taking the busy flag.
        try
        {
            if (!await CommitEditorsAsync(doc) || doc.IsBusy) return false;
        }
        finally { _pendingSaves.Remove(doc); }

        doc.IsBusy = true;
        var written = false;
        try
        {
            doc.CancelPlacement();
            await doc.SignaturesLoaded;
            var signedChange = doc.HasSignatures && SaveService.ChangesSignedContent(doc.Document);
            if (signedChange)
            {
                if (!ConfirmDialog.Ask(OwnerWindow, Loc.Get("SaveAs"),
                        Loc.Get("SaveSignedCopy"), Loc.Get("SaveUnsignedWarning"), Loc.Get("SaveAs")))
                    return false;
                targetPath = null;
            }
            targetPath ??= ChooseSavePath(doc, signedChange);
            if (targetPath == null) return false;
            var backup = _services.Settings.KeepBackupOnSave;
            bool needsBackup = backup && File.Exists(targetPath) && !SaveService.HasBackupFor(doc.Document, targetPath);
            using var output = OutputReservation.TryAcquire(OwnerWindow, targetPath,
                signedChange ? null : doc, needsBackup);
            if (output == null) return false;

            doc.StatusText = Loc.Get("SavingStatus");
            doc.Busy.Start(Loc.Get("SavingStatus"), canCancel: false);
            var hadRedactions = doc.Document.Session.Model.Pages
                .Any(p => p.OverlayList.Any(o => o is RedactionDraft));
            var result = await _services.SaveService.SaveAsAsync(
                doc.Document, targetPath, backup, CancellationToken.None);
            written = true;
            if (result.Reopened) doc.ResetFormStateAfterSave();
            _ = doc.LoadSignaturesAsync();
            doc.StatusText = !result.Reopened ? Loc.Get("SavePendingChanges")
                : hadRedactions ? Loc.Get("RedactionApplied")
                : Loc.F("SavedStatus", Path.GetFileName(targetPath));
            _services.Settings.TouchRecent(targetPath);
            UpdateSessionSnapshot();
            SyncRecent();
            OnPropertyChanged(nameof(WindowTitle));
            Log.Information("Сохранено: {Path}", targetPath);
            return result.Reopened && !HasChanges(doc);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка сохранения {Path}", targetPath);
            string message = ex switch
            {
                SaveFailedException { Failure: SaveFailure.Backup } => Loc.Get("SaveBackupFailed"),
                SaveFailedException { Failure: SaveFailure.FileChanged } => Loc.Get("SaveChanged"),
                SaveFailedException { Failure: SaveFailure.Reopen } => Loc.Get("SaveReopenFailed"),
                SaveFailedException { Failure: SaveFailure.RecoveryRequired } restore =>
                    Loc.F("SaveRecoveryRequired", restore.Path),
                SaveFailedException { Failure: SaveFailure.SignedOriginal } => Loc.Get("SaveSignedCopy"),
                SaveFailedException { Failure: SaveFailure.SignatureCheck } or
                    { InnerException: SaveFailedException { Failure: SaveFailure.SignatureCheck } } =>
                    Loc.Get("SaveSignCheckFailed"),
                _ when written => Loc.Get("SaveReopenFailed"),
                _ => Loc.F("ErrorSaveFile", Path.GetFileName(targetPath) ?? doc.Title)
            };
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"), message, ex.ToString());
            doc.StatusText = message;
            return false;
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExtractSelected(IList? selection)
    {
        if (ActiveDocument is not { } doc || doc.IsBusy || selection is null || selection.Count == 0) return;
        var indices = selection.Cast<PageViewModel>().Select(p => p.LogicalIndex).OrderBy(i => i).ToArray();

        var dialog = new SaveFileDialog
        {
            Filter = Loc.Get("PdfFilter"),
            FileName = Path.GetFileNameWithoutExtension(doc.Title) + "-pages.pdf",
            DefaultExt = ".pdf",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        using var output = OutputReservation.TryAcquire(OwnerWindow, dialog.FileName);
        if (output == null || !await CommitEditorsAsync(doc)) return;

        doc.IsBusy = true;
        try
        {
            await _services.SaveService.ExtractAsync(doc.Document, indices, dialog.FileName, CancellationToken.None);
            doc.StatusText = Loc.F("ExtractDone", Path.GetFileName(dialog.FileName));
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка извлечения страниц");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"),
                Loc.F("ErrorSaveFile", Path.GetFileName(dialog.FileName)), ex.ToString());
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    // ----- Оформление: колонтитулы, водяной знак, текст, изображения, подпись -----

    [RelayCommand]
    private void ShowHeaderFooter()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        var options = HeaderFooterDialog.Show(OwnerWindow, doc.PageCount);
        if (options == null) return;
        doc.Document.Session.Apply(PageDecorator.BuildHeaderFooter(doc.Document, options));
        doc.StatusText = Loc.Get("DecorApplied");
    }

    [RelayCommand]
    private void ShowWatermark()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        var options = WatermarkDialog.Show(OwnerWindow, doc.PageCount);
        if (options == null) return;
        doc.Document.Session.Apply(PageDecorator.BuildWatermark(doc.Document, options));
        doc.StatusText = Loc.Get("DecorApplied");
    }

    /// <summary>
    /// Инструмент «Текст»: щелчком или рамкой на странице — блок, который
    /// пишется прямо там, как в редакторах вёрстки. Заменил окно «Добавить текст».
    /// </summary>
    [RelayCommand]
    private void ToggleTextTool()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        doc.ToggleTextTool();
    }

    [RelayCommand]
    private void InsertImageOverlay()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        var dialog = new OpenFileDialog { Filter = Loc.Get("ImageFilter") };
        if (dialog.ShowDialog(OwnerWindow) != true) return;

        LoadedImage image;
        try
        {
            image = ImageLoader.FromFile(dialog.FileName);
        }
        catch (Exception ex)
        {
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"),
                Loc.F("ErrorOpenFile", Path.GetFileName(dialog.FileName)), ex.ToString());
            return;
        }

        if (ImagePlaceDialog.Configure(OwnerWindow, image) is { } options)
            BeginImagePlacement(doc, options);
    }

    [RelayCommand]
    private void InsertSignature()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        var pick = SignatureLibraryDialog.Show(OwnerWindow, _services.Signatures);
        if (pick == null || ActiveDocument != doc || doc.IsBusy) return;
        if (pick.GuidePlacement)
            SignatureGuideDialog.Configure(OwnerWindow, doc, pick);
        else
            BeginImagePlacement(doc, pick);
    }

    private static void BeginImagePlacement(DocumentViewModel doc, MarkOptions pick)
    {
        var (image, widthPercent, layer, opacity, _, _) = pick;
        doc.BeginPlacement((page, xPt, yPt) =>
        {
            var widthPt = Math.Min(page.SizePt.WidthPoints * widthPercent / 100.0,
                page.SizePt.HeightPoints / image.Aspect);
            var heightPt = widthPt * image.Aspect;
            xPt = Math.Clamp(xPt, widthPt / 2, Math.Max(widthPt/2, page.SizePt.WidthPoints - widthPt / 2));
            yPt = Math.Clamp(yPt, heightPt / 2, Math.Max(heightPt/2, page.SizePt.HeightPoints - heightPt / 2));
            return new NexusPdf.Pdf.Abstractions.ImageOverlay(
                image.Bgra, image.PixelWidth, image.PixelHeight,
                xPt - widthPt / 2, yPt - heightPt / 2, widthPt, heightPt, image.EncodedJpeg)
                { Layer = layer, Opacity = opacity };
        });
    }

    // ----- Комментарии и аннотации -----

    [RelayCommand]
    private void AddNote()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        var note = NoteDialog.Show(OwnerWindow);
        if (note == null) return;
        doc.BeginPlacement((_, xPt, yPt) =>
            new NexusPdf.Pdf.Abstractions.NoteAnnotationDraft(xPt, yPt, note.Contents, note.Author));
    }

    [RelayCommand]
    private void AddHighlight()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        // Текст выделен — размечается именно он, по строкам и настоящей
        // аннотацией Highlight. Растягивать рамку поверх собственного
        // выделения пользователю незачем.
        if (doc.MarkupSelection(NexusPdf.Pdf.Abstractions.TextMarkupKind.Highlight)) return;
        doc.BeginRectPlacement((_, rect) =>
            new NexusPdf.Pdf.Abstractions.ShapeAnnotationDraft(
                rect.X, rect.Y, rect.Width, rect.Height,
                StrokeArgb: 0x00000000, FillArgb: 0x66FDE047, BorderWidthPt: 0,
                IsEllipse: false, Contents: "", Author: Environment.UserName));
    }

    [RelayCommand]
    private void AddRectShape()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        doc.BeginRectPlacement((_, rect) =>
            new NexusPdf.Pdf.Abstractions.ShapeAnnotationDraft(
                rect.X, rect.Y, rect.Width, rect.Height,
                StrokeArgb: 0xFFDC2626, FillArgb: 0x00000000, BorderWidthPt: 2,
                IsEllipse: false, Contents: "", Author: Environment.UserName));
    }

    [RelayCommand]
    private void AddEllipseShape()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        doc.BeginRectPlacement((_, rect) =>
            new NexusPdf.Pdf.Abstractions.ShapeAnnotationDraft(
                rect.X, rect.Y, rect.Width, rect.Height,
                StrokeArgb: 0xFFDC2626, FillArgb: 0x00000000, BorderWidthPt: 2,
                IsEllipse: true, Contents: "", Author: Environment.UserName));
    }

    [RelayCommand]
    private void AddRedaction()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        // Выделенный текст вымарывается сразу по своим строкам: попадать
        // рамкой в строку мышью — лишний шанс промахнуться мимо секретного.
        if (doc.RedactSelection()) return;
        doc.BeginRectPlacement((_, rect) =>
            new NexusPdf.Pdf.Abstractions.RedactionDraft(
                rect.X, rect.Y, rect.Width, rect.Height));
        // После BeginRectPlacement: он ставит общий PlaceRectHint, а
        // предупреждение об УНИЧТОЖЕНИИ содержимого должно его перекрыть.
        doc.StatusText = Loc.Get("RedactHint");
    }

    [RelayCommand]
    private async Task ToggleCommentsActive()
    {
        if (ActiveDocument is { } doc)
        {
            if (doc.IsCommentsVisible && !ShowCommentsDock) { SelectDock("Comments"); return; }
            await doc.ToggleCommentsCommand.ExecuteAsync(null);
            SyncComments(doc);
        }
    }

    [RelayCommand]
    private async Task ToggleFormModeActive()
    {
        if (ActiveDocument is { } doc)
            await doc.ToggleFormModeCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void ShowSignatures()
    {
        if (ActiveDocument is { HasSignatures: true } doc)
            SignaturesDialog.Show(OwnerWindow, doc.Signatures);
    }

    [RelayCommand]
    private async Task SignWithCertificate()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy || !_services.Tools.IsAvailable) return;

        // Фоновая инспекция подписей на больших файлах идёт секунды —
        // отказ «уже подписан» не должен зависеть от гонки с ней.
        doc.IsBusy = true;
        try { await doc.SignaturesLoaded; }
        finally { doc.IsBusy = false; }
        if (doc.HasSignatures)
        {
            // Наш конвейер нормализует файл перед подписью — существующие
            // подписи при этом были бы разрушены. Честно отказываем.
            // (SignCopyAsync дополнительно перепроверяет исходный файл сам.)
            ErrorDialog.Show(OwnerWindow, Loc.Get("SignTitle"),
                Loc.Get("SignAlreadySigned"), "");
            return;
        }

        var request = SignDialog.Show(OwnerWindow);
        if (request == null) return;

        var dialog = new SaveFileDialog
        {
            Filter = Loc.Get("PdfFilter"),
            FileName = Path.GetFileNameWithoutExtension(doc.Title) + "-signed.pdf",
            DefaultExt = ".pdf",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        using var output = OutputReservation.TryAcquire(OwnerWindow, dialog.FileName);
        if (output == null || !await CommitEditorsAsync(doc)) return;

        doc.IsBusy = true;
        doc.StatusText = Loc.Get("SigningStatus");
        try
        {
            await _services.Tools.SignCopyAsync(doc.Document, dialog.FileName,
                request.Certificate, request.Reason, request.Location,
                request.VisibleStamp, CancellationToken.None);
            doc.StatusText = Loc.F("SignDone", Path.GetFileName(dialog.FileName));
            Log.Information("Создана подписанная копия: {Path}", dialog.FileName);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка подписания");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"),
                Loc.F("ErrorSaveFile", Path.GetFileName(dialog.FileName)), ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    [RelayCommand]
    private Task RecognizeText() =>
        ActiveDocument is { } doc ? RunRecognitionAsync(doc) : Task.CompletedTask;

    private async Task RunRecognitionAsync(DocumentViewModel doc, int? editablePage = null)
    {
        if (doc.IsBusy || !await CommitEditorsAsync(doc) || doc.IsBusy) return;
        if (!_services.Ocr.IsAvailable)
        {
            // Движок мог отвалиться уже после старта (нет VC++ runtime,
            // антивирус заблокировал dll): вместо «мёртвого» пункта меню —
            // честная причина, и пункт скрывается.
            ErrorDialog.Show(OwnerWindow, Loc.Get("OcrTitle"),
                _services.Ocr.UnavailableReason ?? Loc.Get("OcrError"), "");
            OnPropertyChanged(nameof(HasOcr));
            return;
        }
        doc.CancelPlacement();
        doc.IsBusy = true; // клики по страницам во время распознавания игнорируются
        try
        {
            OcrDialog.Run(OwnerWindow, _services, doc, editablePage: editablePage);
        }
        finally
        {
            doc.IsBusy = false;
            if (!_services.Ocr.IsAvailable)
                OnPropertyChanged(nameof(HasOcr)); // движок упал во время прогона
        }
    }

    /// <summary>
    /// Разбор открытого документа для «умного» режима. Ошибка здесь не должна
    /// мешать сжатию: просто вернём «неизвестно» и возьмём настройки вёрстки.
    /// </summary>
    private async Task<NexusPdf.Ux.DocumentImageProfile> ReadImageProfileAsync(DocumentViewModel doc)
    {
        try
        {
            var summary = await doc.Document.PrimaryHandle.GetImageSummaryAsync(
                NexusPdf.Ux.DocumentImageProfile.SampleLimit, CancellationToken.None);
            return new NexusPdf.Ux.DocumentImageProfile(
                doc.Document.PrimaryHandle.Info.PageCount, summary.Images, summary.TextLength,
                summary.SampledPages, summary.AverageImageDpi, summary.ScanPages);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Не удалось разобрать документ перед сжатием");
            return NexusPdf.Ux.DocumentImageProfile.Unknown;
        }
    }

    /// <summary>
    /// Чем стали картинки: у сканов текст и фон хранятся с разной плотностью,
    /// и пользователь видит обе, а не одну цифру из настроек.
    /// </summary>
    private static string DescribeImages(PdfCompressionImageReport? images)
    {
        if (images is not { IsEmpty: false }) return "";
        var parts = new List<string>();
        var scans = images.LayeredScans + images.BilevelScans;
        if (scans > 0)
            parts.Add(images.BackgroundDpi.IsEmpty
                ? Loc.F("OptimizeImagesScansText", scans, images.TextDpi)
                : Loc.F("OptimizeImagesScans", scans, images.TextDpi, images.BackgroundDpi));
        if (images.Pictures > 0)
            parts.Add(Loc.F("OptimizeImagesPictures", images.Pictures, images.PictureDpi));
        return parts.Count == 0 ? "" : " " + string.Join(" ", parts);
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1024 * 1024
            ? (bytes / 1024.0 / 1024.0).ToString("0.#") + " MB"
            : (bytes / 1024.0).ToString("0") + " KB";

    /// <summary>
    /// Единое окно подготовки документа: качество страниц, вес изображений и
    /// структура файла.
    ///
    /// Раньше это были три команды, и каждая просила «сохранить как»: чтобы
    /// почистить скан и сжать его, документ приходилось делать дважды и
    /// оставлять на диске лишний файл. Здесь всё выбирается сразу, конвейер
    /// сам выдерживает порядок, а результат ложится в ОТКРЫТЫЙ документ —
    /// сохранение остаётся обычным и происходит тогда, когда решит пользователь.
    /// </summary>
    [RelayCommand]
    private Task OptimizeDocument() => OptimizeCore(false);

    [RelayCommand]
    private Task ImproveScans() => OptimizeCore(true);

    private async Task OptimizeCore(bool clarity)
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;

        if (!await CommitEditorsAsync(doc) || ActiveDocument != doc || doc.IsBusy) return;
        var snapshot = doc.Document.Session.ChangeStamp;

        // Предпросмотр строится на ТЕКУЩЕЙ странице: наклон и фон у разных
        // страниц разные, и показывать чужую было бы обманом.
        ScanPreviewPage? preview = null;
        try
        {
            var index = Math.Clamp(doc.CurrentPageNumber - 1, 0, Math.Max(0, doc.PageCount - 1));
            var size = doc.Document.GetLogicalPageSize(index);
            var scale = Math.Min(900.0 / Math.Max(1, size.WidthPoints), 1200.0 / Math.Max(1, size.HeightPoints));
            var width = Math.Max(64, (int)(size.WidthPoints * scale));
            var height = Math.Max(64, (int)(size.HeightPoints * scale));
            var image = await doc.Document.RenderLogicalPageAsync(index, width, height, CancellationToken.None);
            preview = new ScanPreviewPage(image.Bgra, image.PixelWidth, image.PixelHeight, index + 1);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Не удалось отрисовать страницу для предпросмотра обработки");
        }

        // Разбор документа ДО окна: «умный» режим сжатия и подсказки должны
        // говорить об этом файле, а не вообще.
        var profile = await ReadImageProfileAsync(doc);
        if (ActiveDocument != doc || doc.IsBusy || doc.Document.Session.ChangeStamp != snapshot) return;
        var plan = OptimizeDocumentDialog.Show(
            OwnerWindow, preview, doc.PageCount, profile, _services.Tools.IsAvailable, clarity);
        if (plan == null || !await CommitEditorsAsync(doc) || ActiveDocument != doc ||
            doc.IsBusy || doc.Document.Session.ChangeStamp != snapshot) return;
        int reviewPage = preview?.PageNumber ?? 1;
        if (plan.Enhance?.Pages is { Count: > 0 } chosen && !chosen.Contains(reviewPage - 1))
            reviewPage = chosen[0] + 1;

        doc.IsBusy = true;
        var pages = Math.Max(1, doc.PageCount);
        var ct = doc.Busy.Start(Loc.F("OptimizeRunning", Loc.Get("OptimizeStagePreparing")),
            canCancel: true, determinate: true);
        var progress = new Progress<ProcessingProgress>(p =>
        {
            var stage = Loc.Get(p.Stage switch
            {
                ProcessingStage.Enhancing => "OptimizeStageEnhancing",
                ProcessingStage.Compressing => "OptimizeStageCompressing",
                ProcessingStage.Optimizing => "OptimizeStageOptimizing",
                ProcessingStage.Applying => "OptimizeStageApplying",
                _ => "OptimizeStagePreparing",
            });
            var share = p.Total > 0 ? (double)p.Done / p.Total : 0;
            doc.Busy.Report(share, Loc.F("OptimizeRunning", stage));
            doc.StatusText = Loc.F("OptimizeRunning", stage);
        });

        try
        {
            var result = await _services.Tools.ProcessInPlaceAsync(
                doc.Document, plan, NexusPdf.Infrastructure.AppPaths.ProcessedFolder,
                progress, ct, (before, after, token) => QualityReview.ReviewAsync(
                    _services.Engine, before, after, reviewPage, () => OwnerWindow, token));

            // Документ переехал на обработанный источник: список страниц,
            // миниатюры и растровый кэш смотрят на прежний файл и обязаны
            // пересобраться.
            doc.ReloadAfterProcessing();

            doc.StatusText = result.BytesAfter < result.BytesBefore
                ? Loc.F("OptimizeDocDone", FormatSize(result.BytesBefore), FormatSize(result.BytesAfter)) +
                  DescribeImages(result.Images)
                : Loc.F("OptimizeDoneNoGain", FormatSize(result.BytesAfter));
            Log.Information(
                "Обработка документа: {Before} → {After} байт, выровнено {Straight}, пятен {Speckles}, картинок пересжато {Images}, структура {Structure}",
                result.BytesBefore, result.BytesAfter, result.Enhance.PagesStraightened,
                result.Enhance.SpecklesRemoved, result.Recompressed, result.StructureOptimized);
        }
        catch (OperationCanceledException)
        {
            doc.StatusText = Loc.Get("BusyCancelled");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка обработки документа");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"), Loc.Get("OptimizeFailed"), ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    /// <summary>Правка внешнего редактора доступна, только если редактор реально найден.</summary>
    public bool HasImageEditor => ExternalImageEditor.IsEditorAvailable();

    [RelayCommand]
    private async Task EditPageInPaint()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy || doc.PageCount == 0) return;
        if (!ExternalImageEditor.IsEditorAvailable())
        {
            ErrorDialog.Show(OwnerWindow, Loc.Get("PaintEditTitle"), Loc.Get("PaintNoEditor"), "");
            return;
        }

        var request = PaintEditDialog.Show(OwnerWindow, wholePage: true, _services.Ocr.IsAvailable);
        if (request == null) return;

        var pageIndex = Math.Clamp(doc.CurrentPageNumber - 1, 0, doc.PageCount - 1);
        var page = doc.Pages[pageIndex];
        doc.IsBusy = true;
        doc.StatusText = Loc.Get("PaintExporting");
        ExternalEditWorkspace? workspace = null;
        ExternalImageEditor? editor = null;
        try
        {
            // 1. Экспорт ТОЛЬКО содержимого страницы: аннотации и поля форм
            //    остаются в документе и не должны попасть в картинку дважды.
            var size = doc.Document.GetLogicalPageSize(pageIndex);
            var scale = request.Dpi / 72.0;
            var width = Math.Max(1, (int)Math.Round(size.WidthPoints * scale));
            var height = Math.Max(1, (int)Math.Round(size.HeightPoints * scale));
            var image = await doc.Document.RenderLogicalPageContentOnlyAsync(
                pageIndex, width, height, CancellationToken.None);
            var bgra = request.Grayscale ? ToGrayscale(image.Bgra) : image.Bgra;

            workspace = ExternalEditWorkspace.Create(
                Path.GetFileNameWithoutExtension(doc.Title) + $"-p{pageIndex + 1}");
            await File.WriteAllBytesAsync(workspace.ImagePath,
                ImageEncoder.EncodePng(bgra, image.PixelWidth, image.PixelHeight, request.Dpi));

            var before = ImageEncoder.ToBitmap(bgra, image.PixelWidth, image.PixelHeight);

            // 2. Запуск редактора: путь не задан жёстко, ожидания закрытия нет.
            editor = new ExternalImageEditor(workspace.ImagePath);
            if (!editor.Launch())
            {
                ErrorDialog.Show(OwnerWindow, Loc.Get("PaintEditTitle"), Loc.Get("PaintNoEditor"), "");
                return;
            }

            doc.StatusText = Loc.Get("PaintWaitWaiting");
            var edited = PaintWaitDialog.Run(OwnerWindow, editor, workspace.ImagePath, before);
            if (edited == null)
            {
                doc.StatusText = Loc.Get("PaintCancelled");
                return;
            }

            // 3. Импорт: заменяется ТОЛЬКО визуальное содержимое страницы.
            var imported = ImageEncoder.DecodeBgra(edited);
            doc.Document.Session.Apply(new NexusPdf.Domain.AddOverlayOperation(pageIndex,
                new NexusPdf.Pdf.Abstractions.PageRasterReplacement(
                    imported.Bgra, imported.PixelWidth, imported.PixelHeight)));
            var dpiScale = OwnerWindow != null
                ? System.Windows.Media.VisualTreeHelper.GetDpi(OwnerWindow).DpiScaleX
                : 1.0;
            page.ForceRefresh(dpiScale);
            doc.StatusText = Loc.Get("PaintImported");
            Log.Information("Страница {Page} заменена правкой из внешнего редактора", pageIndex + 1);

            // 4. По желанию — распознать текст на новой картинке.
            if (request.RunOcrAfter && _services.Ocr.IsAvailable)
            {
                doc.StatusText = Loc.Get("OcrTitle");
                var result = await _services.Ocr.RecognizeAsync(
                    doc.Document, new[] { pageIndex }, null, CancellationToken.None);
                doc.StatusText = result.PagesRecognized > 0
                    ? Loc.F("PaintImportedWithOcr", result.WordCount)
                    : Loc.Get("PaintImported");
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка правки страницы во внешнем редакторе");
            ErrorDialog.Show(OwnerWindow, Loc.Get("PaintEditTitle"), ex.Message, ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            editor?.Dispose();
            workspace?.Dispose(); // временное изображение удаляется всегда
            doc.IsBusy = false;
        }
    }

    /// <summary>
    /// Слои документа. Флажки переключают слои сразу в открытой вкладке
    /// (показ, поиск, печать) — файл при этом не меняется, история правок
    /// остаётся. Чтобы слои так открывались в любой программе, видимость
    /// записывается в копию файла.
    /// </summary>
    [RelayCommand]
    private async Task ShowLayers()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;

        try
        {
            doc.IsBusy = true;
            var handle = doc.Document.PrimaryHandle;
            var layers = await handle.GetLayersAsync(CancellationToken.None);
            doc.IsBusy = false;
            if (layers.Count == 0)
            {
                doc.StatusText = Loc.Get("LayersNone");
                return;
            }

            var choice = LayersDialog.Choose(OwnerWindow, layers, doc.FilePath != null,
                async visibility =>
                {
                    await handle.SetLayerVisibilityAsync(visibility, CancellationToken.None);
                    doc.RefreshAfterLayerChange();
                });
            if (choice == null || doc.FilePath is not { } path)
            {
                doc.StatusText = Loc.Get("Ready");
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Loc.Get("LayersSaveCopy"),
                Filter = Loc.Get("PdfFilter"),
                FileName = Path.GetFileNameWithoutExtension(path) + "-layers.pdf",
            };
            if (dialog.ShowDialog(OwnerWindow) != true)
            {
                doc.StatusText = Loc.Get("Ready");
                return;
            }

            using var output = OutputReservation.TryAcquire(OwnerWindow, dialog.FileName);
            if (output == null) return;
            doc.IsBusy = true;
            doc.StatusText = Loc.Get("LayersApplying");
            await SafeFileReplace.WriteAndReplaceAsync(dialog.FileName,
                tmp => doc.Document.PrimaryHandle.SaveWithLayerVisibilityAsync(choice, tmp, CancellationToken.None),
                async tmp =>
                {
                    await using var check = await _services.Engine.OpenAsync(tmp, doc.Document.Password, CancellationToken.None);
                    if (check.Info.PageCount != doc.Document.PrimaryHandle.Info.PageCount)
                        throw new InvalidDataException();
                }, keepBackup: false, CancellationToken.None);
            doc.StatusText = Loc.F("LayersSaved", Path.GetFileName(dialog.FileName));
            Log.Information("Копия со слоями сохранена: {Path}", dialog.FileName);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка работы со слоями документа");
            ErrorDialog.Show(OwnerWindow, Loc.Get("LayersTitle"), ex.Message, ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    /// <summary>Список вложенных файлов. Открывать их программа не умеет — только сохранять.</summary>
    [RelayCommand]
    private async Task ShowAttachments()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        try
        {
            var attachments = await doc.Document.PrimaryHandle
                .GetAttachmentsAsync(CancellationToken.None);
            if (attachments.Count == 0)
            {
                doc.StatusText = Loc.Get("AttachmentsNone");
                return;
            }
            AttachmentsDialog.Show(OwnerWindow, attachments,
                index => doc.Document.PrimaryHandle.ReadAttachmentAsync(index, CancellationToken.None));
            doc.StatusText = Loc.Get("Ready");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка чтения вложений документа");
            ErrorDialog.Show(OwnerWindow, Loc.Get("AttachmentsTitle"), ex.Message, ex.ToString());
        }
    }

    /// <summary>
    /// Правка текста по кнопке и из контекстного меню. Открывает ровно то же
    /// поле ввода на месте, что и двойной клик: раньше здесь была вторая,
    /// отдельная реализация — она искала строку только в файле и на надписи,
    /// добавленной в этом же сеансе, отвечала «текста нет».
    /// </summary>
    [RelayCommand]
    private void EditExistingText()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy || doc.PageCount == 0) return;

        // Объект уже выбран (правая кнопка по надписи) — просить попасть в него
        // мышью ещё раз незачем, открываем сразу.
        if (doc.SelectedObject is { Overlay: NexusPdf.Pdf.Abstractions.TextOverlay } selection)
        {
            doc.RequestInlineEdit(selection.Page,
                selection.Box.XPt + selection.Box.WidthPt / 2,
                selection.Box.YPt + selection.Box.HeightPt / 2,
                isExplicit: true);
            return;
        }

        doc.BeginPlacement((page, x, y) =>
        {
            doc.RequestInlineEdit(page, x, y, isExplicit: true);
            return null;
        });
        doc.StatusText = Loc.Get("TextEditHint");
    }

    /// <summary>
    /// Править в точке нечего. Страницу могли распознать в поисковом режиме —
    /// в этом сеансе или раньше, в самом файле (<paramref name="hiddenText"/>):
    /// текст там есть, но он невидимый слой поверх скана. Сказать «текста нет»
    /// было бы прямой неправдой — текст как раз есть, он просто другого рода.
    /// </summary>
    private async void ExplainNothingToEdit(DocumentViewModel doc, PageViewModel page, bool hiddenText)
    {
        if (doc.IsBusy || !Documents.Contains(doc) || !doc.Pages.Contains(page)) return;
        var draft = HasSearchOnlyOcrLayer(doc, page);
        if (hiddenText && !draft)
        {
            InfoDialog.Show(OwnerWindow, Loc.Get("TextEditTitle"), Loc.Get("OcrExistingText"));
            return;
        }
        if (draft)
        {
            if (ConfirmDialog.Ask(OwnerWindow, Loc.Get("TextEditTitle"),
                    Loc.Get("TextEditOcrSearchOnly"),
                    Loc.Get("TextEditOcrSearchOnlyHint"),
                    Loc.Get("TextEditOcrRecognizeAgain")))
            {
                await RunRecognitionAsync(doc, page.LogicalIndex);
            }
            else
            {
                doc.StatusText = Loc.Get("Ready");
            }
            return;
        }
        doc.StatusText = Loc.Get("TextEditNotFound");
    }

    /// <summary>
    /// Страница распознана «для поиска»: невидимый текстовый слой поверх скана.
    /// Такой текст ищется и копируется, но править в нём нечего — настоящих
    /// текстовых объектов на странице нет.
    /// </summary>
    private static bool HasSearchOnlyOcrLayer(DocumentViewModel doc, PageViewModel page)
    {
        var overlays = doc.Document.Session.Model.Pages[page.LogicalIndex].OverlayList;
        foreach (var overlay in overlays)
        {
            if (overlay is NexusPdf.Pdf.Abstractions.OcrTextLayerOverlay)
                return true;
        }
        return false;
    }

    // ----- Рельс инструментов (левая колонка) -----

    /// <summary>
    /// Группы инструментов рельса. Панель сверху показывает настройки только
    /// ВЫБРАННОЙ группы: раньше все двадцать кнопок и палитра рисования жили
    /// в одной строке и не помещались.
    /// </summary>
    public enum ToolGroup { None, Pages, Comment, Edit, Measure, Forms, Protect }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToolGroup))]
    [NotifyPropertyChangedFor(nameof(IsGroupPages))]
    [NotifyPropertyChangedFor(nameof(IsGroupComment))]
    [NotifyPropertyChangedFor(nameof(IsGroupEdit))]
    [NotifyPropertyChangedFor(nameof(IsGroupMeasure))]
    [NotifyPropertyChangedFor(nameof(IsGroupForms))]
    [NotifyPropertyChangedFor(nameof(IsGroupProtect))]
    private ToolGroup _activeToolGroup = ToolGroup.None;

    public bool HasToolGroup => ActiveToolGroup != ToolGroup.None;
    public bool IsGroupPages => ActiveToolGroup == ToolGroup.Pages;
    public bool IsGroupComment => ActiveToolGroup == ToolGroup.Comment;
    public bool IsGroupEdit => ActiveToolGroup == ToolGroup.Edit;
    public bool IsGroupMeasure => ActiveToolGroup == ToolGroup.Measure;
    public bool IsGroupForms => ActiveToolGroup == ToolGroup.Forms;
    public bool IsGroupProtect => ActiveToolGroup == ToolGroup.Protect;

    /// <summary>Рельс переключает режимы сам — синхронизация с документом в это время молчит.</summary>
    private bool _railChanging;

    [RelayCommand]
    private async Task SelectToolGroup(string? name)
    {
        if (ActiveDocument is { IsBusy: true }) return;
        if (!Enum.TryParse<ToolGroup>(name, out var group))
            return;
        var chosen = ActiveToolGroup == group ? ToolGroup.None : group;

        _railChanging = true;
        try
        {
            ActiveToolGroup = chosen;
            if (ActiveDocument is not { } doc) return;
            // «Страницы» — это режим просмотра, а не набор кнопок, поэтому рельс
            // переключает его напрямую.
            doc.IsOrganizeMode = chosen == ToolGroup.Pages;
            if (chosen != ToolGroup.Comment)
                doc.SelectDrawTool(DocumentViewModel.DrawTool.None);
            if (chosen == ToolGroup.Measure)
            {
                // Открыли группу — линейка уже в руке, второй щелчок не нужен.
                if (!doc.IsMeasuring)
                    doc.SelectMeasureTool(DocumentViewModel.MeasureTool.Distance);
            }
            else
            {
                doc.StopMeasurement();
            }
            // «Формы» — тоже режим: открыли группу, и поля уже заполняются. Раньше
            // после неё приходилось искать и нажимать ещё одну кнопку наверху.
            if (chosen == ToolGroup.Forms)
                await doc.EnterFormModeAsync();
            else if (doc.IsFormMode)
                await doc.ExitFormModeAsync();
        }
        finally
        {
            _railChanging = false;
            SyncRailWithDocument(ActiveDocument);
        }
    }

    private async Task EnterFormsFromRailAsync(DocumentViewModel doc)
    {
        await doc.EnterFormModeAsync();
        if (ReferenceEquals(doc, ActiveDocument)) SyncRailWithDocument(doc);
    }

    /// <summary>
    /// Рельс показывает режим ТЕКУЩЕГО документа. Режим включается не только
    /// рельсом: щелчком по полю формы, кнопкой организатора на быстрой панели,
    /// переключением вкладки — и подсвеченная группа обязана это отражать, иначе
    /// следующий щелчок по рельсу делает противоположное ожидаемому.
    /// </summary>
    private void SyncRailWithDocument(DocumentViewModel? doc)
    {
        if (_railChanging) return;
        // Заполнение, включённое щелчком по полю, панель группы НЕ открывает:
        // панель встаёт над документом и сдвигает страницу вниз — курсор
        // оказывался уже не над тем полем, по которому щёлкнули. Подсветка
        // полей и строка состояния и так показывают, что идёт заполнение.
        var modal = doc == null ? ToolGroup.None
            : doc.IsOrganizeMode ? ToolGroup.Pages
            : doc.IsFormMode && ActiveToolGroup == ToolGroup.Forms ? ToolGroup.Forms
            : doc.IsMeasuring ? ToolGroup.Measure
            : ToolGroup.None;
        if (modal != ToolGroup.None)
            ActiveToolGroup = modal;
        else if (ActiveToolGroup is ToolGroup.Pages or ToolGroup.Forms or ToolGroup.Measure)
            ActiveToolGroup = ToolGroup.None;
    }

    partial void OnActiveDocumentChanged(DocumentViewModel? value)
    {
        SyncRailWithDocument(value);
        if (value != null) SyncComments(value);
    }

    // Переключились на другую вкладку — ввод в блоке прежней закончен.
    partial void OnActiveDocumentChanging(DocumentViewModel? oldValue, DocumentViewModel? newValue) =>
        oldValue?.CommitTextBlock();

    /// <summary>Оформление нового текстового блока — последнее выбранное (из настроек).</summary>
    private (NexusPdf.Pdf.Abstractions.TextBlocks.TextStyle Style, NexusPdf.Pdf.Abstractions.TextBlocks.TextAlign Align, double LineSpacing) TextDefaults()
    {
        var saved = _services.Settings.DefaultTextStyle;
        var size = double.IsFinite(saved.SizePt) ? Math.Clamp(saved.SizePt, 4, 300) : 11;
        var spacing = double.IsFinite(saved.LineSpacing) ? Math.Clamp(saved.LineSpacing, 0.5, 5) : 1.15;
        var align = Enum.TryParse<NexusPdf.Pdf.Abstractions.TextBlocks.TextAlign>(saved.Align, out var parsed) && Enum.IsDefined(parsed)
            ? parsed : NexusPdf.Pdf.Abstractions.TextBlocks.TextAlign.Left;
        var family = string.IsNullOrWhiteSpace(saved.Family) ? NexusPdf.Pdf.Abstractions.TextBlocks.FontCatalog.DefaultFamily : saved.Family;
        return (new NexusPdf.Pdf.Abstractions.TextBlocks.TextStyle(family, size, saved.Bold, saved.Italic, ColorArgb: saved.ColorArgb | 0xFF000000), align, spacing);
    }

    private void RememberTextDefaults(
        NexusPdf.Pdf.Abstractions.TextBlocks.TextStyle style, NexusPdf.Pdf.Abstractions.TextBlocks.TextAlign align, double spacing)
    {
        var saved = _services.Settings.DefaultTextStyle;
        saved.Family = style.FontFamily;
        saved.SizePt = style.FontSizePt;
        saved.Bold = style.Bold;
        saved.Italic = style.Italic;
        saved.ColorArgb = style.ColorArgb;
        saved.Align = align.ToString();
        saved.LineSpacing = spacing;
        _services.Settings.TouchRecentFont(style.FontFamily);
        _services.SaveSettings();
    }

    // ----- Измерение -----

    public sealed record MeasureUnitOption(NexusPdf.Pdf.Abstractions.MeasureUnit Unit, string Name);

    /// <summary>Единицы для выпадающего списка: символ и полное название.</summary>
    public IReadOnlyList<MeasureUnitOption> MeasureUnitOptions { get; } =
        Enum.GetValues<NexusPdf.Pdf.Abstractions.MeasureUnit>()
            .Select(u => new MeasureUnitOption(u,
                DocumentViewModel.UnitSymbol(u) + " — " + Loc.Get("MeasureUnitName" + u)))
            .ToList();

    public IReadOnlyList<int> MeasureDecimalsOptions { get; } = new[] { 0, 1, 2, 3, 4 };

    private void SelectMeasureTool(DocumentViewModel.MeasureTool tool)
    {
        if (ActiveDocument is not { } doc || doc.PageCount == 0) return;
        // Инструмент вызван из палитры или меню: панель масштаба обязана быть
        // на виду, иначе человек измеряет, не видя, в каком масштабе.
        if (ActiveToolGroup != ToolGroup.Measure)
        {
            ActiveToolGroup = ToolGroup.Measure;
            doc.IsOrganizeMode = false;
            doc.SelectDrawTool(DocumentViewModel.DrawTool.None);
        }
        doc.SelectMeasureTool(tool);
    }

    [RelayCommand]
    private void MeasureDistance() => SelectMeasureTool(DocumentViewModel.MeasureTool.Distance);

    [RelayCommand]
    private void MeasurePerimeter() => SelectMeasureTool(DocumentViewModel.MeasureTool.Perimeter);

    [RelayCommand]
    private void MeasureArea() => SelectMeasureTool(DocumentViewModel.MeasureTool.Area);

    [RelayCommand]
    private void MeasureCalibrate() => SelectMeasureTool(DocumentViewModel.MeasureTool.Calibrate);

    [RelayCommand]
    private void SetMeasureColor(string? argb)
    {
        if (ActiveDocument is not { } doc || argb == null) return;
        if (uint.TryParse(argb.TrimStart('#'),
                System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
            doc.MeasureColorArgb = value;
    }

    /// <summary>Размер миниатюр организатора — общий для всех документов и запоминается.</summary>
    private void ConnectOrganizeSettings(DocumentViewModel vm)
    {
        vm.OrganizeThumbWidth = NexusPdf.Ux.ThumbnailSizing.Clamp(_services.Settings.OrganizeThumbWidth);
        vm.ThumbSizeSettled += (_, _) =>
        {
            if (Math.Abs(_services.Settings.OrganizeThumbWidth - vm.OrganizeThumbWidth) < 0.5) return;
            _services.Settings.OrganizeThumbWidth = vm.OrganizeThumbWidth;
            _services.SaveSettings();
            // Остальные открытые документы подхватывают тот же размер.
            foreach (var other in Documents)
            {
                if (!ReferenceEquals(other, vm))
                    other.OrganizeThumbWidth = vm.OrganizeThumbWidth;
            }
        };
    }

    /// <summary>
    /// PDF из выбранных страниц для переноса в папку Проводника. Собирается
    /// синхронно, пока мышь только начинает тащить: Проводник копирует файл в
    /// момент броска, и он обязан быть готов заранее. Обычно это доли секунды;
    /// если за 15 секунд не успели (сотни страниц с вымарыванием) — страницы
    /// тащатся только внутри программы, а причина уходит в журнал.
    /// </summary>
    private string? BuildDragFile(DocumentViewModel doc, IReadOnlyList<int> indices)
    {
        if (doc.IsBusy || indices.Count == 0) return null;
        try
        {
            var folder = NexusPdf.Infrastructure.AppPaths.DragOutFolder;
            Directory.CreateDirectory(folder);
            var baseName = Path.GetFileNameWithoutExtension(doc.Title);
            foreach (var bad in Path.GetInvalidFileNameChars())
                baseName = baseName.Replace(bad, '_');
            var name = Loc.F("DragOutFileName", baseName, NexusPdf.Ux.PageRanges.Format(indices));
            var path = Path.Combine(folder, name);

            var task = _services.SaveService.ExtractAsync(doc.Document, indices, path, CancellationToken.None);
            if (!task.Wait(TimeSpan.FromSeconds(15)))
            {
                Log.Warning("Файл для переноса страниц {Pages} не успел собраться за 15 с", NexusPdf.Ux.PageRanges.Format(indices));
                return null;
            }
            Log.Information("Страницы {Pages} подготовлены к переносу: {Path}", NexusPdf.Ux.PageRanges.Format(indices), path);
            return path;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Не удалось собрать файл для переноса страниц");
            return null;
        }
    }

    /// <summary>
    /// Настройки измерения живут в настройках программы: новый документ
    /// открывается с масштабом и единицей прошлого, а изменения запоминаются.
    /// </summary>
    private void ConnectMeasureSettings(DocumentViewModel vm)
    {
        var settings = _services.Settings;
        var unit = Enum.TryParse<NexusPdf.Pdf.Abstractions.MeasureUnit>(settings.MeasureUnit, out var parsed)
            ? parsed
            : NexusPdf.Pdf.Abstractions.MeasureUnit.Meter;
        vm.ApplyMeasureSettings(settings.MeasureScaleRatio, unit, settings.MeasureDecimals, settings.MeasureSnap);

        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(DocumentViewModel.MeasureScaleRatio)
                or nameof(DocumentViewModel.MeasureUnit)
                or nameof(DocumentViewModel.MeasureDecimals)
                or nameof(DocumentViewModel.MeasureSnap)))
                return;
            settings.MeasureScaleRatio = vm.MeasureScaleRatio;
            settings.MeasureUnit = vm.MeasureUnit.ToString();
            settings.MeasureDecimals = vm.MeasureDecimals;
            settings.MeasureSnap = vm.MeasureSnap;
            _services.SaveSettings();
        };
    }

    // ----- Профили рабочих пространств -----

    /// <summary>
    /// Профиль — набор состояний интерфейса под задачу: читать, править и
    /// рецензировать удобно с разными открытыми панелями, и переключать их по
    /// одной каждый раз не должно быть работой.
    /// </summary>
    [RelayCommand]
    private void ApplyWorkspace(string? id) => ApplyWorkspace(id, remember: true, changeZoom: true);

    /// <summary>
    /// Восстановление рабочего пространства на открытом документе. Масштаб при
    /// этом НЕ трогается: его выбирает начальная подгонка страницы, и
    /// перебивать её на каждом открытии — значит спорить с пользователем.
    /// </summary>
    private void RestoreWorkspace() =>
        ApplyWorkspace(_services.Settings.Workspace, remember: false, changeZoom: false);

    private void ApplyWorkspace(string? id, bool remember, bool changeZoom)
    {
        var profile = NexusPdf.Ux.WorkspaceProfile.ById(id);
        if (remember)
        {
            _services.Settings.Workspace = profile.Id;
            _services.SaveSettings();
        }

        var rail = profile.Rail switch
        {
            NexusPdf.Ux.ToolRail.Pages => ToolGroup.Pages,
            NexusPdf.Ux.ToolRail.Comment => ToolGroup.Comment,
            NexusPdf.Ux.ToolRail.Edit => ToolGroup.Edit,
            NexusPdf.Ux.ToolRail.Forms => ToolGroup.Forms,
            NexusPdf.Ux.ToolRail.Protect => ToolGroup.Protect,
            _ => ToolGroup.None,
        };

        DocumentViewModel? doc;
        _railChanging = true;
        try
        {
            ActiveToolGroup = rail;
            doc = ActiveDocument;
            if (doc == null) return;

            doc.IsOrganizeMode = profile.Organize;
            if (profile.CommentsPanel) _dock = "Comments";
            doc.IsCommentsVisible = profile.CommentsPanel;
            Panels = Panels.With(NexusPdf.Ux.UiPanel.Comments, doc.IsCommentsVisible);
            // Оглавление показывается только если оно у документа есть: пустая
            // вкладка вместо миниатюр была бы хуже, чем миниатюры.
            doc.IsOutlineVisible = profile.Outline && doc.HasBookmarks;
            if (profile.Rail != NexusPdf.Ux.ToolRail.Comment)
                doc.SelectDrawTool(DocumentViewModel.DrawTool.None);
            doc.StopMeasurement();
            if (rail == ToolGroup.Forms)
                _ = EnterFormsFromRailAsync(doc);
            else if (doc.IsFormMode)
                _ = doc.ExitFormModeAsync();
        }
        finally
        {
            _railChanging = false;
        }

        if (!changeZoom)
            return;
        if (!profile.Organize)
        {
            if (profile.FitWholePage)
                doc.FitPageCommand.Execute(null);
            else
                doc.FitWidthCommand.Execute(null);
        }
        doc.StatusText = Loc.F("UxWorkspaceApplied", Loc.Get(profile.TitleKey));
    }

    // ----- Рисование от руки -----

    /// <summary>Палитра рисования: контрастные цвета, различимые и на белом, и на скане.</summary>
    public sealed record DrawSwatch(string Name, string Argb)
    {
        public System.Windows.Media.Brush Brush =>
            new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter
                    .ConvertFromString("#" + Argb[2..])!);
    }

    public IReadOnlyList<DrawSwatch> DrawPalette { get; } = new[]
    {
        new DrawSwatch(Loc.Get("DrawColorRed"), "FFE02424"),
        new DrawSwatch(Loc.Get("DrawColorBlue"), "FF2563EB"),
        new DrawSwatch(Loc.Get("DrawColorGreen"), "FF16A34A"),
        new DrawSwatch(Loc.Get("DrawColorOrange"), "FFF59E0B"),
        new DrawSwatch(Loc.Get("DrawColorBlack"), "FF111827"),
    };

    [RelayCommand]
    private void DrawPencil() => ActiveDocument?.SelectDrawTool(DocumentViewModel.DrawTool.Pencil);

    [RelayCommand]
    private void DrawLine() => ActiveDocument?.SelectDrawTool(DocumentViewModel.DrawTool.Line);

    [RelayCommand]
    private void DrawArrow() => ActiveDocument?.SelectDrawTool(DocumentViewModel.DrawTool.Arrow);

    /// <summary>Цвет линии задаётся строкой #AARRGGBB из палитры в разметке.</summary>
    [RelayCommand]
    private void SetDrawColor(string? argb)
    {
        if (ActiveDocument is not { } doc || argb == null) return;
        if (uint.TryParse(argb.TrimStart('#'),
                System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
            doc.DrawColorArgb = value;
    }

    [RelayCommand]
    private void SetDrawWidth(string? widthPt)
    {
        if (ActiveDocument is not { } doc) return;
        if (double.TryParse(widthPt, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value) && value > 0)
            doc.DrawWidthPt = value;
    }

    [RelayCommand]
    private void EditImageInPaint()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy || doc.PageCount == 0) return;
        if (!ExternalImageEditor.IsEditorAvailable())
        {
            ErrorDialog.Show(OwnerWindow, Loc.Get("PaintEditTitle"), Loc.Get("PaintNoEditor"), "");
            return;
        }

        // Диалога нет намеренно: картинка берётся в своём разрешении, поэтому
        // выбирать DPI нечего, а страница не растрируется — выбирать способ
        // возврата тоже не нужно.
        doc.BeginPlacement((page, x, y) =>
        {
            _ = EditImageCoreAsync(doc, page, x, y);
            return null;
        });
        doc.StatusText = Loc.Get("PaintImageHint");
    }

    private async Task EditImageCoreAsync(DocumentViewModel doc, PageViewModel page, double xPt, double yPt)
    {
        ExternalEditWorkspace? workspace = null;
        ExternalImageEditor? editor = null;
        try
        {
            var handle = doc.Document.Handles[page.PageRef.SourceId];
            var target = await handle.GetImageObjectAtAsync(
                page.PageRef.SourcePageIndex, page.PageRef.RotationOffset, xPt, yPt,
                CancellationToken.None);
            if (target == null)
            {
                doc.StatusText = Loc.Get("PaintImageNotFound");
                return;
            }

            doc.IsBusy = true;
            doc.StatusText = Loc.Get("PaintExporting");

            // Экспорт в натуральном разрешении картинки: ни увеличения, ни
            // потери деталей при выходе в редактор не происходит.
            workspace = ExternalEditWorkspace.Create(
                Path.GetFileNameWithoutExtension(doc.Title) + $"-p{page.LogicalIndex + 1}-image");
            await File.WriteAllBytesAsync(workspace.ImagePath,
                ImageEncoder.EncodePng(target.Bgra, target.PixelWidth, target.PixelHeight, 96));

            editor = new ExternalImageEditor(workspace.ImagePath);
            if (!editor.Launch())
            {
                ErrorDialog.Show(OwnerWindow, Loc.Get("PaintEditTitle"), Loc.Get("PaintNoEditor"), "");
                return;
            }

            doc.StatusText = Loc.Get("PaintWaitWaiting");
            var edited = PaintWaitDialog.Run(OwnerWindow, editor, workspace.ImagePath,
                ImageEncoder.ToBitmap(target.Bgra, target.PixelWidth, target.PixelHeight));
            if (edited == null)
            {
                doc.StatusText = Loc.Get("PaintCancelled");
                return;
            }

            // Возврат: подменяется растр САМОГО объекта, поэтому его место,
            // масштаб, поворот и обрезка сохраняются, а страница остаётся
            // текстовой. Размер картинки в пикселях может отличаться от
            // исходного — PDF растянет её по прежней рамке.
            var imported = ImageEncoder.DecodeBgra(edited);
            doc.Document.Session.Apply(new NexusPdf.Domain.AddOverlayOperation(page.LogicalIndex,
                new NexusPdf.Pdf.Abstractions.ImageObjectReplacement(
                    target.ObjectIndex, imported.Bgra, imported.PixelWidth, imported.PixelHeight)));
            var dpiScale = OwnerWindow != null
                ? System.Windows.Media.VisualTreeHelper.GetDpi(OwnerWindow).DpiScaleX
                : 1.0;
            page.ForceRefresh(dpiScale);
            doc.StatusText = Loc.Get("PaintImageDone");
            Log.Information("Изображение {Index} страницы {Page} заменено правкой из редактора",
                target.ObjectIndex, page.LogicalIndex + 1);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка правки изображения во внешнем редакторе");
            ErrorDialog.Show(OwnerWindow, Loc.Get("PaintEditTitle"), ex.Message, ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            editor?.Dispose();
            workspace?.Dispose();
            doc.IsBusy = false;
        }
    }

    [RelayCommand]
    private void EditRegionInPaint()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy || doc.PageCount == 0) return;
        if (!ExternalImageEditor.IsEditorAvailable())
        {
            ErrorDialog.Show(OwnerWindow, Loc.Get("PaintEditTitle"), Loc.Get("PaintNoEditor"), "");
            return;
        }
        var request = PaintEditDialog.Show(OwnerWindow, wholePage: false, _services.Ocr.IsAvailable);
        if (request == null) return;

        // Жест выбора рамки: обработка начнётся после отпускания мыши, поэтому
        // фабрика ничего не создаёт (возвращает null) и запускает конвейер сама.
        doc.BeginRectPlacement((page, rect) =>
        {
            if (rect.Width >= 8 && rect.Height >= 8)
                _ = EditRegionCoreAsync(doc, page, rect, request);
            return null;
        });
        doc.StatusText = Loc.Get("PaintRegionHint");
    }

    private async Task EditRegionCoreAsync(
        DocumentViewModel doc, PageViewModel page, Rect regionPt, PaintEditRequest request)
    {
        doc.IsBusy = true;
        doc.StatusText = Loc.Get("PaintExporting");
        ExternalEditWorkspace? workspace = null;
        ExternalImageEditor? editor = null;
        try
        {
            var pageIndex = page.LogicalIndex;
            var size = doc.Document.GetLogicalPageSize(pageIndex);
            var scale = request.Dpi / 72.0;
            var pageWidth = Math.Max(1, (int)Math.Round(size.WidthPoints * scale));
            var pageHeight = Math.Max(1, (int)Math.Round(size.HeightPoints * scale));
            var full = await doc.Document.RenderLogicalPageContentOnlyAsync(
                pageIndex, pageWidth, pageHeight, CancellationToken.None);

            // Вырезаем область в пикселях растра.
            var x0 = Math.Clamp((int)Math.Floor(regionPt.X * scale), 0, pageWidth - 1);
            var y0 = Math.Clamp((int)Math.Floor(regionPt.Y * scale), 0, pageHeight - 1);
            var x1 = Math.Clamp((int)Math.Ceiling((regionPt.X + regionPt.Width) * scale), x0 + 1, pageWidth);
            var y1 = Math.Clamp((int)Math.Ceiling((regionPt.Y + regionPt.Height) * scale), y0 + 1, pageHeight);
            var cropWidth = x1 - x0;
            var cropHeight = y1 - y0;
            var crop = new byte[cropWidth * cropHeight * 4];
            for (var y = 0; y < cropHeight; y++)
            {
                Buffer.BlockCopy(full.Bgra, (y0 + y) * full.Stride + x0 * 4,
                    crop, y * cropWidth * 4, cropWidth * 4);
            }
            if (request.Grayscale)
                crop = ToGrayscale(crop);

            workspace = ExternalEditWorkspace.Create(
                Path.GetFileNameWithoutExtension(doc.Title) + $"-p{pageIndex + 1}-region");
            await File.WriteAllBytesAsync(workspace.ImagePath,
                ImageEncoder.EncodePng(crop, cropWidth, cropHeight, request.Dpi));

            editor = new ExternalImageEditor(workspace.ImagePath);
            if (!editor.Launch())
            {
                ErrorDialog.Show(OwnerWindow, Loc.Get("PaintEditTitle"), Loc.Get("PaintNoEditor"), "");
                return;
            }

            var edited = PaintWaitDialog.Run(OwnerWindow, editor, workspace.ImagePath,
                ImageEncoder.ToBitmap(crop, cropWidth, cropHeight));
            if (edited == null)
            {
                doc.StatusText = Loc.Get("PaintCancelled");
                return;
            }

            var imported = ImageEncoder.DecodeBgra(edited);
            if (request.RegionMode == RegionReturnMode.Overlay)
            {
                // Картинка ложится поверх; прежнее содержимое области остаётся
                // в файле — об этом честно сказано в диалоге и в статусе.
                doc.Document.Session.Apply(new NexusPdf.Domain.AddOverlayOperation(pageIndex,
                    new NexusPdf.Pdf.Abstractions.ImageOverlay(
                        imported.Bgra, imported.PixelWidth, imported.PixelHeight,
                        regionPt.X, regionPt.Y, regionPt.Width, regionPt.Height)));
                doc.StatusText = Loc.Get("PaintRegionOverlayDone");
            }
            else
            {
                // Уничтожение: правленый фрагмент вклеивается в растр всей
                // страницы, и страница заменяется этим растром целиком —
                // прежнее содержимое под областью физически исчезает.
                var composed = (byte[])full.Bgra.Clone();
                var scaleX = (double)imported.PixelWidth / cropWidth;
                var scaleY = (double)imported.PixelHeight / cropHeight;
                for (var y = 0; y < cropHeight; y++)
                {
                    var srcY = Math.Min(imported.PixelHeight - 1, (int)(y * scaleY));
                    for (var x = 0; x < cropWidth; x++)
                    {
                        var srcX = Math.Min(imported.PixelWidth - 1, (int)(x * scaleX));
                        var src = (srcY * imported.PixelWidth + srcX) * 4;
                        var dst = (y0 + y) * full.Stride + (x0 + x) * 4;
                        composed[dst] = imported.Bgra[src];
                        composed[dst + 1] = imported.Bgra[src + 1];
                        composed[dst + 2] = imported.Bgra[src + 2];
                        composed[dst + 3] = 0xFF;
                    }
                }
                doc.Document.Session.Apply(new NexusPdf.Domain.AddOverlayOperation(pageIndex,
                    new NexusPdf.Pdf.Abstractions.PageRasterReplacement(composed, pageWidth, pageHeight)));
                doc.StatusText = Loc.Get("PaintRegionDestroyDone");
            }

            var dpiScale = OwnerWindow != null
                ? System.Windows.Media.VisualTreeHelper.GetDpi(OwnerWindow).DpiScaleX
                : 1.0;
            page.ForceRefresh(dpiScale);
            Log.Information("Область страницы {Page} обновлена правкой из редактора (режим {Mode})",
                pageIndex + 1, request.RegionMode);

            if (request.RunOcrAfter && _services.Ocr.IsAvailable &&
                request.RegionMode == RegionReturnMode.DestroyOriginal)
            {
                var result = await _services.Ocr.RecognizeAsync(
                    doc.Document, new[] { pageIndex }, null, CancellationToken.None);
                if (result.PagesRecognized > 0)
                    doc.StatusText = Loc.F("PaintImportedWithOcr", result.WordCount);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка правки области во внешнем редакторе");
            ErrorDialog.Show(OwnerWindow, Loc.Get("PaintEditTitle"), ex.Message, ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            editor?.Dispose();
            workspace?.Dispose();
            doc.IsBusy = false;
        }
    }

    private static byte[] ToGrayscale(byte[] bgra)
    {
        var result = new byte[bgra.Length];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            // Коэффициенты яркости BT.601 — привычная «серая» печать.
            var gray = (byte)((bgra[i + 2] * 299 + bgra[i + 1] * 587 + bgra[i] * 114) / 1000);
            result[i] = gray;
            result[i + 1] = gray;
            result[i + 2] = gray;
            result[i + 3] = bgra[i + 3];
        }
        return result;
    }

    // ----- Конвертация и пакетная обработка -----

    private bool _convertBusy; // глобальные операции без открытого документа

    [RelayCommand]
    private async Task ExportImages()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        var request = ExportImagesDialog.Show(OwnerWindow, doc.PageCount, doc.CurrentPageNumber - 1,
            doc.OrganizeSelectedPages.Select(p => p.LogicalIndex).ToArray());
        if (request == null) return;
        var folder = new OpenFolderDialog { Title = Loc.Get("ExportImagesPickFolder") };
        if (folder.ShowDialog(OwnerWindow) != true) return;

        var targets = request.Pages;
        doc.IsBusy = true;
        try
        {
            var baseName = Path.GetFileNameWithoutExtension(doc.Title);
            var extension = request.Jpeg ? "jpg" : "png";
            // Существующие файлы не перезаписываются молча: занятые имена
            // получают суффикс « (2)» — как в пакетной обработке.
            var prefix = baseName;
            var n = 2;
            while (Directory.EnumerateFiles(folder.FolderName, $"{prefix}-*.{extension}").Any())
                prefix = $"{baseName} ({n++})";
            var token = doc.Busy.Start(Loc.Get("ExportImagesTitle"), canCancel: true, determinate: true);
            var count = await _services.Convert.ExportImagesAsync(
                doc.Document, targets, request.Dpi,
                async (image, pageIndex, effectiveDpi, ct) =>
                {
                    var path = Path.Combine(folder.FolderName, $"{prefix}-{pageIndex + 1:000}.{extension}");
                    var bytes = ImageEncoder.Encode(image, request.Jpeg, effectiveDpi, request.JpegQuality);
                    await SafeFileReplace.WriteAndReplaceAsync(path,
                        tmp => File.WriteAllBytesAsync(tmp, bytes, ct), _ => Task.CompletedTask,
                        keepBackup: false, ct);
                },
                new Progress<(int Done, int Total)>(p =>
                {
                    doc.Busy.Report(p.Total > 0 ? (double)p.Done / p.Total : 0,
                        Loc.F("BusyPageOf", p.Done, p.Total));
                    doc.StatusText = Loc.F("ExportImagesProgress", p.Done, p.Total);
                }),
                token);
            doc.StatusText = Loc.F("ExportImagesDone", count, folder.FolderName);
            Log.Information("Экспортировано {Count} страниц в {Folder}", count, folder.FolderName);
        }
        catch (OperationCanceledException)
        {
            doc.StatusText = Loc.Get("BusyCancelled");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка экспорта изображений");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"), Loc.Get("ExportImagesTitle"), ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    /// <summary>
    /// Что сказать про страницы без текстового слоя.
    ///
    /// Молчать нельзя: пустой лист в книге и пустая страница в документе
    /// выглядят как «в PDF ничего не было», а на деле это непрочитанный скан.
    /// </summary>
    private static string ScanNote(int scanned, int recognized)
    {
        if (scanned == 0) return string.Empty;
        return recognized > 0
            ? " — " + Loc.F("ExportScansRecognized", recognized, scanned)
            : " — " + Loc.F("ExportScansSkipped", scanned);
    }

    /// <summary>
    /// Документ → документ Word.
    ///
    /// Пользователю честно говорится, что разметка ВОССТАНОВЛЕНА: в PDF нет ни
    /// абзацев, ни таблиц, и результат всегда компромисс. Обещать «как в
    /// оригинале» — значит подставить того, кто отправит файл дальше не глядя.
    /// </summary>
    [RelayCommand]
    private async Task ExportWord()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        var request = ExportDocumentDialog.Show(
            OwnerWindow, forWord: true, doc.PageCount, doc.CurrentPageNumber - 1,
            _services.Ocr.IsAvailable, _services.Ocr.UnavailableReason);
        if (request == null) return;

        var dialog = new SaveFileDialog
        {
            Filter = Loc.Get("DocxFilter"),
            FileName = Path.GetFileNameWithoutExtension(doc.Title) + ".docx",
            DefaultExt = ".docx",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        using var output = OutputReservation.TryAcquire(OwnerWindow, dialog.FileName);
        if (output == null || !await CommitEditorsAsync(doc)) return;

        doc.IsBusy = true;
        try
        {
            var token = doc.Busy.Start(Loc.Get("ExportWordTitle"), canCancel: true, determinate: true);
            var summary = await _services.Convert.ExportToWordAsync(
                doc.Document, dialog.FileName, request.Pages,
                // Картинки жмутся кодеками Windows: фотография в PNG без
                // потерь весила бы в десятки раз больше без всякой пользы.
                new WordExportOptions(
                    KeepLinks: request.KeepLinks,
                    KeepImages: request.KeepImages,
                    KeepComments: request.KeepComments,
                    Encode: ImageEncoder.EncodeForDocument),
                new PageAnalysisOptions(
                    DetectWhitespaceTables: request.DetectTables,
                    RecognizeScans: request.RecognizeScans),
                new Progress<(int Done, int Total)>(p =>
                {
                    doc.Busy.Report(p.Total > 0 ? (double)p.Done / p.Total : 0,
                        Loc.F("ExportWordProgress", p.Done, p.Total));
                }),
                token);

            doc.StatusText = Loc.F("ExportWordDone", summary.Pages, summary.Paragraphs,
                summary.Tables, summary.Images, summary.Links, summary.Comments) +
                " — " + Loc.Get("ExportWordHint") +
                ScanNote(summary.ScannedPages, summary.RecognizedPages);
            Log.Information("Экспорт в Word: {File}, страниц {Pages}", dialog.FileName, summary.Pages);
        }
        catch (OperationCanceledException)
        {
            doc.StatusText = Loc.Get("BusyCancelled");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка экспорта в Word");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"), Loc.Get("ExportWordTitle"), ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    /// <summary>
    /// Таблицы документа → книга Excel.
    ///
    /// Итог показывается разбором: сколько таблиц взято по нарисованным
    /// границам, а сколько восстановлено по расположению текста. Второе —
    /// догадка, и пользователь должен об этом знать, а не выяснять потом.
    /// </summary>
    [RelayCommand]
    private async Task ExportExcel()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        var request = ExportDocumentDialog.Show(
            OwnerWindow, forWord: false, doc.PageCount, doc.CurrentPageNumber - 1,
            _services.Ocr.IsAvailable, _services.Ocr.UnavailableReason);
        if (request == null) return;

        var dialog = new SaveFileDialog
        {
            Filter = Loc.Get("XlsxFilter"),
            FileName = Path.GetFileNameWithoutExtension(doc.Title) + ".xlsx",
            DefaultExt = ".xlsx",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        using var output = OutputReservation.TryAcquire(OwnerWindow, dialog.FileName);
        if (output == null || !await CommitEditorsAsync(doc)) return;

        doc.IsBusy = true;
        try
        {
            var token = doc.Busy.Start(Loc.Get("ExportExcelTitle"), canCancel: true, determinate: true);
            var options = new ExcelExportOptions(DecimalIsComma: request.DecimalIsComma, KeepLinks: request.KeepLinks);
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            ExcelExportOptions Review(IReadOnlyList<ExcelColumnReview> columns) => dispatcher.Invoke(() =>
            {
                token.ThrowIfCancellationRequested();
                var formats = ExcelReviewDialog.Choose(OwnerWindow, columns);
                if (formats == null) throw new OperationCanceledException();
                return options with { ColumnFormats = formats };
            });
            var summary = await _services.Convert.ExportToExcelAsync(
                doc.Document, dialog.FileName, request.Pages, options,
                new PageAnalysisOptions(
                    DetectWhitespaceTables: request.DetectTables,
                    RecognizeScans: request.RecognizeScans),
                new Progress<(int Done, int Total)>(p =>
                {
                    doc.Busy.Report(p.Total > 0 ? (double)p.Done / p.Total : 0,
                        Loc.F("ExportExcelProgress", p.Done, p.Total));
                }),
                token, review: request.ReviewNumbers ? Review : null);

            doc.StatusText = Loc.F("ExportExcelDone", summary.Sheets, summary.Tables,
                summary.RulingTables, summary.GuessedTables, summary.Links);
            if (summary.GuessedTables > 0)
                doc.StatusText += " — " + Loc.F("ExportExcelGuessHint", summary.GuessedTables);
            doc.StatusText += ScanNote(summary.ScannedPages, summary.RecognizedPages);
            if (summary.AmbiguousCells > 0)
                doc.StatusText += " · " + Loc.F("ExcelAmbiguous", summary.AmbiguousCells, summary.PreservedCells);
            Log.Information("Экспорт в Excel: {File}, таблиц {Tables}", dialog.FileName, summary.Tables);
        }
        catch (OperationCanceledException)
        {
            doc.StatusText = Loc.Get("BusyCancelled");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка экспорта в Excel");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"), Loc.Get("ExportExcelTitle"), ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task ExtractText()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        var dialog = new SaveFileDialog
        {
            Filter = Loc.Get("TxtFilter"),
            FileName = Path.GetFileNameWithoutExtension(doc.Title) + ".txt",
            DefaultExt = ".txt",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        using var output = OutputReservation.TryAcquire(OwnerWindow, dialog.FileName);
        if (output == null || !await CommitEditorsAsync(doc)) return;
        doc.IsBusy = true;
        try
        {
            var text = await _services.Convert.ExtractTextAsync(
                doc.Document, doc.Busy.Start(Loc.Get("ExtractTextMenu")));
            await SafeFileReplace.WriteAndReplaceAsync(dialog.FileName,
                tmp => File.WriteAllTextAsync(tmp, text, System.Text.Encoding.UTF8),
                _ => Task.CompletedTask, keepBackup: false, CancellationToken.None);
            doc.StatusText = Loc.F("ExtractTextDone", Path.GetFileName(dialog.FileName));
        }
        catch (OperationCanceledException)
        {
            doc.StatusText = Loc.Get("BusyCancelled");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка извлечения текста");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"),
                Loc.F("ErrorSaveFile", Path.GetFileName(dialog.FileName)), ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task CreateFromImages()
    {
        if (_convertBusy) return;
        var open = new OpenFileDialog { Filter = Loc.Get("ImageFilter"), Multiselect = true };
        if (open.ShowDialog(OwnerWindow) != true || open.FileNames.Length == 0) return;
        var save = new SaveFileDialog
        {
            Filter = Loc.Get("PdfFilter"),
            FileName = Loc.Get("FromImagesDefaultName"),
            DefaultExt = ".pdf",
        };
        if (save.ShowDialog(OwnerWindow) != true) return;
        if (RejectIfTargetOpenAnywhere(save.FileName)) return;

        _convertBusy = true;
        try
        {
            // Декодирование пачки фото — работа на секунды: не на UI-потоке.
            var files = open.FileNames;
            var specs = await Task.Run(() => files.Select(ImageEncoder.DecodeAsPageSpec).ToList());
            await _services.Convert.CreateFromImagesAsync(specs, save.FileName, CancellationToken.None);
            Log.Information("Создан PDF из {Count} изображений: {Path}", specs.Count, save.FileName);
            await OpenFilesAsync(new[] { save.FileName });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка сборки PDF из изображений");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"),
                Loc.F("ErrorSaveFile", Path.GetFileName(save.FileName)), ex.ToString());
        }
        finally
        {
            _convertBusy = false;
        }
    }

    [RelayCommand]
    private async Task MergePdfs()
    {
        if (_convertBusy) return;
        var open = new OpenFileDialog { Filter = Loc.Get("PdfFilter"), Multiselect = true };
        if (open.ShowDialog(OwnerWindow) != true) return;
        if (open.FileNames.Length < 2)
        {
            ErrorDialog.Show(OwnerWindow, Loc.Get("MergeMenu"), Loc.Get("MergeNeedTwo"), "");
            return;
        }
        var save = new SaveFileDialog
        {
            Filter = Loc.Get("PdfFilter"),
            FileName = Loc.Get("MergeDefaultName"),
            DefaultExt = ".pdf",
        };
        if (save.ShowDialog(OwnerWindow) != true) return;
        if (RejectIfTargetOpenAnywhere(save.FileName)) return;

        _convertBusy = true;
        try
        {
            var pages = await _services.Convert.MergeAsync(open.FileNames, save.FileName, CancellationToken.None);
            Log.Information("Объединено {Files} файлов ({Pages} страниц): {Path}",
                open.FileNames.Length, pages, save.FileName);
            await OpenFilesAsync(new[] { save.FileName });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка объединения PDF");
            ErrorDialog.Show(OwnerWindow, Loc.Get("MergeMenu"),
                Loc.F("ErrorSaveFile", Path.GetFileName(save.FileName)), ex.ToString());
        }
        finally
        {
            _convertBusy = false;
        }
    }

    [RelayCommand]
    private void ShowBatch() => BatchDialog.Run(OwnerWindow, _services);

    [RelayCommand]
    private void ShowBatchPrint() => BatchPrintDialog.Run(OwnerWindow, _services);

    [RelayCommand]
    private void CompareDocuments()
    {
        if (ActiveDocument is { IsBusy: true }) return; // идёт сохранение: файл на диске в переходном состоянии
        CompareDialog.Run(OwnerWindow, _services.Engine, ActiveDocument?.FilePath);
    }

    [RelayCommand]
    private async Task ShowProperties()
    {
        if (ActiveDocument is { IsBusy: false } doc)
            await DocPropertiesDialog.ShowAsync(OwnerWindow, doc);
    }

    /// <summary>Цель записи не должна быть открыта ни в одной вкладке НИ ОДНОГО окна приложения.</summary>
    private bool RejectIfTargetOpenAnywhere(string targetPath) =>
        OutputReservation.Reject(OwnerWindow, targetPath);

    [RelayCommand]
    private void PrintActive()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy) return;
        // Собственный центр печати вместо системного диалога: предпросмотр,
        // раскладка и возможности принтера живут там.
        PrintCenterDialog.Run(OwnerWindow, doc, _services);
    }

    [RelayCommand]
    private async Task ProtectWithPassword()
    {
        if (ActiveDocument is not { } doc || doc.IsBusy || !_services.Tools.IsAvailable) return;

        var password = PasswordSetDialog.Show(OwnerWindow);
        if (password == null) return;

        var dialog = new SaveFileDialog
        {
            Filter = Loc.Get("PdfFilter"),
            FileName = Path.GetFileNameWithoutExtension(doc.Title) + "-protected.pdf",
            DefaultExt = ".pdf",
        };
        if (dialog.ShowDialog(OwnerWindow) != true) return;
        using var output = OutputReservation.TryAcquire(OwnerWindow, dialog.FileName);
        if (output == null || !await CommitEditorsAsync(doc)) return;

        doc.IsBusy = true;
        doc.StatusText = Loc.Get("SavingStatus");
        try
        {
            await _services.Tools.ProtectCopyAsync(doc.Document, dialog.FileName, password, null, CancellationToken.None);
            doc.StatusText = Loc.F("ProtectDone", Path.GetFileName(dialog.FileName));
            Log.Information("Создана защищённая копия: {Path}", dialog.FileName);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Ошибка создания защищённой копии");
            ErrorDialog.Show(OwnerWindow, Loc.Get("ErrorTitle"),
                Loc.F("ErrorSaveFile", Path.GetFileName(dialog.FileName)), ex.ToString());
            doc.StatusText = Loc.Get("Ready");
        }
        finally
        {
            doc.Busy.Finish();
            doc.IsBusy = false;
        }
    }


    // ----- Вкладки и окна -----

    private bool _closingDocuments;
    internal bool ClosingWindow { get; private set; }

    [RelayCommand]
    private async Task CloseTab(DocumentViewModel? doc)
    {
        if ((doc ?? ActiveDocument) is { } selected)
            await CloseDocumentsAsync([selected], closingWindow: false);
    }

    public Task<bool> TryCloseAllAsync() =>
        CloseDocumentsAsync(Documents.ToList(), closingWindow: true);

    private async Task<bool> CloseDocumentsAsync(IReadOnlyList<DocumentViewModel> targets, bool closingWindow)
    {
        if (_closingDocuments || ClosingWindow || targets.Any(d => d.IsBusy || _pendingSaves.Contains(d) || !Documents.Contains(d)) ||
            closingWindow && (_convertBusy || PendingOpens > 0 || RestoreSessionCommand.IsRunning || WorkspaceBusy))
            return false;

        _closingDocuments = true;
        try
        {
            // Commit the live editors before checking IsDirty, including a first, still-focused edit.
            foreach (var doc in targets)
                if (!await CommitEditorsAsync(doc)) return false;

            var revisions = targets.ToDictionary(d => d, d => d.SnapshotRevision);
            var dirty = targets.Where(HasChanges).ToList();
            var saved = new HashSet<DocumentViewModel>();
            if (dirty.Count > 0)
            {
                var (result, toSave) = UnsavedChangesDialog.ShowForMany(OwnerWindow, dirty);
                if (result == UnsavedChangesResult.Cancel) return false;
                if (result == UnsavedChangesResult.Save)
                {
                    foreach (var doc in toSave)
                    {
                        if (doc.SnapshotRevision != revisions[doc] ||
                            !await SaveCoreAsync(doc, doc.FilePath)) return false;
                        saved.Add(doc);
                        revisions[doc] = doc.SnapshotRevision;
                    }
                }
            }

            // A save can yield to another window. Never close newly opened tabs or edits
            // made after the user selected which revisions to discard.
            if (closingWindow && (PendingOpens > 0 || Documents.Count != targets.Count ||
                                  _convertBusy || WorkspaceBusy)) return false;
            foreach (var doc in targets)
            {
                if (doc.IsBusy || !Documents.Contains(doc) || doc.ActiveTextEdit != null ||
                    PendingInlineEdits.HasPending(doc) || doc.SnapshotRevision != revisions[doc] ||
                    HasChanges(doc) && (saved.Contains(doc) || !dirty.Contains(doc))) return false;
            }

            if (closingWindow)
            {
                SnapshotBeforeExit();
                ClosingWindow = true;
            }
            foreach (var doc in targets)
            {
                if (!saved.Contains(doc)) DiscardSnapshots(doc);
                Documents.Remove(doc);
            }
            if (ActiveDocument == null || targets.Contains(ActiveDocument))
                ActiveDocument = Documents.LastOrDefault();
            OnPropertyChanged(nameof(HasDocuments));
            OnPropertyChanged(nameof(ShowStartScreen));
            OnPropertyChanged(nameof(IsOpeningFiles));
            if (!closingWindow) UpdateSessionSnapshot();
            foreach (var doc in targets)
            {
                try { await doc.DisposeAsync(); }
                catch (Exception ex) { Log.Warning(ex, "Could not release closed PDF"); }
            }
            return true;
        }
        finally { _closingDocuments = false; }
    }

    [RelayCommand]
    private void NewWindow() => WindowManager.OpenWindow(_services, null);

    [RelayCommand]
    private void DetachTab(DocumentViewModel? doc)
    {
        doc ??= ActiveDocument;
        if (doc == null || doc.IsBusy || _closingDocuments || ClosingWindow || Documents.Count == 0) return;
        Documents.Remove(doc);
        ActiveDocument = Documents.LastOrDefault();
        OnPropertyChanged(nameof(HasDocuments));
        OnPropertyChanged(nameof(ShowStartScreen));
        OnPropertyChanged(nameof(IsOpeningFiles));
        WindowManager.OpenWindow(_services, doc);
    }

    // ----- Проксирование команд активного документа (горячие клавиши окна) -----

    [RelayCommand] private void UndoActive() => ActiveDocument?.UndoCommand.Execute(null);
    [RelayCommand] private void RedoActive() => ActiveDocument?.RedoCommand.Execute(null);
    [RelayCommand] private void RotateViewRight() => ActiveDocument?.RotateView(1);
    [RelayCommand] private void RotateViewLeft() => ActiveDocument?.RotateView(-1);
    [RelayCommand] private void ZoomInActive() => ActiveDocument?.ZoomInCommand.Execute(null);
    [RelayCommand] private void ZoomOutActive() => ActiveDocument?.ZoomOutCommand.Execute(null);
    [RelayCommand] private void ZoomActualActive() => ActiveDocument?.ZoomActualCommand.Execute(null);
    [RelayCommand] private void ToggleFindActive() => ActiveDocument?.ToggleFindCommand.Execute(null);
    [RelayCommand] private void FitWidthActive() => ActiveDocument?.FitWidthCommand.Execute(null);
    [RelayCommand] private void FitPageActive() => ActiveDocument?.FitPageCommand.Execute(null);

    [RelayCommand]
    private void NextTab()
    {
        if (Documents.Count < 2 || ActiveDocument == null) return;
        var index = Documents.IndexOf(ActiveDocument);
        ActiveDocument = Documents[(index + 1) % Documents.Count];
    }

    [RelayCommand]
    private void PreviousTab()
    {
        if (Documents.Count < 2 || ActiveDocument == null) return;
        var index = Documents.IndexOf(ActiveDocument);
        ActiveDocument = Documents[(index - 1 + Documents.Count) % Documents.Count];
    }

    [RelayCommand]
    private void ToggleOrganize()
    {
        if (ActiveDocument is { } doc)
            doc.IsOrganizeMode = !doc.IsOrganizeMode;
    }

    [RelayCommand]
    private async Task CloseActiveTab() => await CloseTab(null);

    // ----- Настройки -----

    [RelayCommand]
    private void SetTheme(string theme)
    {
        _services.Settings.Theme = theme;
        _services.SaveSettings();
        ThemeManager.Apply(theme);
    }

    [RelayCommand]
    private void SetLanguage(string language)
    {
        if (_services.Settings.Language == language) return;
        _services.Settings.Language = language;
        _services.SaveSettings();
        MessageBox.Show(Loc.Get("LanguageRestartNote"), Loc.Get("AppName"),
            MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>
    /// Плотность интерфейса. Применяется немедленно: смотреть на новые размеры
    /// после перезапуска — не способ выбрать, что удобнее.
    /// </summary>
    [RelayCommand]
    private void SetDensity(string density)
    {
        _services.Settings.UiDensity = density;
        _services.SaveSettings();
        Services.Ux.TouchInputWatcher.SetSetting(density);
        if (ActiveDocument is { } doc)
            doc.StatusText = Loc.Get("UxDensityApplied");
    }

    public bool KeepBackupOnSave => _services.Settings.KeepBackupOnSave;

    /// <summary>
    /// Резервная копия рядом с файлом при сохранении.
    ///
    /// Настройка была в файле настроек и работала, но включить её из
    /// программы было нельзя — то есть для пользователя её не существовало.
    /// </summary>
    [RelayCommand]
    private void ToggleKeepBackup()
    {
        _services.Settings.KeepBackupOnSave = !_services.Settings.KeepBackupOnSave;
        _services.SaveSettings();
        OnPropertyChanged(nameof(KeepBackupOnSave));
        if (ActiveDocument is { } doc)
            doc.StatusText = Loc.Get(_services.Settings.KeepBackupOnSave
                ? "SettingBackupOn" : "SettingBackupOff");
    }

    public bool SingleInstance => _services.Settings.SingleInstance;

    /// <summary>
    /// Открывать документы в уже запущенной программе или каждый в своём окне.
    /// Проверяется при запуске, поэтому применяется со следующего открытия
    /// файла — об этом и говорит строка состояния.
    /// </summary>
    [RelayCommand]
    private void ToggleSingleInstance()
    {
        _services.Settings.SingleInstance = !_services.Settings.SingleInstance;
        _services.SaveSettings();
        OnPropertyChanged(nameof(SingleInstance));
        if (ActiveDocument is { } doc)
            doc.StatusText = Loc.Get(_services.Settings.SingleInstance
                ? "SettingSingleInstanceOn" : "SettingSingleInstanceOff");
    }

    public bool RunFormScripts => _services.Settings.RunFormScripts;

    /// <summary>
    /// Скрипты форм (формат, проверки, расчёты). Песочница создаётся при
    /// первом заполнении документа, поэтому настройка действует на формы,
    /// которые начнут заполнять после неё.
    /// </summary>
    [RelayCommand]
    private void ToggleFormScripts()
    {
        _services.Settings.RunFormScripts = !_services.Settings.RunFormScripts;
        _services.SaveSettings();
        OnPropertyChanged(nameof(RunFormScripts));
        if (ActiveDocument is { } doc)
            doc.StatusText = Loc.Get(_services.Settings.RunFormScripts
                ? "SettingFormScriptsOn" : "SettingFormScriptsOff");
    }

    [RelayCommand]
    private void About()
    {
        AboutDialog.Show(OwnerWindow, _services.Ocr.EngineName);
    }
}
