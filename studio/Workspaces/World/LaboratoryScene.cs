using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

// U and V are gate-local metres, relative to the centre of the selected rail face.
// Scale moves the anchor, while the printed pattern and plate stay in physical metres.
internal sealed record GateMarker([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Id, double Size, int Rail, int Face, double U, double V,
    double Angle = 0, bool Plate = true, double Margin = .008, string? Family = MarkerPatterns.AprilTag, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanarMount? Mount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? QuietZone = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CardColor = null)
{
    internal const string CardAsset = "color-card";
    internal static readonly GateMarker RedCard = new(null,.15,0,2,0,0,Plate:false,Family:null,QuietZone:0,CardColor:"#FF0000");
    internal double WhiteMargin => QuietZone ?? (CardColor!=null ? 0 : Size/MarkerPatterns.Definition(Family!).Cells);
    internal double TotalSize => Size+2*WhiteMargin;
    internal double OuterRadius => TotalSize/2+(Plate ? Margin : 0);
}

internal sealed record LabObject(Guid Id, string AssetId, string Name, Vector3D Position, Vector3D Rotation,
    Vector3D Scale, bool Visible, bool Locked, Dictionary<string,string> Colors, GateMarker[] Markers,
    Dictionary<string,double>? Parameters=null, Dictionary<string,string>? Finishes=null)
{
    [JsonIgnore] public WorldAsset Asset => Equipment.Resolve(this);
    [JsonIgnore] public bool StandaloneMarker => AssetId==GateMarker.CardAsset || MarkerPatterns.ForAsset(AssetId) is not null;
    [JsonIgnore] public Matrix3D Frame
    {
        get
        {
            var frame = Matrix3D.Identity;
            frame.Rotate(new Quaternion(new(1,0,0), Rotation.X));
            frame.Rotate(new Quaternion(new(0,1,0), Rotation.Y));
            frame.Rotate(new Quaternion(new(0,0,1), Rotation.Z));
            frame.Translate(Position);
            return frame;
        }
    }

    [JsonIgnore] public Matrix3D Transform
    {
        get
        {
            var m = Frame;
            m.ScalePrepend(Scale);
            return m;
        }
    }

    public static LabObject Create(WorldAsset asset, Vector3D pos) =>
        asset.Preset is {} template ? template with {Id=Guid.NewGuid(),Position=pos} :
            new(Guid.NewGuid(),asset.Id,asset.Name,pos,new(),new(1,1,1),true,false,new(),
                asset.Id==GateMarker.CardAsset ? [GateMarker.RedCard] :
                MarkerPatterns.ForAsset(asset.Id) is {} family ? [new(0,.16,0,2,0,0, Plate:false, Family:family)] : []);

    public static Color Original(GeometryModel3D part) =>
        ((SolidColorBrush)((DiffuseMaterial)((MaterialGroup)part.Material).Children[0]).Brush).Color;

    public static string Hex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    private static readonly string[] faces=["Front","Rear","Left","Right","Top","Bottom"];
    public string RegionOf(GeometryModel3D part)
    {
        if (AssetId is "box" or "cylinder")
        {
            int index=Asset.Geometry.Model.Children.IndexOf(part)-Asset.Geometry.Model.Children.Count+Asset.Geometry.CollisionHulls.Count;
            if (AssetId=="box" && Parameters!=null) return faces[index];
            if (AssetId=="cylinder" && index>0) return index==1 ? "Bottom cap" : "Top cap";
        }
        var original=Hex(Original(part));
        // Keep older individually painted support posts editable.
        if (AssetId=="gate" && original=="#3D4146" && !Colors.ContainsKey(original) && Finishes?.ContainsKey(original)!=true)
            return "#50545B";
        return original;
    }
    public string BaseColor(string key)=>key.StartsWith('#') ? key : AssetId=="box" ? "#5DA3E8" : "#E7B567";
    public string ColorFor(string key)=>Colors.GetValueOrDefault(key,Colors.GetValueOrDefault(BaseColor(key),BaseColor(key)));
    public string Paint(GeometryModel3D part)=>ColorFor(RegionOf(part));
    public string FinishOf(GeometryModel3D part)=>Finishes?.GetValueOrDefault(RegionOf(part))??"Default";

    public IEnumerable<string> Regions()=>AssetId=="box" ? faces : Asset.Geometry.Model.Children.OfType<GeometryModel3D>()
        .Select(RegionOf).Where(key=>key!="#18222A").Distinct();

    // Rails in the geometry are left upright, sill, right upright, lintel.
    public (Point3D Origin, Vector3D Right, Vector3D Up, Vector3D Normal, double Width, double Height) Surface(int rail,int face)
    {
        var b = AssetId=="pad" ? Asset.Bounds : Asset.Geometry.CollisionHulls[^(4-rail)].Bounds;
        Vector3D x=new(1,0,0), y=new(0,1,0), z=new(0,0,1);
        var (right,up) = face switch
        {
            0 => (x,z), 1 => (-x,z), 2 => (x,y), 3 => (x,-y), 4 => (-y,z), _ => (y,z)
        };
        var normal=Vector3D.CrossProduct(right,up);
        var size=new Vector3D(b.SizeX,b.SizeY,b.SizeZ);
        var origin=new Point3D(b.X,b.Y,b.Z)+size*.5+normal*(Math.Abs(Vector3D.DotProduct(size,normal))*.5);
        return (origin,right,up,normal,Math.Abs(Vector3D.DotProduct(size,right)),Math.Abs(Vector3D.DotProduct(size,up)));
    }

    public Matrix3D MarkerFrame(GateMarker marker)
    {
        if (marker.Mount is {} mount) return mount.Frame(this, marker);
        if (StandaloneMarker) return Frame;
        var face=Surface(marker.Rail,marker.Face);
        var origin=Transform.Transform(face.Origin+face.Right*marker.U+face.Up*marker.V);
        var u=Frame.Transform(face.Right);
        var v=Frame.Transform(face.Up);
        var n=Frame.Transform(face.Normal);
        var m=new Matrix3D(u.X,u.Y,u.Z,0,v.X,v.Y,v.Z,0,n.X,n.Y,n.Z,0,origin.X,origin.Y,origin.Z,1);
        m.RotatePrepend(new Quaternion(new(0,0,1),marker.Angle));
        return m;
    }
}

internal static class LabGeometry
{
    private static readonly Dictionary<(string? Family,int? Id,string? Color,double Size,bool Plate,double Margin,double WhiteMargin), AssetGeometry> Prints = new();

    internal record Part(MeshGeometry3D Mesh, Matrix3D Transform, string Color, bool Solid, bool Print=false,string Finish="Default")
    {
        public Point3D[] Vertices() => Mesh.Positions.Distinct().Select(p=>Transform.Transform(p)).ToArray();
    }

    public static IEnumerable<Part> Parts(LabObject item)
    {
        var transform=item.Transform;
        if (!item.StandaloneMarker)
            foreach (var model in item.Asset.Geometry.Model.Children.OfType<GeometryModel3D>())
            {
                var mesh=(MeshGeometry3D)model.Geometry;
                yield return new(mesh,transform,item.Paint(model),item.Asset.Geometry.CollisionHulls.Contains(mesh),Finish:item.FinishOf(model));
            }
        foreach (var marker in item.Markers)
            foreach (var part in Print(item,marker)) yield return part;
    }

    public static IEnumerable<Part> Print(LabObject item, GateMarker marker)
    {
        var frame=item.MarkerFrame(marker);
        var key=(marker.Family,marker.Id,marker.CardColor,marker.Size,marker.Plate,marker.Margin,marker.WhiteMargin);
        if (!Prints.TryGetValue(key,out var geometry))
        {
            geometry=new AssetGeometry();
            BuildPrint(geometry,marker);
            geometry.Model.Freeze();
            if (Prints.Count>=256) Prints.Clear();
            Prints.Add(key,geometry);
        }
        foreach (var part in geometry.Model.Children.OfType<GeometryModel3D>())
        {
            string color=LabObject.Hex(LabObject.Original(part));
            yield return new((MeshGeometry3D)part.Geometry,frame,color,marker.CardColor==null && marker.Mount==null && !item.StandaloneMarker && color!="#000000",true);
        }
    }

    internal static void BuildPrint(AssetGeometry geometry, GateMarker marker)
    {
        if (marker.CardColor is {} color)
        {
            if (marker.WhiteMargin>0)
                geometry.Box(0,0,.001,marker.TotalSize,marker.TotalSize,.001,"#FFFFFF");
            geometry.Box(0,0,.0016,marker.Size,marker.Size,.0002,color);
            return;
        }
        var rows=MarkerPatterns.Read(marker.Family!,marker.Id!.Value);
        double cell=marker.Size/rows.Length;
        double side=marker.TotalSize;
        double middle=(rows.Length-1)*.5;
        double baseZ=marker.Plate ? .008 : .0005;
        if (marker.Plate)
            geometry.Box(0,0,.004,side+2*marker.Margin,side+2*marker.Margin,.008,"#303840");
        geometry.Box(0,0,baseZ+.0005,side,side,.001,"#FFFFFF");
        for (int row=0; row<rows.Length; row++)
        {
            int bits=rows[row];
            for (int col=0; col<rows.Length; col++)
            {
                if ((bits & (128>>col))!=0) continue;
                int start=col;
                while (col<rows.Length-1 && (bits & (64>>col))==0) col++;
                geometry.Box(((start+col)*.5-middle)*cell,(middle-row)*cell,baseZ+.0011,
                    cell*(col-start+1),cell,.0002,"#000000");
            }
        }
    }

    public static void Require(LabObject[]? objects,string? preset)
    {
        if (objects is not {Length:>0}) return;
        if (preset!=StudioProject.LaboratoryWorld || objects.Any(o=>o==null || o.Id==Guid.Empty)
            || objects.Select(o=>o.Id).Distinct().Count()!=objects.Length)
            throw new InvalidDataException("Invalid laboratory scene or duplicate object identity.");
        foreach (var item in objects)
        {
            var error=Validate(item);
            if (error!=null) throw new InvalidDataException(error);
        }
        var errorMessage=Intersection(objects,null);
        if (errorMessage!=null) throw new InvalidDataException(errorMessage);
    }

    public static string? Validate(LabObject item,bool checkAutoFootprint=false)
    {
        static bool Finite(Vector3D vector) => double.IsFinite(vector.LengthSquared);
        if (!WorldAsset.Library.Any(a=>a.Id==item.AssetId) || string.IsNullOrWhiteSpace(item.Name)
            || item.Name.Length>64 || !Finite(item.Position) || !Finite(item.Rotation) || !Finite(item.Scale)
            || item.Scale.X<.01 || item.Scale.Y<.01 || item.Scale.Z<.01 || item.Colors==null || item.Markers==null)
            return "Invalid object or transform. Minimum scale is 0.01.";
        if (Equipment.Validate(item) is {} problem) return problem;
        var regions=item.Regions().ToHashSet();
        if (item.AssetId=="box") regions.Add("#5DA3E8");
        // Turning off a marking must not discard its color or finish.
        if (item.AssetId is "cone" or "pad") regions.Add("#FAFCFF");
        if (item.Finishes?.Any(p=>!regions.Contains(p.Key) || !Equipment.Finishes.Contains(p.Value))==true)
            return "Invalid material.";
        foreach (var (key,value) in item.Colors)
            if (!regions.Contains(key) || value is not {Length:7} || value[0]!='#' || !value.Skip(1).All(Uri.IsHexDigit))
                return "Invalid material color.";
        var boards=new List<Hull>();
        if (item.StandaloneMarker && item.Markers.Length!=1)
            return "A standalone marker must contain one pattern.";
        foreach (var tag in item.Markers)
        {
            if (tag==null || (tag.Mount==null && !item.StandaloneMarker && item.AssetId is not ("gate" or "pad")) ||
                (tag.Mount==null && item.AssetId=="pad" && (tag.Rail!=0 || tag.Face!=2)) ||
                (item.AssetId==GateMarker.CardAsset && tag.CardColor==null) ||
                (tag.CardColor is {} rgb
                    ? rgb.Length!=7 || rgb[0]!='#' || !rgb.Skip(1).All(Uri.IsHexDigit) || tag.Plate ||
                      tag.Id!=null || tag.Family!=null || tag.QuietZone==null ||
                      (item.AssetId!=GateMarker.CardAsset && tag.Mount==null)
                    : tag.Id is not int id || id<0 || tag.Family==null || id>=MarkerPatterns.Definition(tag.Family).Count) || tag.Rail is <0 or >3 || tag.Face is <0 or >5
                || !double.IsFinite(tag.Size+tag.U+tag.V+tag.Angle+tag.Margin) || tag.Size<=0 || tag.Margin<0 || tag.QuietZone<0 || !double.IsFinite(tag.TotalSize+2*tag.Margin))
                return "Check the marker family, ID, size and mount.";
            if (tag.Mount is {} mount)
            {
                if (!mount.Valid(item,tag,checkAutoFootprint || tag.QuietZone.HasValue)) return "Marker does not fit its mounting surface. Adjust the print or its position.";
            }
            else if (item.StandaloneMarker) continue;
            else
            {
                var s=item.Surface(tag.Rail,tag.Face);
                double edge=tag.TotalSize/2*
                    (Math.Abs(Math.Cos(tag.Angle*Math.PI/180))+Math.Abs(Math.Sin(tag.Angle*Math.PI/180)));
                double extra=tag.Plate ? 0 : edge;
                if (item.AssetId=="pad" && item.Value("circle")==1)
                {
                    double radians=tag.Angle*Math.PI/180;
                    double radius=tag.Plate ? 0 : tag.TotalSize/(2*item.Scale.X);
                    double x=radius*Math.Cos(radians),y=radius*Math.Sin(radians);
                    bool Inside(double u,double v)=>(tag.U+u)*(tag.U+u)+(tag.V+v)*(tag.V+v)<=s.Width*s.Width/4+1e-12;
                    if (!(Inside(x-y,x+y) && Inside(x+y,y-x) && Inside(-x+y,-x-y) && Inside(-x-y,x-y)))
                        return "Marker outside circular pad.";
                }
                if ((s.Width/2-Math.Abs(tag.U))*item.Transform.Transform(s.Right).Length+1e-8<extra ||
                    (s.Height/2-Math.Abs(tag.V))*item.Transform.Transform(s.Up).Length+1e-8<extra)
                    return "Keep the anchor on the rail. Use a plate for overhang.";
            }
            var board=new Hull(Print(item,tag).First().Vertices());
            if (boards.Any(other=>Overlap(board,other))) return "Marker plates overlap.";
            boards.Add(board);
        }
        return null;
    }

    internal static bool Collides(Point3D[][] robot,LabObject[] objects)
    {
        var pieces=robot.Select(points=>new Hull(points)).ToArray();
        var bounds=BoundsOf(pieces.SelectMany(h=>new[]{h.Bounds.Location,h.Bounds.Location+(Vector3D)h.Bounds.Size}));
        foreach (var item in objects.Where(o=>o.Visible))
        {
            if (item.Markers.Length==0 && !Crosses(bounds,new MatrixTransform3D(item.Transform).TransformBounds(item.Asset.Bounds))) continue;
            foreach (var part in Parts(item).Where(p=>p.Solid))
            {
                var hull=new Hull(part.Vertices());
                if (pieces.Any(p=>Crosses(p.Bounds,hull.Bounds) && Overlap(p,hull))) return true;
            }
        }
        return false;
    }

    private sealed class Hull(Point3D[] points)
    {
        public Rect3D Bounds { get; }=BoundsOf(points);
        public Point3D Support(Vector3D direction)
        {
            var best=points[0];
            foreach (var p in points) if (Vector3D.DotProduct(p-best,direction)>0) best=p;
            return best;
        }
    }

    public static Rect3D BoundsOf(IEnumerable<Point3D> points)
    {
        var box=Rect3D.Empty;
        foreach (var p in points) box.Union(p);
        return box;
    }

    private static bool Crosses(Rect3D a,Rect3D b) =>
        a.X+a.SizeX>b.X+1e-7 && b.X+b.SizeX>a.X+1e-7 && a.Y+a.SizeY>b.Y+1e-7 && b.Y+b.SizeY>a.Y+1e-7 &&
        a.Z+a.SizeZ>b.Z+1e-7 && b.Z+b.SizeZ>a.Z+1e-7;

    // Convex support mapping (GJK). Test individual solids, never fill the gate or tunnel aperture.
    private static bool Overlap(Hull a,Hull b)
    {
        if (!Crosses(a.Bounds,b.Bounds)) return false;
        Vector3D Support(Vector3D d) => a.Support(d)-b.Support(-d);
        static Vector3D Cross(Vector3D u,Vector3D v) => Vector3D.CrossProduct(u,v);
        static bool Towards(Vector3D axis,Vector3D origin) => Vector3D.DotProduct(axis,origin)>0;
        var simplex=new List<Vector3D>(4);
        Vector3D direction=new(1,.31,.17);
        for (int iteration=0;iteration<48;iteration++)
        {
            if (direction.LengthSquared<1e-28) return true;
            direction.Normalize();
            var p=Support(direction);
            if (Vector3D.DotProduct(p,direction)<1e-7) return false;
            simplex.Insert(0,p);
            if (simplex.Count==1) { direction=-p; continue; }
            var ab=simplex[1]-p;
            if (simplex.Count==2) { direction=Cross(Cross(ab,-p),ab); continue; }
            var ac=simplex[2]-p;
            var normal=Cross(ab,ac);
            if (simplex.Count==4)
            {
                var ad=simplex[3]-p;
                if (Towards(normal,-p)) simplex.RemoveAt(3);
                else if (Towards(Cross(ac,ad),-p)) simplex.RemoveAt(1);
                else if (Towards(Cross(ad,ab),-p)) { simplex.RemoveAt(2); (simplex[1],simplex[2])=(simplex[2],simplex[1]); }
                else return true;
                ab=simplex[1]-p;
                ac=simplex[2]-p;
                normal=Cross(ab,ac);
            }
            if (Towards(Cross(normal,ac),-p))
            {
                simplex.RemoveAt(1);
                direction=Cross(Cross(ac,-p),ac);
            }
            else if (Towards(Cross(ab,normal),-p))
            {
                simplex.RemoveAt(2);
                direction=Cross(Cross(ab,-p),ab);
            }
            else if (Towards(normal,-p)) direction=normal;
            else { (simplex[1],simplex[2])=(simplex[2],simplex[1]); direction=-normal; }
        }
        return true;
    }

    public static string? Intersection(LabObject[] objects, HashSet<Guid>? changed)
    {
        var cache=new Dictionary<Guid,Hull[]>();
        Hull[] Solids(LabObject o)
        {
            if (!cache.TryGetValue(o.Id,out var hulls))
                cache[o.Id]=hulls=Parts(o).Where(p=>p.Solid).Select(p=>new Hull(p.Vertices())).ToArray();
            return hulls;
        }
        var boxes=new Dictionary<Guid,Rect3D>();
        foreach (var item in objects)
        {
            var bounds=new MatrixTransform3D(item.Transform).TransformBounds(item.Asset.Bounds);
            if (item.Markers.Length>0 || changed==null || changed.Contains(item.Id))
            {
                bounds=item.StandaloneMarker ? BoundsOf(Parts(item).SelectMany(p=>p.Vertices())) :
                    BoundsOf(Solids(item).SelectMany(h=>new[]{h.Bounds.Location,h.Bounds.Location+(Vector3D)h.Bounds.Size}));
                if (bounds.X< -8.000001 || bounds.Y< -8.000001 || bounds.Z< -.000001 ||
                    bounds.X+bounds.SizeX>8.000001 || bounds.Y+bounds.SizeY>8.000001 || bounds.Z+bounds.SizeZ>5.39)
                    return "Outside the laboratory.";
            }
            boxes[item.Id]=bounds;
        }
        for (int i=0;i<objects.Length;i++)
        for (int j=0;j<i;j++)
        {
            var a=objects[i];
            var b=objects[j];
            if (changed!=null && !changed.Contains(a.Id) && !changed.Contains(b.Id)) continue;
            if (!Crosses(boxes[a.Id],boxes[b.Id])) continue;
            if (a.StandaloneMarker && b.StandaloneMarker &&
                (a.Markers[0].Mount?.Part==PlanarMount.Room || b.Markers[0].Mount?.Part==PlanarMount.Room) &&
                Overlap(new Hull(Print(a,a.Markers[0]).First().Vertices()),new Hull(Print(b,b.Markers[0]).First().Vertices())))
                return "Marker plates overlap.";
            if (Solids(a).Any(first=>Solids(b).Any(second=>Overlap(first,second))))
                return $"{a.Name} intersects {b.Name}.";
        }
        return null;
    }
}
