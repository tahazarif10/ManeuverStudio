using System.Text.Json;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ManeuverStudio;

public partial class MainWindow
{
    internal static void CheckLayout(string output)
    {
        Environment.SetEnvironmentVariable("MANEUVER_STUDIO_DATA", Path.Combine(output, "workspace-data"));
        Environment.SetEnvironmentVariable("PYTHONPATH", null);
        var app = new App();
        app.InitializeComponent();
        var window = new MainWindow();
        window.MeasureWorkspaces(output);
        var registry = StudioRobotRegistry.Load(Directory.GetCurrentDirectory());
        window.CheckHandlers();
        window.CheckFrameFeeds();
        window.CheckExecution(registry);
        CheckNavigation();
        CheckMounts(output, registry);
        CheckTrust(output);
    }

    private void MeasureWorkspaces(string output)
    {
        var root = (FrameworkElement)Content;
        using var log = new StreamWriter(Path.Combine(output, "layout.txt"));
        foreach (int width in new[] { 1440, 1024 })
        foreach (Workspace target in Enum.GetValues<Workspace>())
        {
            if (target == Workspace.FlightReview) ShowWorkspaceReview();
            else SetWorkspace(target);
            if (activeWorkspace != target || IsVisible) throw new Exception("Unexpected workspace");
            var size = new Size(width, 850);
            root.Measure(size);
            root.Arrange(new Rect(size));
            root.UpdateLayout();
            log.Write($"{width} {target}");
            foreach (FrameworkElement child in new FrameworkElement[] { WorkspaceBody, LauncherPanel,
                Laboratory, FlightShell, FlightReviewHost, Editor, ProjectMenu, RobotMenuHost, WorkspaceNav })
                log.Write($" {child.Name}={child.Visibility}/{child.ActualWidth:F1}/{child.ActualHeight:F1}");
            log.WriteLine();
            if (target == Workspace.FlightReview && FlightReviewHost.Content is not ReplayWindow)
                throw new Exception("Missing review host");
        }
        Console.WriteLine("PASS six offscreen workspace layouts at two widths");
    }
    private void CheckHandlers()
    {
        // Inspect routed subscriptions without raising clicks or opening dialogs.
        static int Count(UIElement control, RoutedEvent key, string method)
        {
            var store = typeof(UIElement).GetProperty("EventHandlersStore",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(control)!;
            var handlers = (RoutedEventHandlerInfo[]?)store.GetType().GetMethod("GetRoutedEventHandlers")!
                .Invoke(store, [key]);
            return handlers?.Count(info => info.Handler.Method.Name == method) ?? 0;
        }
        SetWorkspace(Workspace.Robot);
        for (int i = 0; i < 3; i++)
        {
            DisplayRobotComposition(true);
            DisplayRobotComposition(true);
            Require(Count(OverviewViewport, PreviewMouseDownEvent, nameof(RobotDown)) == 1, "robot input duplicate");
            DisplayRobotComposition(false);
            Require(Count(OverviewViewport, PreviewMouseDownEvent, nameof(RobotDown)) == 0, "robot input leak");
        }
        Require(Count(ReviewNav, Button.ClickEvent, nameof(NavigateWorkspace)) == 1 &&
            Count(ApplyTelloDraft, Button.ClickEvent, nameof(CommitTelloDraft)) == 1 &&
            Count(ExecutionModeChoice, ComboBox.SelectionChangedEvent, nameof(ExecutionModeChanged)) == 1 &&
            Count(TelloCatalogChoice, ListBox.SelectionChangedEvent, nameof(TelloCatalogSelection)) == 1, "duplicate commands");
        Console.WriteLine("PASS routed event subscriptions");
    }
    private static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidDataException(name);
    }

    private static void CheckNavigation()
    {
        var label = new TextBlock();
        int calls = 0, closes = 0;
        var alternate = new RobotEditorContribution("fixture", false, start => start.ArgumentList.Add("preview"),
            frame => { calls++; label.Text = frame.GetProperty("label").GetString(); },
            () => closes++);
        var nav = new WorkspaceNavigation(alternate);
        nav.Select(Workspace.Programming);
        nav.SelectRobot("fixture");
        Require(nav.Begin(Workspace.Robot, true, true, true, false) == NavigationDecision.Busy, "busy editor");
        Require(nav.Begin(Workspace.Robot, true, false, false, false) == NavigationDecision.NeedsProject, "mission gate");
        Require(nav.Begin(Workspace.FlightReview, true, true, false, false) == NavigationDecision.ReviewUnavailable, "review gate");
        Require(nav.Begin(Workspace.Robot, true, true, false, false) == NavigationDecision.OpenEditor, "alternate editor");
        Require(nav.Begin(Workspace.World, true, true, false, false) == NavigationDecision.Ignore, "overlapping navigation");
        nav.Select(Workspace.Robot);
        nav.End();
        nav.SelectRobot("fixture");
        var start = new System.Diagnostics.ProcessStartInfo();
        nav.ActiveEditor!.ConfigurePreview(start);
        Require(start.ArgumentList.Single() == "preview", "editor configuration");
        nav.ActiveEditor.ReadPreview(JsonSerializer.SerializeToElement(new { label = "fixture" }));
        nav.Select(Workspace.World);
        Require(nav.ActiveEditor == null && nav.ReturnFromScene == Workspace.Programming, "scene selection");
        nav.Select(Workspace.Projects);
        Require(nav.ReturnFromProjects == Workspace.World, "project return");
        nav.SelectRobot("quadrotor");
        nav.Select(Workspace.Robot);
        Require(nav.ActiveEditor == null && calls == 1 && closes == 1 && label.Text == "fixture", "editor isolation");
        Console.WriteLine("PASS navigation and alternate editor");
    }

