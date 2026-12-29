using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

// Classic MuJoCo renders transparent surfaces twice, in opposite orders. Flatten
// overlapping coplanar images in editor order before uploading their texture.
internal static class DecalLayers
{
    private sealed class Cache
    {
        public LabObject[]? Hosts;
        public (WorldDecal Decal,Matrix3D Frame)[] Planes=[];
    }
    private static readonly ConditionalWeakTable<WorldDecal[],Cache> cache=new();

    internal static (WorldDecal Decal,Matrix3D Frame)[] ForExport(WorldDecal[] decals,LabObject[] hosts)
    {
        if(decals.Length==0)return [];
        var entry=cache.GetOrCreateValue(decals);
        if(ReferenceEquals(hosts,entry.Hosts))return entry.Planes;
        var visible=WorldDecal.Visible(decals,hosts).ToArray();
        var groups=new List<List<int>>();
        for(int i=0;i<visible.Length;i++)
        {
            var combined=new List<int>{i};
            for(int j=groups.Count-1;j>=0;j--)
                if(groups[j].Any(k=>Overlap(visible[i],visible[k],hosts)))
                {
                    combined.AddRange(groups[j]);
                    groups.RemoveAt(j);
                }
            groups.Add(combined);
        }
        var result=new List<(WorldDecal,Matrix3D)>();
        foreach(var group in groups)
        {
            group.Sort();
            if(group.Count==1)result.Add(visible[group[0]]);
            else Compose(group.Select(i=>visible[i]).ToArray(),result);
        }
        entry.Planes=result.ToArray();
        entry.Hosts=hosts;
        return entry.Planes;
    }

    private static Point3D Corner(WorldDecal d,Matrix3D m,int x,int y)=>
        m.Transform(new Point3D(x*d.Width/2,y*d.Height/2,0));

    private static bool Overlap((WorldDecal Decal,Matrix3D Frame) a,(WorldDecal Decal,Matrix3D Frame) b,LabObject[] hosts)
    {
        var normal=a.Frame.Transform(new Vector3D(0,0,1));
        if(Vector3D.DotProduct(normal,b.Frame.Transform(new Vector3D(0,0,1)))<1-1e-8)return false;
        Point3D Anchor(WorldDecal d)=>d.Frame(Array.Find(hosts,o=>o.Id==d.Host)).Transform(new Point3D());
        var delta=Anchor(a.Decal)-Anchor(b.Decal);
        if(Math.Abs(Vector3D.DotProduct(delta,normal))>1e-6)return false;
        var ax=a.Frame.Transform(new Vector3D(1,0,0));var ay=a.Frame.Transform(new Vector3D(0,1,0));
        var bx=b.Frame.Transform(new Vector3D(1,0,0));var by=b.Frame.Transform(new Vector3D(0,1,0));
        bool Intersects(Vector3D axis)=>2*Math.Abs(Vector3D.DotProduct(delta,axis)) <
            Math.Abs(Vector3D.DotProduct(ax,axis))*a.Decal.Width+Math.Abs(Vector3D.DotProduct(ay,axis))*a.Decal.Height+
            Math.Abs(Vector3D.DotProduct(bx,axis))*b.Decal.Width+Math.Abs(Vector3D.DotProduct(by,axis))*b.Decal.Height;
        return Intersects(ax)&&Intersects(ay)&&Intersects(bx)&&Intersects(by);
    }

    private static void Compose((WorldDecal Decal,Matrix3D Frame)[] layers,List<(WorldDecal,Matrix3D)> result)
    {
        var reference=layers[0].Frame;
        var inverse=reference;inverse.Invert();
        var region=Rect.Empty;
        double density=0;
        var draws=new List<(BitmapSource Image,Point TL,Point TR,Point BL)>();
        foreach(var (d,frame) in layers)
        {
            Point Project(int x,int y){var q=inverse.Transform(Corner(d,frame,x,y));return new(q.X,-q.Y);}
            var tl=Project(-1,1);var tr=Project(1,1);var bl=Project(-1,-1);
            region.Union(tl);region.Union(tr);region.Union(bl);region.Union(Project(1,-1));
            var image=d.Image!.Pixels;
            density=Math.Max(density,Math.Max(image.PixelWidth/d.Width,image.PixelHeight/d.Height));
            draws.Add((image,tl,tr,bl));
        }
        double width=Math.Ceiling(region.Width*density),height=Math.Ceiling(region.Height*density);
        if(!double.IsFinite(width*height) || width*height>64*1024*1024)
            throw new InvalidDataException("Overlapping decals need more than 64 megapixels. Reduce image resolution or separate the layers.");
        int cols=(int)width,rows=(int)height;
        double sx=cols/region.Width,sy=rows/region.Height;
        for(int y=0;y<rows;y+=2048)
        for(int x=0;x<cols;x+=2048)
        {
            int w=Math.Min(2048,cols-x),h=Math.Min(2048,rows-y);
            var visual=new DrawingVisual();
            using(var dc=visual.RenderOpen())
                foreach(var (image,tl,tr,bl) in draws)
                {
                    dc.PushTransform(new MatrixTransform((tr.X-tl.X)*sx,(tr.Y-tl.Y)*sy,(bl.X-tl.X)*sx,(bl.Y-tl.Y)*sy,
                        (tl.X-region.X)*sx-x,(tl.Y-region.Y)*sy-y));
                    dc.DrawImage(image,new Rect(0,0,1,1));
                    dc.Pop();
                }
            var tile=new RenderTargetBitmap(w,h,96,96,PixelFormats.Pbgra32);tile.Render(visual);
            var composite=DecalImage.FromComposite(tile);
            var m=reference;m.TranslatePrepend(new(region.X+(x+w/2d)/sx,-region.Y-(y+h/2d)/sy,0));
            result.Add((layers[0].Decal with {Width=w/sx,Height=h/sy,Hash=composite.Hash,Image=composite},m));
        }
    }
}
