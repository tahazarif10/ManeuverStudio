using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Xml.Linq;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private static readonly Lazy<Material> PanelFinish=new(() =>
    {
        var image=new BitmapImage(new Uri("pack://application:,,,/Assets/Laboratory/wall-panels.jpg"));
        var brush=new ImageBrush(image);
        RenderOptions.SetBitmapScalingMode(brush,BitmapScalingMode.HighQuality);
        var material=new DiffuseMaterial(brush);
        material.Freeze();
        return material;
    });

    // The geometric gaps remain in the physical room. Draw their filtered
    // profile and static occlusion once on the continuous interior elevation.
    private static GeometryModel3D PanelElevation(string side,IEnumerable<XElement> panels)
    {
        int face=side switch {"lab_north"=>2,"lab_south"=>3,"lab_west"=>5,"lab_east"=>4,
            _=>throw new ArgumentOutOfRangeException(nameof(side))};
        bool northSouth=face is 2 or 3;
        var bounds=Rect3D.Empty;
        foreach(var panel in panels){
            var p=Numbers((string)panel.Attribute("pos")!);
            var h=Numbers((string)panel.Attribute("size")!);
            bounds.Union(new Rect3D(p[0]-h[0],p[1]-h[1],p[2]-h[2],2*h[0],2*h[1],2*h[2]));
        }
        var mesh=new MeshGeometry3D();
        foreach(int k in Faces[face]){
            int x=k&1,y=(k>>1)&1,z=(k>>2)&1;
            mesh.Positions.Add(new Point3D(bounds.X+x*bounds.SizeX,bounds.Y+y*bounds.SizeY,bounds.Z+z*bounds.SizeZ));
            mesh.TextureCoordinates.Add(new Point(northSouth?x:y,1-z));
        }
        mesh.TriangleIndices=new(){0,1,2,0,2,3};
        return new GeometryModel3D(mesh,PanelFinish.Value);
    }
}
