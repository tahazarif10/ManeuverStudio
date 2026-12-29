using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ManeuverStudio;

public partial class MainWindow
{
    private enum Workspace { Projects, Robot, World, Programming, Simulation, FlightReview }
    private Workspace activeWorkspace;
    private volatile bool suspendVisualFeed;
    private int workspaceMotionVersion;
    private FrameworkElement[] stagedWorkspaceControls = [];
    private readonly StudioMotion.DampedSpring navigationSpring = new() { EasingMode = EasingMode.EaseIn };
    private readonly ScaleTransform workspaceNavScale = new();
    private readonly TranslateTransform workspaceNavOffset = new();

    private Workspace returnWorkspace = Workspace.Programming;
    private Workspace returnFromScene = Workspace.Programming;
    private TaskCompletionSource? editorClosed;
    private bool workspaceTransition;
    private bool flightBusy;
    private ReplayWindow? workspaceReview;
    private string? reviewRecording;

    private bool LaboratoryActive => activeWorkspace == Workspace.World && worldPreset == StudioProject.LaboratoryWorld
        && robotModel?.ModelId == "ryze_tello" && course.Length == 0;
    private bool EditWorkspace => activeWorkspace is Workspace.Robot or Workspace.World;

    private async void NavigateWorkspace(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string name } && Enum.TryParse<Workspace>(name, out var target))
            await SwitchWorkspace(target);
    }

    private async Task SwitchWorkspace(Workspace target)
    {
        if (target == Workspace.FlightReview)
        {
            MessageBox.Show(this, "Not available yet", Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (workspaceTransition || project is null) return;
        if (target != Workspace.Projects && missionFile is null && target != Workspace.FlightReview)
        {
            SetWorkspace(Workspace.Projects);
            ExplainTransition("Create or open a project first.");
            return;
        }
        if (target is Workspace.World or Workspace.Robot && flightBusy)
        {
            ExplainTransition("Stop the simulation or build before editing the robot or world.");
            return;
        }
        if (target == activeWorkspace && (!EditWorkspace || LaboratoryActive || coursePreview is not null))
        {
            if (target == Workspace.FlightReview) ShowWorkspaceReview();
            return;
        }

        workspaceTransition = true;
        try
        {
            if (target is Workspace.World or Workspace.Robot)
            {
                // The Tello Configurator and World load different preview scenes.
                bool changesTelloScene = target != activeWorkspace && robotModel?.ModelId == "ryze_tello";
                if (!(changesTelloScene ? await FinishEditing(target == Workspace.World) : await CanLeaveEditorAsync())) return;
                SetWorkspace(target);
                if (LaboratoryActive) return;
                // Starting a preview already selects and populates the Inspector before layout.
                if (coursePreview is not null || target != Workspace.Robot) SelectWorkspaceInspector();
                if (coursePreview is null)
                    ToggleCoursePreview(this, new RoutedEventArgs());
            }
            else
            {
                if (!await FinishEditing()) return;
                if (target == Workspace.FlightReview) ShowWorkspaceReview();
                else SetWorkspace(target);
            }
        }
        finally
        {
            workspaceTransition = false;
        }
    }

    private void SelectWorkspaceInspector()
    {
        SetInspectorVisible(true);
        InspectorTabs.SelectedItem = SceneTab;
        quadrotorSelected = activeWorkspace == Workspace.Robot;
        InspectPart(quadrotorSelected ? null : selectedViewportItem, changed: true, dimensions: null);
        DisplayEditorTools();
        if (coursePreview is not null)
        {
            overviewView = default;
            SendOverview();
        }
    }

    private void DisplayEditorTools()
    {
        bool world = activeWorkspace == Workspace.World && coursePreview is not null;
        if (!world) CancelClickPlacement();
        WorldPerspective.Visibility = WorldCounts.Visibility = world ? Visibility.Visible : Visibility.Collapsed;
        SelectionInfo.Visibility = world && selectedViewportItem is not null ? Visibility.Visible : Visibility.Collapsed;
        LibraryShelf.Visibility = world ? Visibility.Visible : Visibility.Collapsed;
        WorldViewportFooter.Visibility = world ? Visibility.Visible : Visibility.Collapsed;
        SceneHierarchyHeading.Visibility = SceneObjects.Visibility =
            activeWorkspace == Workspace.Robot ? Visibility.Collapsed : Visibility.Visible;
        RobotEditButton.Visibility = activeWorkspace == Workspace.Robot && coursePreview is null
            ? Visibility.Visible : Visibility.Collapsed;
        PropertyHeading.Text = activeWorkspace == Workspace.Robot ? "Configuration" : "Properties";
    }

    private bool CanLeaveInspector(bool confirmDraft = true)
    {
        if (objectDrag || awaitingCourseEdit || closingEditor)
        {
            ExplainTransition("Finish the current edit before continuing.");
            return false;
        }
        return !confirmDraft || !EditWorkspace || ConfirmPropertyDraft();
    }

    private async void FinishSceneWorkspace(object sender, RoutedEventArgs e)
    {
        if (activeWorkspace == Workspace.World)
            await SwitchWorkspace(returnFromScene);
        else
            ToggleCoursePreview(sender, e);
    }

    private async Task<bool> FinishEditing(bool enteringWorld = false)
    {
        if (!await CanLeaveEditorAsync()) return false;
        if (editorClosed is not { } finished) return true;
        CloseCourseEditor(enteringWorld);
        await finished.Task;
        return true;
    }

    private void ExplainTransition(string message)
    {
        WorkspaceNotice.Text = message;
        WorkspaceNotice.Visibility = Visibility.Visible;
        Status.Text = message;
        if (activeWorkspace == Workspace.Projects) SetLauncherFeedback(message);
        UpdateWorkspaceState();
    }

    private void ShowWorkspaceReview()
    {
        string? recording = null;
        try
        {
            recording = File.Exists(lastRecording) ? lastRecording : workspace?.LatestRecording();
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ReportProjectError(ex);
        }
        if (workspaceReview is null || recording != reviewRecording)
        {
            workspaceReview?.EndReview();
            workspaceReview = new ReplayWindow(recording, workspace?.Root, project);
            FlightReviewHost.Content = workspaceReview;
            reviewRecording = recording;
        }
        SetWorkspace(Workspace.FlightReview);
    }

    private void SetWorkspace(Workspace target)
    {
        var previous = activeWorkspace;
        bool leavingLaboratory = LaboratoryActive && target != previous;
        if (previous != target)
        {
            EndObserverDrag();
            LabEditor.EndCameraDrag();
            WorkspaceNotice.Visibility = Visibility.Collapsed;
        }
        if (target == Workspace.Projects && previous != Workspace.Projects)
            returnWorkspace = previous;
        if (target is Workspace.World or Workspace.Robot && !EditWorkspace)
            returnFromScene = previous;
        activeWorkspace = target;
        bool robot = target == Workspace.Robot;
        bool coding = target == Workspace.Programming;
        bool flight = target == Workspace.Simulation;
        FlightShell.Visibility = FlightActions.Visibility = FlightFooter.Visibility = flight ? Visibility.Visible : Visibility.Collapsed;
        LabSave.Visibility = flight ? Visibility.Collapsed : Visibility.Visible;
        RailFlight.Background = flight ? new SolidColorBrush(Color.FromRgb(20,63,59)) : Brushes.Transparent;
        RailFlight.Foreground = flight ? Brushes.Aquamarine : Brushes.AliceBlue;
        RailFlight.BorderBrush = flight ? Brushes.Aquamarine : Brushes.Transparent;
        if (robot != (previous == Workspace.Robot)) DisplayRobotShell(robot);
        Laboratory.Visibility = LaboratoryActive || coding || flight || robot ? Visibility.Visible : Visibility.Collapsed;
        LabEditor.Visibility = coding || flight || robot ? Visibility.Collapsed : Visibility.Visible;
        CodeUndo.Visibility = CodeRedo.Visibility = CodeFooter.Visibility = CodeLayouts.Visibility = coding ? Visibility.Visible : Visibility.Collapsed;
        CodeRun.Visibility = coding || robot ? Visibility.Visible : Visibility.Collapsed;
        LabFooter.Visibility = LabContinue.Visibility = LabUndo.Visibility = LabRedo.Visibility = coding || flight || robot ? Visibility.Collapsed : Visibility.Visible;
        RailCode.Background = coding ? new SolidColorBrush(Color.FromRgb(22,51,95)) : Brushes.Transparent;
        SelectEditorRail(RailWorld, !coding && !flight && !robot);
        RailCode.BorderBrush = coding ? Brushes.CornflowerBlue : Brushes.Transparent;
        ShellDestination.Text = flight ? " / Simulation" : coding ? " / Programming" : robot ? " / Robot" : " / World";
        if (LaboratoryActive && project!=null)
            _ = LabEditor.ConfigureRobot(project,telloConfiguration??StudioTelloConfiguration.Stock());
        if (LaboratoryActive) StopIdleViewport();
        ObserverGuideLayer.Visibility = Visibility.Collapsed;
        ViewportHeading.Text = target switch
        {
            Workspace.Robot => "Robot preview",
            Workspace.World => "World editor",
            _ => "Simulation view",
        };
        LauncherPanel.Visibility = target == Workspace.Projects ? Visibility.Visible : Visibility.Collapsed;
        if (target == Workspace.Projects && previous != target) ShowOnboardingStep(OnboardingStep.Welcome);
        FlightReviewHost.Visibility = target == Workspace.FlightReview ? Visibility.Visible : Visibility.Collapsed;
        ApplyMissionWorkspace(target == Workspace.Programming);
        if (IsLoaded)
        {
            if (target != Workspace.Robot) DisplayRobotComposition(false);
            if (target != Workspace.World) DisplayWorldComposition(false);
            DisplaySceneLayout(EditWorkspace);
            if (target == Workspace.World) DisplayWorldComposition(true);
            if (target == Workspace.Robot) DisplayRobotComposition(true);
            DisplayEditorTools();
            ApplySimulationWorkspace(target == Workspace.Simulation);
        }
        SyncObserver();
        suspendVisualFeed = target is Workspace.Programming or Workspace.FlightReview or Workspace.Projects;
        UpdateWorkspaceState();
        PlaceWorkspaceNav(previous != target);
        if (previous != target)
        {
            if (previous is (Workspace.Robot or Workspace.World) && EditWorkspace)
                ++workspaceMotionVersion;
            else StageWorkspaceControls(target);
            if (leavingLaboratory && !EditWorkspace) RefreshIdleViewport();
            else if (worker is null && idleViewport is not null &&
                (previous == Workspace.Simulation || target == Workspace.Simulation))
                RefreshIdleViewport();
        }
    }

    private void LabHistory(object sender, RoutedEventArgs e) => LabEditor.History(sender==LabRedo);

    private static readonly Brush EditorInk = new SolidColorBrush(Color.FromRgb(86,236,197));
    private static readonly Brush EditorFill = new SolidColorBrush(Color.FromRgb(25,61,57));

    private static void SelectEditorRail(Button button, bool selected)
    {
        button.Foreground = selected ? EditorInk : Brushes.AliceBlue;
        button.Background = selected ? EditorFill : Brushes.Transparent;
        button.BorderBrush = selected ? Brushes.Aquamarine : Brushes.Transparent;
    }

    private void DisplayRobotShell(bool show)
    {
        if (show)
        {
            SelectEditorRail(RailRobot, true);
            RailRobot.BorderThickness = new Thickness(1);
        }
        else
        {
            RailRobot.ClearValue(Control.ForegroundProperty);
            RailRobot.ClearValue(Control.BackgroundProperty);
            RailRobot.ClearValue(Control.BorderBrushProperty);
            RailRobot.ClearValue(Control.BorderThicknessProperty);
        }
        RailWorld.BorderThickness = new Thickness(show ? 0 : 1);
        HeaderHistory.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        StandardHeader.Visibility = StandardToolbar.Visibility = StandardStatus.Visibility =
            show ? Visibility.Collapsed : Visibility.Visible;
        RobotMenuHost.Visibility = RobotStatus.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Panel from = show ? StandardHeader : RobotMenuHost;
        Panel to = show ? RobotMenuHost : StandardHeader;
        from.Children.Remove(ProjectMenu);
        to.Children.Add(ProjectMenu);
        // Keep the viewport tree mounted and align its unscaled content with the shared shell.
        Panel.SetZIndex(WorkspaceBody, show ? 7 : 0);
        TelloBrowser.Margin = WorkspaceBody.Margin = show ? RobotBodyInsets() : default;
    }

    private Thickness RobotBodyInsets() => new(Laboratory.ColumnDefinitions[0].Width.Value * LabScale.ScaleX,
        Laboratory.RowDefinitions[0].Height.Value * LabScale.ScaleY, 0,
        Laboratory.RowDefinitions[2].Height.Value * LabScale.ScaleY);

    private void LaboratorySizeChanged(object sender, SizeChangedEventArgs e)
    {
        // The untransformed client grid reports available DIPs, excluding window chrome.
        var client = e.NewSize;
        if (client.Width <= 0 || client.Height <= 0) return;
        double scale = Math.Clamp(Math.Min(client.Width / 1370, client.Height / 760), .76, 1.18);
        LabScale.ScaleX = LabScale.ScaleY = scale;
        if (activeWorkspace == Workspace.Robot) TelloBrowser.Margin = WorkspaceBody.Margin = RobotBodyInsets();
    }

    private void UpdateWorkspaceState()
    {
        string name = projectFile is not null ? System.IO.Path.GetFileNameWithoutExtension(
            System.IO.Path.GetFileNameWithoutExtension(projectFile)) : missionFile is null ? "No project" : "Unsaved project";
        string activity = flightBusy ? (worker is null ? "Building" : "Simulating")
            : closingEditor ? "Finishing edit" : coursePreview is not null
                ? (activeWorkspace == Workspace.Robot ? "Editing robot" : "Editing world") : "Ready";
        bool modified = Editor.Text != savedSource ||
            (savedScenario is not null && (savedScenario != ScenarioSettingsKey() || savedMissionPath != missionFile
                 || savedRobotConfiguration != robotConfiguration || savedExecution != ReadExecution()
                 || savedTelloConfigurationKey != TelloConfigurationKey()));
        WorkspaceState.Text = $"{name}{(modified ? " *" : "")}  ·  {activity}";
        AutomationProperties.SetName(WorkspaceState, $"{name}, {activity}{(modified ? ", unsaved changes" : "")}");
        WorkspaceState.ToolTip = Status.Text;
        if (LaboratoryActive || activeWorkspace is Workspace.Robot or Workspace.Programming or Workspace.Simulation) LabProject.Text = name + (modified ? " *" : "");
        bool projects = activeWorkspace == Workspace.Projects;
        bool programming = activeWorkspace == Workspace.Programming;
        RunButton.ToolTip = flightBusy ? "Show active simulation or build" : "Run the current project";
        RunButton.IsEnabled = !projects && project is not null && missionFile is not null;
        StopButton.Visibility = flightBusy ? Visibility.Visible : Visibility.Collapsed;
        RunButton.Visibility = activeWorkspace == Workspace.Simulation && worker is not null ? Visibility.Collapsed : Visibility.Visible;
        OpenButton.Visibility = SaveButton.Visibility = programming ? Visibility.Visible : Visibility.Collapsed;
        OpenProjectButton.Visibility = projects || EditWorkspace ? Visibility.Collapsed : Visibility.Visible;
        SaveProjectButton.Visibility = projects ? Visibility.Collapsed : Visibility.Visible;
        FlightStop.Visibility = MissionBadge.Visibility = flightBusy ? Visibility.Visible : Visibility.Collapsed;
        FlightStop.IsEnabled = StopButton.IsEnabled;
        FlightRun.Visibility = flightBusy ? Visibility.Collapsed : Visibility.Visible;
        FlightContext.Text = (UsesWorldScene ? "16 × 16 m     |     " : "") + (sdkWorker || ReadExecution()?.Mode == StudioExecution.TelloSdk ? "Tello SDK · Loopback" : "Simulation");
        ScenarioStrip.Visibility = activeWorkspace == Workspace.Simulation && !flightBusy
            ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceSettings.Visibility = projects ? Visibility.Visible : Visibility.Collapsed;
        SceneTab.Header = activeWorkspace == Workspace.Robot ? "Robot" : "World";
        EditViewportButton.Visibility = flightBusy ? Visibility.Collapsed : Visibility.Visible;
        FinishWorldEditing.Visibility = EditWorkspace && !TelloCatalogActive && coursePreview is not null && !flightBusy
            ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceState.SetResourceReference(ForegroundProperty,
            coursePreview is not null ? "Editing" : "Muted");
    }

    private async void StageWorkspaceControls(Workspace workspace)
    {
        int version = ++workspaceMotionVersion;
        foreach (var control in stagedWorkspaceControls)
            control.BeginAnimation(OpacityProperty, null);
        stagedWorkspaceControls = workspace switch
        {
            Workspace.Programming => [MissionBreadcrumb, MissionStatusBar],
            Workspace.World => [WorldToolbar, WorldViewportFooter],
            Workspace.Robot => [RobotViewportHeader, RobotViewportFooter],
            Workspace.Simulation => [SimulationStatus, SimulationFloatingTools],
            _ => [],
        };
        if (!StudioMotion.Enabled) return;
        foreach (var control in stagedWorkspaceControls)
        {
            if (version != workspaceMotionVersion || !StudioMotion.Enabled) return;
            StudioMotion.Reveal(control, StudioMotion.ControlMs, from: .86);
            await Task.Delay(36);
        }
    }

    private void OpenWorkspaceOverflow(object sender, RoutedEventArgs e)
    {
        WorkspaceOverflow.ContextMenu.PlacementTarget = WorkspaceOverflow;
        WorkspaceOverflow.ContextMenu.IsOpen = true;
    }

    private void MarkActiveWorkspace(object sender, RoutedEventArgs e)
    {
        foreach (var item in ((ContextMenu)sender).Items.OfType<MenuItem>())
            item.IsChecked = item.Tag as string == activeWorkspace.ToString();
    }

    private void UpdateWorkspaceNavigationLayout()
    {
        if (TelloCatalogActive)
        {
            CompactWorkspaceNav.Visibility = WorkspaceNav.Visibility = Visibility.Collapsed;
            return;
        }
        bool compact = ActualWidth < 1200;
        if (CompactWorkspaceNav.Visibility == (compact ? Visibility.Visible : Visibility.Collapsed)
            && WorkspaceNav.Visibility == (compact ? Visibility.Collapsed : Visibility.Visible)) return;
        bool transferFocus = compact ? WorkspaceNav.IsKeyboardFocusWithin : CompactWorkspaceNav.IsKeyboardFocusWithin;
        CompactWorkspaceNav.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceNav.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        if (!compact) WorkspaceOverflow.ContextMenu.IsOpen = false;
        Dispatcher.InvokeAsync(() =>
        {
            PlaceWorkspaceNav(false);
            if (!transferFocus) return;
            if (CompactWorkspaceNav.IsVisible) WorkspaceOverflow.Focus();
            else WorkspaceButtons[(int)activeWorkspace].Focus();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private StudioToolbarButton[] WorkspaceButtons => [ProjectsNav, RobotNav, SceneNav, EditorNav, SimulationNav, ReviewNav];

    private void PlaceWorkspaceNav(bool animate)
    {
        if (!IsLoaded) return;
        var buttons = WorkspaceButtons;
        var selected = buttons[(int)activeWorkspace];
        CompactActiveWorkspace.Text = (string)selected.Content;
        AutomationProperties.SetItemStatus(WorkspaceOverflow, $"Active workspace: {selected.Content}");
        foreach (var button in buttons)
        {
            AutomationProperties.SetItemStatus(button, button == selected ? "Active workspace" : "");
            button.SetWorkspaceSelection(button == selected);
        }
        if (!WorkspaceNav.IsVisible || selected.ActualWidth <= 0) return;
        bool alreadyVisible = WorkspaceNavIndicator.IsVisible;
        if (!alreadyVisible)
            WorkspaceNavIndicator.RenderTransform = new TransformGroup
            {
                Children = { workspaceNavScale, workspaceNavOffset }
            };
        var location = selected.TranslatePoint(new Point(), WorkspaceNav);
        int duration = animate && alreadyVisible ? StudioMotion.SelectionMs : 0;
        StudioMotion.Move(workspaceNavScale, ScaleTransform.ScaleXProperty, selected.ActualWidth, duration, navigationSpring);
        StudioMotion.Move(workspaceNavOffset, TranslateTransform.XProperty, location.X, duration, navigationSpring);
        WorkspaceNavIndicator.Visibility = Visibility.Visible;
    }
}
