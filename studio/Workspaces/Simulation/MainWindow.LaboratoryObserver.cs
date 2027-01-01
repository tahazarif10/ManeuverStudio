using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private Model3DGroup roomLighting = null!;
    private static bool VisibleFrom(string name, Point3D eye) => name switch
    {
        "lab_roof" => eye.Z < 5.4, "lab_north" => eye.Y < 8, "lab_south" => eye.Y > -8,
        "lab_east" => eye.X < 8, "lab_west" => eye.X > -8, _ => true
    };

    // Separate visual parents and camera. Only immutable geometry and materials are shared.
    internal sealed class Observer
    {
        private readonly LaboratoryView world;
        private readonly Dictionary<string, ModelVisual3D> shell = new();
        private readonly MatrixTransform3D transform = new();
        private readonly ModelVisual3D robot = new();
        private readonly RobotContact contact = new();
        private sealed record Rotor(AxisAngleRotation3D Axis,GeometryModel3D Blade,GeometryModel3D Disc,Model3DGroup Hub);
        private readonly Dictionary<int, Rotor> blades = new();
        internal readonly PerspectiveCamera Camera;
        internal readonly Point3D Home;
        internal readonly double Yaw, Elevation, Distance;
        internal readonly bool Grid;
        internal Point3D Position => transform.Matrix.Transform(new Point3D());
        internal bool HasRobot => robot.Content != null;
        internal readonly LabObject[] Gates;

        internal Observer(LaboratoryView source, Viewport3D viewport)
        {
            world = source;
            if (source.sides.Count == 0) source.BuildRoom();
            source.gridFloor ??= source.sides["lab_floor"].Geometry;
            Grid = source.gridVisible;
            var pose = source.current;
            (Home,Yaw,Elevation,Distance) = (pose.Target,pose.Yaw,-pose.Pitch,pose.Distance);
            Camera = source.Lens.Clone();
            viewport.Camera = Camera;
            viewport.Children.Clear();
            foreach (var name in source.sides.Keys)
            {
                shell[name] = new ModelVisual3D();
                viewport.Children.Add(shell[name]);
            }
            viewport.Children.Add(new ModelVisual3D { Content = source.roomLighting });
            Gates = source.Objects.Where(IsGate).ToArray();
            // Share the World's frozen material batches only while membership matches.
            var visible = source.Objects.Where(o => o.Visible).ToHashSet();
            if (source.staticBatch.Content is { IsFrozen: true } batch && visible.IsSupersetOf(source.batched))
            {
                viewport.Children.Add(new ModelVisual3D { Content = batch });
                visible.ExceptWith(source.batched);
            }
            foreach (var item in visible)
            {
                var content = source.instances.TryGetValue(item.Id,out var rendered) && rendered.Item == item
                    ? rendered.Visual.Content : source.MakeModel(item);
                viewport.Children.Add(new ModelVisual3D { Content = content });
            }
            if(source.decalVisual.Content is {} decals) viewport.Children.Add(new ModelVisual3D {Content=decals});
            if (source.RobotPose is {} start)
            {
                transform.Matrix = start.Matrix;
                contact.Place(start.X,start.Y,start.Z);
                viewport.Children.Add(contact.Visual);
            }
            robot.Transform = transform;
            viewport.Children.Add(robot);
        }

        internal static bool IsGate(LabObject item) => item.Visible && item.AssetId is "gate" or "ring";

        internal LabObject? PickAsset(Viewport3D viewport, Point point)
        {
            var hit = VisualTreeHelper.HitTest(viewport, point) as RayMeshGeometry3DHitTestResult;
            if (hit == null || hit.VisualHit == robot || (hit.VisualHit is ModelVisual3D visual && shell.ContainsValue(visual))) return null;
            var front = Camera.LookDirection;
            front.Normalize();
            var right = Vector3D.CrossProduct(front, Camera.UpDirection);
            right.Normalize();
            var ray = front + ViewportNavigation.ZoomOffset(point, right, Vector3D.CrossProduct(right, front),
                viewport.RenderSize, 2 * Math.Tan(Camera.FieldOfView * Math.PI / 360), 1);
            ray.Normalize();
            return world.PickRay(Camera.Position, ray, false)?.Item;
        }

        internal void AttachRobot()
        {
            if (world.assembly is not {} model || world.RobotPose is null) return;
            var body = new Model3DGroup();
            foreach (var part in model.Body.Children) body.Children.Add(part);
            string[] names = ["fl","fr","rr","rl"];
            for (int i=0; i<names.Length; i++)
            {
                if (!model.Propellers.TryGetValue(names[i],out int index)) continue;
                var hull = model.Hulls.First(h => h.Name == "prop_inertia_" + names[i]);
                var axis = new AxisAngleRotation3D(new(0,0,1),0);
                var part = (GeometryModel3D)body.Children[index];
                var pivot = new Point3D(hull.Points.Average(p=>p.X),hull.Points.Average(p=>p.Y),
                    part.Bounds.Z+part.Bounds.SizeZ/2);
                var blade = new GeometryModel3D(part.Geometry,part.Material)
                {
                    BackMaterial = part.BackMaterial,
                    Transform = new RotateTransform3D(axis,pivot)
                };
                // Match the existing observer's high-speed swept disc.
                var mesh = new MeshGeometry3D();
                mesh.Positions.Add(pivot);
                for (int j=0;j<48;j++)
                {
                    double angle = j*Math.Tau/48;
                    mesh.Positions.Add(pivot+new Vector3D(.0381*Math.Cos(angle),.0381*Math.Sin(angle),0));
                    mesh.TriangleIndices.Add(0);
                    mesh.TriangleIndices.Add(j+1);
                    mesh.TriangleIndices.Add((j+1)%48+1);
                }
                var paint = new DiffuseMaterial(new SolidColorBrush(Color.FromArgb(102,59,66,77)));
                var disc = new GeometryModel3D(mesh,paint) { BackMaterial=paint };
                disc.Freeze();
                var hub = new Model3DGroup();
                hub.Children.Add(blade);
                body.Children[index] = hub;
                blades[i] = new(axis,blade,disc,hub);
            }
            robot.Content = body;
        }

        internal void Present(double[] pose)
        {
            var matrix = Matrix3D.Identity;
            matrix.Rotate(new Quaternion(pose[4],pose[5],pose[6],pose[3]));
            matrix.Translate(new(pose[0],pose[1],pose[2]));
            var previous = transform.Matrix;
            if (previous != matrix)
            {
                transform.Matrix = matrix;
                if (previous.OffsetX != pose[0] || previous.OffsetY != pose[1] || previous.OffsetZ != pose[2])
                    contact.Place(pose[0],pose[1],pose[2]);
            }
            foreach (var (index,rotor) in blades)
            {
                bool spin = pose[11+index] > 0;
                var visual = spin ? rotor.Disc : rotor.Blade;
                if (rotor.Hub.Children[0] != visual) rotor.Hub.Children[0] = visual;
                if (!spin)
                {
                    double angle = pose[7+index] * 180 / Math.PI;
                    if (rotor.Axis.Angle != angle) rotor.Axis.Angle = angle;
                }
            }
        }

        internal void SetView(Point3D eye, Vector3D forward, bool grid)
        {
            if (Camera.Position != eye) Camera.Position = eye;
            if (Camera.LookDirection != forward) Camera.LookDirection = forward;
            if (!grid) world.EnsurePlainFloor();
            foreach (var (name,visual) in shell)
            {
                var content = name == "lab_floor" ? (grid ? world.gridFloor : world.plainFloor)
                    : VisibleFrom(name,eye) ? world.sides[name].Geometry : null;
                if (visual.Content != content) visual.Content = content;
            }
        }
    }
}

