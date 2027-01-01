using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

internal static class WorldRobotPoseGeometry
{
    extension(WorldRobotPose pose)
    {
        internal Matrix3D Matrix
        {
            get
            {
                var matrix = Matrix3D.Identity;
                matrix.Rotate(new Quaternion(new(0,0,1), pose.Heading));
                matrix.Translate(new(pose.X, pose.Y, pose.Z));
                return matrix;
            }
        }
    }
}

public partial class LaboratoryView
{
    private sealed record PartData(string Name,double[] Vertices,int[] Faces,bool Solid,string Color);
    private sealed record AssemblyData(PartData[] Parts,string Name,double Mass,int Modules);
    private sealed record RobotHull(string Name,Point3D[] Points);
    private sealed record VisualAssembly(string Name,Model3DGroup Body,Model3DGroup Valid,Model3DGroup Invalid,RobotHull[] Hulls,double Mass,int Modules,Dictionary<string,int> Propellers);
    private VisualAssembly? assembly;
    private readonly RobotContact robotFloorContact=new();
    private readonly ModelVisual3D robotVisual=new();
    private WorldRobotPose? candidate;
    private readonly ScaleTransform3D ghostEntrance=new(1,1,1);
    internal WorldRobotPose? RobotPose { get; private set; }
    private bool robotSelected,placingRobot;
    private int robotAxis=-1;
    private string? assemblyKey,placementHint;
    private string? robotProblem;
    internal string? RobotError => RobotPose==null ? "Place My Robot in the World workspace before running." :
        assembly==null ? "Wait for the configured robot to load in World." : ValidateRobot(RobotPose,Objects);
    internal void NotifyRobot(string message)=>StatusText=message;
    private static readonly JsonSerializerOptions ModelOptions=new(){PropertyNameCaseInsensitive=true};

    private static VisualAssembly ReadAssembly(string json)
    {
        var data=JsonSerializer.Deserialize<AssemblyData>(json,ModelOptions)??throw new InvalidDataException("Empty robot model.");
        var normal=new Model3DGroup(); var valid=new Model3DGroup(); var invalid=new Model3DGroup();
        var hulls=new List<RobotHull>();
        var props=new Dictionary<string,int>();
        foreach (var part in data.Parts)
        {
            var points=new Point3D[part.Vertices.Length/3];
            for(int i=0;i<points.Length;i++) points[i]=new(part.Vertices[3*i],part.Vertices[3*i+1],part.Vertices[3*i+2]);
            if(part.Solid) hulls.Add(new(part.Name,points));
            if(part.Faces.Length==0) continue;
            TelloProductVisual.Parts.Value.TryGetValue(part.Name,out var stock);
            var mesh=stock?.Geometry ?? new MeshGeometry3D {Positions=new(points),TriangleIndices=new(part.Faces)};
            mesh.Freeze();
            void Add(Model3DGroup group,Color? tint)
            {
                if(stock!=null && tint==null){group.Children.Add(stock);return;}
                var mat=PaintMaterial(part.Color,tint,false);
                group.Children.Add(new GeometryModel3D(mesh,mat){BackMaterial=mat});
            }
            if (part.Name.StartsWith("visual_prop_")) props[part.Name[12..]]=normal.Children.Count;
            Add(normal,null); Add(valid,Colors.Aquamarine); Add(invalid,Colors.Red);
        }
        normal.Freeze(); valid.Freeze(); invalid.Freeze();
        return new(data.Name,normal,valid,invalid,[..hulls],data.Mass,data.Modules,props);
    }

    private Task assemblyLoad=Task.CompletedTask;
    internal Task ConfigureRobot(string root,StudioTelloConfiguration config)
    {
        var key=JsonSerializer.Serialize(config,StudioProject.JsonOptions);
        if(assemblyKey==key) return assemblyLoad;
        return assemblyLoad=LoadAssembly(root,key);
    }

