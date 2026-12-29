using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ManeuverStudio;

public partial class MainWindow
{
    private string? worldPreset;

    private sealed record ProjectTemplate(string Name, string FileName, string Description)
    {
        public override string ToString() => Name;
    }

    private void InitializeLauncher()
    {
        LauncherFolder.Text = workspace!.Root;
        InitializeOnboarding();
        SetWorkspace(Workspace.Projects);
    }

    private string TemplatePath(ProjectTemplate template) =>
        Path.Combine(project!, "projects", template.FileName + ".maneuver.json");

    private async void ShowLauncher(object sender, RoutedEventArgs e)
    {
        if (workspace is null) return;
        LauncherFeedback.Text = "";
        await SwitchWorkspace(Workspace.Projects);
        if (activeWorkspace == Workspace.Projects) ShowOnboardingStep(OnboardingStep.Welcome);
    }

    private async void ReturnToProject(object sender, RoutedEventArgs e) =>
        await SwitchWorkspace(returnWorkspace);

    private void BrowseProjectLocation(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose a location for your project" };
        if (Directory.Exists(LauncherFolder.Text)) picker.InitialDirectory = LauncherFolder.Text;
        if (picker.ShowDialog(this) == true) LauncherFolder.Text = picker.FolderName;
    }

    private string? CreateProjectCopy(StudioRobotModel selected, ProjectTemplate? template)
    {
        LauncherFeedback.Text = "";
        try
        {
            var name = LauncherName.Text.Trim();
            if (name.Length == 0 || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || Path.GetFileNameWithoutExtension(name).Split('.')[0].ToUpperInvariant() is
                    "CON" or "PRN" or "AUX" or "NUL" or "COM1" or "COM2" or "COM3" or "COM4" or "COM5"
                    or "COM6" or "COM7" or "COM8" or "COM9" or "LPT1" or "LPT2" or "LPT3" or "LPT4"
                    or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9")
            {
                LauncherName.Focus();
                throw new InvalidDataException("Enter a valid Windows project name.");
            }
            var location = LauncherFolder.Text.Trim();
            if (!Path.IsPathFullyQualified(location))
            {
                LauncherFolder.Focus();
                throw new InvalidDataException("Choose an absolute project location.");
            }
            var parent = Path.GetFullPath(location);
            var destination = Path.Combine(parent, name);
            if (Path.Exists(destination))
            {
                LauncherName.Focus();
                throw new InvalidDataException("A file or folder with that name already exists at this location.");
            }

            var templatePath = template is null ? null : TemplatePath(template);
            var registry = robotRegistry ?? throw new InvalidDataException("The robot registry is unavailable.");
            var example = templatePath is null ? null : StudioProject.Load(templatePath, registry);
            var model = example is not null ? registry.Get(example.RobotModelId) : selected;
            bool sdk = example is null && LauncherStarter.SelectedItem == LauncherTelloSdkStarter
                && model.ControllerInterfaces.Contains("tello_sdk");
            var sourceTemplate = example is not null ? example.ResolveMission(templatePath!)
                : sdk ? Path.Combine(project!, "missions", "tello_sdk_flight.py")
                : model.StarterMission is string starter ? Path.Combine(project!, starter) : null;
            string sourceName = sourceTemplate is null ? "controller.py" : Path.GetFileName(sourceTemplate);
            string fileName = name + ".maneuver.json";

            Directory.CreateDirectory(parent);
            // Stage beside the destination so the directory move stays on one volume.
            var stagingPath = Path.Combine(parent, $".maneuver-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingPath);
            var source = Path.Combine(stagingPath, sourceName);
            var settings = Path.Combine(stagingPath, fileName);
            try
            {
                if (sourceTemplate is null) File.WriteAllText(source, PythonStarter);
                else File.Copy(sourceTemplate, source);
                StudioProject.Save(settings, source, example?.Scenario ?? new StudioScenario([0, 0], null),
                    example?.Course ?? [], model, example?.Robot,
                    sdk ? new StudioExecution(StudioExecution.TelloSdk) : example?.Execution,
                    example is null ? (selected.ModelId == "ryze_tello" ? StudioProject.LaboratoryWorld : StudioProject.EmptyWorld) : example.WorldPreset,
                    overwrite: false, robotPose: example is null && model.ModelId == "ryze_tello"
                        ? new WorldRobotPose(0, 0, .020, 0) : example?.RobotPose);
                StudioProject.Load(settings, registry);
                Directory.Move(stagingPath, destination);
            }
            finally
            {
                if (Directory.Exists(stagingPath))
                {
                    File.Delete(source);
                    File.Delete(settings);
                    Directory.Delete(stagingPath);
                }
            }
            return Path.Combine(destination, fileName);
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            SetLauncherFeedback(ex.Message);
            return null;
        }
    }

    private void AddWorldArguments(ProcessStartInfo start)
    {
        start.ArgumentList.Add("--robot-model");
        start.ArgumentList.Add(ActiveRobot.ModelId);
        if (worldPreset is null) return;
        start.ArgumentList.Add("--world-preset");
        start.ArgumentList.Add(worldPreset);
        if (worldPreset==StudioProject.LaboratoryWorld && LabEditor.RobotPose is {} pose)
        {
            start.ArgumentList.Add("--robot-pose");
            foreach (double value in new[]{pose.X,pose.Y,pose.Z,pose.Heading})
                start.ArgumentList.Add(value.ToString("R",System.Globalization.CultureInfo.InvariantCulture));
        }
        if (worldPreset == StudioProject.LaboratoryWorld)
        {
            start.ArgumentList.Add("--laboratory-file");
            start.ArgumentList.Add(LaboratoryExport.Write(LabEditor.Objects,LabEditor.Decals));
        }
    }

    private const string PythonStarter = """
        # The motors start disarmed. Set motors_armed to True to enable flight.
        import numpy as np


        class Mission:
            def __init__(self):
                self.motors_armed = False
                self.horizontal_velocity_target = np.zeros(2)
                self.height_target = 0.8  # metres, used when armed
                self.landing_state = "Starter"

            def guide(self, offset, altitude, velocity, time_s, camera_axes):
                pass

            def advance(self, timestep):
                pass

            def touchdown(self, on_pad):
                return False

        """;
}