public partial class MainWindow
{
    private LaboratoryView.Observer? roomObserver;
    private bool UsesWorldScene => worldPreset == StudioProject.LaboratoryWorld;
    private bool ShowingWorld => roomObserver != null && activeWorkspace == Workspace.Simulation;
    private Point3D focusPoint, followPoint;
    private LabObject? observerSelection;

    private void PickObserverObject(Point p)
    {
        observerSelection = roomObserver?.PickAsset(LabObserver, p);
        if (observerSelection is { } asset) Status.Text = $"Selected {asset.Name}";
        else Status.Text = "Ready";
    }

    private void FocusObserverSelection()
    {
        if (observerSelection is not { } item || displayedObserverPose is not { } pose)
        {
            SetObserverFraming("robot");
            return;
        }
        var bounds = new MatrixTransform3D(item.Transform).TransformBounds(item.Asset.Bounds);
        var center = bounds.Location + new Vector3D(bounds.SizeX, bounds.SizeY, bounds.SizeZ) * .5;
        double radius = .5 * new Vector3D(bounds.SizeX, bounds.SizeY, bounds.SizeZ).Length;
        double tangent = Math.Tan(roomObserver!.Camera.FieldOfView * Math.PI / 360) *
            Math.Min(1, LabObserver.ActualHeight / LabObserver.ActualWidth);
        observerDrag.CancelZoom();
        BeginManualObserver();
        BeginObserverFraming();
        manualObserverPose = pose with { Center = center, Distance = radius / Math.Sin(Math.Atan(tangent)) * 1.1 };
        DrawObserver();
    }
    private double approachYaw;
    private long followTick;
    private readonly record struct ObserverPose(Point3D Center, double Yaw, double Elevation, double Distance);
    private ObserverPose? displayedObserverPose, observerTransitionStart;
    private ObserverPose manualObserverPose;
    private long observerTransitionTick;
    private bool observerFramingUpdate;