    private async Task LoadAssembly(string root,string key)
    {
        assemblyKey=key; assembly=null; RobotThumbnail.Content=null; PlaceRobot.IsEnabled=false;
        RobotInfo.Text="Loading assembly…"; RenderRobot();
        try
        {
            var start=MainWindow.CreateWorkerStart(root);
            start.ArgumentList.Add("--describe-tello");
            start.ArgumentList.Add("--component-configuration-json"); start.ArgumentList.Add(key);
            using var worker=Process.Start(start)??throw new IOException("Could not start the robot model worker.");
            var output=worker.StandardOutput.ReadToEndAsync();
            var diagnostics=worker.StandardError.ReadToEndAsync();
            await worker.WaitForExitAsync();
            if(worker.ExitCode!=0) throw new InvalidDataException((await diagnostics).Trim());
            var json=await output;
            var model=await Task.Run(()=>ReadAssembly(json));
            if(assemblyKey!=key) return;
            assembly=model;
            var thumbnail=new Model3DGroup();
            thumbnail.Children.Add(new AmbientLight(Color.FromRgb(125,125,125)));
            thumbnail.Children.Add(new DirectionalLight(Colors.White,new(-1,1,-2)));
            thumbnail.Children.Add(model.Body);
            RobotThumbnail.Content=thumbnail;
            RobotCardName.Text=RobotInspectorName.Text=model.Name;
            RobotInfo.Text=$"{model.Mass*1000:F1} g · {model.Modules} {(model.Modules==1 ? "module" : "modules")}";
            PlaceRobot.IsEnabled=true;
            RenderRobot(); DrawTools();
            if(RobotPose!=null && RobotError is {} issue) StatusText=issue;
        }
        catch(Exception ex) when(ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or InvalidDataException)
        {
            if(assemblyKey!=key) return;
            assemblyKey=null; RobotInfo.Text="Assembly unavailable"; StatusText=ex.Message;
        }
    }

    private sealed record SupportFace(Point3D A,Point3D B,Point3D C);
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LabObject,SupportFace[]> supportFaces=new();

    private static SupportFace[] BuildSupportFaces(LabObject item)
    {
        var faces=new List<SupportFace>();
        foreach(var part in LabGeometry.Parts(item).Where(p=>p.Solid))
        {
            var mesh=part.Mesh;
            var indices=mesh.TriangleIndices;
            for(int i=0;i<indices.Count;i+=3)
            {
                Point3D Vertex(int j)=>part.Transform.Transform(mesh.Positions[indices[i+j]]);
                var a=Vertex(0); var b=Vertex(1); var c=Vertex(2);
                var normal=Vector3D.CrossProduct(b-a,c-a);
                if(normal.Z>0 && Math.Abs(normal.X)+Math.Abs(normal.Y)<=normal.Z*1e-5)
                    faces.Add(new(a,b,c));
            }
        }
        return [..faces];
    }

    private static IEnumerable<double> SurfaceHeights(double x,double y,LabObject[] objects)
    {
        yield return 0;
        foreach(var item in objects.Where(o=>o.Visible))
        {
            var box=new MatrixTransform3D(item.Transform).TransformBounds(item.Asset.Bounds);
            if(item.Markers.Length==0 && (x<box.X || x>box.X+box.SizeX || y<box.Y || y>box.Y+box.SizeY)) continue;
            double Edge(Point3D a,Point3D b)=>(b.X-a.X)*(y-a.Y)-(b.Y-a.Y)*(x-a.X);
            foreach(var (a,b,c) in supportFaces.GetValue(item,BuildSupportFaces))
                if(Edge(a,b)>=-1e-10 && Edge(b,c)>=-1e-10 && Edge(c,a)>=-1e-10)
                    yield return a.Z;
        }
    }

