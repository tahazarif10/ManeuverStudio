using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

internal sealed class ViewportNavigation
{
    // The laboratory floor surface is Z = 0. Clear its rendered overlays by a fraction of a millimeter.
    internal const double GroundClearance = .0002;

    internal static double LimitElevation(double elevation, double targetZ, double distance) =>
        Math.Min(elevation, Math.Asin(Math.Clamp((targetZ - GroundClearance) / distance, -1, 1)) * 180 / Math.PI);

    private Point? previous;
    private Cursor? restingCursor;
    private MouseButton button;
    internal bool SuppressContextMenu { get; set; }
    internal bool Owns(MouseButton value) => IsPending && button == value;
    private static bool CrossedThreshold(Vector delta) =>
        Math.Abs(delta.X) >= SystemParameters.MinimumHorizontalDragDistance ||
        Math.Abs(delta.Y) >= SystemParameters.MinimumVerticalDragDistance;

    internal bool IsClick(FrameworkElement viewport, MouseButtonEventArgs e) =>
        Owns(MouseButton.Left) && !IsDragging && previous is Point start &&
        !CrossedThreshold(e.GetPosition(viewport) - start);
    internal bool IsPending => previous.HasValue;
    internal bool IsDragging { get; private set; }

    internal void Begin(FrameworkElement viewport, MouseButtonEventArgs e)
    {
        if (IsPending || Mouse.Captured is not null) return;
        CancelZoom();
        SuppressContextMenu = false;
        viewport.Focus();
        button = e.ChangedButton;
        previous = e.GetPosition(viewport);
        e.Handled = true;
    }

    internal bool Move(FrameworkElement viewport, MouseEventArgs e, out Vector delta, out bool pan)
    {
        delta = default;
        pan = button == MouseButton.Right;
        if (previous is not Point start) return false;
        if ((pan ? e.RightButton : e.LeftButton) != MouseButtonState.Pressed)
        {
            End(viewport);
            return false;
        }

        Point position = e.GetPosition(viewport);
        delta = position - start;
        if (!IsDragging)
        {
            if (!CrossedThreshold(delta)) return false;
            if (!viewport.CaptureMouse())
            {
                End(viewport);
                return false;
            }
            restingCursor = viewport.Cursor;
            IsDragging = true;
            SuppressContextMenu = pan;
        }

        previous = position;
        viewport.Cursor = pan ? Cursors.SizeAll : Cursors.Hand;
        e.Handled = true;
        return delta.LengthSquared > 0;
    }

    internal void End(FrameworkElement viewport)
    {
        previous = null;
        if (!IsDragging) return;
        IsDragging = false;
        viewport.Cursor = restingCursor;
        restingCursor = null;
        if (viewport.IsMouseCaptured) viewport.ReleaseMouseCapture();
    }

    internal static Vector OrbitAngles(Vector delta, double height, double elevation)
    {
        double degreesPerDip = 180 / Math.Max(1, height);
        return new(-delta.X * degreesPerDip,
            Math.Clamp(elevation - delta.Y * degreesPerDip, -89.99, 89.99) - elevation);
    }

    internal static Vector3D Pan(Vector delta, Vector3D right, Vector3D up, double horizontalSpanPerMeter,
        double width, double distance) =>
        (-delta.X * right + delta.Y * up) * (distance * horizontalSpanPerMeter / width);

    internal static Vector3D ZoomOffset(Point cursor, Vector3D right, Vector3D up, Size viewport,
        double horizontalSpanPerMeter, double distanceChange) =>
        ((cursor.X - viewport.Width / 2) * right + (viewport.Height / 2 - cursor.Y) * up) *
        (distanceChange * horizontalSpanPerMeter / viewport.Width);

    internal static double FitRoom(double yawDegrees, double elevationDegrees, double horizontalTangent, double aspect)
    {
        double yaw = yawDegrees * Math.PI / 180;
        double elevation = elevationDegrees * Math.PI / 180;
        var forward = new Vector3D(Math.Cos(yaw) * Math.Cos(elevation),
            Math.Sin(yaw) * Math.Cos(elevation), Math.Sin(elevation));
        var right = new Vector3D(Math.Sin(yaw), -Math.Cos(yaw), 0);
        var up = Vector3D.CrossProduct(right, forward);
        double distance = 0;
        foreach (double x in new[] { -8d, 8d })
        foreach (double y in new[] { -8d, 8d })
        foreach (double z in new[] { -2.7, 2.7 })
        {
            var corner = new Vector3D(x, y, z);
            double requiredDepth = Math.Max(Math.Abs(Vector3D.DotProduct(corner, right)),
                aspect * Math.Abs(Vector3D.DotProduct(corner, up))) / (.92 * horizontalTangent);
            distance = Math.Max(distance, requiredDepth - Vector3D.DotProduct(corner, forward));
        }
        return distance;
    }

