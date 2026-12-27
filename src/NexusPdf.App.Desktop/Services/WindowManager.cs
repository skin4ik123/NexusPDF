using NexusPdf.App.Desktop.ViewModels;
using NexusPdf.App.Desktop.Views;

namespace NexusPdf.App.Desktop.Services;

/// <summary>Учёт окон приложения: создание, перенос вкладок, сбор открытых файлов.</summary>
public static class WindowManager
{
    private static readonly List<MainWindow> Windows = new();
    private static MainWindow? _lastActive;

    /// <param name="pendingFiles">
    /// Сколько файлов будет открыто сразу после показа окна (аргументы
    /// командной строки, двойной щелчок в проводнике). Окно узнаёт об этом ДО
    /// первой отрисовки: иначе оно успевает показать стартовый экран
    /// «откройте файл» ровно тогда, когда файл уже открывается.
    /// </param>
    public static MainWindow OpenWindow(
        AppServices services, DocumentViewModel? initialDocument, int pendingFiles = 0, Action<MainViewModel>? beforeShow = null)
    {
        var vm = new MainViewModel(services) { PendingOpens = pendingFiles };
        var window = new MainWindow(vm);
        Windows.Add(window);
        window.Activated += (_, _) => _lastActive = window;
        window.Closed += (_, _) =>
        {
            Windows.Remove(window);
            if (_lastActive == window) _lastActive = null;
        };
        beforeShow?.Invoke(vm);
        window.Show();
        BringToFront(window);

        if (initialDocument != null)
        {
            vm.Documents.Add(initialDocument);
            vm.ActiveDocument = initialDocument;
        }
        return window;
    }

    /// <summary>
    /// Показать окно, которому передали файл: развернуть из свёрнутого — в
    /// прежнее состояние (развёрнутое на весь экран остаётся таким, а не
    /// становится обычным, как при WindowState = Normal) — и вывести вперёд.
    /// </summary>
    public static void BringToFront(System.Windows.Window window)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        if (window.WindowState == System.Windows.WindowState.Minimized)
        {
            if (handle != IntPtr.Zero)
                ShowWindow(handle, SwRestore);
            else
                window.WindowState = System.Windows.WindowState.Normal;
        }
        if (handle == IntPtr.Zero || !window.IsVisible) return;

        // Пока открыта печать или запрос пароля, главное окно заблокировано.
        // Активировать нужно сам диалог, в том числе системный (без WPF Window).
        if (!IsWindowEnabled(handle))
        {
            var popup = GetLastActivePopup(handle);
            if (popup != handle && IsWindowVisible(popup) && IsWindowEnabled(popup))
                SetForegroundWindow(popup);
            return;
        }

        if (window.IsActive || window.Activate()) return;

        // При первом Show окно ещё может не быть готово к активации.
        // Одна попытка после раскладки, пока пользователь не переключился.
        var foreground = GetForegroundWindow();
        window.Dispatcher.InvokeAsync(() =>
        {
            if (window.IsVisible && !window.IsActive && window.WindowState != System.Windows.WindowState.Minimized &&
                GetForegroundWindow() == foreground && IsWindowEnabled(handle))
                window.Activate();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private const int SwRestore = 9;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetLastActivePopup(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr window);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    public static MainWindow? ActiveOrFirst() =>
        Windows.FirstOrDefault(w => w.IsActive) ?? _lastActive ?? Windows.FirstOrDefault();

    // Проводник на переднем плане — у NexusPDF сейчас нет IsActive.
    // Уже открытый PDF должен вернуться в своё окно, не создавая вторую вкладку.
    public static MainWindow? TargetForOpen(IReadOnlyList<string> files)
    {
        var preferred = ActiveOrFirst();
        if (files.Count != 1) return preferred;
        bool HasFile(MainWindow w) => w.ViewModel.Documents.Any(d =>
            string.Equals(d.FilePath, files[0], StringComparison.OrdinalIgnoreCase));
        if (preferred != null && HasFile(preferred)) return preferred;
        return Windows.FirstOrDefault(HasFile) ?? preferred;
    }

    public static IEnumerable<MainViewModel> AllViewModels() =>
        Windows.Select(w => w.ViewModel);

    public static IReadOnlyList<string> CollectOpenFiles() =>
        Windows.SelectMany(w => w.ViewModel.Documents)
            .Select(d => d.FilePath)
            .Where(p => p != null)
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