    private void BeginObserverFraming()
    {
        StopObserverFraming();
        if (!StudioMotion.Enabled || displayedObserverPose is not { } start) return;
        observerTransitionStart = start;
        observerTransitionTick = Environment.TickCount64;
        CompositionTarget.Rendering += AnimateObserverFraming;
    }

    private void AnimateObserverFraming(object? sender, EventArgs e)
    {
        if (!suspendVisualFeed && WindowState != WindowState.Minimized && LabObserver.IsVisible) DrawObserver();
    }

    private void StopObserverFraming()
    {
        if (observerTransitionStart is null) return;
        observerTransitionStart = null;
        CompositionTarget.Rendering -= AnimateObserverFraming;
    }

    private void BeginManualObserver()
    {
        if (!ShowingWorld || displayedObserverPose is not { } pose) return;
        StopObserverFraming();
        observerFramingUpdate = true;
        FollowDrone.IsChecked = false;
        observerFramingUpdate = false;
        manualObserverPose = pose;
        observerFraming = "manual";
        baseOrbitElevation = pose.Elevation;
        overviewView = default;
    }

    private void InterruptObserverFraming()
    {
        if (observerTransitionStart is null || displayedObserverPose is not { } pose) return;
        StopObserverFraming();
        manualObserverPose = pose;
        observerFraming = "manual";
        baseOrbitElevation = pose.Elevation;
        overviewView = default;
    }

