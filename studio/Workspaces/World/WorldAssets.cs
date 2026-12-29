using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Controls;

namespace ManeuverStudio;

// Coordinates in metres, origin at the centre of the footprint, Z up.
// Each solid is convex. Keep the individual hulls so openings stay traversable.
internal sealed class WorldAsset(string id, string name, string category, Action<AssetGeometry> build)
{
    public LabObject? Preset { get; init; }
    public string Id => id;
    public string Name => name;
    public string Category => category;
    public AssetGeometry Geometry => geometry.Value;
    public Rect3D Bounds => Geometry.Bounds;
    public string Collision => Id!=GateMarker.CardAsset && MarkerPatterns.ForAsset(Id) is null ? "Static" : "None";
    private readonly Lazy<AssetGeometry> geometry = new(() =>
    {
        var result = new AssetGeometry();
        build(result);
        result.Model.Freeze();
        return result;
    });

    private ImageSource? thumbnail;
    public ImageSource Thumbnail
    {
        get
        {
            if (thumbnail != null) return thumbnail;
            var view = new Viewport3D { Camera = PreviewCamera() };
            view.Children.Add(new ModelVisual3D { Content = Geometry.Model });
            view.Measure(new Size(400, 300));
            view.Arrange(new Rect(0, 0, 400, 300));
            var image = new RenderTargetBitmap(400, 300, 96, 96, PixelFormats.Pbgra32);
            image.Render(view);
            image.Freeze();
            return thumbnail = image;
        }
    }

    public OrthographicCamera PreviewCamera()
    {
        var b = Bounds;
        var center = new Point3D(0, 0, b.SizeZ / 2);
        var direction = (Preset?.AssetId??Id) switch
        {
            "tunnel" => new Vector3D(-1.5,1,-.55),
            "pad" => new Vector3D(.33,1,-.55),
            "ring" => new Vector3D(-.57,1,-.42),
            _ => new Vector3D(.55,1,-.39)
        };
        direction.Normalize();
        var camera = new OrthographicCamera(center - direction * Math.Max(5,b.SizeX+b.SizeY+b.SizeZ), direction, new(0,0,1), 1);
        var right = Vector3D.CrossProduct(direction, camera.UpDirection);
        right.Normalize();
        var up = Vector3D.CrossProduct(right, direction);
        double extent = 0;
        foreach (var solid in Geometry.CollisionHulls)
        foreach (var vertex in solid.Positions)
        {
            var offset = vertex - center;
            extent = Math.Max(extent, Math.Max(Math.Abs(Vector3D.DotProduct(offset, right)), Math.Abs(Vector3D.DotProduct(offset, up)) * 4/3));
        }
        camera.Width = 2.10 * extent;
        return camera;
    }

    public static readonly WorldAsset[] Library =
    [
        MarkerTemplate("marker-apriltag", MarkerPatterns.AprilTag),
        MarkerTemplate("marker-aruco4", MarkerPatterns.Aruco4),
        MarkerTemplate("marker-aruco5", MarkerPatterns.Aruco5),
        new(GateMarker.CardAsset,"Color Card","Vision & Markers",g=>LabGeometry.BuildPrint(g,GateMarker.RedCard)),
        new("gate", "Race Gate", "Flight & Racing", g => g.Gate()),
        new("ring", "Flight Ring", "Flight & Racing", g => g.Ring()),
        new("tunnel", "Tunnel", "Flight & Racing", g => g.Tunnel()),
        new("pad", "Landing Pad", "Flight & Racing", g => g.Pad()),
        new("box", "Box", "Basic Shapes", g => g.Box(0,0,.25,.5,.5,.5,"#5DA3E8")),
        new("sphere", "Sphere", "Basic Shapes", g => g.Round(.25,.25,0,.5,"#42D1AC", sphere:true)),
        new("cylinder", "Cylinder", "Basic Shapes", g => g.Capped(.25,.7)),
        new("ramp", "Ramp", "Obstacles", g => g.Ramp()),
        new("cone", "Cone", "Obstacles", g => g.Cone()),
        new("wall", "Wall", "Obstacles", g => g.Box(0,0,.75,2,.15,1.5,"#ADB7C4"))
    ];

    private static WorldAsset MarkerTemplate(string id,string family) =>
        new(id,family,"Vision & Markers",g=>LabGeometry.BuildPrint(g,new(0,.16,0,2,0,0,Plate:false,Family:family)));
}

