using System.Diagnostics;
using System.Text.Json;

namespace ManeuverStudio;

internal enum Workspace { Projects, Robot, World, Programming, Simulation, FlightReview }
internal enum NavigationDecision { Ignore, ReviewUnavailable, NeedsProject, Busy, Open, OpenEditor, ChangeScene }

internal readonly record struct WorkspaceContribution(bool Editor = false, bool SuspendFeed = false,
    bool RequiresMission = true, bool Available = true)
{
    internal static WorkspaceContribution For(Workspace workspace) => workspace switch
    {
        Workspace.Projects => new(SuspendFeed: true, RequiresMission: false),
        Workspace.Robot or Workspace.World => new(Editor: true),
        Workspace.Programming => new(SuspendFeed: true),
        Workspace.Simulation => new(RequiresMission: true),
        Workspace.FlightReview => new(SuspendFeed: true, Available: false),
        _ => throw new ArgumentOutOfRangeException(nameof(workspace))
    };
}

internal sealed record RobotEditorContribution(string ModelId, bool SeparateScene,
    Action<ProcessStartInfo> ConfigurePreview, Action<JsonElement> ReadPreview, Action Close,
    Action<JsonElement>? ReadPlacement = null);

internal sealed class WorkspaceNavigation(params RobotEditorContribution[] editors)
{
    private readonly Dictionary<string, RobotEditorContribution> contributions =
        editors.ToDictionary(editor => editor.ModelId, StringComparer.Ordinal);

    internal Workspace Active { get; private set; }
    internal Workspace ReturnFromProjects { get; private set; } = Workspace.Programming;
    internal Workspace ReturnFromScene { get; private set; } = Workspace.Programming;
    internal WorkspaceContribution Current => WorkspaceContribution.For(Active);
    internal bool Editing => Current.Editor;
    internal bool Transitioning { get; private set; }
    internal RobotEditorContribution? Editor { get; private set; }
    internal RobotEditorContribution? ActiveEditor => Active == Workspace.Robot ? Editor : null;

    internal void SelectRobot(string modelId)
    {
        var next = contributions.GetValueOrDefault(modelId);
        if (next == Editor) return;
        Editor?.Close();
        Editor = next;
    }

    internal NavigationDecision Begin(Workspace target, bool hasRoot, bool hasMission, bool busy, bool sceneOpen)
    {
        var destination = WorkspaceContribution.For(target);
        if (!destination.Available) return NavigationDecision.ReviewUnavailable;
        if (Transitioning || !hasRoot) return NavigationDecision.Ignore;
        if (destination.RequiresMission && !hasMission) return NavigationDecision.NeedsProject;
        bool edit = destination.Editor;
        if (edit && busy) return NavigationDecision.Busy;
        if (target == Active && (!edit || sceneOpen)) return NavigationDecision.Ignore;
        Transitioning = true;
        if (!edit) return NavigationDecision.Open;
        return target != Active && Editor?.SeparateScene == true
            ? NavigationDecision.ChangeScene : NavigationDecision.OpenEditor;
    }

    internal void End() => Transitioning = false;

    internal void Select(Workspace target)
    {
        if (target == Workspace.Projects && Active != target) ReturnFromProjects = Active;
        if (WorkspaceContribution.For(target).Editor && !Editing) ReturnFromScene = Active;
        Active = target;
    }
}
