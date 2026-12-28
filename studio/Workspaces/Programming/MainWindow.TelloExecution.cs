using Microsoft.Win32;
using System.IO;
using System.Windows;

namespace ManeuverStudio;

public partial class MainWindow
{
    private const string TelloPackagesEnvironment = "MANEUVER_STUDIO_TELLO_PACKAGES";
    private string? telloPackages;
    private bool sdkWorker;
    private bool sdkStopSent;
    private bool closeAfterSdk;

    private string? TelloPackages => telloPackages ?? Environment.GetEnvironmentVariable(TelloPackagesEnvironment);

    private void UpdateTelloControls(bool selected)
    {
        bool available = robotModel?.ControllerInterfaces.Contains("tello_sdk") == true;
        TelloSdkExecutionOption.IsEnabled = available;
        TelloSdkExecutionOption.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        TelloSdkControls.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        TelloPackagesChoice.Visibility = UseManagedScriptPython ? Visibility.Collapsed : Visibility.Visible;
        TelloPackagesLabel.Text = UseManagedScriptPython ? "SDK scripts use managed Python and its bundled packages." :
            "SDK scripts use the selected Python packages. Simulator video requires PyAV with libx264 and Pillow."
            + (string.IsNullOrWhiteSpace(TelloPackages) ? "" : "  ·  Packages folder selected");
        TelloPackagesLabel.ToolTip = UseManagedScriptPython ? null : TelloPackages;
    }

    private void ChooseTelloPackages(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose an existing Python packages folder" };
        if (Directory.Exists(TelloPackages)) picker.InitialDirectory = TelloPackages;
        if (picker.ShowDialog(this) != true) return;
        telloPackages = picker.FolderName;
        UpdateTelloControls(true);
    }

    private void OpenTelloFlightTemplate(object sender, RoutedEventArgs e) =>
        OpenTelloSource("tello_sdk_flight.py", false);

    private void OpenTelloTagExample(object sender, RoutedEventArgs e) =>
        OpenTelloSource("tello_sdk_apriltag.py", true);

    private void OpenTelloSource(string file, bool video)
    {
        if (project is null || workspace is null ||
            !ActiveRobot.ControllerInterfaces.Contains("tello_sdk") || !ConfirmChanges()) return;
        try
        {
            var folder = Path.Combine(workspace.Root, "missions");
            Directory.CreateDirectory(folder);
            var copy = Path.Combine(folder, file);
            if (!File.Exists(copy)) File.Copy(Path.Combine(project, "missions", file), copy);
            if (ReadMission(copy, new StudioExecution(StudioExecution.TelloSdk, video), inferMode: false))
                Status.Text = video ? "AprilTag example opened · use a world with AprilTag 42" : "Tello SDK flight template opened";
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ReportProjectError(ex);
        }
    }

    private async void RequestSdkStop()
    {
        if (sdkStopSent || worker is not { HasExited: false } process) return;
        sdkStopSent = stopRequested = true;
        ShowSimulationRunState("Stopping…", "Editing");
        SendViewportCommand(new { stop = true });

        // Leave the worker time to land, close the video sender, and reap its controller.
        await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(TimeSpan.FromSeconds(16)));
        if (ReferenceEquals(worker, process) && !process.HasExited)
        {
            Output.AppendText("The SDK worker exceeded its shutdown time limit." + Environment.NewLine);
            StopWorker();
        }
    }
}