    private async void SyncObserver()
    {
        if (!UsesWorldScene || activeWorkspace != Workspace.Simulation || project == null)
        {
            EndObserverDrag();
            StopObserverFraming();
            displayedObserverPose = null;
            if (roomObserver == null) return;
            roomObserver = null;
            LabObserver.Visibility = Visibility.Collapsed;
            LabObserver.Children.Clear();
            Overview.Visibility = Visibility.Visible;
            OverviewViewport.SetResourceReference(BackgroundProperty,"Well");
            observerViewport = false;
            ViewControls.IsEnabled = overviewUpdates != null;
            return;
        }
        observerSelection = null;
        observerDrag.CancelZoom();
        StopIdleViewport();
        Overview.Source = null;
        OverviewViewport.Background = new SolidColorBrush(Color.FromRgb(54,59,64));
        Overview.Visibility = Visibility.Collapsed;
        LabObserver.Visibility = Visibility.Visible;
        observerViewport = true;
        ViewControls.IsEnabled = true;
        FocusRobotButton.Visibility = FitWorldButton.Visibility = ObserverGridToggle.Visibility =
            ObserverLabelsToggle.Visibility = Visibility.Visible;
        FollowDrone.Visibility = worker == null ? Visibility.Collapsed : Visibility.Visible;
        FollowDrone.IsChecked = false;
        observerFraming = "home";
        overviewView = default;
        var observer = roomObserver = new LaboratoryView.Observer(LabEditor,LabObserver);
        followPoint = observer.Position;
        followTick = 0;
        var gate = observer.Gates.MinBy(g=>(g.Position.ToVector()-(Vector3D)observer.Position).LengthSquared);
        Vector3D approach = gate == null ? new(0,0,0) : gate.Position.ToVector() - (Vector3D)observer.Position;
        approachYaw = approach.Length < .05 ? observer.Yaw : Math.Atan2(approach.Y,approach.X)*180/Math.PI + 32;
        ObserverGridToggle.IsChecked = observer.Grid;
        ObserverLabelsToggle.IsChecked = false;
        UpdateCourseSummary();
        DrawObserver();
        await LabEditor.ConfigureRobot(project,telloConfiguration ?? StudioTelloConfiguration.Stock());
        if (observer != roomObserver) return;
        observer.AttachRobot();
        FocusRobotButton.IsEnabled = observer.HasRobot;
        DrawObserver();
    }

    private void ObserverSizeChanged(object sender, SizeChangedEventArgs e) => DrawObserver();

    private (Size Size, double Dpi, double Scale) observerSurface;

    private void UpdateObserverSampling()
    {
        var dpi = VisualTreeHelper.GetDpi(LabObserver);
        var surface = (LabObserver.RenderSize, dpi.DpiScaleX, LabScale.ScaleX);
        if (observerSurface == surface || PresentationSource.FromVisual(LabObserver) is null) return;
        observerSurface = surface;

        // Include shell scaling and per-monitor DPI. At 10 MP WPF multisampling
        // starves the concurrent OpenGL cameras. Keep every native pixel, but
        // reserve multisampling for surfaces up to a UHD frame.
        var bounds = LabObserver.TransformToAncestor(this).TransformBounds(new Rect(LabObserver.RenderSize));
        double pixels = bounds.Width * dpi.DpiScaleX * bounds.Height * dpi.DpiScaleY;
        RenderOptions.SetEdgeMode(LabObserver, pixels > 3840 * 2160 ? EdgeMode.Aliased : EdgeMode.Unspecified);
    }

