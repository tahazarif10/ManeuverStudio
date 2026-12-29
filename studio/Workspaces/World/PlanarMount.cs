using System.Runtime.CompilerServices;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

// The containing LabObject is the owner. Simple shapes use normalized bounds, compound solids a picked
// triangle and barycentric coordinates. Neither representation scales the print.
internal sealed record PlanarMount(int Part, int Count, Vector3D Anchor, Vector3D Normal, int Triangle=-1)
{
    internal const int Room = -2, Whole = -1;
    private static readonly ConditionalWeakTable<LabObject,Dictionary<GateMarker,Matrix3D>> frames = new();

    internal static bool WholeAsset(string id) => id is "box" or "wall" or "ramp" or "pad" or "cylinder";

    private Rect3D Bounds(LabObject item)
    {
        var hulls=item.Asset.Geometry.CollisionHulls;
        if (Part!=Whole) return hulls[Part].Bounds;
        var bounds=Rect3D.Empty;
        foreach (var mesh in hulls) bounds.Union(mesh.Bounds);
        return bounds;
    }

    internal static PlanarMount? Pick(LabObject item,int part,Point3D local,Vector3D n,int triangle=-1,double a=0,double bWeight=0)
    {
        if (item.StandaloneMarker || item.AssetId=="sphere" ||
            (item.AssetId=="cylinder" || item.AssetId=="pad" && item.Value("circle")==1) && Math.Abs(n.Z)<.999999)
            return null;
        var hulls=item.Asset.Geometry.CollisionHulls;
        // A cone's sloping round shell is tessellated for rendering, not a series of mountable planes.
        if (item.AssetId=="cone" && part!=0 && Math.Abs(n.Z)<.999999) return null;
        var mount=new PlanarMount(WholeAsset(item.AssetId)?Whole:part,hulls.Count,default,default);
        if (mount.Part!=Whole && triangle>=0)
            return mount with {Triangle=triangle,Anchor=new(a,bWeight,0),Normal=n};
        var b=mount.Bounds(item);
        if (Math.Min(b.SizeX,Math.Min(b.SizeY,b.SizeZ))<=0) return null;
        var normal=new Vector3D(n.X*b.SizeX,n.Y*b.SizeY,n.Z*b.SizeZ);
        normal.Normalize();
        return mount with {Anchor=new((local.X-b.X)/b.SizeX,(local.Y-b.Y)/b.SizeY,(local.Z-b.Z)/b.SizeZ),Normal=normal};
    }

    private int ResolvePart(LabObject item)
    {
        int count=item.Asset.Geometry.CollisionHulls.Count;
        if (count==Count) return Part;
        // The hoop occupies the final 48 hulls in both stock and resized rings.
        if (item.AssetId=="ring" && Part>=Count-48) return count-(Count-Part);
        if (item.AssetId=="ring" && Part<8) return Part;
        // The stock ring has separate uprights. The resized model joins each to its foot.
        if (item.AssetId=="ring" && Count==58 && count==56 && Part is 8 or 9)
            return Part==8 ? 1 : 5;
        return -1;
    }

    private (Point3D Point,Vector3D Normal) LocalPlane(LabObject item)
    {
        if (Triangle>=0)
        {
            var mesh=item.Asset.Geometry.CollisionHulls[ResolvePart(item)];
            var indices=mesh.TriangleIndices;
            var a=mesh.Positions[indices[Triangle]];
            var u=mesh.Positions[indices[Triangle+1]]-a;
            var v=mesh.Positions[indices[Triangle+2]]-a;
            return (a+u*Anchor.X+v*Anchor.Y,Vector3D.CrossProduct(u,v));
        }
        var b=Bounds(item);
        return (new(b.X+Anchor.X*b.SizeX,b.Y+Anchor.Y*b.SizeY,b.Z+Anchor.Z*b.SizeZ),
            new(Normal.X/b.SizeX,Normal.Y/b.SizeY,Normal.Z/b.SizeZ));
    }

    internal Matrix3D Frame(LabObject item,GateMarker tag)
    {
        var cache=frames.GetOrCreateValue(item);
        lock(cache)
        {
            if(!cache.TryGetValue(tag,out var found))
                cache.Add(tag,found=Frame(item,tag.U,tag.V,tag.Angle));
            return found;
        }
    }

