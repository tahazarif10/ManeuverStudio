using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace ManeuverStudio;

public partial class MainWindow
{
    private const string TelloModuleDrag = "ManeuverStudio.TelloModule";
    private Point? libraryDragStart;
    private Border? surfaceDropMarker;
    private sealed record SurfaceChoice(double[] Point, int Axis, int Sign, ExperimentalAnchor? Anchor = null);

    private int DefaultTelloAnchor(bool camera)
    {
        if (camera) return 1;
        var anchors = componentPreview!.ExperimentalAnchors;
        return new[] { 0, 2, 1 }.FirstOrDefault(index => index < anchors.Length && !telloEntries.Any(entry =>
            entry.Mount is { } mount && Math.Abs(mount.PositionM[0] - anchors[index].SurfaceM[0]) < .017));
    }

    private void OpenCategorizedModuleLibrary(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        button.Tag = TelloCatalogChoice.SelectedItem is CatalogSelection { Group: "Cameras" } ? "rgb" : "tof";
        OpenTelloBrowser(button, e);
    }

    private async void ContinueTelloToWorld(object sender, RoutedEventArgs e)
    {
        if (!TelloCatalogActive || componentRequest is not null) return;
        if (draftModule is not null)
        {
            ComponentMessage("Apply or cancel the mount preview before continuing.");
            TelloDraftId.Focus();
            return;
        }
        if (worldPreset is StudioProject.EmptyWorld or StudioProject.LaboratoryWorld)
        {
            if (new WorldSelection(this).ShowDialog() != true) return;
            if (course.Length == 0) worldPreset = StudioProject.LaboratoryWorld;
        }
        await SwitchWorkspace(Workspace.World);
    }

    private SurfaceChoice? PickMountSurface(Point point)
    {
        if (componentPreview is not { } preview || placementProjection is not { } camera
            || Overview.Source is not ImageSource image) return null;
        var bounds = GetImageBounds(image);
        if (bounds.Width < 80 || bounds.Height < 60) return null;
        var origin = Overview.TranslatePoint(bounds.TopLeft, TelloMountOverlay);
        var uv = point - origin;
        if (uv.X < 0 || uv.Y < 0 || uv.X > bounds.Width || uv.Y > bounds.Height) return null;

        var anchor = preview.ExperimentalAnchors
            .Select(candidate => (Anchor: candidate, Hit: ProjectTello(AnchorWorld(candidate))))
            .Where(item => item.Hit is Point hit && (hit - point).Length <= 19)
            .OrderBy(item => (item.Hit!.Value - point).Length)
            .FirstOrDefault().Anchor;

        double u = (uv.X / bounds.Width - .5) * camera.Aspect * camera.Scale;
        double v = (.5 - uv.Y / bounds.Height) * camera.Scale;
        var eye = camera.Eye.Zip(preview.BodyOrigin, (a, b) => a - b).ToArray();
        var direction = camera.Forward.Select((f, i) => f + u * camera.Right[i] + v * camera.Up[i]).ToArray();
        double[] ToLocal(double[] values) => Enumerable.Range(0, 3)
            .Select(j => preview.BodyAxes.Select((row, i) => row[j] * values[i]).Sum()).ToArray();
        var rayOrigin = ToLocal(eye);
        var rayDirection = ToLocal(direction);
        double distance = double.PositiveInfinity;
        SurfaceChoice? nearest = null;
        for (int axis = 0; axis < 3; axis++)
        {
            if (Math.Abs(rayDirection[axis]) < 1e-8) continue;
            int sign = -Math.Sign(rayDirection[axis]);
            double face = preview.ShellCenterM[axis] + sign * preview.ShellHalfM[axis];
            double t = (face - rayOrigin[axis]) / rayDirection[axis];
            if (t <= 0 || t >= distance) continue;
            var hit = rayOrigin.Select((value, i) => value + t * rayDirection[i]).ToArray();
            if (Enumerable.Range(0, 3).Any(i =>
                    Math.Abs(hit[i] - preview.ShellCenterM[i]) > preview.ShellHalfM[i] + 1e-7)) continue;
            nearest = new SurfaceChoice(hit, axis, sign);
            distance = t;
        }
        if (nearest is not { } exposed || exposed is { Axis: 2, Sign: -1 }) return null;
        return exposed.Axis == 2 && anchor is not null
            ? new SurfaceChoice(anchor.SurfaceM, 2, 1, anchor) : exposed;
    }

