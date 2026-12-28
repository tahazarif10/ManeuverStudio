using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

// Materialize a read-only worker snapshot, shared across previews and launches.
// Passing a path also keeps large scenes out of the Windows command line.
internal static class LaboratoryExport
{
    private static double[] Coordinates(Point3D p) => [p.X,p.Y,p.Z];
    private static double[] Direction(Vector3D d) => [d.X,d.Y,d.Z];

    private static IEnumerable<object> Shapes(LabGeometry.Part part)
    {
        var (specular,power)=Equipment.Finish(part.Finish);
        var mesh=part.Mesh;
        var m=part.Transform;
        if (mesh.Positions.Count==24 && (part.Solid || part.Print))
        {
            var a=m.Transform(mesh.Positions[0]);
            var x=m.Transform(mesh.Positions[1])-a;
            var y=m.Transform(mesh.Positions[3])-a;
            var z=a-m.Transform(mesh.Positions[7]);
            if (Math.Abs(Vector3D.DotProduct(x,z))+Math.Abs(Vector3D.DotProduct(y,z))+
                Math.Abs(Vector3D.DotProduct(x,y))<1e-10)
            {
                yield return new { center=Coordinates(a+(x+y-z)*.5), x=Direction(x), y=Direction(y),
                    depth=z.Length, rgb=part.Color, solid=part.Solid, print=part.Print,specular,power };
                yield break;
            }
        }
        if (part.Solid)
        {
            yield return new { points=part.Vertices().Select(Coordinates),rgb=part.Color,solid=true,specular,power };
            yield break;
        }
        // Thin convex prisms retain the catalog's printed stripes and face details.
        for (int i=0;i<mesh.TriangleIndices.Count;i+=3)
        {
            Point3D At(int j) => m.Transform(mesh.Positions[mesh.TriangleIndices[i+j]]);
            var a=At(0);
            var b=At(1);
            var c=At(2);
            var n=Vector3D.CrossProduct(b-a,c-a);
            if (n.LengthSquared<1e-24) continue;
            n.Normalize();
            n*=.0001;
            yield return new { points=new[]{a,b,c,a-n,b-n,c-n}.Select(Coordinates),rgb=part.Color,solid=false,specular,power };
        }
    }

    // MuJoCo reads PNG. Decode the same embedded JPEGs as the editor once per build.
    private static readonly Lazy<string> Materials = new(() =>
    {
        var folder = Path.Combine(StudioWorkspace.StateDirectory, "cache", "laboratory",
            typeof(LaboratoryExport).Module.ModuleVersionId.ToString("N"));
        Directory.CreateDirectory(folder);
        foreach (var name in LaboratoryView.TilesByMaterial.Value.Values.Select(tile => tile.Image).Distinct())
        {
            var path = Path.Combine(folder, name + ".png");
            if (File.Exists(path)) continue;
            var uri = new Uri($"/Assets/Laboratory/{name}.jpg", UriKind.Relative);
            using var input = Application.GetResourceStream(uri).Stream;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad));
            string temp = path + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = File.Create(temp)) encoder.Save(output);
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally { File.Delete(temp); }
        }
        return folder;
    });

    // Observer scoring only. Transform the actual clear aperture into world coordinates.
    private static object? Opening(LabObject item)
    {
        if (!LaboratoryView.Observer.IsGate(item)) return null;
        bool ring = item.AssetId == "ring";
        double bottom = ring ? item.Value("support")+item.Value("tube") : item.Surface(1,2).Origin.Z;
        double height = ring ? item.Value("diameter") : item.Surface(3,3).Origin.Z-bottom;
        double width = ring ? height : item.Value("width");
        var m = item.Transform;
        return new { ring, center=Coordinates(m.Transform(new Point3D(0,0,bottom+height/2))),
            right=Direction(m.Transform(new Vector3D(width/2,0,0))),
            up=Direction(m.Transform(new Vector3D(0,0,height/2))) };
    }

    public static string Write(LabObject[] objects)
    {
        var directory=Materials.Value;
        var bytes=JsonSerializer.SerializeToUtf8Bytes(objects.Where(o=>o.Visible).Select(o=>
            new {id=o.Id,opening=Opening(o),parts=LabGeometry.Parts(o).SelectMany(Shapes)}));
        var file=Path.Combine(directory,Convert.ToHexString(SHA256.HashData(bytes))+".json");
        if (File.Exists(file)) return file;
        string temp=file+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllBytes(temp,bytes);
            try { File.Move(temp,file); }
            catch (IOException) when (File.Exists(file)) { }
        }
        finally { File.Delete(temp); }
        return file;
    }
}
