using System.Runtime.CompilerServices;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

// Dimensions are model-space metres. The inspector reports the corresponding
// installed length along the indicated local axis, even after a gizmo resize.
internal record AssetParameter(string Key,string Label,double Default,int Axis=0,
    double Min=.01,double Max=16,string Unit="m",bool Advanced=false,string[]? Options=null)
{
    public double Multiplier(ProjectVector scale) => (Axis switch {0=>scale.X,1=>scale.Y,2=>scale.Z,_=>1})*(Unit=="mm"?1000:1);
}

internal static class Equipment
{
    public static readonly string[] Finishes=["Default","Matte plastic","Painted metal","Rubber","Wood","Concrete"];
    public static (double Specular,double Power) Finish(string? name) => name switch
    {
        "Matte plastic"=>(.13,18), "Painted metal"=>(.67,55), "Rubber"=>(.055,9),
        "Wood"=>(.21,12), "Concrete"=>(.03,5), _=>(.26,28)
    };

    private static readonly AssetParameter feet=new("foot","Foot length",.4,1,.08,4,"m",true);
    private static readonly AssetParameter sole=new("sole","Foot width",.08,0,.03,1,"mm",true);
    private static readonly AssetParameter width=new("width","Width",1);
    private static readonly Dictionary<string,AssetParameter[]> schemas=new()
    {
        ["gate"]=[new("width","Opening width",1.056,0,.1),new("height","Opening height",.981,2,.1),
            new("frame","Frame thickness",.064,0,.015,.4,"mm"),new("base","Base height",.107,2,.05,4),
            new("depth","Frame depth",.064,1,.01,.4,"mm",true),feet,sole],
        ["ring"]=[new("diameter","Inner diameter",.95,0,.1),new("tube","Tube thickness",.04,0,.01,.5,"mm"),
            new("support","Support height",.295,2,.08,5),new("spacing","Support spacing",.84,0,.06),feet,sole],
        ["tunnel"]=[new("length","Length",2,1,.1),new("diameter","Inner diameter",.96,0,.1),
            new("wall","Wall thickness",.02,0,.004,.4,"mm"),new("ribs","Rib count",5,-1,2,24,""),
            new("pitch","Rib spacing",.495,1,.025)],
        ["pad"]=[width,new("length","Length",1,1),new("thickness","Thickness",.02,2,.002,.25,"mm"),
            new("circle","Shape",0,-1,0,1,"",false,["Rectangular","Circular"]),
            new("symbol","Marking",0,-1,0,2,"",false,["H","Number","Plain"]),
            new("number","Number",1,-1,0,99,"")],
        ["cone"]=[new("height","Height",.58,2,.1),new("base","Base diameter",.3,0,.04),
            new("tip","Tip diameter",.03,0,.002,4,"mm"),new("bands","Stripe count",1,-1,0,8,""),
            new("band","Stripe width",.12,2,.002,2,"mm")],
        ["wall"]=[width with {Default=2},new("height","Height",1.5,2),new("depth","Thickness",.15,1)],
        ["box"]=[width with {Label="Width · X",Default=.5},new("depth","Depth · Y",.5,1),new("height","Height · Z",.5,2)],
        ["ramp"]=[new("width","Width",.7,1),new("length","Horizontal length",1),new("height","Height",.35,2),
            new("angle","Incline angle",0,-1,.1,89.9,"°")],
        ["cylinder"]=[new("radius","Radius",.25,0,.01,8),new("height","Height",.7,2)],
        ["sphere"]=[new("diameter","Diameter",.5)]
    };

    public static AssetParameter[] Fields(string id)=>id!=GateMarker.CardAsset && MarkerPatterns.ForAsset(id) is null ? schemas[id] : [];
    public static string? Validate(LabObject item)
    {
        var fields=Fields(item.AssetId);
        if (item.Parameters is {} values && values.Any(kv=>!fields.Any(f=>f.Key==kv.Key && f.Key!="angle" &&
            kv.Value>=f.Min && kv.Value<=f.Max && (f.Unit!="" || kv.Value==Math.Round(kv.Value)))))
            return "Invalid geometry parameter or count.";
        double V(string key)=>item.Value(key);
        return item.AssetId switch
        {
            "gate" when V("sole")>=V("width")+V("frame") || V("foot")<V("depth") =>
                "Feet must be separate and at least as long as frame depth.",
            "ring" when V("spacing")>V("diameter")+V("tube") || V("spacing")<=V("sole") =>
                "Place both supports under the ring, without overlapping feet.",
            "tunnel" when (V("ribs")-1)*V("pitch")>V("length")-.02+1e-8 =>
                "Reduce rib spacing or increase tunnel length.",
            "cone" when V("tip")>=V("base") || V("band")*V("bands")>=V("height")*.9 =>
                "Keep tip smaller than base and leave space between stripes.",
            "pad" when V("circle")==1 && (V("length")!=V("width") || item.Scale.X!=item.Scale.Y) => "A circular pad needs equal dimensions.",
            _=>null
        };
    }

    // Parameter snapshots are replaced on edit. Moving, painting and history
    // reuse the same frozen meshes without retaining discarded numeric drafts.
    private static readonly ConditionalWeakTable<Dictionary<string,double>,WorldAsset> cache=new();
    public static WorldAsset Resolve(LabObject item)
    {
        var stock=WorldAsset.Library.First(a=>a.Id==item.AssetId);
        if (item.Parameters==null || item.StandaloneMarker) return stock;
        return cache.GetValue(item.Parameters,_=>new(stock.Id,stock.Name,stock.Category,g=>g.Generate(item)));
    }

    public static double Value(this LabObject item,string key)
    {
        if (key=="angle") return Math.Atan2(item.Value("height")*item.Scale.Z,item.Value("length")*item.Scale.X)*180/Math.PI;
        if (item.Parameters!=null && item.Parameters.TryGetValue(key,out double v)) return v;
        return Fields(item.AssetId).First(f=>f.Key==key).Default;
    }

    public static LabObject Resize(this LabObject item,AssetParameter f,double displayed)
    {
        var values=new Dictionary<string,double>(item.Parameters??[]);
        double value=displayed/f.Multiplier(item.Scale);
        if (f.Key=="angle")
        {
            if (!(value>=f.Min && value<=f.Max)) throw new ArgumentOutOfRangeException(nameof(displayed));
            values["height"]=item.Value("length")*Math.Tan(value*Math.PI/180)*item.Scale.X/item.Scale.Z;
        }
        else values[f.Key]=value;
        if (item.AssetId=="pad" && values.GetValueOrDefault("circle")==1)
            values["length"]=values.GetValueOrDefault("width",item.Value("width"));
        if (item.AssetId=="tunnel" && f.Key is "ribs" or "length")
        {
            double length=values.GetValueOrDefault("length",item.Value("length"));
            double count=values.GetValueOrDefault("ribs",item.Value("ribs"));
            values["pitch"]=(length-.02)/(count-1);
        }
        if (item.AssetId=="pad" && values.GetValueOrDefault("circle")==1 && item.Scale.X!=item.Scale.Y)
            return item with {Parameters=values,Scale=new(item.Scale.X,item.Scale.X,item.Scale.Z)};
        return item with {Parameters=values};
    }
}
