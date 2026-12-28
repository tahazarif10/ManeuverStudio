using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Xml.Linq;

namespace ManeuverStudio;

public partial class LaboratoryView : UserControl
{
    private readonly Dictionary<string, (ModelVisual3D Visual, Model3DGroup Geometry)> sides = new();
    private readonly record struct Pose(Point3D Target, double Yaw, double Pitch, double Distance);
    private static readonly Pose Interior = new(new Point3D(-.6, 1.5, 2.21), 63, .3, 9.2);
    private Pose current = Interior, goal = Interior;
    private readonly ViewportNavigation cameraDrag = new();
    private bool animating, updatingChoice, focusOnClick;
    private long previousTick;

    public LaboratoryView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                if (!editingReady)
                {
                    if (sides.Count == 0) BuildRoom();
                    InitializeCatalog();
                    BuildGuides();
                    InitializeEditing();
                }
                RenderScene();
                Apply();
                Stage.Focus();
            }
            else { EndCameraDrag(); CancelGesture(); Stop(); }
        };
        Stage.ContextMenuOpening += (_, e) =>
        {
            if (e.CursorLeft >= 0 && cameraDrag.SuppressContextMenu) e.Handled = true;
        };
        Stage.LostKeyboardFocus += (_, _) => EndCameraDrag();
        Stage.MouseLeave += (_, _) =>
        {
            if (!cameraDrag.IsDragging) EndCameraDrag();
        };
        Unloaded += (_, _) => { EndCameraDrag(); Stop(); };
    }

    private static double[] Numbers(string text) => text.Split(' ').Select(s => double.Parse(s, CultureInfo.InvariantCulture)).ToArray();

    internal static readonly Lazy<XElement> RoomDefinition = new(() =>
    {
        using var stream = Application.GetResourceStream(new Uri("/Assets/Laboratory/room.xml", UriKind.Relative)).Stream;
        return XDocument.Load(stream).Root!;
    });
    internal static readonly Lazy<Dictionary<string,(string Image,double Meters)>> TilesByMaterial = new(() =>
        RoomDefinition.Value.Element("custom")!.Elements("text").ToDictionary(e => (string)e.Attribute("name")!, e =>
        {
            var fields = ((string)e.Attribute("data")!).Split(' ');
            return (fields[0], double.Parse(fields[1],CultureInfo.InvariantCulture));
        }));
    private static readonly Lazy<Dictionary<string,Material>> RoomMaterials = new(() =>
    {
        var result = new Dictionary<string,Material>();
        var definitions=RoomDefinition.Value.Element("asset")!.Elements("material").ToDictionary(e => (string)e.Attribute("name")!);
        definitions["lab_plain"]=definitions["lab_floor"];
        foreach(var (name,entry) in definitions)
        {
            var rgb=Numbers((string)entry.Attribute("rgba")!);
            Brush brush=new SolidColorBrush(Color.FromRgb((byte)(255*rgb[0]),(byte)(255*rgb[1]),(byte)(255*rgb[2])));
            if(TilesByMaterial.Value.TryGetValue(name,out var tile))
                brush=new ImageBrush(new BitmapImage(new Uri($"pack://application:,,,/Assets/Laboratory/{tile.Image}.jpg")))
                    {TileMode=TileMode.Tile,ViewportUnits=BrushMappingMode.Absolute,Viewport=new Rect(0,0,1,1)};
            var group=new MaterialGroup();
            group.Children.Add(name is "lab_glass" or "lab_strip" or "lab_lamp" ? new EmissiveMaterial(brush) : new DiffuseMaterial(brush));
            if(name is "lab_floor" or "lab_plain"){
                byte intensity=(byte)(255*double.Parse((string)entry.Attribute("specular")!,CultureInfo.InvariantCulture));
                group.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(intensity,intensity,intensity)),15));
            }
            group.Freeze();
            result[name]=group;
        }
        return result;
    });

    private void BuildRoom()
    {
        var xml = RoomDefinition.Value;
        var materials = RoomMaterials.Value;
        foreach (var body in xml.Element("worldbody")!.Elements("body"))
        {
            var group = new Model3DGroup();
            foreach (var batch in body.Elements("geom").GroupBy(g => (string)g.Attribute("material")!))
            {
                if(batch.Key=="lab_panel"){
                    group.Children.Add(PanelElevation((string)body.Attribute("name")!,batch));
                    continue;
                }
                var mesh = new MeshGeometry3D();
                foreach (var geom in batch)
                    AddBox(mesh, Numbers((string)geom.Attribute("pos")!), Numbers((string)geom.Attribute("size")!), TilesByMaterial.Value.GetValueOrDefault(batch.Key).Meters);
                group.Children.Add(new GeometryModel3D(mesh, materials[batch.Key]));
            }
            AddRoomBake(group,body);
            group.Freeze();
            var visual = new ModelVisual3D { Content = group };
            sides.Add((string)body.Attribute("name")!, (visual, group));
            Scene.Children.Add(visual);
        }
        var lights = new Model3DGroup();
        lights.Children.Add(new AmbientLight(Color.FromRgb(130,134,141)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(115,108,97), new Vector3D(.55,.65,-.78)));
        lights.Children.Add(new DirectionalLight(Color.FromRgb(63,72,84), new Vector3D(-.6,-.4,-.9)));
        lights.Freeze();
        roomLighting = lights;
        Scene.Children.Add(new ModelVisual3D {Content = lights});
    }

    private static readonly int[][] Faces = [[4,5,7,6],[2,3,1,0],[0,1,5,4],[3,2,6,7],[2,0,4,6],[1,3,7,5]];
    private static readonly Point[] UV = [new(0,1),new(1,1),new(1,0),new(0,0)];
    private static void AddBox(MeshGeometry3D mesh, double[] p, double[] h,double tile=0)
    {
        foreach (var face in Faces)
        {
            int start = mesh.Positions.Count;
            for (int i=0;i<4;i++)
            {
                int k=face[i];
                mesh.Positions.Add(new Point3D(p[0]+((k&1)==0?-h[0]:h[0]),p[1]+((k&2)==0?-h[1]:h[1]),p[2]+((k&4)==0?-h[2]:h[2])));
                int axisU=face[0]^face[1], axisV=face[0]^face[3];
                double extent(int axis)=>2*h[axis==1?0:axis==2?1:2];
                mesh.TextureCoordinates.Add(tile==0 ? UV[i] : new Point(0.5+(UV[i].X-.5)*extent(axisU)/tile,0.5+(UV[i].Y-.5)*extent(axisV)/tile));
            }
            foreach (int i in new[]{0,1,2,0,2,3}) mesh.TriangleIndices.Add(start+i);
        }
    }

    private static Vector3D Forward(Pose p)
    {
        double yaw=p.Yaw*Math.PI/180, pitch=p.Pitch*Math.PI/180;
        return new(Math.Cos(yaw)*Math.Cos(pitch),Math.Sin(yaw)*Math.Cos(pitch),-Math.Sin(pitch));
    }

    private void Apply()
    {
        var f=Forward(current);
        var eye=current.Target-f*current.Distance;
        if (eye.Z < ViewportNavigation.GroundClearance)
        {
            current = current with { Target = current.Target + new Vector3D(0, 0, ViewportNavigation.GroundClearance - eye.Z) };
            eye.Z = ViewportNavigation.GroundClearance;
        }
        Lens.Position=eye;
        Lens.LookDirection=f;
        UpdateGuides(f);
        DrawTools();
        foreach (var (name,side) in sides)
        {
            bool visible=VisibleFrom(name, eye);
            var model=visible?side.Geometry:null;
            if (side.Visual.Content!=model) side.Visual.Content=model;
        }
    }

    private void Aim(Pose p)
    {
        cameraDrag.CancelZoom();
        var goalEye = p.Target - Forward(p) * p.Distance;
        goal = goalEye.Z < ViewportNavigation.GroundClearance
            ? p with { Target = p.Target + new Vector3D(0, 0, ViewportNavigation.GroundClearance - goalEye.Z) }
            : p;
        if (!StudioMotion.Enabled) { Stop(); current=goal; Apply(); return; }
        if (animating) return;
        animating=true;
        previousTick=Stopwatch.GetTimestamp();
        CompositionTarget.Rendering+=Tick;
    }

    private void Tick(object? sender, EventArgs e)
    {
        long now=Stopwatch.GetTimestamp();
        double t=1-Math.Exp(-Stopwatch.GetElapsedTime(previousTick,now).TotalSeconds*24);
        previousTick=now;
        var delta=goal.Target-current.Target;
        double yaw=Math.IEEERemainder(goal.Yaw-current.Yaw,360), pitch=goal.Pitch-current.Pitch, distance=goal.Distance-current.Distance;
        if (delta.Length+Math.Abs(yaw)+Math.Abs(pitch)+Math.Abs(distance)<.003 || !StudioMotion.Enabled)
        { current=goal; Stop(); animateDimensions=editingDimensions; }
        else current=new(current.Target+delta*t,current.Yaw+yaw*t,current.Pitch+pitch*t,current.Distance+distance*t);
        Apply();
    }

    private void Stop()
    {
        CompositionTarget.Rendering-=Tick;
        animating=false;
    }

    private double FitDistance() => Math.Max(17, 15*Stage.ActualWidth/Math.Max(1,Stage.ActualHeight));
    private void AngleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Stage == null || updatingChoice) return;
        if (LabAngle.SelectedIndex==5) { Fit(sender,e); return; }
        if (LabAngle.SelectedIndex==6) { Reset(sender,e); return; }
        Aim(LabAngle.SelectedIndex switch {
            1 => new(new(0,0,0),90,89.99,FitDistance()),
            2 => new(new(0,0,2.4),90,0,14),
            3 => new(new(0,0,2.4),0,0,14),
            _ => Interior
        });
    }

    private void Choose(int index, Pose p)
    {
        updatingChoice=true; LabAngle.SelectedIndex=index < 0 ? 4 : index; updatingChoice=false; Aim(p);
    }
    private void Fit(object sender, RoutedEventArgs e)
    {
        double aspect = Math.Max(1, Stage.ActualWidth) / Math.Max(1, Stage.ActualHeight);
        Choose(-1, new(new(0, 0, 2.7), 52, 38, ViewportNavigation.FitRoom(52, -38, HorizontalSpan() / 2, aspect)));
    }
    private void Reset(object sender, RoutedEventArgs e) => Choose(0,Interior);
    private void PointerDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is not (MouseButton.Left or MouseButton.Right) || cameraDrag.IsPending) return;
        cameraDrag.CancelZoom();
        Stage.Focus();
        focusOnClick = e.ClickCount == 2;
        if (e.ChangedButton == MouseButton.Left && BeginPointer(e)) e.Handled = true;
        else cameraDrag.Begin(Stage, e);
    }

    private void PointerUp(object sender, MouseButtonEventArgs e)
    {
        if (cameraDrag.Owns(e.ChangedButton))
        {
            bool select = cameraDrag.IsClick(Stage, e);
            EndCameraDrag();
            if (select)
            {
                PickObject(e.GetPosition(Stage));
                if (focusOnClick && robotSelected) FocusRobot();
                else if (focusOnClick && Active is { } item) FocusObject(item);
            }
            e.Handled = true;
        }
        else if (!cameraDrag.IsPending && FinishPointer(e)) e.Handled = true;
    }

    internal void EndCameraDrag()
    {
        cameraDrag.CancelZoom();
        cameraDrag.End(Stage);
    }

    private void LostPointer(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Stage)) EndCameraDrag();
    }

    private void PointerMove(object sender, MouseEventArgs e)
    {
        if (!cameraDrag.IsPending)
        {
            UpdatePointer(e);
            return;
        }
        if (!cameraDrag.Move(Stage, e, out var delta, out bool pan)) return;

        if (pan)
        {
            var (right, up) = CameraAxes(current);
            var shift = ViewportNavigation.Pan(delta, right, up, HorizontalSpan(), Stage.ActualWidth, current.Distance);
            NavigateImmediately(current with { Target = current.Target + shift });
        }
        else
        {
            var angles = ViewportNavigation.OrbitAngles(delta, Stage.ActualHeight, -current.Pitch);
            double elevation = ViewportNavigation.LimitElevation(-current.Pitch + angles.Y, current.Target.Z, current.Distance);
            NavigateImmediately(current with { Yaw = current.Yaw + angles.X, Pitch = -elevation });
        }
    }

    private static (Vector3D Right, Vector3D Up) CameraAxes(Pose pose)
    {
        var forward = Forward(pose);
        var right = Vector3D.CrossProduct(forward, new(0, 0, 1));
        right.Normalize();
        return (right, Vector3D.CrossProduct(right, forward));
    }

    private double HorizontalSpan() => 2 * Math.Tan(Lens.FieldOfView * Math.PI / 360);

    private void NavigateImmediately(Pose pose)
    {
        Stop();
        updatingChoice = true;
        LabAngle.SelectedIndex = 4;
        updatingChoice = false;
        current = pose;
        Apply();
        goal = current;
    }

    private void Wheel(object sender, MouseWheelEventArgs e)
    {
        if (Stage.ActualWidth < 1 || Stage.ActualHeight < 1 || Stage.IsMouseCaptured) return;
        Stop();
        cameraDrag.Wheel(Scene, e.GetPosition(Scene), e.Delta, current.Distance,
            (pivot, depth) => NavigateImmediately(current with { Target = pivot, Distance = depth }));
        e.Handled = true;
    }

    private void Navigate(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Home) Fit(sender, e);
        else if (e.Key == Key.F && robotSelected) FocusRobot();
        else if (e.Key == Key.F && Active is { } item) FocusObject(item);
        else if (e.Key == Key.Escape && cameraDrag.IsPending) EndCameraDrag();
        else if(e.Key is Key.Left or Key.Right) Choose(-1,goal with {Yaw=goal.Yaw+(e.Key==Key.Left?-12:12)});
        else if (e.Key is Key.Up or Key.Down)
        {
            double elevation = Math.Clamp(-goal.Pitch + (e.Key == Key.Up ? -8 : 8), -89.9, 89.9);
            Choose(-1, goal with { Pitch = -ViewportNavigation.LimitElevation(elevation, goal.Target.Z, goal.Distance) });
        }
        else return;
        e.Handled=true;
    }
}
