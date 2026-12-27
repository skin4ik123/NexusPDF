using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Globalization;

namespace NexusPdf.Setup;

public partial class SetupWindow : Window
{
    private readonly SetupOptions _options;
    private string? _upgradeNote;
    private static readonly (string Key, string English, string Russian, string Ukrainian)[] Strings =
    {
        ("Window", "Install NexusPDF", "Установка NexusPDF", "Встановлення NexusPDF"),
        ("Tagline", "View, organize, edit.", "Просмотр, организация и правка PDF", "Перегляд, упорядкування та редагування PDF"),
        ("Privacy", "Your documents stay on your computer.", "Ваши документы остаются на компьютере.", "Ваші документи залишаються на комп’ютері."),
        ("Install", "Install", "Установить", "Установити"),
        ("Mode", "Installation mode", "Режим установки", "Режим встановлення"),
        ("Machine", "For all users — with PDF previews in Explorer (recommended)", "Для всех пользователей с просмотром PDF в Проводнике (рекомендуется)", "Для всіх користувачів із переглядом PDF у Провіднику (рекомендовано)"),
        ("User", "Just for me — no administrator rights, no PDF previews in Explorer", "Только для меня, без прав администратора и без просмотра PDF в Проводнике", "Лише для мене, без прав адміністратора й перегляду PDF у Провіднику"),
        ("Folder", "Install folder", "Папка установки", "Папка встановлення"),
        ("Browse", "Browse…", "Обзор…", "Огляд…"),
        ("Desktop", "Add a desktop shortcut", "Создать ярлык на рабочем столе", "Створити ярлик на робочому столі"),
        ("LaunchAfter", "Launch NexusPDF after installation", "Запустить NexusPDF после установки", "Запустити NexusPDF після встановлення"),
        ("Licence", "Licence agreement", "Лицензионное соглашение", "Ліцензійна угода"),
        ("Terms", "By clicking Install you accept the terms of the agreement.", "Нажимая «Установить», вы принимаете условия соглашения.", "Натискаючи «Установити», ви приймаєте умови угоди."),
        ("Preparing", "Preparing…", "Подготовка…", "Підготовка…"),
        ("Time", "This usually takes less than a minute", "Обычно это занимает меньше минуты", "Зазвичай це триває менше хвилини"),
        ("Done", "Done!", "Готово!", "Готово!"),
        ("Ready", "NexusPDF is installed and ready to use.", "NexusPDF установлен и готов к работе.", "NexusPDF встановлено. Можна починати роботу."),
        ("Launch", "Launch NexusPDF", "Запустить NexusPDF", "Запустити NexusPDF"),
        ("Close", "Close", "Закрыть", "Закрити"),
        ("Failed", "Installation did not finish", "Установка не завершена", "Встановлення не завершено"),
        ("CopyReport", "Copy report", "Копировать отчёт", "Копіювати звіт"),
        ("Retry", "Retry", "Повторить", "Повторити"),
        ("Language", "Setup language", "Язык установщика", "Мова інсталятора"),
        ("Version", "Version", "Версия", "Версія"),
        ("UserUpgrade", "An existing per-user installation will be upgraded for this user. To enable PDF previews, uninstall it and install for all users.", "Программа установлена только для вас. Обновление сохранит этот режим. Для просмотра PDF в Проводнике удалите текущую версию и установите для всех пользователей.", "Програму встановлено лише для вас. Оновлення збереже цей режим. Для перегляду PDF у Провіднику видаліть поточну версію й установіть для всіх користувачів."),
        ("MachineUpgrade", "An existing installation for all users will be upgraded in the same mode. Remove the current installation first to change the mode.", "При обновлении установка для всех пользователей сохранится. Чтобы изменить режим, сначала удалите текущую версию.", "Після оновлення програма залишиться доступною всім користувачам. Щоб змінити режим, спершу видаліть поточну версію."),
        ("BadPath", "Enter a full folder path, for example C:\\Apps\\NexusPDF.", "Введите полный путь к папке, например C:\\Apps\\NexusPDF.", "Введіть повний шлях до папки, наприклад C:\\Apps\\NexusPDF."),
        ("Installing", "Installing…", "Установка…", "Встановлення…"),
        ("Unpack", "Unpacking and checking the installer…", "Распаковка и проверка установщика…", "Розпакування та перевірка інсталятора…"),
        ("Damaged", "The installer is incomplete or damaged. Download it again. Windows Installer has not started.", "Установщик повреждён или загружен не полностью. Скачайте его заново. Установка ещё не началась.", "Інсталятор пошкоджений або завантажений не повністю. Завантажте його знову. Інсталяція ще не почалася."),
        ("Cabinet", "Windows could not read the installation archive (1335). Download the installer again and run it from a local drive.", "Windows не удалось прочитать архив установщика (1335). Скачайте его заново и запустите с локального диска.", "Windows не вдалося прочитати архів інсталятора (1335). Завантажте його знову й запустіть із локального диска."),
        ("Windows", "Running Windows Installer…", "Установщик Windows выполняет установку…", "Інсталятор Windows встановлює програму…"),
        ("Complete", "Installation complete", "Установка завершена", "Встановлення завершено"),
        ("Restart", "NexusPDF is installed. A restart may be needed to finish.", "NexusPDF установлен. Может потребоваться перезагрузка.", "NexusPDF встановлено. Може знадобитися перезавантаження."),
        ("Cancelled", "Installation was cancelled.", "Установка отменена.", "Встановлення скасовано."),
        ("OtherInstall", "Another installation is already running. Wait for it to finish.", "Дождитесь завершения другой установки.", "Дочекайтеся завершення іншого встановлення."),
        ("OtherVersion", "Another version of NexusPDF is installed. Remove it first.", "Уже установлена другая версия NexusPDF. Сначала удалите её.", "Уже встановлено іншу версію NexusPDF. Спершу видаліть її."),
        ("Log", "Installation log", "Журнал установки", "Журнал встановлення"),
        ("Error", "Error", "Ошибка", "Помилка"),
    };