    private void CheckExecution(StudioRobotRegistry registry)
    {
        foreach (var model in registry.Models)
        {
            DisplayRobotModel(model);
            for (int index = 0; index < 4; index++)
            {
                var execution = ExecutionSelection.Read(index, true, true);
                DisplayExecution(execution);
                Require(ReadExecution() == execution && ExecutionModeChoice.SelectedIndex == index, "execution round trip");
                Require(NativeExecutionOption.IsEnabled == model.SupportsController(ControllerIds.NativeSil1)
                    && TelloSdkExecutionOption.IsEnabled == model.SupportsController(ControllerIds.TelloSdk), "option visibility");
                Require(ExecutionSelection.SourceError(execution, index == 1 ? "example.cpp" : "example.py") == null
                    && ExecutionSelection.SourceError(execution, "example.txt") != null, "source validation");
            }
        }
        Console.WriteLine("PASS WPF execution selection");
    }

    private static void CheckMounts(string output, StudioRobotRegistry registry)
    {
        var editor = new TelloEditor();
        var stock = StudioTelloConfiguration.Stock("creative");
        editor.Load(stock);
        editor.BeginDraft(SensorMount.Id, null);
        Require(!editor.CanUseId("reserved", ["reserved"], []) && !editor.CanUseId("used", [], ["used"])
            && editor.CanUseId("probe", [], []), "mount identifiers");
        int revision = editor.Revise();
        var mount = editor.Place([12, -5, 20, 0, 0, 90], "probe", 5);
        Require(mount.PositionM.SequenceEqual(new[] { .012, -.005, .020 }) &&
            Math.Abs(mount.OrientationWxyz[3] - Math.Sqrt(.5)) < 1e-12, "placement units");
        Require(!editor.Validate(revision - 1, "stale") && editor.Validate(revision, null), "placement revision");
        var proposal = editor.Install(mount);
        var packet = JsonSerializer.SerializeToElement(editor.Request(proposal, "module", null, mount));
        Require(packet.GetProperty("placement").GetProperty("sensor_id").GetString() == "probe"
            && editor.Configuration == stock, "pending installation");
        Require(editor.Accept(proposal, true, null) == "sensor:probe", "selection");
        editor.BeginDraft(SensorMount.Id, mount);
        Require(editor.CanUseId("probe", [], ["probe"]), "editing existing mount");
        var updated = editor.Install(mount with { SampleRateHz = 2 });
        Require(updated.ExperimentalAttachments!.Length == 1, "replace mount");
        editor.Accept(updated, true, null);
        var path = Path.Combine(output, "mount.maneuver.json");
        StudioProject.Save(path, Path.GetFullPath("missions/landing.py"), new StudioScenario([0,0], null),
            [], registry.Get(StudioTelloConfiguration.Tello), telloComponents: updated);
        var reopened = StudioProject.Load(path, registry).TelloComponents!;
        Require(reopened.ExperimentalAttachments!.Single().GetProperty("sample_rate_hz").GetInt32() == 2, "mount persistence");
        editor.Accept(editor.ForMode("realistic"), true, null);
        Require(editor.ForMode("creative") == updated, "mode draft");
        editor.Load(reopened);
        var removed = editor.Remove(mount);
        Require(!removed.HasAttachments && editor.Accept(removed, true, null) == "new-tof-mount", "removal");
        editor.Load(stock with { Installations = [new("slot", "part")] });
        Require(!editor.Restore("slot").HasAttachments, "restore slot");
        Console.WriteLine("PASS Tello editor and mount persistence");
    }

    private static void CheckTrust(string output)
    {
        var root = Directory.CreateDirectory(Path.Combine(output, "trust-" + Guid.NewGuid().ToString("N"))).FullName;
        Directory.CreateDirectory(Path.Combine(root, "simulation"));
        var source = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "project")).FullName, "controller.py");
        var python = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "runtime")).FullName, "python.exe");
        var projectPath = Path.ChangeExtension(source, ".maneuver.json");
        File.WriteAllText(source, "pass");
        File.WriteAllText(projectPath, "{}");
        File.WriteAllText(python, "fixture");
        var approval = new Approval(projectPath, source, python, python, root, null, null, null);
        var original = approval.Fingerprint(default);
        Require(!approval.Reuse(original, false, out _), "unapproved");
        approval.Store(original);
        Require(approval.Reuse(original, false, out _), "approval");
        File.AppendAllText(source, "\n# changed");
        var changed = approval.Fingerprint(default);
        Require(!approval.Reuse(changed, false, out bool cleared) && cleared && !File.Exists(approval.FileName), "invalidation");
        approval.Store(changed);
        Require(!approval.Reuse(changed, true, out cleared) && cleared && !File.Exists(approval.FileName), "revocation");
        Console.WriteLine("PASS local approval, invalidation and revocation");
    }
}