    private double FootBottom=>assembly!.Hulls.Where(p=>p.Name.StartsWith("foot_")).SelectMany(p=>p.Points).Min(p=>p.Z);
    private WorldRobotPose Rest(double x,double y,double heading,double surface)=>new(x,y,surface-FootBottom,Math.IEEERemainder(heading,360));
    private string? ValidateRobot(WorldRobotPose pose,LabObject[] objects)
    {
        if(assembly==null) return "Configured robot unavailable.";
        if(!double.IsFinite(pose.X+pose.Y+pose.Z+pose.Heading)) return "Enter a finite pose.";
        var transform=pose.Matrix;
        var hulls=assembly.Hulls.Select(h=>h.Points.Select(transform.Transform).ToArray()).ToArray();
        var b=LabGeometry.BoundsOf(hulls.SelectMany(h=>h));
        if(b.X< -8 || b.Y< -8 || b.X+b.SizeX>8 || b.Y+b.SizeY>8 || b.Z< -1e-6 || b.Z+b.SizeZ>5.39) return "Robot outside laboratory bounds.";
        if(LabGeometry.Collides(hulls,objects)) return "Robot or module intersects equipment.";
        foreach(var part in assembly.Hulls.Where(h=>h.Name.StartsWith("foot_")))
        {
            double low=part.Points.Min(p=>p.Z);
            foreach(var p in part.Points.Where(v=>v.Z<low+.000001))
            {
                var foot=transform.Transform(p);
                if(!SurfaceHeights(foot.X,foot.Y,objects).Any(z=>Math.Abs(z-foot.Z)<.00001))
                    return "Each landing foot needs horizontal support.";
            }
        }
        return null;
    }

    private void RenderRobot()
    {
        if(!editingReady) return;
        var pose=candidate??RobotPose;
        var previous=robotVisual.Content;
        robotVisual.Content=pose==null || assembly==null ? null : candidate==null ? assembly.Body :
            robotProblem==null ? assembly.Valid : assembly.Invalid;
        if(pose!=null)
        {
            var position=new MatrixTransform3D(pose.Matrix);
            if(candidate==null) robotVisual.Transform=position;
            else
            {
                if(robotVisual.Content!=previous)
                {
                    foreach(var axis in new[]{ScaleTransform3D.ScaleXProperty,ScaleTransform3D.ScaleYProperty,ScaleTransform3D.ScaleZProperty})
                    {
                        ghostEntrance.BeginAnimation(axis,null);
                        ghostEntrance.SetValue(axis,.97);
                        StudioMotion.Move(ghostEntrance,axis,1,StudioMotion.SelectionMs);
                    }
                }
                robotVisual.Transform=new Transform3DGroup { Children={ghostEntrance,position} };
            }
        }
        if(pose!=null && robotVisual.Content!=null){
            robotFloorContact.Place(pose.X,pose.Y,pose.Z);
            if(!Scene.Children.Contains(robotFloorContact.Visual))Scene.Children.Add(robotFloorContact.Visual);
        }else Scene.Children.Remove(robotFloorContact.Visual);
        if(!Scene.Children.Contains(robotVisual)) Scene.Children.Add(robotVisual);
    }

    private void SetRobot(WorldRobotPose? value,string message)
    {
        if(value!=null && ValidateRobot(value,Objects) is {} problem){StatusText=problem;return;}
        undo.Push(Capture()); redo.Clear();
        CancelRobotGesture();
        Restore(new(Objects,[],value,value!=null,Decals,Groups,editingGroup),message);
        if(value!=null) FocusRobot();
    }

    private void CancelRobotGesture()
    {
        if(placingRobot && RobotPose==null) robotSelected=false;
        placingRobot=false; robotAxis=-1; candidate=null; placementHint=null;
        RenderRobot();
    }

    private void StartRobot(object sender,RoutedEventArgs e)
    {
        if(assembly==null) return;
        CancelGesture(); selected.Clear(); robotSelected=true; placingRobot=true;
        RefreshInspector(); Stage.Focus(); Stage.Cursor=Cursors.Cross;
        StatusText="Choose a horizontal surface · Esc to cancel";
    }