    private long wheelTime, frameTime;
    private int direction;
    private double anchorDepth, displayedDepth, targetDepth;
    private double minZoomDepth, maxZoomDepth;
    private Point3D anchorPlaneCenter;
    private Vector3D lateralRay;
    private Action<Point3D, double>? applyZoom;

    internal void Wheel(Viewport3D viewport, Point cursor, int delta, double pivotDistance,
        Action<Point3D, double> apply)
    {
        if (delta == 0 || viewport.ActualWidth < 1 || viewport.ActualHeight < 1 ||
            viewport.Camera is not PerspectiveCamera camera) return;
        long now = Stopwatch.GetTimestamp();
        if (applyZoom == null || Stopwatch.GetElapsedTime(wheelTime, now).TotalMilliseconds > 240)
        {
            CancelZoom();
            var front = camera.LookDirection;
            front.Normalize();
            var right = Vector3D.CrossProduct(front, camera.UpDirection);
            right.Normalize();
            var up = Vector3D.CrossProduct(right, front);
            lateralRay = ZoomOffset(cursor, right, up, viewport.RenderSize,
                2 * Math.Tan(camera.FieldOfView * Math.PI / 360), 1);
            // WPF's perspective picking ray starts on the near clipping plane.
            var hit = VisualTreeHelper.HitTest(viewport, cursor) as RayMeshGeometry3DHitTestResult;
            anchorDepth = hit == null ? Math.Max(1, pivotDistance) :
                camera.NearPlaneDistance + hit.DistanceToRayOrigin / (front + lateralRay).Length;
            anchorDepth = Math.Clamp(anchorDepth, .05, 95);
            anchorPlaneCenter = camera.Position + front * anchorDepth;
            minZoomDepth = .05;
            maxZoomDepth = 95;
            double rayZ = front.Z + lateralRay.Z;
            if (rayZ != 0)
            {
                double floorDepth = anchorDepth + Math.Max(0, camera.Position.Z - GroundClearance) / rayZ;
                if (rayZ > 0) maxZoomDepth = Math.Min(maxZoomDepth, floorDepth);
                else minZoomDepth = Math.Max(minZoomDepth, floorDepth);
            }
            displayedDepth = targetDepth = anchorDepth;
            applyZoom = apply;
            frameTime = now;
        }
        if (direction != Math.Sign(delta)) targetDepth = displayedDepth;
        direction = Math.Sign(delta);
        wheelTime = now;
        targetDepth = Math.Clamp(targetDepth * Math.Exp(-.16 * delta / 120d), minZoomDepth, maxZoomDepth);
        if (!StudioMotion.Enabled) { UpdateZoom(targetDepth); return; }
        if (!zoomAnimating)
        {
            zoomAnimating = true;
            frameTime = now;
            CompositionTarget.Rendering += AnimateZoom;
        }
    }

    private bool zoomAnimating;

    private void AnimateZoom(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double remaining = Math.Exp(-32 * Stopwatch.GetElapsedTime(frameTime, now).TotalSeconds);
        frameTime = now;
        double logGap = Math.Log(displayedDepth / targetDepth) * remaining;
        if (Math.Abs(logGap) < .00025 || !StudioMotion.Enabled)
        {
            StopZoomAnimation();
            UpdateZoom(targetDepth);
        }
        else UpdateZoom(targetDepth * Math.Exp(logGap));
    }

    private void UpdateZoom(double depth)
    {
        displayedDepth = depth;
        applyZoom?.Invoke(anchorPlaneCenter + lateralRay * (anchorDepth - depth), depth);
    }

    private void StopZoomAnimation()
    {
        if (zoomAnimating) CompositionTarget.Rendering -= AnimateZoom;
        zoomAnimating = false;
    }

    internal void CancelZoom()
    {
        StopZoomAnimation();
        applyZoom = null;
    }
}
