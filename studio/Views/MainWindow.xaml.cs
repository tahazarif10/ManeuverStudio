using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace ManeuverStudio;

public partial class MainWindow : Window
{
    private readonly string? project;
    private StudioWorkspace? workspace;
    private string? projectBrowseFolder;
    private string? missionFile;
    private string? projectFile;
    private string? savedScenario;
    private string? savedMissionPath;
    private StudioRobotConfiguration? robotConfiguration;
    private StudioRobotConfiguration? savedRobotConfiguration;
    private CourseObject[] course = [];
    private string savedSource = "";
    private Process? worker;
    private string? lastRecording;
    private bool stopRequested;
    private string? downwardPreview;
    private string? forwardPreview;
    private string downwardLabel = "Downward camera";
    private StudioRobotRegistry? robotRegistry;
    private StudioRobotModel? robotModel;

    private StudioRobotModel ActiveRobot =>
        robotModel ?? throw new InvalidDataException("The robot registry is unavailable.");

    public MainWindow()
    {
        InitializeComponent();
        Loaded += InitializeUpdates;
        Closed += CompleteUpdateClose;
        Deactivated += (_, _) =>
        {
            EndObserverDrag();
            LabEditor.EndCameraDrag();
        };
        Loaded += (_, _) =>
        {
            UpdateWorkspaceNavigationLayout();
            SetWorkspace(activeWorkspace);
            PlaceWorkspaceNav(false);
        };
        WirePropertyInputs();
        DpiChanged += ScheduleOverviewResize;
        SizeChanged += (_, _) =>
        {
            UpdateWorkspaceWidths();
            UpdateWorkspaceNavigationLayout();
            ConstrainSimulationRail();
        };
        LabEditor.SceneChanged += UpdateWorkspaceState;
        Editor.PreviewKeyDown += HandleEditorShortcut;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.F5 &&
                System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.None)
            {
                e.Handled = true;
                if (!e.IsRepeat)
                    RunMission(this, e);
            }
        };
        Editor.TextChanged += (_, _) =>
        {
            UpdateEditorDirty();
            if (CompilerStatus.Text == "Build succeeded") SetCompilerStatus("Source changed");
            UpdateWorkspaceState();
        };
        foreach (var field in new[] { StartX, StartY, DropoutStart, DropoutEnd })
            field.TextChanged += (_, _) => UpdateWorkspaceState();
        DropoutEnabled.Checked += (_, _) => UpdateWorkspaceState();
        DropoutEnabled.Unchecked += (_, _) => UpdateWorkspaceState();
        Editor.GotKeyboardFocus += (_, _) => StudioMotion.Reveal(MissionLabel, StudioMotion.FocusMs);
        InspectorTabs.SelectionChanged += WorkspaceTabChanged;
        WorkspaceTabsHost.SizeChanged += (_, _) => PlaceWorkspaceTabIndicator(false);
        Loaded += (_, _) => PlaceWorkspaceTabIndicator(false);
        project = FindProject();
        UpdateExecutionControls();
        if (project is null)
        {
            Status.Text = "Project folder not found";
            Output.Text = "Launch the EXE from the Maneuver Studio project or place it inside that folder.";
            RunButton.IsEnabled = false;
        }
        else
        {
            try
            {
                robotRegistry = StudioRobotRegistry.Load(project);
                DisplayRobotModel(robotRegistry.Get(OnboardingRobot));
                workspace = new StudioWorkspace();
                UpdateWorkspaceLabel();
                ApplyScenario(new StudioScenario([0, 0], null));
                SetRunning(false);
                InitializeLauncher();
            }
            catch (Exception ex) when (IsProjectError(ex))
            {
                ReportProjectError(ex);
            }
        }
    }

    private static string BundledPython(string root) => Path.Combine(root, "python", "python.exe");

    private static string? FindProject()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var folder = new DirectoryInfo(start); folder is not null; folder = folder.Parent)
                if (File.Exists(Path.Combine(folder.FullName, "studio_worker.py")))
                    return folder.FullName;
        var externalWorker = ExternalPython.WorkerDirectory;
        if (Directory.Exists(externalWorker))
            return externalWorker;
        return null;
    }

    private void HandleEditorShortcut(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Control)
            return;

        if (e.Key == System.Windows.Input.Key.S)
        {
            e.Handled = true;
            if (SaveButton.IsEnabled)
                SaveMission(sender, e);
            return;
        }

        // TextBox owns editing, including the clipboard and its undo manager.
        // Leave the native editing commands in charge of all other gestures.
    }

    private void UpdateEditorDirty()
    {
        EditorDirty.Visibility = Editor.Text == savedSource ? Visibility.Collapsed : Visibility.Visible;
        if (primaryMissionDocument is { } document) UpdateMissionTab(document);
    }

    private bool ReadMission(string path, StudioExecution? execution = null, bool inferMode = true,
        StudioRobotModel? model = null)
    {
        try
        {
            savedSource = File.ReadAllText(path);
            Editor.LoadSource(savedSource, path);
            missionFile = path;
            if (model is not null) DisplayRobotModel(model);
            DisplayExecution(inferMode && StudioExecution.IsCppSource(path)
                ? new StudioExecution(StudioExecution.NativeCpp17) : execution);
            SetCompilerStatus(FindNativeCompiler() is null ? "GCC required" : "Ready to build");
            MissionLabel.Text = Path.GetFileName(path);
            MissionLabel.ToolTip = path;
            SyncPrimaryMissionDocument(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportProjectError(ex);
            return false;
        }
    }

    private bool SaveSource()
    {
        if (missionFile is null)
            return false;
        try
        {
            if (Editor.Text != savedSource)
            {
                if (!string.Equals(File.ReadAllText(missionFile), savedSource, StringComparison.Ordinal))
                {
                    Status.Text = "Mission changed on disk · reopen it before saving";
                    return false;
                }
                var source = Editor.Text;
                AtomicTextFile.Write(missionFile, source);
                savedSource = source;
                UpdateEditorDirty();
                UpdateWorkspaceState();
                StudioMotion.Reveal(MissionLabel, StudioMotion.FadeMs);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportProjectError(ex);
            return false;
        }
    }

    private bool ConfirmChanges()
    {
        foreach (var document in missionDocuments.Where(d => d != primaryMissionDocument))
            if (!ConfirmMissionDocument(document)) return false;
        if (Editor.Text == savedSource)
            return true;
        return MessageBox.Show(this, "Save changes to the current mission?", Title,
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => SaveSource(),
            MessageBoxResult.No => true,
            _ => false,
        };
    }

    private void OpenMission(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Filter = "Mission sources (*.py;*.cpp;*.cc;*.cxx)|*.py;*.cpp;*.cc;*.cxx|Python (*.py)|*.py|C++ (*.cpp;*.cc;*.cxx)|*.cpp;*.cc;*.cxx"
        };
        if (picker.ShowDialog(this) == true && ConfirmChanges())
            ReadMission(picker.FileName);
    }

    private void SaveMission(object sender, RoutedEventArgs e)
    {
        if (missionEditorVisible && activeMissionDocument is { } document && document != primaryMissionDocument)
        {
            SaveMissionDocument(document);
            return;
        }
        if (SaveSource())
            Status.Text = "Mission saved";
    }

    private async void OpenFlightReview(object sender, RoutedEventArgs e) =>
        await SwitchWorkspace(Workspace.FlightReview);

    private void SelectWorkspace(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose workspace for projects and recordings" };
        if (Directory.Exists(workspace?.Root))
            picker.InitialDirectory = workspace!.Root;
        if (picker.ShowDialog(this) != true)
            return;
        try
        {
            workspace ??= new StudioWorkspace(readPreference: false);
            workspace.Select(picker.FolderName);
            if (onboardingStep == OnboardingStep.Welcome) LauncherFolder.Text = workspace.Root;
            lastRecording = projectBrowseFolder = null;
            UpdateWorkspaceLabel();
            Status.Text = "Workspace selected. The open project keeps its current location.";
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ReportProjectError(ex);
        }
    }

    private async void ImportLegacy(object sender, RoutedEventArgs e)
    {
        var target = workspace;
        if (target is null)
            return;
        var picker = new OpenFolderDialog { Title = "Choose the previous install or workspace", InitialDirectory = project };
        if (picker.ShowDialog(this) != true)
            return;
        SetRunning(true);
        StopButton.IsEnabled = false;
        Status.Text = "Copying and verifying legacy files…";
        try
        {
            var imported = await Task.Run(() => target.Import(picker.FolderName));
            projectBrowseFolder = imported.Folder;
            lastRecording = null;
            Status.Text = $"Imported {imported.Files} files to {imported.Folder}";
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ReportProjectError(ex);
        }
        finally
        {
            SetRunning(false);
        }
    }

    private void UpdateWorkspaceLabel()
    {
        WorkspacePath.Text = workspace?.Root;
        WorkspacePath.ToolTip = workspace?.Root;
        ImportButton.IsEnabled = workspace is not null;
    }

    private async void OpenStudioProject(object sender, RoutedEventArgs e)
    {
        if (flightBusy)
        {
            ExplainTransition("Stop the simulation or build before opening another project.");
            return;
        }
        if (workspaceTransition) return;
        var picker = new OpenFileDialog { Filter = "Maneuver Studio project (*.maneuver.json)|*.maneuver.json" };
        var folder = projectBrowseFolder ?? workspace?.Root;
        if (Directory.Exists(folder))
            picker.InitialDirectory = folder;
        if (picker.ShowDialog(this) == true && await FinishEditing() && ConfirmChanges() && ConfirmProjectSettings())
            LoadStudioProject(picker.FileName);
    }

    private void LoadStudioProject(string path)
    {
        try
        {
            var registry = robotRegistry ?? throw new InvalidDataException("The robot registry is unavailable.");
            var saved = StudioProject.Load(path, registry);
            if (project is not null) saved.Robot?.Battery?.ResolveDefinition(project);
            if (!ReadMission(saved.ResolveMission(path), saved.Execution, inferMode: false,
                    model: registry.Get(saved.RobotModelId)))
                return;
            SetProjectTelloConfiguration(saved.TelloComponents);
            ApplyScenario(saved.Scenario);
            worldPreset = saved.WorldPreset;
            course = saved.Course ?? [];
            LabEditor.LoadScene(saved.LaboratoryObjects ?? [],saved.RobotPose);
            robotConfiguration = saved.Robot is { TotalMassKg: null, Battery: null } ? null : saved.Robot;
            DisplayRobotMass();
            ClearCourseHistory();
            UpdateCourseSummary();
            projectFile = path;
            RefreshMissionFileTree();
            RememberProjectSettings();
            Title = $"Maneuver Studio – {Path.GetFileName(path)}";
            Status.Text = "Project opened";
            RememberRecentProject(path, saved.RobotModelId);
            pendingRecentPreview = saved.RobotModelId == OnboardingRobot ? path : null;
            SetWorkspace(Workspace.Programming);
            SetRunning(false);
            RefreshIdleViewport();
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ReportProjectError(ex);
        }
    }

    private void SaveStudioProject(object sender, RoutedEventArgs e)
    {
        SaveCurrentProject();
    }

    private void SaveStudioProjectAs(object sender, RoutedEventArgs e) => SaveCurrentProject(choosePath: true);

    private bool SaveCurrentProject(bool choosePath = false)
    {
        if (EditWorkspace && !CanLeaveInspector()) return false;
        var path = projectFile;
        if (path is null || choosePath)
        {
            var picker = new SaveFileDialog { Filter = "Maneuver Studio project (*.maneuver.json)|*.maneuver.json",
                Title = choosePath ? "Save project as" : "Save project",
                DefaultExt = ".maneuver.json", AddExtension = true };
            if (path is not null)
                picker.InitialDirectory = Path.GetDirectoryName(path);
            else if (Directory.Exists(workspace?.Root))
                picker.InitialDirectory = workspace!.Root;
            if (picker.ShowDialog(this) != true)
                return false;
            path = picker.FileName;
        }
        return SaveStudioProjectTo(path);
    }

    private bool SaveStudioProjectTo(string path)
    {
        try
        {
            var scenario = ReadScenario();
            var execution = ReadExecution();
            if (!ValidateSourceMode(execution) || !SaveSource())
                return false;
            StudioProject.Save(path, missionFile!, scenario, course, ActiveRobot, robotConfiguration, execution, worldPreset,
                               telloComponents: telloConfiguration, laboratoryObjects: LabEditor.Objects,robotPose:LabEditor.RobotPose);
            projectFile = path;
            RememberProjectSettings();
            Title = $"Maneuver Studio – {Path.GetFileName(path)}";
            Status.Text = "Project saved";
            RememberRecentProject(path, ActiveRobot.ModelId, capture: true);
            return true;
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ReportProjectError(ex);
            return false;
        }
    }

    private void OpenScenario(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "Scenario (*.json)|*.json" };
        if (project is not null)
            picker.InitialDirectory = Path.Combine(project, "scenarios");
        if (picker.ShowDialog(this) == true)
            LoadScenario(picker.FileName);
    }

    private void LoadScenario(string path)
    {
        try
        {
            var scenario = JsonSerializer.Deserialize<StudioScenario>(File.ReadAllText(path), StudioProject.JsonOptions)
                ?? throw new InvalidDataException("The scenario is empty.");
            scenario.Validate();
            ApplyScenario(scenario);
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ReportProjectError(ex);
        }
    }

    private void ApplyScenario(StudioScenario scenario)
    {
        StartX.Text = scenario.InitialOffsetM[0].ToString(CultureInfo.InvariantCulture);
        StartY.Text = scenario.InitialOffsetM[1].ToString(CultureInfo.InvariantCulture);
        DropoutEnabled.IsChecked = scenario.CameraDropout is not null;
        DropoutStart.Text = scenario.CameraDropout?.StartS.ToString(CultureInfo.InvariantCulture) ?? "";
        DropoutEnd.Text = scenario.CameraDropout?.EndS.ToString(CultureInfo.InvariantCulture) ?? "";
    }

    private StudioScenario ReadScenario()
    {
        static double Number(TextBox field) =>
            double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value : throw new InvalidDataException("Enter numbers using a decimal point.");
        var scenario = new StudioScenario([Number(StartX), Number(StartY)], DropoutEnabled.IsChecked == true
            ? new CameraDropout(Number(DropoutStart), Number(DropoutEnd)) : null);
        scenario.Validate();
        return scenario;
    }

    private string ScenarioSettingsKey() => string.Join("|", StartX.Text, StartY.Text, DropoutEnabled.IsChecked,
        DropoutStart.Text, DropoutEnd.Text, worldPreset, JsonSerializer.Serialize(course), LabEditor.SceneKey);

    private void EditCourse(object sender, RoutedEventArgs e)
    {
        var editor = new CourseWindow(course) { Owner = this };
        if (editor.ShowDialog() == true)
        {
            var updated = editor.Course;
            if (!course.SequenceEqual(updated))
            {
                ClearCourseHistory();
                course = updated;
                UpdateCourseSummary();
            }
        }
    }

    private void UpdateCourseSummary()
    {
        RefreshHierarchy();
        if (UsesWorldScene)
        {
            int gates = LabEditor.Objects.Count(LaboratoryView.Observer.IsGate);
            int obstacles = LabEditor.Objects.Count(o => o.Visible && o.AssetId != "pad") - gates;
            CourseSummary.Text = $"{gates} gate{(gates==1?"":"s")}  /  {obstacles} obstacle{(obstacles==1?"":"s")}";
            if (!flightBusy) GateReadout.Text = gates.ToString();
            return;
        }
        CourseSummary.Text = $"{course.Count(item => item.Kind == "gate")} gates  /  {course.Count(item => item.Kind == "obstacle")} obstacles";
    }

    private void RememberProjectSettings()
    {
        savedScenario = ScenarioSettingsKey();
        savedMissionPath = missionFile;
        savedRobotConfiguration = robotConfiguration;
        savedTelloConfigurationKey = TelloConfigurationKey();
        savedExecution = ReadExecution();
        UpdateWorkspaceState();
    }

    private bool ConfirmProjectSettings()
    {
        if (savedScenario is null || (savedScenario == ScenarioSettingsKey() && savedMissionPath == missionFile
            && savedRobotConfiguration == robotConfiguration && savedExecution == ReadExecution()
            && savedTelloConfigurationKey == TelloConfigurationKey()))
            return true;
        return MessageBox.Show(this, "Save changes to the current project settings?", Title,
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => SaveCurrentProject(),
            MessageBoxResult.No => true,
            _ => false,
        };
    }

    private static bool IsProjectError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException;

    private void ReportProjectError(Exception ex)
    {
        Status.Text = ex.Message;
        if (LauncherPanel.Visibility == Visibility.Visible)
            SetLauncherFeedback(ex.Message);
        Output.AppendText(ex.Message + Environment.NewLine);
    }

    private async void RunMission(object sender, RoutedEventArgs e)
    {
        if (project is null || workspaceTransition) return;
        if (pythonScript is not null) { StopMission(sender, e); return; }
        if (ReadExecution()?.Mode == StudioExecution.PythonScript)
        {
            await RunPythonScript();
            return;
        }
        if (flightBusy)
        {
            if (worker is not null) SetWorkspace(Workspace.Simulation);
            ExplainTransition("A simulation or build is active. Use Stop to end it.");
            return;
        }
        if (worldPreset==StudioProject.LaboratoryWorld)
            await LabEditor.ConfigureRobot(project,telloConfiguration??StudioTelloConfiguration.Stock());
        if (worldPreset==StudioProject.LaboratoryWorld && LabEditor.RobotError is {} error)
        {
            SetWorkspace(Workspace.World);
            Status.Text=error;
            LabEditor.NotifyRobot(error);
            return;
        }
        if (missionFile is null)
        {
            SetWorkspace(Workspace.Projects);
            ExplainTransition("Create or open a project before running.");
            return;
        }
        if (workspace is null)
        {
            Status.Text = "Choose a workspace before running a mission.";
            return;
        }
        if (!await FinishEditing() || flightBusy || workspaceTransition)
            return;
        StudioScenario scenario;
        try
        {
            scenario = ReadScenario();
            ActiveRobot.RequireScenario(scenario);
        }
        catch (InvalidDataException ex)
        {
            ReportProjectError(ex);
            return;
        }
        var execution = ReadExecution();
        if (!ValidateSourceMode(execution) || !ConfirmControllerAction(execution, buildOnly: false) || !SaveSource())
            return;
        WorkspaceNotice.Visibility = Visibility.Collapsed;
        string? executable = null;
        bool autoTello = execution is null && ActiveRobot.ControllerInterfaces.Contains("tello_sdk");
        bool useTelloSdk = autoTello || execution?.Mode == StudioExecution.TelloSdk;
        if (execution?.Mode == StudioExecution.NativeCpp17)
        {
            executable = await CompileNativeAsync(forSimulation: true);
            if (executable is null) return;
        }

        var recording = Path.Combine(workspace.Recordings, $"studio-{DateTime.UtcNow:yyyyMMdd-HHmmss-fffffff}");
        ProcessStartInfo start;
        try
        {
            start = CreateWorkerStart(project);
            if (executable is null) _ = ScriptInterpreter();
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            if (executable is not null)
                await Task.Run(() => CompleteNativeBuild(executable));
            ReportProjectError(ex);
            return;
        }
        foreach (var arg in new[] { "--record", recording, "--interactive-view" })
            start.ArgumentList.Add(arg);
        if (executable is null)
        {
            start.ArgumentList.Add(useTelloSdk && !autoTello ? "--tello-sdk" : "--mission");
            start.ArgumentList.Add(missionFile!);
            if (autoTello) start.ArgumentList.Add("--auto-tello");
            if (useTelloSdk)
                start.ArgumentList.Add("--tello-video");
        }
        else
        {
            foreach (var arg in new[] { "--native-controller", executable, "--imu-rate-hz", "100", "--downward-range" })
                start.ArgumentList.Add(arg);
            if (execution!.ForwardCamera)
            {
                start.ArgumentList.Add("--native-camera-rate-hz");
                start.ArgumentList.Add("25");
            }
        }
        AddWorldArguments(start);
        start.ArgumentList.Add("--scenario-json");
        start.ArgumentList.Add(JsonSerializer.Serialize(scenario, StudioProject.JsonOptions));

        if (course.Length > 0)
        {
            start.ArgumentList.Add("--course-json");
            start.ArgumentList.Add(JsonSerializer.Serialize(course, StudioProject.JsonOptions));
        }

        AddOverviewSize(start, observer: true, telloLive: robotModel?.ModelId == "ryze_tello");
        StopIdleViewport();
        var recordingNotice = $"Recording: {recording}{Environment.NewLine}";
        if (executable is null) Output.Text = recordingNotice;
        else Output.AppendText(recordingNotice);
        BeginWorkspaceFrameHandoff();
        ResetFlightTelemetry();
        downwardPreview = forwardPreview = null;
        downwardLabel = "Downward camera";
        ShowSelectedCamera();
        Status.Text = "Starting simulation…";
        ShowSimulationRunState("Starting…", "Editing");
        stopRequested = false;
        sdkStopSent = false;
        sdkWorker = useTelloSdk;
        RecordingBadge.Visibility = Visibility.Collapsed;
        DetectedTags.Text = FeedState.Text = "";
        FlightPhase.Text = "Starting controller";
        SetRunning(true);
        using var process = new Process { StartInfo = start };
        bool workerStarted = false;
        try
        {
            robotConfiguration?.AddWorkerArguments(start, project);
            AddTelloConfigurationArguments(start);
            using var overview = new LiveOverviewFeed(this);
            using var forward = useTelloSdk && UsesWorldScene ? new ForwardFeed(this, start) : null;
            start.Environment.Remove("MANEUVER_STUDIO_CONTROLLER_DISPLAY");
            using var display = useTelloSdk && NativeOpenCvWindows.IsChecked != true
                ? new ControllerDisplayFeed(this, start) : null;
            start.ArgumentList.Add("--overview-map");
            start.ArgumentList.Add(overview.Name);
            if (UsesWorldScene) start.ArgumentList.Add("--world-poses");
            process.Start();
            workerStarted = true;
            worker = process;
            RunButton.Running = true;
            SetWorkspace(Workspace.Simulation);
            ShowSimulationRunState("Running", "Accent");
            var diagnostics = ReadDiagnostics(process);
            var viewCommands = EnableOverview(process.StandardInput, observer: true);
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                    await RenderFrameAsync(line);
                await process.WaitForExitAsync();
            }
            finally
            {
                StopWorker();
                DisableOverview();
                await viewCommands;
                await diagnostics;
            }
            if (executable is not null)
                await Task.Run(() => CompleteNativeBuild(executable));
            Status.Text = stopRequested ? "Stopped" : process.ExitCode == 0 ? "Run finished" : WorkerFailureStatus(process.ExitCode, "Mission failed");
        }
        catch (Exception ex) when (ex is Win32Exception || IsProjectError(ex) || ex is InvalidOperationException or FormatException)
        {
            Output.AppendText(ex.Message + Environment.NewLine);
            Status.Text = "Run failed · see run output";
        }
        finally
        {
            if (executable is not null && !workerStarted)
                await Task.Run(() => CompleteNativeBuild(executable));
            var telemetry = Path.Combine(recording, "telemetry.jsonl");
            if (File.Exists(telemetry) && new FileInfo(telemetry).Length > 0)
                lastRecording = telemetry;
            RunButton.Running = false;
            RecordingBadge.Visibility = Visibility.Collapsed;
            DetectedTags.Text = FeedState.Text = "";
            SetTelemetryState(Status.Text);
            ShowSimulationRunState(Status.Text, Status.Text is "Stopped" or "Run finished" ? "Muted" : "Error");
            worker = null;
            sdkWorker = false;
            WorkspaceNotice.Visibility = Visibility.Collapsed;
            SetRunning(false);
            if (closeAfterSdk)
            {
                closeAfterSdk = false;
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
        }
    }

    private static string WorkerFailureStatus(int exitCode, string operation) => exitCode switch
    {
        10 => "OpenGL unavailable · check the graphics driver or use a local PC. See run output.",
        11 => "Visual C++ x64 runtime required · reopen prerequisites",
        12 => "Tello SDK setup failed · check dependencies and UDP ports in run output",
        13 => "Tello SDK controller failed · see run output",
        _ => $"{operation} · see run output"
    };

    private async Task ReadDiagnostics(Process process)
    {
        while (await process.StandardError.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("Mission: ", StringComparison.Ordinal))
            {
                FlightPhase.Text = line[9..];
                StudioMotion.Reveal(FlightPhase, StudioMotion.ControlMs);
            }
            Output.AppendText(line + Environment.NewLine);
            Output.ScrollToEnd();
        }
    }

    internal static ProcessStartInfo CreateWorkerStart(string root, string script = "studio_worker.py")
    {
        var external = root == ExternalPython.WorkerDirectory;
        var bundled = BundledPython(root);
        var sourceRuntime = Path.Combine(root, ".runtime", "Python314", "python.exe");
        var python = external
            ? ExternalPython.ActiveInterpreter
            : File.Exists(bundled) ? bundled
            : File.Exists(sourceRuntime) ? sourceRuntime
            : Path.Combine(root, ".venv", "Scripts", "python.exe");
        if (external && (string.IsNullOrWhiteSpace(python) || !Path.IsPathFullyQualified(python) || !File.Exists(python)))
            throw new InvalidDataException("Relaunch Maneuver Studio with --prerequisites and select a Windows x64 Python 3.14 interpreter. Check MANEUVER_STUDIO_PYTHON if set.");
        var start = new ProcessStartInfo(python!)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = Encoding.UTF8,
        };
        start.Environment["PYTHONUTF8"] = "1";
        foreach (var arg in new[] { "-B", "-u", "-X", "utf8" })
            start.ArgumentList.Add(arg);
        if (external)
        {
            start.ArgumentList.Add("-E");
            start.ArgumentList.Add(Path.Combine(root, "external_python.py"));
        }
        start.ArgumentList.Add(Path.Combine(root, script));
        return start;
    }

    private async Task RenderFrameAsync(string line)
    {
        using var packet = JsonDocument.Parse(line);
        if (packet.RootElement.TryGetProperty("controller_mode", out var mode) && mode.GetString() == "mission")
        {
            sdkWorker = false;
            if (stopRequested) StopWorker();
            return;
        }
        var frame = packet.RootElement;
        UpdateFlightTelemetry(frame);
        RecordingBadge.Visibility = Visibility.Visible;
        FlightClock.Text = TimeSpan.FromSeconds(frame.GetProperty("time").GetDouble()).ToString(@"mm\:ss\.f");
        if (controllerDisplay?.IsShowing != true && (forwardFeed is null || SelectedCameraRole != "forward"))
        {
            DetectedTags.Text = SelectedCameraRole == "forward" && frame.TryGetProperty("tags", out var tags) && tags.GetArrayLength()>0
                ? "✓   AprilTag " + string.Join(", ", tags.EnumerateArray().Select(t=>t.GetInt32())) + " detected" : "";
            FeedState.Text = frame.GetProperty(SelectedCameraRole=="forward" ? "forward" : "onboard").ValueKind == JsonValueKind.String ? "●  LIVE" : "";
        }
        var requestedRole = SelectedCameraRole;
        var chosen = requestedRole switch
        {
            "forward" => frame.GetProperty("forward").GetString(),
            "downward" => frame.GetProperty("onboard").GetString(),
            _ => null,
        };
        bool showCamera = !suspendVisualFeed && Onboard.IsVisible;
        var image = !showCamera || chosen is null ? null : await Task.Run(() => Decode(chosen));
        downwardPreview = frame.GetProperty("onboard").GetString();
        forwardPreview = frame.GetProperty("forward").GetString();
        var offset = frame.GetProperty("offset");
        downwardLabel = !frame.GetProperty("cameraAvailable").GetBoolean()
            ? "Downward camera  ·  CAMERA DROPOUT"
            : offset.ValueKind == JsonValueKind.Null ? "Downward camera  ·  Marker not found"
            : $"Downward camera  ·  Δx {offset[0].GetInt32():+0;-0;0} px  Δy {offset[1].GetInt32():+0;-0;0} px";
        if (showCamera && !suspendVisualFeed && Onboard.IsVisible)
            ShowSelectedCamera(SelectedCameraRole == requestedRole ? image : null);
        Status.Text = frame.GetProperty("state").GetString();
        if (frame.GetProperty("race") is { ValueKind: JsonValueKind.Object } race)
        {
            foreach (var item in race.GetProperty("events").EnumerateArray())
            {
                Output.AppendText($"{item.GetProperty("time_s").GetDouble():F3} s   {item.GetProperty("kind")}   object {item.GetProperty("object")}{Environment.NewLine}");
                Output.ScrollToEnd();
            }
        }
    }

    private void CameraChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Onboard is not null && CameraLabel is not null)
        {
            ShowSelectedCamera();
            if (simulationLayoutShown) StudioMotion.Reveal(Onboard, StudioMotion.ControlMs);
        }
    }

    private void ShowSelectedCamera(BitmapImage? decoded = null)
    {
        if (controllerDisplay?.Show() == true) return;
        var image = SelectedCameraRole switch
        {
            "forward" => forwardPreview,
            "downward" => downwardPreview,
            _ => null,
        };
        CameraLabel.Text = SelectedCameraRole switch
        {
            "forward" => "Forward camera",
            "downward" => downwardLabel,
            _ => "No supported onboard camera",
        };
        if (forwardFeed != null && SelectedCameraRole == "forward")
            forwardFeed.Show();
        else
            Onboard.Source = decoded ?? (image is null ? null : Decode(image));
    }

    private static BitmapImage Decode(string image)
    {
        using var stream = new MemoryStream(Convert.FromBase64String(image));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void SetRunning(bool running, bool editingScene = false)
    {
        flightBusy = running && !editingScene;
        RunButton.IsEnabled = OpenProjectButton.IsEnabled = project is not null;
        RunButton.ToolTip = flightBusy ? "Show the current run or build" : "Run the current project";
        ExecutionControls.IsEnabled = !running;
        StopButton.IsEnabled = running && !editingScene;
        SaveButton.IsEnabled = !running || editingScene;
        OpenButton.IsEnabled = ScenarioSettings.IsEnabled = !running;
        SaveProjectButton.IsEnabled = !running || editingScene;
        WorkspaceSettings.IsEnabled = !running;
        EditViewportButton.IsEnabled = !running && project is not null;
        Editor.IsReadOnly = running && !editingScene;
        foreach (var document in missionDocuments)
            document.Editor.IsReadOnly = running && !editingScene;
        UpdateWorkspaceState();
    }

    private void StopMission(object sender, RoutedEventArgs e)
    {
        WorkspaceNotice.Visibility = Visibility.Collapsed;
        stopRequested = true;
        if (worker is not null) ShowSimulationRunState("Stopping…", "Editing");
        StopCompiler();
        StopPythonScript();
        if (sdkWorker) RequestSdkStop();
        else StopWorker();
    }

    private void StopWorker()
    {
        try
        {
            if (worker is { HasExited: false })
                worker.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process exited while the stop was requested.
        }
    }

    private bool worldClosePending;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (restartForUpdate && (UpdateWorkActive() || worldClosePending || activeWorkspace == Workspace.World &&
            (GateDraftChanged() || PropertyValidation.Visibility == Visibility.Visible)))
        {
            e.Cancel = true;
            UpdateStatus.Text = "Finish active work before installing the update.";
            base.OnClosing(e);
            return;
        }
        if (worldClosePending || activeWorkspace == Workspace.World &&
            (GateDraftChanged() || PropertyValidation.Visibility == Visibility.Visible))
        {
            e.Cancel = true;
            base.OnClosing(e);
            if (!worldClosePending) ResolveWorldWindowClose();
            return;
        }
        e.Cancel = !CanLeaveInspector() || !ConfirmChanges() || !ConfirmProjectSettings();
        if (!e.Cancel && sdkWorker && worker is { HasExited: false })
        {
            e.Cancel = true;
            closeAfterSdk = true;
            RequestSdkStop();
        }
        if (!e.Cancel)
        {
            workspaceReview?.EndReview();
            StopIdleViewport();
            DisableOverview();
            StopCompiler();
            StopPythonScript();
            StopWorker();
        }
        base.OnClosing(e);
    }

    private async void ResolveWorldWindowClose()
    {
        worldClosePending = true;
        await System.Windows.Threading.Dispatcher.Yield();
        bool close;
        try { close = await CanLeaveEditorAsync(); }
        finally { worldClosePending = false; }
        if (close) Close();
    }
}