internal sealed partial class AssetGeometry
{
    private const string Graphite = "#3D4146", Mint = "#23D5B4", Orange = "#FF7819", White = "#FAFCFF";
    private readonly List<MeshGeometry3D> hulls = [];
    public IReadOnlyList<MeshGeometry3D> CollisionHulls => hulls;
    public Model3DGroup Model { get; } = new();
    public Rect3D Bounds { get; private set; } = Rect3D.Empty;

    public void AddPreset(LabObject item,Model3DGroup model)
    {
        Model.Children.Add(model);
        foreach (var part in LabGeometry.Parts(item).Where(p=>p.Solid))
        {
            var mesh=new MeshGeometry3D();
            foreach (var vertex in part.Mesh.Positions) mesh.Positions.Add(part.Transform.Transform(vertex));
            mesh.Freeze();
            hulls.Add(mesh);
            Bounds=Rect3D.Union(Bounds,mesh.Bounds);
        }
    }

    public AssetGeometry()
    {
        Model.Children.Add(new AmbientLight(Color.FromRgb(114,120,128)));
        Model.Children.Add(new DirectionalLight(Colors.White, new(.4,.48,-1)));
        Model.Children.Add(new DirectionalLight(Color.FromRgb(125,142,163), new(-.8,-1,-.4)));
    }

