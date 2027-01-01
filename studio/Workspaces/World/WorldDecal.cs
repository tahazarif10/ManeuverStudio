using System.IO;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

internal sealed class DecalImage
{
    private const int MaxBytes=32*1024*1024, MaxPixels=4096*4096;
    private readonly byte[] png;
    internal string Hash { get; }
    internal double Aspect { get; }
    internal DiffuseMaterial Material { get; }
    internal bool HasAlpha {get;}
    internal BitmapSource Pixels=>pixels;
    private readonly BitmapSource pixels;

    private DecalImage(byte[] data, BitmapSource pixels,bool hasAlpha)
    {
        this.pixels=pixels; HasAlpha=hasAlpha; png=data;
        Hash=Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        Aspect=(double)pixels.PixelWidth/pixels.PixelHeight;
        Material=new(new ImageBrush(pixels){Stretch=Stretch.Fill});
        Material.Freeze();
    }

    internal void WritePng(Stream output) => output.Write(png);
    internal int PngLength => png.Length;

    internal static DecalImage FromPng(byte[] bytes,string hash)
    {
        if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(hash)) ||
            !bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}))
            throw new InvalidDataException("Invalid prefab PNG or asset hash.");
        return Decode(hash,true,bytes);
    }

    private static DecalImage Decode(string path,bool managed,byte[]? embedded=null)
    {
        try
        {
            using Stream input=embedded==null ? File.OpenRead(path) : new MemoryStream(embedded,false);
            if(input.Length is <=0 or >MaxBytes) throw new InvalidDataException("Image exceeds the 32 MiB limit or is empty.");
            var decoder=BitmapDecoder.Create(input,BitmapCreateOptions.IgnoreColorProfile,BitmapCacheOption.OnDemand);
            if(decoder is not (PngBitmapDecoder or JpegBitmapDecoder) || decoder.Frames.Count!=1)
                throw new InvalidDataException("Choose a single PNG or JPEG image.");
            var frame=decoder.Frames[0];
            if(frame.PixelWidth>4096 || frame.PixelHeight>4096 || (long)frame.PixelWidth*frame.PixelHeight>MaxPixels)
                throw new InvalidDataException("Decal dimensions must be at most 4096 × 4096 pixels.");
            var converted=new FormatConvertedBitmap(frame,PixelFormats.Bgra32,null,0);
            var stride=4*frame.PixelWidth;
            var bytes=new byte[stride*frame.PixelHeight];
            converted.CopyPixels(bytes,stride,0);
            var pixels=BitmapSource.Create(frame.PixelWidth,frame.PixelHeight,96,96,PixelFormats.Bgra32,null,bytes,stride);
            pixels.Freeze();
            using var output=new MemoryStream();
            if(managed && embedded==null){input.Position=0;input.CopyTo(output);}
            else if(!managed)
            {
                var encoder=new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(pixels));
                encoder.Save(output);
            }
            if(output.Length>MaxBytes) throw new InvalidDataException("Decoded PNG exceeds the 32 MiB managed asset limit.");
            bool hasAlpha=false;
            for(int i=3;i<bytes.Length && !hasAlpha;i+=4) hasAlpha=bytes[i]!=255;
            return new(embedded??output.ToArray(),pixels,hasAlpha);
        }
        catch(Exception ex) when(ex is IOException or NotSupportedException or FileFormatException or ArgumentException or System.Runtime.InteropServices.COMException)
        { throw new InvalidDataException($"Cannot read decal {Path.GetFileName(path)}: {ex.Message}",ex); }
    }

    internal static DecalImage FromComposite(BitmapSource source)
    {
        var bitmap=new FormatConvertedBitmap(source,PixelFormats.Bgra32,null,0);
        bitmap.Freeze();
        using var output=new MemoryStream();
        var encoder=new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap)); encoder.Save(output);
        return new(output.ToArray(),bitmap,true);
    }

    // MuJoCo classic draws translucent visuals twice (front-to-back and back-to-front).
    // For one texel the net coverage is 1-(1-a)^2. Only the worker texture is adjusted.
    internal void StoreRenderTexture(string folder)
    {
        if(!HasAlpha){Store(folder);return;}
        string path=Path.Combine(folder,Hash+".png");
        if(File.Exists(path))return;
        Directory.CreateDirectory(folder);
        var stride=pixels.PixelWidth*4;
        var data=new byte[stride*pixels.PixelHeight];
        pixels.CopyPixels(data,stride,0);
        Span<byte> alpha=stackalloc byte[256];
        for(int i=0;i<256;i++)
            alpha[i]=(byte)Math.Clamp(Math.Round(255*(1-Math.Sqrt(1-i/255d))/.99),0,255);
        for(int i=3;i<data.Length;i+=4)data[i]=alpha[data[i]];
        var source=BitmapSource.Create(pixels.PixelWidth,pixels.PixelHeight,96,96,PixelFormats.Bgra32,null,data,stride);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(source));
        var temp=Path.Combine(folder,Guid.NewGuid().ToString("N")+".tmp");
        try
        {
            using(var output=File.Create(temp)) encoder.Save(output);
            try {File.Move(temp,path);} catch(IOException) when(File.Exists(path)) {}
        }
        finally {File.Delete(temp);}
    }

    internal static DecalImage Import(string path)=>Decode(path,false);
    internal static string DirectoryFor(string project)
    {
        var assets=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(project))!,"assets");
        var folder=Path.Combine(assets,"decals");
        RejectLink(assets); RejectLink(folder);
        return folder;
    }

    private static void RejectLink(string path)
    {
        if(new FileInfo(path).LinkTarget!=null || new DirectoryInfo(path).LinkTarget!=null)
            throw new InvalidDataException($"Linked decal asset path: {path}");
    }
    internal static bool ValidHash(string? hash)=>hash is {Length:64} && hash.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static DecalImage Load(string folder,string hash)
    {
        if(!ValidHash(hash)) throw new InvalidDataException("Invalid decal asset identifier.");
        var path=Path.Combine(folder,hash+".png");
        RejectLink(path);
        var image=Decode(path,true);
        if(image.Hash!=hash) throw new InvalidDataException($"Decal asset hash mismatch: {hash}.png");
        return image;
    }

    internal void Store(string folder)
    {
        Directory.CreateDirectory(folder);
        var path=Path.Combine(folder,Hash+".png");
        RejectLink(path);
        if(!File.Exists(path))
        {
            var temp=Path.Combine(folder,Guid.NewGuid().ToString("N")+".tmp");
            try
            {
                File.WriteAllBytes(temp,png);
                try {File.Move(temp,path);return;} catch(IOException) when(File.Exists(path)) {}
            }
            finally {File.Delete(temp);}
        }
        using var existing=File.OpenRead(path);
        if(existing.Length!=png.Length || !SHA256.HashData(existing).AsSpan().SequenceEqual(Convert.FromHexString(Hash)))
            throw new InvalidDataException($"Damaged managed decal: {path}");
    }
}

