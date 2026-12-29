using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class MainWindow
{
    private readonly ViewportNavigation robotDrag = new();
    private static readonly double RobotZoomStep = -Math.Log(.88);
    private long robotWheelTime, robotFrameTime;
    private int robotWheelDirection, robotZoomTransition;
    private double robotZoomTarget, robotAnchorDistance, robotDisplayedDepth, robotMinDepth, robotMaxDepth;
    private CameraView robotZoomStart;
    private Vector3D robotRayOffset, robotPivotOffset;
    private Rect robotZoomBounds;
    private ModelVisual3D? robotPickMesh;

    private void BindRobotNavigation(bool enable)
    {
        var host = OverviewViewport;
        if (enable)
        {
            host.PreviewMouseDown += RobotDown;
            host.PreviewMouseMove += RobotMove;
            host.PreviewMouseUp += RobotUp;
            host.PreviewMouseWheel += RobotWheel;
            host.MouseLeave += RobotLeave;
            host.LostMouseCapture += RobotCancel;
            host.PreviewKeyDown += RobotEscape;
            Deactivated += RobotCancel;
        }
        else
        {
            RobotCancel(this, EventArgs.Empty);
            host.PreviewMouseDown -= RobotDown;
            host.PreviewMouseMove -= RobotMove;
            host.PreviewMouseUp -= RobotUp;
            host.PreviewMouseWheel -= RobotWheel;
            host.MouseLeave -= RobotLeave;
            host.LostMouseCapture -= RobotCancel;
            host.PreviewKeyDown -= RobotEscape;
            Deactivated -= RobotCancel;
        }
    }

    private void RobotCancel(object? sender, EventArgs e)
    {
        CompositionTarget.Rendering -= AnimateRobotZoom;
        robotWheelDirection = 0;
        robotDrag.End(OverviewViewport);
    }

    private void RobotLeave(object sender, MouseEventArgs e)
    {
        if (!robotDrag.IsDragging) robotDrag.End(OverviewViewport);
    }

    private void RobotEscape(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && robotDrag.IsPending)
        {
            RobotCancel(sender, e);
            e.Handled = true;
        }
    }

    private void RobotDown(object sender, MouseButtonEventArgs e)
    {
        if (objectDrag || e.OriginalSource is DependencyObject source && IsViewportControl(source)) return;
        e.Handled = true;
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right) || robotDrag.IsPending ||
            overviewUpdates is null || Overview.Source is null || Mouse.Captured != null) return;
        RobotCancel(sender, e);
        ++cameraTransition;
        robotDrag.Begin(OverviewViewport, e);
    }

    private void RobotUp(object sender, MouseButtonEventArgs e)
    {
        if (!robotDrag.Owns(e.ChangedButton)) return;
        bool pick = robotDrag.IsClick(OverviewViewport, e);
        robotDrag.End(OverviewViewport);
        if (pick && TelloCatalogActive) PickTelloComponent(e.GetPosition(TelloMountOverlay));
        e.Handled = true;
    }

    private void PanRobot(Vector3D offset)
    {
        // Match the worker's preview pan limits.
        overviewView = overviewView with
        {
            PanX = Math.Clamp(overviewView.PanX + offset.X, -12, 12),
            PanY = Math.Clamp(overviewView.PanY + offset.Y, -12, 12),
            PanZ = Math.Clamp(overviewView.PanZ + offset.Z, -12, 12)
        };
    }

    private void RobotMove(object sender, MouseEventArgs e)
    {
        if (!robotDrag.Move(OverviewViewport, e, out var delta, out bool pan) ||
            placementProjection is not { Distance: double depth } p || Overview.Source is not ImageSource image) return;
        var bounds = GetImageBounds(image);
        if (bounds.Width < 1 || bounds.Height < 1) return;
        if (pan)
        {
            PanRobot(ViewportNavigation.Pan(delta, ToVector(p.Right), ToVector(p.Up),
                p.Scale * p.Aspect, bounds.Width, depth));
        }
        else
        {
            double elevation = baseOrbitElevation + overviewView.Elevation;
            var angles = ViewportNavigation.OrbitAngles(delta, bounds.Height, elevation);
            // The robot studio allows underside inspection and limits elevation to ±85°.
            overviewView = overviewView with
            {
                Azimuth = overviewView.Azimuth + angles.X,
                Elevation = Math.Clamp(elevation + angles.Y, -85, 85) - baseOrbitElevation
            };
        }
        SendOverview();
    }

    private double RobotAnchorDepth(PlacementProjection camera, Vector3D ray, double distance)
    {
        if (componentPreview is not { } body) return distance;
        if (robotPickMesh == null)
        {
            var group = new Model3DGroup();
            foreach (var part in TelloProductVisual.Parts.Value.Values) group.Children.Add(part);
            group.Freeze();
            robotPickMesh = new ModelVisual3D { Content = group };
        }

        // BodyAxes maps local to world. Its transpose maps the picking ray back.
        var axes = body.BodyAxes;
        Vector3D Local(Vector3D v) =>
            v.X * ToVector(axes[0]) + v.Y * ToVector(axes[1]) + v.Z * ToVector(axes[2]);
        var origin = Local(ToVector(camera.Eye) - ToVector(body.BodyOrigin));
        var direction = Local(ray);
        double depth = double.PositiveInfinity;
        VisualTreeHelper.HitTest(robotPickMesh, null, result =>
        {
            if (result is not RayMeshGeometry3DHitTestResult hit) return HitTestResultBehavior.Continue;
            depth = hit.DistanceToRayOrigin / direction.Length;
            return HitTestResultBehavior.Stop;
        }, new RayHitTestParameters((Point3D)origin, direction));
        // Installed modules use body-local primitives rather than the stock mesh.
        foreach (var entry in telloEntries)
        {
            if (entry.Mount is not { } mount || entry.Module is not { } module) continue;
            var q = mount.OrientationWxyz;
            var inverse = Matrix3D.Identity;
            inverse.Rotate(new Quaternion(-q[1], -q[2], -q[3], q[0]));
            var eye = inverse.Transform(origin - ToVector(mount.PositionM));
            var localRay = inverse.Transform(direction);
            foreach (var part in module.Visual)
                depth = Math.Min(depth, ModuleDepth(eye - ToVector(part.CenterM), localRay, part));
        }
        return Math.Clamp(double.IsInfinity(depth) ? Math.Max(1, distance) : depth, .05, 95);
    }

    private static double ModuleDepth(Vector3D eye, Vector3D ray, ModuleVisual part)
    {
        double near = 0, far = double.PositiveInfinity;
        bool Slab(double p, double v, double half)
        {
            if (Math.Abs(v) < 1e-12) return Math.Abs(p) <= half;
            double center = -p / v, radius = half / Math.Abs(v);
            near = Math.Max(near, center - radius);
            far = Math.Min(far, center + radius);
            return near <= far;
        }
        var size = part.HalfSizeM;
        if (!Slab(eye.Z, ray.Z, size[^1])) return double.PositiveInfinity;
        if (part.Shape == "box")
            return Slab(eye.X, ray.X, size[0]) && Slab(eye.Y, ray.Y, size[1]) ? near : double.PositiveInfinity;
        if (part.Shape != "cylinder") return double.PositiveInfinity;
        double a = ray.X * ray.X + ray.Y * ray.Y;
        double b = eye.X * ray.X + eye.Y * ray.Y;
        double c = eye.X * eye.X + eye.Y * eye.Y - size[0] * size[0];
        if (a < 1e-12) return c <= 0 ? near : double.PositiveInfinity;
        double disc = b * b - a * c;
        return disc >= 0 && Slab(b, a, Math.Sqrt(disc)) ? near : double.PositiveInfinity;
    }

    private void RobotWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsViewportControl(source)) return;
        e.Handled = true;
        if (e.Delta == 0 || objectDrag || robotDrag.IsDragging || overviewUpdates is null ||
            placementProjection is not { Distance: double depth } p || Overview.Source is not ImageSource image) return;
        var bounds = GetImageBounds(image);
        var cursor = e.GetPosition(Overview);
        if (bounds.Width < 1 || bounds.Height < 1 || !bounds.Contains(cursor)) return;

        long now = Stopwatch.GetTimestamp();
        if (robotWheelDirection == 0 || robotZoomTransition != cameraTransition || bounds != robotZoomBounds ||
            Stopwatch.GetElapsedTime(robotWheelTime, now).TotalMilliseconds > 240)
        {
            robotZoomTransition = ++cameraTransition;
            robotZoomBounds = bounds;
            robotRayOffset = ViewportNavigation.ZoomOffset(new(cursor.X - bounds.X, cursor.Y - bounds.Y),
                ToVector(p.Right), ToVector(p.Up), bounds.Size, p.Scale * p.Aspect, 1);
            var forward = ToVector(p.Forward);
            var ray = forward + robotRayOffset;
            robotAnchorDistance = RobotAnchorDepth(p, ray, depth);
            robotDisplayedDepth = robotZoomTarget = robotAnchorDistance;
            robotPivotOffset = forward * (robotAnchorDistance - depth);
            // Rebase the worker's logarithmic zoom on the hit plane without moving the eye.
            robotZoomStart = overviewView with { Zoom = overviewView.Zoom + Math.Log(depth / robotAnchorDistance) / RobotZoomStep };
            robotMinDepth = Math.Max(.05, depth * Math.Pow(.88, 16 - overviewView.Zoom));
            robotMaxDepth = Math.Min(95, depth * Math.Pow(.88, -12 - overviewView.Zoom));
            if (ray.Z != 0)
            {
                double floor = robotAnchorDistance + Math.Max(0, p.Eye[2] - ViewportNavigation.GroundClearance) / ray.Z;
                if (ray.Z > 0) robotMaxDepth = Math.Clamp(floor, robotMinDepth, robotMaxDepth);
                else robotMinDepth = Math.Clamp(floor, robotMinDepth, robotMaxDepth);
            }
            robotFrameTime = now;
        }
        if (robotWheelDirection != Math.Sign(e.Delta)) robotZoomTarget = robotDisplayedDepth;
        robotWheelDirection = Math.Sign(e.Delta);
        robotWheelTime = now;
        robotZoomTarget = Math.Clamp(robotZoomTarget * Math.Exp(-.16 * e.Delta / 120d), robotMinDepth, robotMaxDepth);
        if (robotFrameTime == 0) robotFrameTime = now;
        CompositionTarget.Rendering -= AnimateRobotZoom;
        if (StudioMotion.Enabled) CompositionTarget.Rendering += AnimateRobotZoom;
        else AnimateRobotZoom(null, EventArgs.Empty);
    }

    private void AnimateRobotZoom(object? sender, EventArgs e)
    {
        if (robotZoomTransition != cameraTransition)
        {
            CompositionTarget.Rendering -= AnimateRobotZoom;
            return;
        }
        long now = Stopwatch.GetTimestamp();
        double gap = Math.Log(robotDisplayedDepth / robotZoomTarget) * Math.Exp(-32 * Stopwatch.GetElapsedTime(robotFrameTime, now).TotalSeconds);
        robotFrameTime = now;
        if (Math.Abs(gap) < .00025 || !StudioMotion.Enabled)
        {
            CompositionTarget.Rendering -= AnimateRobotZoom;
            robotFrameTime = 0;
            gap = 0;
        }
        robotDisplayedDepth = robotZoomTarget * Math.Exp(gap);
        double zoom = Math.Clamp(robotZoomStart.Zoom + Math.Log(robotAnchorDistance / robotDisplayedDepth) / RobotZoomStep, -12, 16);
        overviewView = robotZoomStart with { Zoom = zoom };
        PanRobot(robotPivotOffset + robotRayOffset * (robotAnchorDistance - robotDisplayedDepth));
        SendOverview();
    }
}