    private void DrawObserver()
    {
        if (!ShowingWorld || roomObserver is not {} scene || LabObserver.ActualHeight < 1 || LabObserver.ActualWidth < 1) return;
        UpdateObserverSampling();
        var v = overviewView;
        bool fit = observerFraming == "world" && !v.Follow;
        bool chase = v.Follow && scene.Gates.Length>0;
        bool focus = observerFraming == "robot" || v.Follow;
        if (v.Follow)
        {
            long tick = Environment.TickCount64;
            double blend = followTick==0 || !StudioMotion.Enabled ? 1 : 1-Math.Exp(-(tick-followTick)/42d);
            followPoint += (scene.Position-followPoint)*blend;
            followTick=tick;
        }
        else followTick=0;
        bool manual = observerFraming == "manual" && !v.Follow;
        baseOrbitElevation = fit ? -48 : chase ? -7 : focus ? -24 : manual ? manualObserverPose.Elevation : scene.Elevation;
        orbitBaseDistance = scene.Distance;
        double yawDegrees = (chase ? approachYaw : manual ? manualObserverPose.Yaw : scene.Yaw) + v.Azimuth;
        double elevation = Math.Clamp(baseOrbitElevation + v.Elevation, -89.99, 89.99);
        double aspect = LabObserver.ActualWidth / LabObserver.ActualHeight;
        double tan = Math.Tan(scene.Camera.FieldOfView * Math.PI / 360);
        var center = v.Follow ? followPoint : focus ? focusPoint : fit ? new Point3D(0,0,2.7) :
            manual ? manualObserverPose.Center : scene.Home;
        center += new Vector3D(v.PanX,v.PanY,v.PanZ);
        if (chase)
        {
            double axis = (approachYaw-32)*Math.PI/180;
            center += new Vector3D(.59*Math.Cos(axis),.59*Math.Sin(axis),.085);
        }
        double distance = chase ? Math.Max(1.12, aspect * .81) : focus ? .48 * Math.Max(1, aspect) :
            manual ? manualObserverPose.Distance : scene.Distance;
        if (fit) distance = ViewportNavigation.FitRoom(scene.Yaw, -48, tan, aspect);
        distance = Math.Clamp(distance * Math.Pow(.88, v.Zoom), .05, 95);

        if (observerTransitionStart is { } start)
        {
            double progress = (Environment.TickCount64 - observerTransitionTick) / (double)ResetViewMs;
            if (progress >= 1 || !StudioMotion.Enabled) StopObserverFraming();
            else
            {
                double blend = 1 - Math.Pow(1 - progress, 3);
                center = start.Center + (center - start.Center) * blend;
                yawDegrees = start.Yaw + Math.IEEERemainder(yawDegrees - start.Yaw, 360) * blend;
                elevation = start.Elevation + (elevation - start.Elevation) * blend;
                distance = start.Distance + (distance - start.Distance) * blend;
            }
        }

        double yaw = yawDegrees * Math.PI / 180;
        double pitch = elevation * Math.PI / 180;
        UpdateFlightCube(yaw, pitch);
        Vector3D forward = new(Math.Cos(yaw) * Math.Cos(pitch), Math.Sin(yaw) * Math.Cos(pitch), Math.Sin(pitch));
        Vector3D right = new(Math.Sin(yaw), -Math.Cos(yaw), 0);
        var up = Vector3D.CrossProduct(right, forward);
        var eye = center - distance * forward;
        if (eye.Z < ViewportNavigation.GroundClearance)
        {
            double lift = ViewportNavigation.GroundClearance - eye.Z;
            center.Z += lift;
            eye.Z = ViewportNavigation.GroundClearance;
            if (manual && observerTransitionStart is null)
                overviewView = v with { PanZ = v.PanZ + lift };
        }
        displayedObserverPose = new(center, yawDegrees, elevation, distance);
        bool grid = ObserverGridToggle.IsChecked == true;
        scene.SetView(eye,forward,grid);
        double[]? Project(Point3D p)
        {
            var ray = p-eye;
            double depth = Vector3D.DotProduct(ray,forward);
            if (depth < .035) return null;
            double x = .5 + Vector3D.DotProduct(ray,right)/(2*tan*depth), y = .5 - Vector3D.DotProduct(ray,up)*aspect/(2*tan*depth);
            return x is > 0 and < 1 && y is > 0 and < 1 ? [x,y] : null;
        }
        int gate = -1;
        double[]? label = null;
        for (int i=0; ObserverLabelsToggle.IsChecked == true && i<scene.Gates.Length; i++)
        {
            var item = scene.Gates[i];
            var bounds = new MatrixTransform3D(item.Transform).TransformBounds(item.Asset.Geometry.Model.Bounds);
            label = Project(new(bounds.X+bounds.SizeX/2,bounds.Y+bounds.SizeY/2,bounds.Z+bounds.SizeZ+.1));
            if (label != null) { gate = i; break; }
        }
        UpdateViewportProjection(new PlacementProjection([eye.X,eye.Y,eye.Z],[forward.X,forward.Y,forward.Z],
            [up.X,up.Y,up.Z],[right.X,right.Y,right.Z],2*tan/aspect,aspect,distance,grid ? 1 : 0,
            scene.HasRobot ? Project(scene.Position) : null,label,gate,16,16));
    }
}
