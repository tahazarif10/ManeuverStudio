using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private readonly Dictionary<string,Model3DGroup> assetModels=new();
    private readonly ModelVisual3D ghost=new();
    private LabObject? placement;
    private AssemblyPrefab? placingPrefab;
    private PrefabCard? waitingForPrefab;
    private Point? prefabDrop;
    private Rect3D prefabBounds;
    private Vector3D prefabTarget;
    private Model3DGroup? prefabGhost;
    private LabObject[]? prefabItems;
    private GateMarker? pendingMarker;
    private int replaceMarker=-1;
    private LabObject[]? pending;
    private bool valid;
    private Point? dragStart;
    private FrameworkElement? dragSource;

    private static Material PaintMaterial(string hex,Color? tint,bool print,string finish="Default")
    {
        var color=(Color)ColorConverter.ConvertFromString(hex);
        if (tint is Color feedback && !print)
            color=Color.FromArgb(125,(byte)((color.R+feedback.R*2)/3),(byte)((color.G+feedback.G*2)/3),(byte)((color.B+feedback.B*2)/3));
        var mat=new MaterialGroup();
        mat.Children.Add(new DiffuseMaterial(new SolidColorBrush(color)));
        if (print) mat.Children.Add(new EmissiveMaterial(new SolidColorBrush(color)));
        else
        {
            var (specular,power)=Equipment.Finish(finish);
            byte c=(byte)(specular*255);
            mat.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(c,c,c)),power));
        }
        mat.Freeze();
        return mat;
    }

    private Model3DGroup GeometryFor(LabObject item, Color? tint)
    {
        string key=item.AssetId+"|"+string.Join(";",item.Parameters??[])+
            "|"+string.Join(";",item.Finishes??[])+"|"+string.Join(";",item.Colors)+tint;
        if (assetModels.TryGetValue(key,out var existing)) return existing;
        var result=new Model3DGroup();
        foreach (var group in item.Asset.Geometry.Model.Children.OfType<GeometryModel3D>().GroupBy(p=>(Color:item.Paint(p),Finish:item.FinishOf(p))))
        {
            var mesh=new MeshGeometry3D();
            foreach (var part in group)
            {
                var source=(MeshGeometry3D)part.Geometry;
                int start=mesh.Positions.Count;
                foreach (var p in source.Positions) mesh.Positions.Add(p);
                foreach (var index in source.TriangleIndices) mesh.TriangleIndices.Add(start+index);
            }
            result.Children.Add(new GeometryModel3D(mesh,PaintMaterial(group.Key.Color,tint,false,group.Key.Finish)));
        }
        result.Freeze();
        if (assetModels.Count>=64) assetModels.Clear();
        return assetModels[key]=result;
    }

    private static readonly Lazy<Material[]> ContactMaterials = new(() =>
        Enumerable.Range(0,16).Select(level=>{
            var brush=new RadialGradientBrush();
            byte alpha=(byte)(148/(1+level*.24));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(alpha,18,21,24),0));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(alpha*.65),18,21,24),.4));
            brush.GradientStops.Add(new GradientStop(Color.FromArgb(0,18,21,24),1));
            Material material=new DiffuseMaterial(brush);
            material.Freeze();
            return material;
        }).ToArray());

    private static void AddContact(Model3DGroup result,LabObject item)
    {
        var bounds=item.Asset.Bounds;
        var world=new MatrixTransform3D(item.Transform).TransformBounds(bounds);
        double height=Math.Max(0,world.Z);
        double spread=Math.Min(height*.32,1.2);
        var mesh=new MeshGeometry3D();
        void Shadow(double x,double y,double width,double depth)
        {
            int start=mesh.Positions.Count;
            foreach (var corner in UV)
            {
                mesh.Positions.Add(new Point3D(x+(corner.X-.5)*(width+spread),y+(.5-corner.Y)*(depth+spread),.0008));
                mesh.TextureCoordinates.Add(corner);
            }
            foreach (int i in new[]{0,1,2,0,2,3}) mesh.TriangleIndices.Add(start+i);
        }
        double w=bounds.SizeX*item.Scale.X,d=bounds.SizeY*item.Scale.Y;
        if (item.AssetId is not ("gate" or "ring")) Shadow(0,0,w*1.6,d*1.45);
        if (item.AssetId is "gate" or "ring")
            foreach (int side in new[]{-1,1})
                Shadow(side*(item.AssetId=="gate" ? item.Value("width")+item.Value("frame") : item.Value("spacing"))*.5*item.Scale.X,0,item.Value("sole")*3*item.Scale.X,item.Value("foot")*1.8*item.Scale.Y);
        var frame=Matrix3D.Identity;
        frame.Rotate(new Quaternion(Unit(2),item.Rotation.Z));
        frame.Translate(new Vector3D(item.Position.X,item.Position.Y,0));
        result.Children.Add(new GeometryModel3D(mesh,ContactMaterials.Value[Math.Min(15,(int)(height*10))]) {Transform=new MatrixTransform3D(frame)});
    }

    private Model3DGroup MakeModel(LabObject item,Color? tint=null,bool contact=true)
    {
        var result=new Model3DGroup();
        if (!item.StandaloneMarker)
        {
            if (tint==null && contact) AddContact(result,item);
            var body=new Model3DGroup {Transform=new MatrixTransform3D(item.Transform)};
            body.Children.Add(GeometryFor(item,tint));
            result.Children.Add(body);
        }
        foreach (var tag in item.Markers)
        {
            foreach (var group in LabGeometry.Print(item,tag).GroupBy(p=>p.Color))
            {
                var mesh=new MeshGeometry3D();
                foreach (var p in group)
                {
                    int start=mesh.Positions.Count;
                    foreach (var point in p.Mesh.Positions) mesh.Positions.Add(p.Transform.Transform(point));
                    foreach (var i in p.Mesh.TriangleIndices) mesh.TriangleIndices.Add(start+i);
                }
                result.Children.Add(new GeometryModel3D(mesh,PaintMaterial(group.Key,null,true)));
            }
        }
        result.Freeze();
        return result;
    }

    private readonly ModelVisual3D staticBatch=new();
    private LabObject[] batched=[];

    // Bake repeated, unselected instances into shared material batches only when
    // their membership changes. Camera movement and active drags reuse these meshes.
    private void UpdateBatch(LabObject[] items)
    {
        if (items.SequenceEqual(batched)) return;
        batched=items;
        if (items.Length==0)
        {
            Scene.Children.Remove(staticBatch);
            staticBatch.Content=null;
            return;
        }
        var batches=new Dictionary<Material,MeshGeometry3D>();
        void Append(GeometryModel3D part,Matrix3D matrix)
        {
            var source=(MeshGeometry3D)part.Geometry;
            if (!batches.TryGetValue(part.Material,out var target))
                batches[part.Material]=target=new MeshGeometry3D();
            int start=target.Positions.Count;
            foreach (var point in source.Positions) target.Positions.Add(matrix.Transform(point));
            foreach (var uv in source.TextureCoordinates) target.TextureCoordinates.Add(uv);
            foreach (var i in source.TriangleIndices) target.TriangleIndices.Add(start+i);
        }
        foreach (var item in items)
        {
            var transform=item.Transform;
            foreach (GeometryModel3D part in GeometryFor(item,null).Children) Append(part,transform);
            var shadows=new Model3DGroup();
            AddContact(shadows,item);
            foreach (GeometryModel3D part in shadows.Children) Append(part,part.Transform.Value);
        }
        var group=new Model3DGroup();
        foreach (var (mat,mesh) in batches) group.Children.Add(new GeometryModel3D(mesh,mat));
        group.Freeze();
        staticBatch.Content=group;
        if (!Scene.Children.Contains(staticBatch)) Scene.Children.Add(staticBatch);
    }

    private void RenderScene(LabObject[]? preview=null)
    {
        if (!editingReady) return;
        var items=preview??Objects;
        var visible=items.Where(o=>o.Visible).Select(o=>o.Id).ToHashSet();
        UpdateBatch(items.Length<16 ? [] : items.Where(o=>o.Visible && o.Markers.Length==0 && !selected.Contains(o.Id))
            .GroupBy(o=>o.AssetId).Where(g=>g.Count()>=4).SelectMany(g=>g).ToArray());
        visible.ExceptWith(batched.Select(o=>o.Id));
        foreach (var id in instances.Keys.Where(id=>!visible.Contains(id)).ToArray())
        {
            Scene.Children.Remove(instances[id].Visual);
            instances.Remove(id);
        }
        foreach (var item in items)
        {
            if (!visible.Contains(item.Id)) continue;
            if (!instances.TryGetValue(item.Id,out var old))
            {
                old=(item,new ModelVisual3D());
                Scene.Children.Add(old.Visual);
            }
            else if (old.Item==item) continue;
            old.Visual.Content=MakeModel(item);
            instances[item.Id]=(item,old.Visual);
        }
        PresentDecals(items);
        RenderRobot();
        DrawTools();
    }

    private (Point3D Eye,Vector3D Ray) RayAt(Point point)
    {
        var front=Forward(current);
        var right=Vector3D.CrossProduct(front,new(0,0,1));
        right.Normalize();
        var up=Vector3D.CrossProduct(right,front);
        double slope=2*Math.Tan(Lens.FieldOfView*Math.PI/360)/Stage.ActualWidth;
        var ray=front+slope*((point.X-Stage.ActualWidth/2)*right+(Stage.ActualHeight/2-point.Y)*up);
        ray.Normalize();
        return (Lens.Position,ray);
    }

    private record Hit(LabObject? Item,Point3D Point,Vector3D Normal,int Part,int Triangle=-1,double A=0,double B=0);
    private Hit? Pick(Point pixel,bool floor=true)
    {
        var (eye,ray)=RayAt(pixel);
        return PickRay(eye, ray, floor);
    }

    private Hit? PickRay(Point3D eye, Vector3D ray, bool floor)
    {
        double best=double.PositiveInfinity;
        Hit? hit=null;
        if (floor && ray.Z< -1e-8 && eye.Z>0)
        {
            best=-eye.Z/ray.Z;
            hit=new(null,eye+ray*best,Unit(2),-1);
        }
        if (floor && (placement?.StandaloneMarker==true || pendingMarker!=null || placingDecal!=null))
        {
            if ((pendingMarker!=null || placingDecal!=null) && ray.Z>1e-8)
            {
                double t=(5.39-eye.Z)/ray.Z;
                var point=eye+ray*t;
                if (t>=.035 && t<best && Math.Abs(point.X)<=8 && Math.Abs(point.Y)<=8)
                {
                    best=t;
                    hit=new(null,point,-Unit(2),-1);
                }
            }
            foreach (var normal in new[] { Unit(0),-Unit(0),Unit(1),-Unit(1) })
            {
                double approach=Vector3D.DotProduct(ray,normal);
                if (approach>=-1e-8) continue;
                double t=(-8-Vector3D.DotProduct((Vector3D)eye,normal))/approach;
                if (t<.035 || t>=best) continue;
                var point=eye+ray*t;
                if (Math.Abs(point.X)>8.000001 || Math.Abs(point.Y)>8.000001 || point.Z<0 || point.Z>5.39) continue;
                best=t;
                hit=new(null,point,normal,-1);
            }
        }
        foreach (var o in Objects)
        {
            if (!o.Visible || (pendingMarker!=null || placingDecal!=null) && o.StandaloneMarker) continue;
            if (o.StandaloneMarker)
            {
                var marker=o.Markers[0];
                var inverseMarker=o.MarkerFrame(marker);
                inverseMarker.Invert();
                var localEye=inverseMarker.Transform(eye);
                var localRay=inverseMarker.Transform(ray);
                if (localRay.Z>=-1e-8) continue;
                double t=-localEye.Z/localRay.Z;
                var local=localEye+localRay*t;
                double half=marker.OuterRadius;
                if (t>=.035 && t<best && Math.Abs(local.X)<=half && Math.Abs(local.Y)<=half)
                {
                    best=t;
                    hit=new(o,eye+ray*t,Unit(2),0);
                }
                continue;
            }
            var inverse=o.Transform;
            inverse.Invert();
            var origin=inverse.Transform(eye);
            var d=inverse.Transform(ray);
            var hulls=o.Asset.Geometry.CollisionHulls;
            for (int i=0;i<hulls.Count;i++)
            {
                var mesh=hulls[i];
                var indices=mesh.TriangleIndices;
                for (int j=0;j<indices.Count;j+=3)
                {
                    var p=mesh.Positions[indices[j]];
                    var u=mesh.Positions[indices[j+1]]-p;
                    var v=mesh.Positions[indices[j+2]]-p;
                    var cross=Vector3D.CrossProduct(d,v);
                    double det=Vector3D.DotProduct(u,cross);
                    if (det<=1e-12) continue;
                    double a=Vector3D.DotProduct(origin-p,cross)/det;
                    if (a<0 || a>1) continue;
                    var q=Vector3D.CrossProduct(origin-p,u);
                    double b=Vector3D.DotProduct(d,q)/det;
                    if (b<0 || a+b>1) continue;
                    double t=Vector3D.DotProduct(v,q)/det;
                    if (t<.035 || t>=best) continue;
                    best=t;
                    var normal=Vector3D.CrossProduct(u,v);
                    normal.Normalize();
                    hit=new(o,eye+ray*t,normal,i,j,a,b);
                }
            }
        }
        return hit;
    }

    private void PickObject(Point p)
    {
        var hit=Pick(p);
        if (HitRobot(p,hit)) { SelectRobot(); return; }
        robotSelected=false;
        if (hit?.Item is {} item)
        {
            if (Select(item.Id,Extend,focusOnClick)) focusOnClick=false;
        }
        else
        {
            selected.Clear();
            RefreshInspector();
            SelectRoom(Stage,new RoutedEventArgs());
        }
    }

    private void InitializeDrag()
    {
        foreach (var source in new FrameworkElement[]{RobotCard,Tiles,AddTag,MoveTag,CopyTag,MarkerList})
        {
            source.PreviewMouseLeftButtonDown+=(_,e)=>
            {
                if (source==Tiles && ItemsControl.ContainerFromElement(Tiles,e.OriginalSource as DependencyObject) is not ListBoxItem) return;
                dragSource=source;
                dragStart=e.GetPosition(this);
            };
        }
        PreviewMouseMove+=(_,e)=>
        {
            if (e.LeftButton!=MouseButtonState.Pressed || dragStart is not Point start || dragSource==null) return;
            if ((e.GetPosition(this)-start).Length<6) return;
            var source=dragSource;
            dragStart=null;
            if (source==RobotCard) { StartRobot(source,e); if(placingRobot) Stage.CaptureMouse(); }
            else if (source==Tiles) StartPlacement(source,e);
            else NewMarker(source,e);
            if (placement!=null || placingPrefab!=null || waitingForPrefab!=null || pendingMarker!=null) Stage.CaptureMouse();
        };
        PreviewMouseLeftButtonUp+=(_,_)=>dragStart=null;
    }

    private void StartPlacement(object sender,RoutedEventArgs e)
    {
        CancelGesture();
        if (Tiles.SelectedItem is PrefabCard card)
        {
            if (selectedPrefab==null)
            {
                if (sender==Tiles)
                {
                    waitingForPrefab=card;
                    Stage.Focus();
                    StatusText="Loading prefab…";
                    card.Load();
                }
                return;
            }
            placingPrefab=selectedPrefab;
            prefabBounds=PrefabBounds(placingPrefab);
            prefabGhost=PrefabModel(placingPrefab);
            prefabItems=placingPrefab.Instantiate(placingPrefab.Origin.ToVector(),new(),Groups).Items;
        }
        else if (Tiles.SelectedItem is WorldAsset asset)
        {
            RememberSelection();
            placement=LabObject.Create(asset,new());
        }
        else return;
        Stage.Focus();
        StatusText="Pick a surface · Esc to cancel";
        Stage.Cursor=Cursors.Cross;
    }

    private double Quantize(double value,double step) => Snap.IsChecked==true ? Math.Round(value/step)*step : value;

    private void UpdatePlacement(Point mouse)
    {
        var hit=Pick(mouse);
        if (hit==null || !new Rect(Stage.RenderSize).Contains(mouse))
        {
            valid=false;
            ghost.Content=null;
            StatusText="Point at the laboratory floor or a surface.";
            return;
        }
        if (pendingMarker!=null) { PreviewMarker(hit); return; }
        if (placement==null && placingPrefab==null) return;
        var p=hit.Point;
        var normal=hit.Item?.Frame.Transform(hit.Normal)??hit.Normal;
        var b=placingPrefab!=null ? prefabBounds : new MatrixTransform3D(placement!.Transform).TransformBounds(placement!.Asset.Bounds);
        double extent=.5*(Math.Abs(normal.X)*b.SizeX+Math.Abs(normal.Y)*b.SizeY+Math.Abs(normal.Z)*b.SizeZ);
        var target=new Vector3D(Quantize(p.X,Step),Quantize(p.Y,Step),p.Z+b.SizeZ/2);
        target+=normal*(extent-Vector3D.DotProduct(target-(Vector3D)p,normal));
        target.Z-=b.SizeZ/2;
        if (Math.Abs(target.Z)<1e-8) target.Z=0;
        if (placingPrefab!=null)
        {
            var delta=target-Foot(b);
            prefabTarget=placingPrefab.Origin.ToVector()+delta;
            pending=[..Objects,..prefabItems!.Select(o=>o with {Position=o.Position+delta.ToProject()})];
            var problem=Check(pending);
            valid=problem==null;
            ghost.Content=prefabGhost;
            ghost.Transform=new TranslateTransform3D(delta);
            if (!Scene.Children.Contains(ghost)) Scene.Children.Add(ghost);
            StatusText=problem??$"{placingPrefab.Name} · {target.X:F2}, {target.Y:F2}, {target.Z:F2} m";
            return;
        }
        if (placement==null) return;
        var item=placement with {Position=target.ToProject()};
        if (placement.StandaloneMarker)
        {
            normal.Normalize();
            item=placement with
            {
                Position=((Vector3D)p+normal*.0002).ToProject(),
                Rotation=new(-Math.Asin(Math.Clamp(normal.Y,-1,1))*180/Math.PI,
                    Math.Atan2(normal.X,normal.Z)*180/Math.PI,0)
            };
            target=item.Position.ToVector();
        }
        pending=[..Objects,item];
        var error=Check(pending);
        valid=error==null;
        ghost.Content=MakeModel(item,valid ? Colors.Aquamarine : Colors.Red);
        if (!Scene.Children.Contains(ghost)) Scene.Children.Add(ghost);
        StatusText=error??$"{item.Name} · {target.X:F2}, {target.Y:F2}, {target.Z:F2} m";
        DrawTools();
    }

    private void ConfirmPlacement(Point p)
    {
        UpdatePlacement(p);
        if (!valid || pending==null) return;
        if (placingPrefab is {} prefab)
        {
            CancelGesture();
            InsertPrefab(prefab,prefabTarget,new());
            return;
        }
        var items=pending;
        bool marker=pendingMarker!=null;
        int markerIndex=destinationIndex;
        CancelGesture();
        if (marker)
        {
            markerSelection=markerIndex;
            Commit(items,[markerDestination],"Marker mounted");
            Markers.IsExpanded=true;
        }
        else
        {
            tool=Tool.Move;
            TransformSection.IsExpanded=true;
            UpdateTool();
            Commit(items,[items[^1].Id],"Placed");
            if (!inspectorOpen) ToggleInspector(Stage,new RoutedEventArgs());
            StudioMotion.Reveal(EditPanel,200);
            RevealTools();
        }
        Stage.Focus();
    }

    private void CancelGesture()
    {
        if (!editingReady) return;
        bool reset=pending!=null || handle!=null || placingRobot || robotAxis>=0;
        CancelRobotGesture();
        placement=null;
        placingPrefab=null;
        waitingForPrefab=null;
        prefabDrop=null;
        prefabGhost=null;
        prefabItems=null;
        ghost.Transform=Transform3D.Identity;
        pendingMarker=null;
        if(placingDecal!=null){placingDecal=null;ShowDecal();}
        markerDragStart=null;
        pending=null;
        pendingGroups=null;
        handle=null;
        dragStart=null;
        Scene.Children.Remove(ghost);
        ghost.Content=null;
        Stage.Cursor=Cursors.Arrow;
        if (Stage.IsMouseCaptured) Stage.ReleaseMouseCapture();
        if (reset) { RenderScene(); RefreshInspector(); }
    }

    private bool BeginPointer(MouseButtonEventArgs e)
    {
        if (e.ChangedButton!=MouseButton.Left) return false;
        var pt=e.GetPosition(Stage);
        if (placingDecal!=null) { Stage.CaptureMouse(); return true; }
        if (RobotDown(pt)) return true;
        if (placement!=null || placingPrefab!=null || pendingMarker!=null)
        {
            Stage.CaptureMouse();
            return true;
        }
        if (Active is {Locked:false,Visible:true} gate)
        {
            if (StartHandle(pt)) return true;
            if (PickMarker(gate,pt))
            {
                Stage.CaptureMouse();
                return true;
            }
        }
        return false;
    }

    private bool UpdatePointer(MouseEventArgs e)
    {
        if (markerDragStart is Point start && e.LeftButton==MouseButtonState.Pressed)
        {
            if ((e.GetPosition(Stage)-start).Length<5) return true;
            markerDragStart=null;
            pendingMarker=CurrentMarker;
            replaceMarker=markerSelection;
        }
        if (RobotMove(e.GetPosition(Stage))) return true;
        if (handle!=null) { DragHandle(e.GetPosition(Stage)); return true; }
        if (placement==null && placingPrefab==null && pendingMarker==null) return false;
        UpdatePlacement(e.GetPosition(Stage));
        return true;
    }

    private bool FinishPointer(MouseButtonEventArgs e)
    {
        if (e.ChangedButton!=MouseButton.Left) return false;
        if (waitingForPrefab!=null)
        {
            Stage.ReleaseMouseCapture();
            var point=e.GetPosition(Stage);
            if (new Rect(Stage.RenderSize).Contains(point)) prefabDrop=point;
            else CancelGesture();
            return true;
        }
        if (placingDecal!=null) { Stage.ReleaseMouseCapture(); PlaceDecal(e.GetPosition(Stage)); return true; }
        if (RobotUp(e.GetPosition(Stage))) return true;
        if (markerDragStart!=null)
        {
            markerDragStart=null;
            Stage.ReleaseMouseCapture();
            return true;
        }
        if (handle!=null)
        {
            var before=selected.ToArray();
            var result=pending;
            var movedGroups=pendingGroups;
            pendingGroups=null;
            handle=null;
            pending=null;
            Stage.ReleaseMouseCapture();
            if (result!=null && Commit(result,before,"Transform applied",movedGroups:movedGroups) && Snap.IsChecked==true)
                StudioMotion.Reveal(Overlay,140,.67);
            return true;
        }
        if (placement==null && placingPrefab==null && pendingMarker==null) return false;
        Stage.ReleaseMouseCapture();
        if (new Rect(Stage.RenderSize).Contains(e.GetPosition(Stage))) ConfirmPlacement(e.GetPosition(Stage));
        else CancelGesture();
        return true;
    }
}
