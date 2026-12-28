using System.Runtime.InteropServices;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ManeuverStudio;

public partial class App : Application
{
    private Mutex? installationMutex;
    private readonly ResourceDictionary accessibilityPalette = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(ApplyWindowChrome));
        Resources.MergedDictionaries.Add(accessibilityPalette);
        ApplySystemPalette();
        SystemParameters.StaticPropertyChanged += SystemAppearanceChanged;
        StudioMotion.Register();
        base.OnStartup(e);
        if (Directory.Exists(ExternalPython.WorkerDirectory))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var setup = new PythonPrerequisitesWindow(e.Args.Contains("--prerequisites"));
            if (setup.ShowDialog() != true)
            {
                Shutdown();
                return;
            }
            ShutdownMode = ShutdownMode.OnMainWindowClose;
        }
        if (!AcquireInstallation()) { Shutdown(1); return; }
        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= SystemAppearanceChanged;
        installationMutex?.ReleaseMutex();
        installationMutex?.Dispose();
        base.OnExit(e);
    }

    private bool AcquireInstallation()
    {
        string root = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        string helper = Path.Combine(root, "StudioMaintenance.exe");
        if (!File.Exists(helper)) return true;
        try
        {
            if (File.Exists(Path.Combine(root, ".studio-update", "pending.xml")))
            {
                using var recovery = Process.Start(new ProcessStartInfo(helper, "--recover-update")
                {
                    UseShellExecute = false, CreateNoWindow = true
                }) ?? throw new IOException("Unable to start update recovery.");
                if (!recovery.WaitForExit(30000) || recovery.ExitCode != 0)
                    throw new IOException("Update recovery could not finish. Close other instances and try again.");
            }
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant()))).ToLowerInvariant();
            var mutex = new Mutex(false, @"Global\ManeuverStudio.Install." + hash);
            bool acquired;
            try { acquired = mutex.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                mutex.Dispose();
                throw new IOException("Maneuver Studio is already running or applying an update.");
            }
            if (File.Exists(Path.Combine(root, ".studio-update", "pending.xml")))
            {
                mutex.ReleaseMutex();
                mutex.Dispose();
                throw new IOException("An update was interrupted. Start Maneuver Studio again to recover.");
            }
            installationMutex = mutex;
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Maneuver Studio");
            return false;
        }
    }

    private void SystemAppearanceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
            Dispatcher.InvokeAsync(ApplySystemPalette);
    }

    private void ApplySystemPalette()
    {
        (string Key, Color Color)[] systemPalette =
        [
            ("StudioBackground", SystemColors.WindowColor), ("Shell", SystemColors.WindowColor),
            ("Panel", SystemColors.WindowColor), ("Well", SystemColors.WindowColor),
            ("ControlSurface", SystemColors.ControlColor), ("Line", SystemColors.WindowTextColor),
            ("ControlBorder", SystemColors.WindowTextColor), ("Text", SystemColors.WindowTextColor),
            ("Muted", SystemColors.WindowTextColor), ("Accent", SystemColors.HighlightColor),
            ("AccentInk", SystemColors.HighlightTextColor), ("Hover", SystemColors.ControlColor),
            ("Pressed", SystemColors.ControlColor), ("AccentHover", SystemColors.HighlightColor),
            ("AccentPressed", SystemColors.HighlightColor), ("SelectionSurface", SystemColors.WindowColor),
            ("Focus", SystemColors.WindowTextColor), ("Editing", SystemColors.WindowTextColor),
            ("Error", SystemColors.WindowTextColor),
            ("WorkspaceAccent", SystemColors.HighlightColor), ("WorkspaceAccentInk", SystemColors.HighlightTextColor),
            ("StatusReady", SystemColors.WindowTextColor), ("StatusWarning", SystemColors.WindowTextColor),
            ("StatusDanger", SystemColors.WindowTextColor), ("StatusInfo", SystemColors.WindowTextColor),
            ("DestructiveFill", SystemColors.HighlightColor), ("DestructiveInk", SystemColors.HighlightTextColor),
            ("WorkspaceProjects", SystemColors.HighlightColor), ("WorkspaceRobot", SystemColors.HighlightColor),
            ("WorkspaceWorld", SystemColors.HighlightColor), ("WorkspaceFirmware", SystemColors.HighlightColor),
            ("WorkspaceProgramming", SystemColors.HighlightColor), ("WorkspaceSimulation", SystemColors.HighlightColor),
            ("WorkspaceReview", SystemColors.HighlightColor), ("WorkspaceHub", SystemColors.HighlightColor),
            ("WorkspaceLibrary", SystemColors.HighlightColor),
        ];
        if (SystemParameters.HighContrast) accessibilityPalette["StudioToolbarShadow"] = new System.Windows.Media.Effects.DropShadowEffect { Opacity = 0 };
        else accessibilityPalette.Remove("StudioToolbarShadow");

        foreach (var (name, color) in systemPalette)
        {
            if (SystemParameters.HighContrast)
                accessibilityPalette[name] = new SolidColorBrush(color);
            else
                accessibilityPalette.Remove(name);
        }
    }

    private static void ApplyWindowChrome(object sender, RoutedEventArgs e)
    {
        if (sender is Window window && !SystemParameters.HighContrast &&
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            const int useImmersiveDarkMode = 20;
            var dark = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, useImmersiveDarkMode, ref dark, sizeof(int));
        }
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);
}