    private bool RobotMove(Point p)
    {
        if(!placingRobot && robotAxis<0) return false;
        if(assembly==null) return false;
        if(robotAxis<0)
        {
            var hit=Pick(p);
            if(hit==null || !new Rect(Stage.RenderSize).Contains(p))
            { candidate=null; robotProblem="Point at a supporting surface."; }
            else
            {
                var normal=hit.Item?.Frame.Transform(hit.Normal)??Unit(2);
                candidate=Rest(Quantize(hit.Point.X,Step),Quantize(hit.Point.Y,Step),RobotPose?.Heading??0,hit.Point.Z);
                robotProblem=normal.Z<.99999 ? "Choose a horizontal supporting surface." : ValidateRobot(candidate,Objects);
            }
        }
        else if(RobotPose is {} start)
        {
            var diff=PlaneVector(p,Unit(2))-PlaneVector(dragPixel,Unit(2));
            double x=start.X+(robotAxis==1 ? 0 : Quantize(diff.X,Step));
            double y=start.Y+(robotAxis==0 ? 0 : Quantize(diff.Y,Step));
            var a=PlaneVector(dragPixel,Unit(2)); var b=PlaneVector(p,Unit(2));
            candidate=robotAxis==2 ? start with {Heading=start.Heading+Quantize((Math.Atan2(b.Y,b.X)-Math.Atan2(a.Y,a.X))*180/Math.PI,AngleIncrement)} :
                Rest(x,y,start.Heading,SurfaceHeights(x,y,Objects).MinBy(z=>Math.Abs(z-start.Z-FootBottom)));
            robotProblem=ValidateRobot(candidate,Objects);
        }
        RenderRobot(); DrawTools(); RefreshRobotInspector();
        string hint=robotProblem??"Supported · release or click to place";
        if(hint!=placementHint) {StatusText=hint;placementHint=hint;}
        return true;
    }

    private bool RobotDown(Point p)
    {
        if(placingRobot){Stage.CaptureMouse();return true;}
        if(!robotSelected || RobotPose==null) return false;
        var hit=handles.LastOrDefault(h=>h.Shape.FillContains(p)||h.Shape.StrokeContains(pickPen,p));
        if(hit==null) return false;
        robotAxis=hit.Axis;dragPixel=p; Stage.CaptureMouse(); return true;
    }

    private bool RobotUp(Point p)
    {
        if(!placingRobot && robotAxis<0) return false;
        RobotMove(p);
        Stage.ReleaseMouseCapture();
        if(candidate!=null && robotProblem==null) SetRobot(candidate,"Initial pose applied");
        else if(robotAxis>=0 || !new Rect(Stage.RenderSize).Contains(p)) CancelGesture();
        return true;
    }

    private void FocusRobot()
    {
        if(RobotPose is {} pose)
            Choose(-1,new(new(pose.X,pose.Y,pose.Z),125,24,.30*Math.Max(1,Stage.ActualWidth/Stage.ActualHeight)));
    }

    private bool HitRobot(Point p,Hit? obstacle)
    {
        if(RobotPose==null || assembly==null) return false;
        var (origin,dir)=RayAt(p);
        var inv=RobotPose.Matrix; inv.Invert();
        var eye=inv.Transform(origin); var ray=inv.Transform(dir);
        var limit=obstacle==null ? double.PositiveInfinity : (obstacle.Point-origin).Length;
        foreach(GeometryModel3D part in assembly.Body.Children)
        {
            var mesh=(MeshGeometry3D)part.Geometry;
            var bounds=mesh.Bounds;
            double near=0,far=limit;
            for(int i=0;i<3;i++)
            {
                double d=Component(ray,i),o=Component((Vector3D)eye,i),lo=Component((Vector3D)bounds.Location,i);
                double hi=lo+Component((Vector3D)bounds.Size,i);
                if(Math.Abs(d)<1e-10) { if(o<lo || o>hi) far=-1; continue; }
                double a=(lo-o)/d,b=(hi-o)/d;
                near=Math.Max(near,Math.Min(a,b));far=Math.Min(far,Math.Max(a,b));
            }
            if(far>=near) return true;
        }
        return false;
    }

    private void SelectRobot()
    {
        CancelGesture(); selected.Clear(); robotSelected=true;
        RefreshInspector(); FocusRobot(); Stage.Focus(); StudioMotion.Reveal(RobotInspector,200);
    }

    private void AppendRobotNode()
    {
        if(RobotPose==null) return;
        var button=new Button {Style=(Style)Resources["MiniAction"],Content=assembly?.Name??RobotCardName.Text,HorizontalContentAlignment=HorizontalAlignment.Left,
            BorderBrush=robotSelected ? Brushes.Aquamarine : Brushes.Gray};
        AutomationProperties.SetAutomationId(button,"SceneRobot");
        button.Click+=(_,_)=>SelectRobot(); Hierarchy.Children.Add(button);
    }

