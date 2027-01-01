using System.Text.Json.Serialization;

namespace ManeuverStudio;

// The containing LabObject is the owner. Simple shapes use normalized bounds, compound solids a picked
// triangle and barycentric coordinates. Neither representation scales the print.
public sealed record PlanarMount(int Part, int Count, ProjectVector Anchor, ProjectVector Normal, int Triangle=-1)
{
    public const int Room = -2, Whole = -1;
}

// U and V are gate-local metres, relative to the centre of the selected rail face.
// Scale moves the anchor, while the printed pattern and plate stay in physical metres.
public sealed record GateMarker([property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Id, double Size, int Rail, int Face, double U, double V,
    double Angle = 0, bool Plate = true, double Margin = .008, string? Family = "tag36h11", [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanarMount? Mount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? QuietZone = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CardColor = null)
{
    public const string CardAsset = "color-card";
    public static readonly GateMarker RedCard = new(null,.15,0,2,0,0,Plate:false,Family:null,QuietZone:0,CardColor:"#FF0000");
}

public sealed record LabObject(Guid Id, string AssetId, string Name, ProjectVector Position, ProjectVector Rotation,
    ProjectVector Scale, bool Visible, bool Locked, Dictionary<string,string> Colors, GateMarker[] Markers,
    Dictionary<string,double>? Parameters=null, Dictionary<string,string>? Finishes=null);

public record DecalData(Guid Id,string Name,string Hash,Guid? Host,PlanarMount? Mount,
    ProjectVector Position,ProjectVector Rotation,double Width,double Height,bool LockAspect,double U=0,double V=0,double Angle=0);
