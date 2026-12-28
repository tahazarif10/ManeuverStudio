using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Xml.Linq;

namespace ManeuverStudio;

// Only the stock visual parts are cached. Attachments and physical hulls belong
// to the assembly that requested them. All coordinates are body-local metres.
internal static class TelloProductVisual
{
    internal static readonly Lazy<Dictionary<string,GeometryModel3D>> Parts=new(Load);

    private static XElement Resource(string name)
    {
        using var stream=Application.GetResourceStream(new Uri("/Assets/Tello/"+name,UriKind.Relative)).Stream;
        return XDocument.Load(stream).Root!;
    }

    private static double[] Values(XElement e,string key) =>
        e.Attribute(key)!.Value.Split(' ',StringSplitOptions.RemoveEmptyEntries)
            .Select(s=>double.Parse(s,CultureInfo.InvariantCulture)).ToArray();

    private static Dictionary<string,GeometryModel3D> Load()
    {
        var scene=Resource("scene.xml");
        var paints=new Dictionary<string,Material>();
        var result=new Dictionary<string,GeometryModel3D>();
        foreach(var part in Resource("visual_meshes.xml").Elements("mesh")){
            var suffix=part.Attribute("name")!.Value["tello_mesh_".Length..];
            var finish=suffix.StartsWith("prop_",StringComparison.Ordinal)?"prop":suffix;
            if(!paints.TryGetValue(finish,out var paint)){
                var definition=scene.Descendants("material").Single(m=>(string?)m.Attribute("name")=="tello_"+finish);
                paint=Finish(definition,finish);
                paints.Add(finish,paint);
            }
            var p=Values(part,"vertex");var n=Values(part,"normal");var uv=Values(part,"texcoord");
            var mesh=new MeshGeometry3D{TriangleIndices=Int32Collection.Parse(part.Attribute("face")!.Value)};
            for(int i=0;i<p.Length/3;i++){
                mesh.Positions.Add(new(p[3*i],p[3*i+1],p[3*i+2]));
                mesh.Normals.Add(new(n[3*i],n[3*i+1],n[3*i+2]));
                mesh.TextureCoordinates.Add(new(uv[2*i],uv[2*i+1]));
            }
            var model=new GeometryModel3D(mesh,paint){BackMaterial=paint};
            model.Freeze();result.Add("visual_"+suffix,model);
        }
        return result;
    }

    private static Material Finish(XElement definition,string key)
    {
        var rgb=Values(definition,"rgba");
        const int width=128,height=128;
        var pixels=new byte[width*height*4];
        for(int y=0;y<height;y++)for(int x=0;x<width;x++){
            double grain=key=="metal"?1+.021*Math.Cos(y*.92)+.014*Math.Sin(y*2.9):1;
            double value=(.14+.86*x/(width-1d))*grain;
            for(int channel=0;channel<3;channel++)
                pixels[(y*width+x)*4+channel]=(byte)Math.Clamp(Math.Round(255*rgb[2-channel]*value),0,255);
            pixels[(y*width+x)*4+3]=255;
        }
        Brush brush;
        if(key is "cap" or "prop" or "glass" or "led"){
            var c=Color.FromRgb((byte)(255*rgb[0]),(byte)(255*rgb[1]),(byte)(255*rgb[2]));
            brush=new SolidColorBrush(c);
        }else{
            brush=new ImageBrush(BitmapSource.Create(width,height,96,96,PixelFormats.Bgra32,null,pixels,width*4)){
                ViewportUnits=BrushMappingMode.Absolute,Viewport=new Rect(0,0,1,1),TileMode=TileMode.FlipXY};
        }
        var mat=new MaterialGroup();
        mat.Children.Add(new DiffuseMaterial(brush));
        var gloss=(double?)definition.Attribute("shininess")??.25;
        byte spec=(byte)(255*((double?)definition.Attribute("specular")??.1));
        mat.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(spec,spec,spec)),8+100*gloss));
        if(key=="led")mat.Children.Add(new EmissiveMaterial(new SolidColorBrush(Color.FromRgb(8,65,21))));
        mat.Freeze();
        return mat;
    }
}