    private void Add(MeshGeometry3D mesh, string color, bool solid = true)
    {
        if (solid)
        {
            hulls.Add(mesh);
            Bounds = Rect3D.Union(Bounds,mesh.Bounds);
        }
        var material = new MaterialGroup();
        material.Children.Add(new DiffuseMaterial(new SolidColorBrush((Color)ColorConverter.ConvertFromString(color))));
        material.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromRgb(64,68,72)), 24));
        Model.Children.Add(new GeometryModel3D(mesh, material));
    }

    private static void Face(MeshGeometry3D mesh, params Point3D[] points)
    {
        int start = mesh.Positions.Count;
        foreach (var point in points) mesh.Positions.Add(point);
        for (int i = 2; i < points.Length; i++)
        {
            mesh.TriangleIndices.Add(start);
            mesh.TriangleIndices.Add(start+i-1);
            mesh.TriangleIndices.Add(start+i);
        }
    }

    public void Box(double x, double y, double z, double w, double d, double h, string color, double tilt = 0)
    {
        var mesh = new MeshGeometry3D();
        var rotation = new RotateTransform3D(new AxisAngleRotation3D(new(0,1,0),tilt));
        var vertices = Enumerable.Range(0,8).Select(i => new Point3D(x,y,z) + rotation.Transform(
            new Vector3D((i%2-.5)*w, ((i>>1)%2-.5)*d, ((i>>2)-.5)*h))).ToArray();
        void Side(int a,int b,int c,int e) => Face(mesh, vertices[a],vertices[b],vertices[c],vertices[e]);
        Side(4,5,7,6);
        Side(2,3,1,0);
        Side(0,1,5,4);
        Side(3,2,6,7);
        Side(2,0,4,6);
        Side(1,3,7,5);
        Add(mesh,color);
    }

    public void Round(double bottom, double top, double z, double height, string color, bool sphere = false)
    {
        var mesh = new MeshGeometry3D();
        int stacks = sphere ? 24 : 1;
        Point3D Vertex(int i, int j)
        {
            double t = (double)j/stacks, angle = i*Math.Tau/48;
            double radius = sphere ? bottom*Math.Sin(Math.PI*t) : bottom+(top-bottom)*t;
            return new(radius*Math.Cos(angle), radius*Math.Sin(angle),
                z+height*(sphere ? (1-Math.Cos(Math.PI*t))/2 : t));
        }
        for (int i=0; i<48; i++)
        {
            if (!sphere)
            {
                Face(mesh, new(0,0,z), Vertex(i+1,0), Vertex(i,0));
                Face(mesh, new(0,0,z+height), Vertex(i,1), Vertex(i+1,1));
            }
            for (int j=0; j<stacks; j++)
            {
                var a=Vertex(i,j);
                var b=Vertex(i+1,j);
                var c=Vertex(i+1,j+1);
                var d=Vertex(i,j+1);
                if (sphere && j==0) Face(mesh,a,c,d);
                else if (sphere && j==stacks-1) Face(mesh,a,b,c);
                else Face(mesh,a,b,c,d);
            }
        }
        Add(mesh,color);
    }

    private void Feet(double offset)
    {
        foreach (int side in new[]{-1,1})
        {
            Box(side*offset,0,.025,.08,.40,.05,"#50545B");
            Box(side*offset,0,.085,.075,.09,.07,Graphite);
            foreach (int end in new[]{-1,1})
                Box(side*offset,end*.061,.075,.055,.022,.068,Graphite);
        }
    }

    public void Gate()
    {
        Feet(.56);
        foreach (int side in new[]{-1,1})
        {
            Box(side*.56,0,.632,.064,.064,1.024,Mint);
            Box(0,0,side>0 ? 1.172 : .135,1.184,.056,.056,Mint);
        }
        var bolts = new MeshGeometry3D();
        foreach (double x in new[]{-.56,.56})
        foreach (double z in new[]{.08,1.128})
        {
            double y=z<.1 ? -.046 : -.033;
            for (int i=0;i<12;i++)
            {
                Point3D Rim(int j) => new(x+.009*Math.Cos(j*Math.PI/6),y,z+.009*Math.Sin(j*Math.PI/6));
                Face(bolts,new(x,y,z),Rim(i),Rim(i+1));
            }
        }
        Add(bolts,"#18222A",false);
        var stripes = new MeshGeometry3D();
        foreach (double x in new[]{-.45,-.34,.25,.36})
        {
            double z = x<0 ? 1.144 : .107;
            Face(stripes,new(x,-.029,z),new(x+.06,-.029,z),new(x+.11,-.029,z+.056),new(x+.05,-.029,z+.056));
        }
        foreach (double x in new[]{-.592,.528})
        foreach (double z in new[]{.64,.74})
            Face(stripes,new(x,-.033,z),new(x+.064,-.033,z+.05),new(x+.064,-.033,z+.1),new(x,-.033,z+.05));
        Add(stripes,White,false);
    }

    private void Hoop(double radius, double center, double depth, double thickness, string color, double y=0)
    {
        const int count=48;
        double width=2*(radius+thickness/2)*Math.Tan(Math.PI/count);
        for (int i=0;i<count;i++)
        {
            double angle=i*Math.Tau/count;
            Box(radius*Math.Sin(angle), y, center+radius*Math.Cos(angle), width,depth,thickness,color,360d*i/count);
        }
    }

    public void Ring()
    {
        Feet(.42);
        foreach (int side in new[]{-1,1}) Box(side*.42,0,.31,.045,.045,.44,Graphite);
        Hoop(.495,.81,.055,.04,Orange);
    }

    public void Tunnel()
    {
        Hoop(.49,.51,2,.02,"#2763B9");
        var liner=new MeshGeometry3D();
        Point3D Inner(int i,double y)
        {
            double angle=(i+.5)*Math.Tau/48;
            double radius=.479/Math.Cos(Math.PI/48);
            return new(radius*Math.Sin(angle),y,.51+radius*Math.Cos(angle));
        }
        for (int i=0;i<48;i++)
            Face(liner,Inner(i,-1),Inner(i,1),Inner(i+1,1),Inner(i+1,-1));
        Add(liner,"#112D61",false);
        foreach (double y in new[]{-.99,-.5,0,.5,.99}) Hoop(.501,.51,.02,.018,"#9DB1C9",y);
    }

    public void Pad()
    {
        Box(0,0,.01,1,1,.02,Orange);
        var ink = new MeshGeometry3D();
        Point3D P(int i,double r) => new(r*Math.Cos(i*Math.Tau/64),r*Math.Sin(i*Math.Tau/64),.0205);
        for (int i=0;i<64;i++) Face(ink,P(i,.31),P(i,.34),P(i+1,.34),P(i+1,.31));
        foreach (double x in new[]{-.14,.08})
            Face(ink,new(x,-.16,.0205),new(x+.06,-.16,.0205),new(x+.06,.16,.0205),new(x,.16,.0205));
        Face(ink,new(-.08,-.03,.0205),new(.08,-.03,.0205),new(.08,.03,.0205),new(-.08,.03,.0205));
        Add(ink,White,false);
    }

    public void Cone()
    {
        Box(0,0,.02,.36,.36,.04,Graphite);
        Round(.15,.09,.04,.24,Orange);
        Round(.09,.06,.28,.12,White);
        Round(.06,.015,.4,.18,Orange);
    }

    public void Ramp(double length=1,double width=.7,double height=.35)
    {
        var mesh = new MeshGeometry3D();
        Point3D a=new(-length/2,-width/2,0), b=new(length/2,-width/2,0), c=new(length/2,-width/2,height);
        Vector3D depth=new(0,width,0);
        Face(mesh,a,b,c);
        Face(mesh,c+depth,b+depth,a+depth);
        Face(mesh,a,a+depth,b+depth,b);
        Face(mesh,b,b+depth,c+depth,c);
        Face(mesh,a,c,c+depth,a+depth);
        Add(mesh,"#F39445");
    }
}