internal sealed record WorldDecal(Guid Id,string Name,string Hash,Guid? Host,PlanarMount? Mount,
    ProjectVector Position,ProjectVector Rotation,double Width,double Height,bool LockAspect,double U=0,double V=0,double Angle=0)
    : DecalData(Id,Name,Hash,Host,Mount,Position,Rotation,Width,Height,LockAspect,U,V,Angle)
{
    [JsonIgnore] internal DecalImage? Image {get;init;}

    internal Matrix3D Frame(LabObject? host)
    {
        if(host!=null && Mount!=null) return Mount.Frame(host,U,V,Angle);
        var m=Matrix3D.Identity;
        m.Rotate(new Quaternion(new(1,0,0),Rotation.X));
        m.Rotate(new Quaternion(new(0,1,0),Rotation.Y));
        m.Rotate(new Quaternion(new(0,0,1),Rotation.Z));
        m.Translate(Position.ToVector());
        m.TranslatePrepend(new(U,V,0));
        m.RotatePrepend(new Quaternion(new(0,0,1),Angle));
        return m;
    }

    internal WorldDecal Detached(LabObject? host)
    {
        var m=Frame(host);
        return this with {Host=null,Mount=null,Position=new(m.OffsetX,m.OffsetY,m.OffsetZ),
            Rotation=m.ToWorldTransform().Euler(),U=0,V=0,Angle=0};
    }

    internal bool Valid(LabObject? host)=>Id!=Guid.Empty && !string.IsNullOrWhiteSpace(Name) && Name.Length<=128 &&
        DecalImage.ValidHash(Hash) && Width>0 && Height>0 && double.IsFinite(Width+Height+U+V+Angle+Position.Length+Rotation.Length) &&
        (Host==null ? Mount==null || ValidRoom() : host!=null && host.Id==Host && Mount!=null && Mount.Part!=PlanarMount.Room &&
         Mount.Fits(host,U,V,Angle,Width/2,Height/2));

    private bool ValidRoom()
    {
        if(Mount?.Part!=PlanarMount.Room) return false;
        var n=Mount.Normal.ToVector();
        if(n.LengthSquared!=1 || Math.Max(Math.Abs(n.X),Math.Max(Math.Abs(n.Y),Math.Abs(n.Z)))!=1) return false;
        var m=Frame(null);
        double plane=n.Z==1?0:n.Z==-1?-5.39:-8;
        if(Vector3D.DotProduct(m.Transform(new Vector3D(0,0,1)),n)<1-1e-8 ||
            Math.Abs(Vector3D.DotProduct(new(m.OffsetX,m.OffsetY,m.OffsetZ),n)-plane)>1e-6)return false;
        bool Fits(double x,double y){
            var p=m.Transform(new Point3D(x,y,0));
            return Math.Abs(p.X)<=8.000001 && Math.Abs(p.Y)<=8.000001 && p.Z>=-.000001 && p.Z<=5.390001;
        }
        return Fits(-Width/2,-Height/2)&&Fits(Width/2,-Height/2)&&Fits(Width/2,Height/2)&&Fits(-Width/2,Height/2);
    }

    internal Matrix3D RenderFrame(LabObject? host,int layer)
    {
        var m=Frame(host);
        m.TranslatePrepend(new(0,0,.001+.0001*layer));
        return m;
    }

    internal GeometryModel3D Model(Matrix3D frame)
    {
        double w=Width/2,h=Height/2;
        var mesh=new MeshGeometry3D {Positions=new([new(-w,-h,0),new(w,-h,0),new(w,h,0),new(-w,h,0)]),
            TextureCoordinates=new([new(0,1),new(1,1),new(1,0),new(0,0)]),TriangleIndices=new([0,1,2,0,2,3])};
        var model=new GeometryModel3D(mesh,Image!.Material){BackMaterial=Image.Material,Transform=new MatrixTransform3D(frame)};
        model.Freeze(); return model;
    }

    internal static IEnumerable<(WorldDecal Decal,Matrix3D Frame)> Visible(WorldDecal[] decals,LabObject[] objects)
    {
        // A separate physical surface needs no stacking offset. Compare only at scene edits/export.
        var planes=new List<(Point3D Center,Vector3D Normal,double Radius,int Layer)>();
        foreach(var d in decals)
        {
            var host=d.Host==null?null:Array.Find(objects,o=>o.Id==d.Host);
            if(d.Host!=null && (host?.Visible!=true || !d.Valid(host)))continue;
            var frame=d.Frame(host);
            var center=frame.Transform(new Point3D());
            var normal=frame.Transform(new Vector3D(0,0,1));
            double radius=Math.Sqrt(d.Width*d.Width+d.Height*d.Height)/2;
            int layer=0;
            foreach(var prior in planes)
            {
                var delta=center-prior.Center;
                if(Vector3D.DotProduct(normal,prior.Normal)>1-1e-8 && Math.Abs(Vector3D.DotProduct(delta,normal))<1e-6 &&
                    delta.LengthSquared<(radius+prior.Radius)*(radius+prior.Radius))
                    layer=Math.Max(layer,prior.Layer+1);
            }
            planes.Add((center,normal,radius,layer));
            yield return (d,d.RenderFrame(host,layer));
        }
    }

    internal static WorldDecal[] Read(WorldDecal[] decals,LabObject[] objects,string project)
    {
        var images=new Dictionary<string,DecalImage>();
        var ids=new HashSet<Guid>();
        return decals.Select(d=>{
            if(d==null || !ids.Add(d.Id) || !d.Valid(Array.Find(objects,o=>o.Id==d.Host)))
                throw new InvalidDataException("Invalid decal dimensions, identifier or mounting face.");
            if(!images.TryGetValue(d.Hash,out var image))
                images.Add(d.Hash,image=DecalImage.Load(DecalImage.DirectoryFor(project),d.Hash));
            return d with {Image=image};
        }).ToArray();
    }
}
