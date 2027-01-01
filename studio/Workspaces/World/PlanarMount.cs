using System.Runtime.CompilerServices;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

internal static class MountGeometry
{
    private static readonly ConditionalWeakTable<LabObject,Dictionary<GateMarker,Matrix3D>> frames = new();

    extension(PlanarMount mount)
    {
        internal static PlanarMount? Pick(LabObject item,int part,Point3D local,Vector3D n,int triangle=-1,double a=0,double bWeight=0)
        {
            if (item.StandaloneMarker || item.AssetId=="sphere" ||
                (item.AssetId=="cylinder" || item.AssetId=="pad" && item.Value("circle")==1) && Math.Abs(n.Z)<.999999)
                return null;
            var hulls=item.Asset.Geometry.CollisionHulls;
            // A cone's sloping round shell is tessellated for rendering, not a series of mountable planes.
            if (item.AssetId=="cone" && part!=0 && Math.Abs(n.Z)<.999999) return null;
            var candidate=new PlanarMount(PlanarMount.WholeAsset(item.AssetId)?PlanarMount.Whole:part,hulls.Count,default,default);
            if (candidate.Part!=PlanarMount.Whole && triangle>=0)
                return candidate with {Triangle=triangle,Anchor=new(a,bWeight,0),Normal=n.ToProject()};
            var b=candidate.Bounds(item);
            if (Math.Min(b.SizeX,Math.Min(b.SizeY,b.SizeZ))<=0) return null;
            var normal=new Vector3D(n.X*b.SizeX,n.Y*b.SizeY,n.Z*b.SizeZ);
            normal.Normalize();
            return candidate with {Anchor=new((local.X-b.X)/b.SizeX,(local.Y-b.Y)/b.SizeY,(local.Z-b.Z)/b.SizeZ),Normal=normal.ToProject()};
        }

        internal static bool WholeAsset(string id) => id is "box" or "wall" or "ramp" or "pad" or "cylinder";

        private Rect3D Bounds(LabObject item)
        {
            var hulls=item.Asset.Geometry.CollisionHulls;
            if (mount.Part!=PlanarMount.Whole) return hulls[mount.Part].Bounds;
            var bounds=Rect3D.Empty;
            foreach (var mesh in hulls) bounds.Union(mesh.Bounds);
            return bounds;
        }

        private int ResolvePart(LabObject item)
        {
            int count=item.Asset.Geometry.CollisionHulls.Count;
            if (count==mount.Count) return mount.Part;
            // The hoop occupies the final 48 hulls in both stock and resized rings.
            if (item.AssetId=="ring" && mount.Part>=mount.Count-48) return count-(mount.Count-mount.Part);
            if (item.AssetId=="ring" && mount.Part<8) return mount.Part;
            // The stock ring has separate uprights. The resized model joins each to its foot.
            if (item.AssetId=="ring" && mount.Count==58 && count==56 && mount.Part is 8 or 9)
                return mount.Part==8 ? 1 : 5;
            return -1;
        }

        private (Point3D Point,Vector3D Normal) LocalPlane(LabObject item)
        {
            if (mount.Triangle>=0)
            {
                var mesh=item.Asset.Geometry.CollisionHulls[mount.ResolvePart(item)];
                var indices=mesh.TriangleIndices;
                var a=mesh.Positions[indices[mount.Triangle]];
                var u=mesh.Positions[indices[mount.Triangle+1]]-a;
                var v=mesh.Positions[indices[mount.Triangle+2]]-a;
                return (a+u*mount.Anchor.X+v*mount.Anchor.Y,Vector3D.CrossProduct(u,v));
            }
            var b=mount.Bounds(item);
            return (new(b.X+mount.Anchor.X*b.SizeX,b.Y+mount.Anchor.Y*b.SizeY,b.Z+mount.Anchor.Z*b.SizeZ),
                new(mount.Normal.X/b.SizeX,mount.Normal.Y/b.SizeY,mount.Normal.Z/b.SizeZ));
        }

        internal Matrix3D Frame(LabObject item,GateMarker tag)
        {
            var cache=frames.GetOrCreateValue(item);
            lock(cache)
            {
                if(!cache.TryGetValue(tag,out var found))
                    cache.Add(tag,found=mount.Frame(item,tag.U,tag.V,tag.Angle));
                return found;
            }
        }

        internal Matrix3D Frame(LabObject item,double offsetU,double offsetV,double angle)
        {
            var frame=item.Frame;
            if (mount.Part!=PlanarMount.Room)
            {
                var (point,localNormal)=mount.LocalPlane(item);
                var s=item.Scale;
                var n=new Vector3D(localNormal.X/s.X,localNormal.Y/s.Y,localNormal.Z/s.Z);
                n.Normalize();
                var axis=Math.Abs(mount.Normal.Z)>.999999 ? new Vector3D(0,1,0) : new Vector3D(0,0,1);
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
            if (mount.Part==PlanarMount.Room)
            {
                if (!item.StandaloneMarker || !double.IsFinite(mount.Normal.LengthSquared) ||
                    Math.Abs(mount.Normal.LengthSquared-1)>1e-8 ||
                    Math.Max(Math.Abs(mount.Normal.X),Math.Max(Math.Abs(mount.Normal.Y),Math.Abs(mount.Normal.Z)))!=1) return false;
                var plane=mount.Frame(item,tag);
                var position=new Vector3D(plane.OffsetX,plane.OffsetY,plane.OffsetZ);
                double distance=mount.Normal.Z==1 ? 0 : mount.Normal.Z==-1 ? -5.39 : -8;
                return Vector3D.DotProduct(plane.Transform(new Vector3D(0,0,1)),mount.Normal.ToVector())>1-1e-8 &&
                    Math.Abs(Vector3D.DotProduct(position,mount.Normal.ToVector())-distance)<1e-6;
            }
            double half=checkFootprint && !tag.Plate ? tag.TotalSize/2 : 0;
            return mount.Fits(item,tag.U,tag.V,tag.Angle,half,half);
        }

        internal bool Fits(LabObject item,double u,double v,double angle,double halfWidth,double halfHeight)
        {
            var hulls=item.Asset.Geometry.CollisionHulls;
            if (item.StandaloneMarker || !double.IsFinite(mount.Anchor.LengthSquared+mount.Normal.LengthSquared) ||
                Math.Abs(mount.Normal.LengthSquared-1)>1e-6 ||
                (mount.Part==PlanarMount.Whole ? !PlanarMount.WholeAsset(item.AssetId) : mount.Part<0 || mount.Part>=mount.Count || mount.ResolvePart(item)<0 || mount.ResolvePart(item)>=hulls.Count)) return false;
            if (mount.Part==PlanarMount.Whole && mount.Triangle!=-1 || mount.Part!=PlanarMount.Whole && (mount.Triangle<0 || mount.Triangle%3!=0 ||
                mount.Triangle>hulls[mount.ResolvePart(item)].TriangleIndices.Count-3 || mount.Anchor.X<0 || mount.Anchor.Y<0 || mount.Anchor.X+mount.Anchor.Y>1.000000001))
                return false;
            var frame=mount.Frame(item,u,v,angle);
            var inverse=item.Transform; inverse.Invert();
            var n=mount.LocalPlane(item).Normal;
            n.Normalize();
            bool OnFace(double x,double y)
            {
                var p=inverse.Transform(frame.Transform(new Point3D(x,y,0)));
                for (int k=0;k<hulls.Count;k++)
                {
                    if (mount.Part!=PlanarMount.Whole && k!=mount.ResolvePart(item)) continue;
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
}
