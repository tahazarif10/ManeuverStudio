using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class MainWindow
{
    private const string CoursePartFormat = "ManeuverStudio.CoursePart";
    private Point partDragStart;
    private bool partDragActive;
    private string? clickPlacementKind;
    private const string WorldGestureHint =
        "Drag to move   ·   Shift + drag for height   ·   Alt + drag to rotate   ·   Scroll to zoom";

    private void StartClickPlacement(string kind)
    {
        if (partDragActive || !CanEditHierarchy || !ConfirmPropertyDraft()) return;
        clickPlacementKind = kind;
        HoverOutline.Points.Clear();
        HidePlacementGhost();
        WorldViewportHint.Text = $"Place {kind} · Click the floor or press Enter to place at the center · Esc to cancel";
        if (compactHierarchyOpen)
        {
            compactHierarchyOpen = false;
            SetCompactHierarchyVisibility();
        }
        OverviewViewport.Focus();
    }

    private void CancelClickPlacement()
    {
        if (clickPlacementKind is null) return;
        clickPlacementKind = null;
        HidePlacementGhost();
        WorldViewportHint.Text = WorldGestureHint;
    }

    private void UpdateClickPlacement(MouseEventArgs e)
    {
        if (clickPlacementKind is not { } kind || !CanEditHierarchy ||
            ImagePoint(e) is not { } point || !ShowPlacementWireframe(kind, point))
            HidePlacementGhost();
    }

    private void PlaceArmedPart(double[]? point, Point position)
    {
        if (clickPlacementKind is not { } kind || !CanEditHierarchy || !ConfirmPropertyDraft()) return;
        if (point is null || !TryPlacePart(kind, point, position))
        {
            HidePlacementGhost();
            WorldViewportHint.Text = $"Place {kind} · Choose a point over the floor · Esc to cancel";
            return;
        }
        CancelClickPlacement();
    }

    private bool TryPlacePart(string kind, double[] point, Point position)
    {
        if (!ShowPlacementWireframe(kind, point)) return false;
        HidePlacementGhost();
        BeginCourseChange();
        pendingDropPulse = position;
        SendViewportCommand(new { command = "drop", kind, point });
        return true;
    }
    private Point? pendingDropPulse;
    private PlacementProjection? placementProjection;
    private sealed record PlacementProjection(double[] Eye, double[] Forward, double[] Up, double[] Right, double Scale, double Aspect, double? Distance = null,
        double GridSpacing = 0, double[]? ObserverRobot = null, double[]? ObserverGate = null, int ObserverGateIndex = -1,
        double FloorWidth = 0, double FloorDepth = 0);
    private static readonly Brush GateOutline = new SolidColorBrush(Color.FromRgb(109, 229, 230));
    private static readonly Brush GateFill = new SolidColorBrush(Color.FromArgb(38, 109, 229, 230));
    private static readonly Brush ObstacleFill = new SolidColorBrush(Color.FromArgb(40, 255, 197, 120));

    private static DoubleAnimation Animate(double from, double to, int milliseconds) =>
        new(from, to, TimeSpan.FromMilliseconds(StudioMotion.Enabled ? milliseconds : 0))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

    private void PartMouseDown(object sender, MouseButtonEventArgs e)
    {
        partDragStart = e.GetPosition(this);
    }

    private void PartMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not Button { IsPressed: true, Tag: string kind } card ||
            e.LeftButton != MouseButtonState.Pressed || !CourseTools.IsEnabled || partDragActive)
            return;
        var distance = e.GetPosition(this) - partDragStart;
        if (Math.Abs(distance.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(distance.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        CancelClickPlacement();
        partDragActive = true;
        try
        {
            card.ReleaseMouseCapture();
            DragDrop.DoDragDrop(card, new DataObject(CoursePartFormat, kind), DragDropEffects.Copy);
        }
        finally
        {
            HidePlacementGhost();
            partDragActive = false;
        }
        e.Handled = true;
    }

    private string? DropKind(DragEventArgs e)
    {
        if (!partDragActive || overviewUpdates is null || !CourseTools.IsEnabled ||
            !e.Data.GetDataPresent(CoursePartFormat))
            return null;
        var kind = e.Data.GetData(CoursePartFormat) as string;
        return kind is "gate" or "obstacle" ? kind : null;
    }

    private void PartDragOver(object sender, DragEventArgs e)
    {
        if (HandleTelloModuleDrag(e, drop: false)) return;
        var kind = DropKind(e);
        if (kind is not null && PointOnImage(e) is { } uv && ShowPlacementWireframe(kind, uv))
        {
            var position = e.GetPosition(PlacementOverlay);
            Canvas.SetLeft(PlacementGhost, position.X + 12);
            Canvas.SetTop(PlacementGhost, position.Y - 34);
            Canvas.SetLeft(PlacementReticle, position.X - PlacementReticle.Width / 2);
            Canvas.SetTop(PlacementReticle, position.Y - PlacementReticle.Height / 2);
            PlacementReticle.Visibility = Visibility.Visible;
            if (PlacementGhost.Visibility != Visibility.Visible)
            {
                PlacementLabel.Text = kind == "gate" ? "Place gate" : "Place obstacle";
                PlacementIcon.Data = Geometry.Parse(kind == "gate"
                    ? "M1,1 L14,1 14,17 1,17 Z M4,4 L11,4 11,14 4,14 Z"
                    : "M1,5 L8,1 15,5 15,13 8,17 1,13 Z M1,5 L8,9 15,5 M8,9 L8,17");
                PlacementGhost.Visibility = Visibility.Visible;
                PlacementGhost.BeginAnimation(OpacityProperty, Animate(0, 1, 125));
                ((ScaleTransform)PlacementGhost.RenderTransform).BeginAnimation(ScaleTransform.ScaleXProperty, Animate(.85, 1, 160));
            }
            e.Effects = DragDropEffects.Copy;
        }
        else
        {
            HidePlacementGhost();
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void PartDragLeave(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(TelloModuleDrag)) ClearTelloDropMarker();
        else HidePlacementGhost();
    }

    private void PartDrop(object sender, DragEventArgs e)
    {
        if (HandleTelloModuleDrag(e, drop: true)) return;
        var kind = DropKind(e);
        var point = PointOnImage(e);
        HidePlacementGhost();
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        if (kind is not null && point is not null && TryPlacePart(kind, point, e.GetPosition(PlacementOverlay)))
            e.Effects = DragDropEffects.Copy;
    }

    private void PlayPlacementPulse(Point position)
    {
        Canvas.SetLeft(PlacementPulse, position.X - PlacementPulse.Width / 2);
        Canvas.SetTop(PlacementPulse, position.Y - PlacementPulse.Height / 2);
        PlacementPulse.Visibility = Visibility.Visible;
        var scale = (ScaleTransform)PlacementPulse.RenderTransform;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, Animate(.35, 2.4, 420));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Animate(.35, 2.4, 420));
        var fade = Animate(1, 0, 420);
        fade.Completed += (_, _) => PlacementPulse.Visibility = Visibility.Collapsed;
        PlacementPulse.BeginAnimation(OpacityProperty, fade);
    }

    private double[]? PointOnImage(DragEventArgs e) =>
        ImageCoordinates(e.GetPosition(Overview)) is { } uv && uv[0] is >= 0 and <= 1 && uv[1] is >= 0 and <= 1
            ? uv : null;

    private void HidePlacementGhost()
    {
        PlacementGhost.Visibility = Visibility.Collapsed;
        PlacementReticle.Visibility = Visibility.Collapsed;
        PlacementWireframe.Visibility = Visibility.Collapsed;
    }

    private bool ShowPlacementWireframe(string kind, double[] uv)
    {
        if (uv[0] is < 0 or > 1 || uv[1] is < 0 or > 1 ||
            placementProjection is not { } projection || Overview.Source is not BitmapSource source)
            return false;
        static Vector3D Vector(double[] values) => new(values[0], values[1], values[2]);
        var eye = (Point3D)Vector(projection.Eye);
        var forward = Vector(projection.Forward);
        var up = Vector(projection.Up);
        var right = Vector(projection.Right);
        var ray = forward + projection.Scale * ((uv[0] - .5) * projection.Aspect * right + (.5 - uv[1]) * up);
        var distance = -eye.Z / ray.Z;
        if (Math.Abs(ray.Z) < .04 || distance is <= 0 or >= 45)
            return false;
        var floor = eye + ray * distance;
        var bounds = GetImageBounds(source);
        var origin = Overview.TranslatePoint(bounds.TopLeft, PlacementOverlay);

        Point Project(Point3D world)
        {
            var delta = world - eye;
            var depth = Math.Max(.05, Vector3D.DotProduct(delta, forward));
            var u = .5 + Vector3D.DotProduct(delta, right) / (depth * projection.Scale * projection.Aspect);
            var v = .5 - Vector3D.DotProduct(delta, up) / (depth * projection.Scale);
            return new Point(origin.X + u * bounds.Width, origin.Y + v * bounds.Height);
        }

        var outline = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var shape = outline.Open())
        {
            void Trace(bool closed, params Point3D[] points)
            {
                shape.BeginFigure(Project(points[0]), isFilled: closed, isClosed: closed);
                foreach (var point in points.Skip(1))
                    shape.LineTo(Project(point), isStroked: true, isSmoothJoin: false);
            }

            Point3D At(double x, double y, double z) => new(floor.X + x, floor.Y + y, z);
            if (kind == "gate")
            {
                Trace(true, At(0, -.74, .98), At(0, .74, .98), At(0, .74, 2.32), At(0, -.74, 2.32));
                Trace(true, At(0, -.65, 1.07), At(0, .65, 1.07), At(0, .65, 2.23), At(0, -.65, 2.23));
                Trace(false, At(0, -.70, .98), At(0, -.70, 0));
                Trace(false, At(0, .70, .98), At(0, .70, 0));
            }
            else
            {
                Trace(true, At(-.25, -.25, .5), At(.25, -.25, .5), At(.25, .25, .5), At(-.25, .25, .5));
                Trace(false, At(-.25, -.25, .5), At(-.25, -.25, 0), At(.25, -.25, 0), At(.25, -.25, .5));
                Trace(false, At(-.25, -.25, 0), At(-.25, .25, 0), At(-.25, .25, .5));
                Trace(false, At(.25, .25, .5), At(.25, .25, 0), At(.25, -.25, 0));
                Trace(false, At(.25, .25, 0), At(-.25, .25, 0));
            }
        }
        PlacementWireframe.Data = outline;
        PlacementWireframe.Fill = kind == "gate" ? GateFill : ObstacleFill;
        PlacementWireframe.Stroke = kind == "gate" ? GateOutline : (Brush)FindResource("Accent");
        PlacementWireframe.Visibility = Visibility.Visible;
        return true;
    }
}