    private void PlaceDraftOnSurface(SurfaceChoice surface)
    {
        if (componentPreview?.Modules.FirstOrDefault(module => module.Id == draftModule) is not { } module) return;
        loadingDraft = true;
        TelloDraftAnchor.SelectedItem = (TelloDraftAnchor.ItemsSource as ExperimentalAnchor[])?
            .FirstOrDefault(preset => surface.Anchor is not null && preset.SurfaceM == surface.Anchor.SurfaceM);
        SetTelloSurfacePose(surface, module);
        loadingDraft = false;
        TelloDraftChanged(TelloDraftX, new RoutedEventArgs());
    }

    private void SetTelloSurfacePose(SurfaceChoice surface, LocalModule module)
    {
        var position = (double[])surface.Point.Clone();
        position[surface.Axis] += surface.Sign * module.DepthM / 2;
        double[] angles = surface.Axis switch
        {
            // On vertical faces keep camera image up aligned with body +Z.
            0 when module.Id == SensorMount.CameraId => [-90, 0, surface.Sign > 0 ? -90 : 90],
            1 when module.Id == SensorMount.CameraId => [-90, 0, surface.Sign > 0 ? 0 : 180],
            0 => [0, surface.Sign * 90, 0],
            1 => [-surface.Sign * 90, 0, 0],
            _ => [0, 0, module.Id == SensorMount.Id ? 90 : 0],
        };
        SetTelloDraftPose(position, angles);
    }

    private void TelloLibraryPointerDown(object sender, MouseButtonEventArgs e)
    {
        libraryDragStart = libraryBrowser ? e.GetPosition(TelloBrowserRows) : null;
    }

    private void TelloLibraryPointerMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || libraryDragStart is not Point start || !libraryBrowser
            || TelloBrowserRows.SelectedItem is not CatalogSelection { Module: { } module } item
            || !libraryIds.Contains(item.Id) || MountRestriction(item) is not null) return;
        Vector delta = e.GetPosition(TelloBrowserRows) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        libraryDragStart = null;
        CloseTelloBrowser(sender, e);
        try { DragDrop.DoDragDrop(OverviewViewport, new DataObject(TelloModuleDrag, module.Id), DragDropEffects.Copy); }
        finally { ClearTelloDropMarker(); }
    }

    private LocalModule? TelloDragModule(DragEventArgs e) =>
        TelloCatalogActive && componentPreview is { } preview && e.Data.GetDataPresent(TelloModuleDrag)
            && e.Data.GetData(TelloModuleDrag) is string id
            ? preview.Modules.FirstOrDefault(module => module.Id == id && libraryIds.Contains(id))
            : null;

    private bool HandleTelloModuleDrag(DragEventArgs e, bool drop)
    {
        if (!e.Data.GetDataPresent(TelloModuleDrag)) return false;
        var module = TelloDragModule(e);
        var point = e.GetPosition(TelloMountOverlay);
        var surface = module is null ? null : PickMountSurface(point);
        bool ready = module is not null && surface is not null &&
            MountRestriction(new CatalogSelection(module.Id, module.Name, Module: module)) is null;
        e.Handled = true;
        e.Effects = ready ? DragDropEffects.Copy : DragDropEffects.None;
        if (!ready || drop) ClearTelloDropMarker();
        if (!ready || module is null || surface is null) return true;
        if (drop)
        {
            OpenTelloDraft(module.Id, null);
            PlaceDraftOnSurface(surface);
        }
        else if (ProjectTello(AnchorWorld(new ExperimentalAnchor("", surface.Point))) is Point projected)
        {
            if (surfaceDropMarker is null)
            {
                surfaceDropMarker = new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(9),
                    BorderBrush = (Brush)FindResource("WorkspaceRobot"), BorderThickness = new Thickness(2) };
                TelloFeedbackOverlay.Children.Add(surfaceDropMarker);
            }
            Canvas.SetLeft(surfaceDropMarker, projected.X - 9);
            Canvas.SetTop(surfaceDropMarker, projected.Y - 9);
        }
        return true;
    }

    private void ClearTelloDropMarker()
    {
        if (surfaceDropMarker is null) return;
        TelloFeedbackOverlay.Children.Remove(surfaceDropMarker);
        surfaceDropMarker = null;
    }
}