    private void RefreshRobotInspector()
    {
        var pose=candidate??RobotPose;
        RobotInspector.Visibility=robotSelected && pose!=null ? Visibility.Visible : Visibility.Collapsed;
        PlaceRobot.Content=RobotPose==null ? "Place robot" : "Reposition";
        if(!robotSelected || pose==null) return;
        RobotX.Text=Number(pose.X);RobotY.Text=Number(pose.Y);RobotZ.Text=Number(pose.Z);RobotHeading.Text=Number(pose.Heading);
    }
    private void PoseEdited(object sender,RoutedEventArgs e)
    {
        if(syncing || !robotSelected || assembly==null || RobotPose is not {} old) return;
        if(ReadNumber(RobotX,out var x)&&ReadNumber(RobotY,out var y)&&ReadNumber(RobotHeading,out var heading))
        {
            var pose=Rest(x,y,heading,SurfaceHeights(x,y,Objects).MinBy(z=>Math.Abs(z-old.Z-FootBottom)));
            if(pose!=old) SetRobot(pose,"Initial pose applied");
        }
        RefreshRobotInspector();
    }
    private void RemoveWorldRobot(object sender,RoutedEventArgs e)=>SetRobot(null,"Robot removed from world");
    private void ResetRobot(object sender,RoutedEventArgs e)=>SetRobot(Rest(0,0,0,0),"Initial pose reset");

    private bool DrawWorldRobotTools()
    {
        if(!robotSelected || assembly==null || (candidate??RobotPose) is not {} pose) return false;
        pivot=new(pose.X,pose.Y,pose.Z);
        var center=Project(pivot);
        Point At(Vector3D offset)=>Project(pivot+offset);
        if(candidate!=null && robotProblem!=null)
        {
            var warning=Brushes.Salmon;
            LineArt(new EllipseGeometry(center,12,12),warning,2);
            Caption(robotProblem,center+new Vector(0,-24),warning);
            return true;
        }
        var forward=pose.Matrix.Transform(Unit(0));
        Point nose=At(forward*.105);
        var d=nose-center;
        if(d.Length>1) {
            d.Normalize();var side=new Vector(-d.Y,d.X);
            LineArt(new LineGeometry(center,nose),Brushes.Aquamarine,2);
            LineArt(PolygonOf([nose,nose-d*9+side*4,nose-d*9-side*4]),Brushes.Aquamarine,1,Brushes.Aquamarine);
            Caption("Forward",nose+side*12,Brushes.Aquamarine);
        }
        if(placingRobot) return true;
        double size=2*Vector3D.DotProduct(pivot-Lens.Position,Forward(current))*Math.Tan(Lens.FieldOfView*Math.PI/360)*70/Stage.ActualWidth;
        if(tool==Tool.Rotate)
        {
            var ring=PolygonOf(Enumerable.Range(0,97).Select(i=>At(new(size*Math.Cos(i*Math.Tau/96),size*Math.Sin(i*Math.Tau/96),0))),false);
            LineArt(ring,axes[2],2); handles.Add(new(2,false,ring));
        }
        else if(tool==Tool.Move)
        {
            for(int i=0;i<2;i++)
            {
                Point end=At(Unit(i)*size);var axis=end-center;
                if(axis.Length<1)continue;
                axis.Normalize();var side=new Vector(-axis.Y,axis.X);
                var shape=new LineGeometry(center,end);LineArt(shape,axes[i],3);
                var tip=PolygonOf([end,end-axis*10+side*4,end-axis*10-side*4]);LineArt(tip,axes[i],1,axes[i]);
                handles.Add(new(i,false,shape));handles.Add(new(i,false,tip));
            }
            var hub=new RectangleGeometry(new Rect(center-new Vector(6,6),new Size(12,12)));
            LineArt(hub,Brushes.White,1,Brushes.Silver); handles.Add(new(3,true,hub));
        }
        return true;
    }
}
