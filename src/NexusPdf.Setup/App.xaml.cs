using System.Windows;

namespace NexusPdf.Setup;

public partial class App : System.Windows.Application
{
    private async void OnAppStartup(object sender, StartupEventArgs e)
    {
        var options = SetupOptions.Parse(e.Args);
        if (options.Silent)
        {
            // Тихий режим: /S [/allusers] [/dir=путь] [/nodesktop]
            // Без подключения к родительской консоли все сообщения ниже
            // пропадали, и от установщика оставался только код возврата.
            ParentConsole.AttachToParent();
            int exitCode;
            try
            {
                if (!string.IsNullOrWhiteSpace(options.CustomDir) &&
                    !System.IO.Path.IsPathRooted(options.CustomDir))
                {
                    Console.Error.WriteLine("NexusPdfSetup: /dir= requires a full path (code 87).");
                    Shutdown(87);
                    return;
                }

                var installed = InstalledProductInspector.Detect();
                if (installed == InstalledContext.PerUser && options.AllUsers ||
                    installed == InstalledContext.PerMachine && !options.AllUsers)
                {
                    Console.Error.WriteLine(
                        "NexusPdfSetup: the product is already installed in the other mode (per-user/per-machine). " +
                        "Remove the existing copy first (code 1638).");
                    Shutdown(1638);
                    return;
                }

                var msi = SetupEngine.ExtractMsi();
                var result = await SetupEngine.InstallAsync(options, msi);
                exitCode = result.ExitCode;
            }
            catch (PackageIntegrityException ex)
            {
                Console.Error.WriteLine(ex.Message);
                exitCode = 1620; // ERROR_INSTALL_PACKAGE_INVALID
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                exitCode = 1603;
            }
            Shutdown(exitCode);
            return;
        }

        UseSystemTheme();
        MainWindow = new SetupWindow(options);
        MainWindow.Show();
    }

    /// <summary>
    /// Светлая или тёмная палитра — как у приложений Windows («Режим приложения
    /// по умолчанию» в параметрах персонализации).
    /// </summary>
    private void UseSystemTheme()
    {
        var dark = Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is int light && light == 0;
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri($"/NexusPdfSetup;component/Themes/{(dark ? "Dark" : "Light")}.xaml", UriKind.Relative),
        });
    }
}