    internal Matrix3D Frame(LabObject item,double offsetU,double offsetV,double angle)
    {
        var frame=item.Frame;
        if (Part!=Room)
        {
            var (point,localNormal)=LocalPlane(item);
            var s=item.Scale;
            var n=new Vector3D(localNormal.X/s.X,localNormal.Y/s.Y,localNormal.Z/s.Z);
            n.Normalize();
            var axis=Math.Abs(Normal.Z)>.999999 ? new Vector3D(0,1,0) : new Vector3D(0,0,1);
            var u=Vector3D.CrossProduct(axis,n); u.Normalize();
            var v=Vector3D.CrossProduct(n,u);
            var p=item.Transform.Transform(point);
            u=frame.Transform(u); v=frame.Transform(v); n=frame.Transform(n);
            frame=new(u.X,u.Y,u.Z,0,v.X,v.Y,v.Z,0,n.X,n.Y,n.Z,0,p.X,p.Y,p.Z,1);
        }
        frame.TranslatePrepend(new(offsetU,offsetV,0));
        frame.RotatePrepend(new Quaternion(new(0,0,1),angle));
        return frame;
    }

    internal bool Valid(LabObject item,GateMarker tag,bool checkFootprint=false)
    {
        if (Part==Room)
        {
            if (!item.StandaloneMarker || !double.IsFinite(Normal.LengthSquared) ||
                Math.Abs(Normal.LengthSquared-1)>1e-8 ||
                Math.Max(Math.Abs(Normal.X),Math.Max(Math.Abs(Normal.Y),Math.Abs(Normal.Z)))!=1) return false;
            var plane=Frame(item,tag);
            var position=new Vector3D(plane.OffsetX,plane.OffsetY,plane.OffsetZ);
            double distance=Normal.Z==1 ? 0 : Normal.Z==-1 ? -5.39 : -8;
            return Vector3D.DotProduct(plane.Transform(new Vector3D(0,0,1)),Normal)>1-1e-8 &&
                Math.Abs(Vector3D.DotProduct(position,Normal)-distance)<1e-6;
        }
        double half=checkFootprint && !tag.Plate ? tag.TotalSize/2 : 0;
        return Fits(item,tag.U,tag.V,tag.Angle,half,half);
    }

    internal bool Fits(LabObject item,double u,double v,double angle,double halfWidth,double halfHeight)
    {
        var hulls=item.Asset.Geometry.CollisionHulls;
        if (item.StandaloneMarker || !double.IsFinite(Anchor.LengthSquared+Normal.LengthSquared) ||
            Math.Abs(Normal.LengthSquared-1)>1e-6 ||
            (Part==Whole ? !WholeAsset(item.AssetId) : Part<0 || Part>=Count || ResolvePart(item)<0 || ResolvePart(item)>=hulls.Count)) return false;
        if (Part==Whole && Triangle!=-1 || Part!=Whole && (Triangle<0 || Triangle%3!=0 ||
            Triangle>hulls[ResolvePart(item)].TriangleIndices.Count-3 || Anchor.X<0 || Anchor.Y<0 || Anchor.X+Anchor.Y>1.000000001))
            return false;
        var frame=Frame(item,u,v,angle);
        var inverse=item.Transform; inverse.Invert();
        var n=LocalPlane(item).Normal;
        n.Normalize();
        bool OnFace(double x,double y)
        {
            var p=inverse.Transform(frame.Transform(new Point3D(x,y,0)));
            for (int k=0;k<hulls.Count;k++)
            {
                if (Part!=Whole && k!=ResolvePart(item)) continue;
                var mesh=hulls[k];var idx=mesh.TriangleIndices;
                for (int i=0;i<idx.Count;i+=3)
                {
                    var a=mesh.Positions[idx[i]]; var b=mesh.Positions[idx[i+1]]; var c=mesh.Positions[idx[i+2]];
                    var cross=Vector3D.CrossProduct(b-a,c-a);
                    if (cross.LengthSquared<1e-20) continue;
                    cross.Normalize();
                    if (Vector3D.DotProduct(cross,n)<.999999 || Math.Abs(Vector3D.DotProduct(p-a,n))>1e-6) continue;
                    double Side(Point3D x,Point3D y)=>Vector3D.DotProduct(Vector3D.CrossProduct(y-x,p-x),n);
                    if (Side(a,b)>=-1e-9 && Side(b,c)>=-1e-9 && Side(c,a)>=-1e-9) return true;
                }
            }
            return false;
        }
        if (!OnFace(0,0)) return false;
        // A rigid plate can overhang its anchor, as on the original gate mounts.
        if (halfWidth==0 && halfHeight==0) return true;
        return OnFace(-halfWidth,-halfHeight) && OnFace(halfWidth,-halfHeight) &&
            OnFace(halfWidth,halfHeight) && OnFace(-halfWidth,halfHeight);
    }
}