    private string T(string key) => (string)Resources["Setup." + key];

    private void OnLanguageChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (SetupLanguage.SelectedValue is not string lang) return;
        foreach (var item in Strings)
            Resources["Setup." + item.Key] = lang switch
            {
                "ru" => item.Russian,
                "uk" => item.Ukrainian,
                _ => item.English,
            };
        VersionText.Text = $"{T("Version")} {SetupEngine.ProductVersion}";
        if (_upgradeNote != null) ContextNote.Text = T(_upgradeNote);
    }

    private bool _pathEditedByUser;
    private bool _installing;
    private string? _lastLogPath;
    private string? _lastError;

    public SetupWindow(SetupOptions options)
    {
        _options = options;
        InitializeComponent();
        LicenseText.Text = SetupEngine.LoadLicenseText();
        var lang = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        SetupLanguage.SelectedValue = lang is "ru" or "uk" ? lang : "en";
        PathBox.Text = SetupOptions.DefaultInstallDir(allUsers: true);
        _pathEditedByUser = false;

        // Windows Installer не выполняет обновление через границу контекстов:
        // если копия уже установлена, режим фиксируется на существующем.
        var installed = InstalledProductInspector.Detect();
        if (installed == InstalledContext.PerUser)
        {
            PerUserRadio.IsChecked = true;
            PerMachineRadio.IsEnabled = false;
            _upgradeNote = "UserUpgrade";
            ContextNote.Text = T(_upgradeNote);
            ContextNoteBox.Visibility = Visibility.Visible;
        }
        else if (installed == InstalledContext.PerMachine)
        {
            PerMachineRadio.IsChecked = true;
            PerUserRadio.IsEnabled = false;
            _upgradeNote = "MachineUpgrade";
            ContextNote.Text = T(_upgradeNote);
            ContextNoteBox.Visibility = Visibility.Visible;
        }

    }

    private void OnDragWindow(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void OnScopeChanged(object sender, RoutedEventArgs e)
    {
        if (PathBox == null || _pathEditedByUser) return;
        var allUsers = PerMachineRadio.IsChecked == true;
        var text = SetupOptions.DefaultInstallDir(allUsers);
        _suppressPathEvent = true;
        PathBox.Text = text;
        _suppressPathEvent = false;
    }

    private bool _suppressPathEvent;

    private void OnPathEdited(object sender, RoutedEventArgs e)
    {
        if (!_suppressPathEvent && PathBox.IsKeyboardFocused)
            _pathEditedByUser = true;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = T("Folder"),
            InitialDirectory = Path.GetDirectoryName(PathBox.Text) ?? "",
        };
        if (dialog.ShowDialog(this) == true)
        {
            _pathEditedByUser = true;
            PathBox.Text = Path.Combine(dialog.FolderName, "NexusPDF");
        }
    }

    private async void OnInstall(object sender, RoutedEventArgs e)
    {
        if (_installing) return;
        _installing = true;

        _options.AllUsers = PerMachineRadio.IsChecked == true;
        _options.DesktopShortcut = DesktopCheck.IsChecked == true;
        var defaultDir = SetupOptions.DefaultInstallDir(_options.AllUsers);

        PathErrorRow.Visibility = Visibility.Collapsed;
        var rawPath = PathBox.Text.Trim();
        if (rawPath.Length == 0)
        {
            _options.CustomDir = null;
        }
        else
        {
            string fullPath;
            try
            {
                if (!Path.IsPathRooted(rawPath))
                    throw new ArgumentException("the path is not absolute");
                fullPath = Path.GetFullPath(rawPath);
            }
            catch
            {
                PathError.Text = T("BadPath");
                PathErrorRow.Visibility = Visibility.Visible;
                _installing = false;
                return;
            }
            _options.CustomDir = string.Equals(fullPath, defaultDir, StringComparison.OrdinalIgnoreCase)
                ? null
                : fullPath;
        }

        ShowPage(ProgressPage);
        HeaderText.Text = T("Installing");
        CloseButton.IsEnabled = false;
        SetupLanguage.IsEnabled = false;
        _lastLogPath = _lastError = null;
        ProgressStatus.Text = T("Unpack");

        try
        {
            var msi = await Task.Run(SetupEngine.ExtractMsi);
            ProgressStatus.Text = T("Windows");
            var result = await SetupEngine.InstallAsync(_options, msi);
            _lastLogPath = result.LogPath;

            if (result.ExitCode is 0 or 3010)
            {
                HeaderText.Text = T("Complete");
                if (result.ExitCode == 3010)
                    DoneText.Text = T("Restart");
                LaunchButton.Visibility = LaunchCheck.IsChecked == true
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                ShowPage(DonePage);
            }
            else if (result.ExitCode == 1602)
            {
                HeaderText.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "Setup.Install");
                ShowPage(OptionsPage); // пользователь отменил (или отклонил UAC) — вернуться к выбору
            }
            else
            {
                // Голый код Windows Installer человеку ничего не говорит, поэтому
                // самые частые из них названы словами; остальные остаются номером
                // для отчёта, который тут же можно скопировать кнопкой.
                var reason = result.ExitCode switch
                {
                    1602 => T("Cancelled"),
                    1603 when await Task.Run(() => PackageIntegrity.HasCabinetError(result.LogPath)) => T("Cabinet"),
                    1618 => T("OtherInstall"),
                    1638 => T("OtherVersion"),
                    _ => $"{T("Failed")} (Windows Installer {result.ExitCode}).",
                };
                ShowError(reason + (_lastLogPath != null ? $"\n{T("Log")} — {_lastLogPath}" : ""));
            }
        }
        catch (PackageIntegrityException ex)
        {
            _lastError = ex.Message;
            ShowError(T("Damaged"));
        }
        catch (Exception ex)
        {
            _lastError = ex.ToString();
            ShowError(ex.Message);
        }
        finally
        {
            SetupLanguage.IsEnabled = OptionsPage.Visibility == Visibility.Visible;
            CloseButton.IsEnabled = true;
            _installing = false;
        }
    }

    private void ShowError(string message)
    {
        HeaderText.Text = T("Error");
        ErrorText.Text = message;
        ShowPage(ErrorPage);
    }

    private void ShowPage(FrameworkElement page)
    {
        OptionsPage.Visibility = Visibility.Collapsed;
        ProgressPage.Visibility = Visibility.Collapsed;
        DonePage.Visibility = Visibility.Collapsed;
        ErrorPage.Visibility = Visibility.Collapsed;
        page.Visibility = Visibility.Visible;
    }

    private void OnRetry(object sender, RoutedEventArgs e)
    {
        HeaderText.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "Setup.Install");
        ShowPage(OptionsPage);
        SetupLanguage.IsEnabled = true;
    }

    private void OnCopyReport(object sender, RoutedEventArgs e)
    {
        try
        {
            var report = ErrorText.Text;
            if (_lastError != null) report += Environment.NewLine + _lastError;
            if (_lastLogPath != null && File.Exists(_lastLogPath))
                report += Environment.NewLine + "--- msiexec log (tail) ---" + Environment.NewLine +
                          string.Join(Environment.NewLine, File.ReadLines(_lastLogPath).TakeLast(80));
            Clipboard.SetText(report);
        }
        catch
        {
            // буфер обмена занят — не критично
        }
    }

    private void OnLaunch(object sender, RoutedEventArgs e)
    {
        SetupEngine.LaunchInstalledApp(_options);
        Close();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
