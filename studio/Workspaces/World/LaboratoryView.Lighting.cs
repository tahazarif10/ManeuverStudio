using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Xml.Linq;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private static readonly Lazy<Dictionary<string,Material>> BakeMaterials=new(() =>
        new[]{"floor","wall","roof"}.ToDictionary(key=>key,key=>{
            var brush=new ImageBrush(new BitmapImage(new Uri($"pack://application:,,,/Assets/Laboratory/bake-{key}.png")));
            Material material=new DiffuseMaterial(brush);
            material.Freeze();
            return material;
        }));

    private static void AddRoomBake(Model3DGroup group,XElement body)
    {
        var side=(string)body.Attribute("name")!;
        var (key,face,axis,sign)=side switch {
            "lab_floor"=>("floor",0,2,1), "lab_roof"=>("roof",1,2,-1),
            "lab_north"=>("wall",2,1,-1), "lab_south"=>("wall",3,1,1),
            "lab_west"=>("wall",5,0,1), _=>("wall",4,0,-1)
        };
        var mesh=new MeshGeometry3D();
        foreach(var geom in body.Elements("geom")){
            var surface=(string)geom.Attribute("material")!;
            if(surface is "lab_panel" or "lab_joint" or "lab_lamp" or "lab_strip")continue;
            var p=Numbers((string)geom.Attribute("pos")!);
            var h=Numbers((string)geom.Attribute("size")!);
            int start=mesh.Positions.Count;
            foreach(int k in Faces[face]){
                var pt=new Point3D(p[0]+((k&1)==0?-h[0]:h[0]),p[1]+((k&2)==0?-h[1]:h[1]),p[2]+((k&4)==0?-h[2]:h[2]));
                var uv=key=="wall"? new Point(.5+(axis==0?pt.Y:pt.X)/16,1-pt.Z/5.4)
                    :new Point(.5+pt.X/16,.5-pt.Y/16);
                double offset=sign*.00017;
                pt+=new Vector3D(axis==0?offset:0,axis==1?offset:0,axis==2?offset:0);
                mesh.Positions.Add(pt);mesh.TextureCoordinates.Add(uv);
            }
            foreach(int i in new[]{0,1,2,0,2,3})mesh.TriangleIndices.Add(start+i);
        }
        group.Children.Add(new GeometryModel3D(mesh,BakeMaterials.Value[key]));
    }

    private sealed class RobotContact
    {
        private static readonly MeshGeometry3D Footprint=MakeFootprint();
        private static MeshGeometry3D MakeFootprint(){
            var mesh=new MeshGeometry3D{Positions=new(){new(-1,-1,0),new(1,-1,0),new(1,1,0),new(-1,1,0)},
                TextureCoordinates=new(UV),TriangleIndices=new(){0,1,2,0,2,3}};
            mesh.Freeze();return mesh;
        }
        private readonly MatrixTransform3D frame=new();
        internal readonly ModelVisual3D Visual=new();
        private readonly GradientStop core=new();
        internal RobotContact(){
            var brush=new RadialGradientBrush();
            brush.GradientStops.Add(core);brush.GradientStops.Add(new GradientStop(Color.FromArgb(0,20,23,26),1));
            Visual.Content=new GeometryModel3D(Footprint,new DiffuseMaterial(brush));
            Visual.Transform=frame;
        }
        internal void Place(double x,double y,double z){
            double h=Math.Max(0,z-.025), spread=Math.Min(.38,h*.19);
            var m=Matrix3D.Identity;
            m.M11=.078+spread;m.M22=.062+spread;m.OffsetX=x;m.OffsetY=y;m.OffsetZ=.00085;
            frame.Matrix=m;
            core.Color=Color.FromArgb((byte)(155/(1+2*h)),20,23,26);
        }
    }
}
