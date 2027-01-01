using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ManeuverStudio;

public sealed record CameraDropout(double StartS, double EndS);

public sealed record StudioScenario(double[] InitialOffsetM, CameraDropout? CameraDropout)
{
    public void Validate()
    {
        if (InitialOffsetM is not { Length: 2 } || !InitialOffsetM.All(double.IsFinite))
            throw new InvalidDataException("Enter two finite start coordinates.");
        if (CameraDropout is { } outage &&
            (!double.IsFinite(outage.StartS) || !double.IsFinite(outage.EndS)
             || outage.StartS < 0 || outage.EndS <= outage.StartS))
            throw new InvalidDataException("Camera dropout must have 0 ≤ start < end.");
    }
}

public sealed record AprilTagAttachment(int MarkerId, double SizeM, string Mount)
{
    public static IReadOnlyList<string> Mounts { get; } = ["top-left", "top-center", "top-right"];

    public void Validate()
    {
        if (MarkerId is < 0 or > 586)
            throw new InvalidDataException("tag36h11 marker ID must be an integer from 0 to 586.");
        if (!double.IsFinite(SizeM) || SizeM > double.MaxValue / 2 || SizeM / 16 <= 0)
            throw new InvalidDataException("AprilTag size must be a finite positive number of metres.");
        if (!Mounts.Contains(Mount))
            throw new InvalidDataException("Choose an AprilTag mount.");
    }
}

public sealed record CourseObject(string Kind, double X, double Y, double Z,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] double YawDeg = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Name = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? OpeningWidthM = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? OpeningHeightM = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FrameColor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AprilTagAttachment? AprilTag = null)
{
    public const double DefaultOpeningWidthM = 1.30;
    public const double DefaultOpeningHeightM = 1.16;
    private const double FrameThicknessM = .09;

    [JsonIgnore] public bool HasOpeningDimensions => OpeningWidthM is not null || OpeningHeightM is not null;
    [JsonIgnore] public double EffectiveOpeningWidthM => OpeningWidthM ?? DefaultOpeningWidthM;
    [JsonIgnore] public double EffectiveOpeningHeightM => OpeningHeightM ?? DefaultOpeningHeightM;
    [JsonIgnore] public double FrameHalfWidthM => Kind == "gate" ? EffectiveOpeningWidthM / 2 + FrameThicknessM : .25;
    [JsonIgnore] public double MinimumHeightM => Kind == "gate" ? EffectiveOpeningHeightM / 2 + FrameThicknessM : .25;

    public static bool IsValidOpeningDimension(double value) => double.IsFinite(value) && value / 2 > 0;

    public static bool IsValidFrameColor(string color) =>
        Regex.IsMatch(color, @"\A#[0-9a-fA-F]{6}\z");

    public void Validate()
    {
        if (AprilTag is not null)
        {
            if (Kind != "gate") throw new InvalidDataException("AprilTag attachments are supported on gates.");
            AprilTag.Validate();
        }
        if (FrameColor is not null && (Kind != "gate" || !IsValidFrameColor(FrameColor)))
            throw new InvalidDataException("Gate frame color must use #RRGGBB.");
        if ((HasOpeningDimensions && Kind != "gate") || !IsValidOpeningDimension(EffectiveOpeningWidthM)
            || !IsValidOpeningDimension(EffectiveOpeningHeightM))
            throw new InvalidDataException("Gate opening dimensions must be finite positive metres.");
        if (Kind is not ("gate" or "obstacle") || !double.IsFinite(X) || !double.IsFinite(Y)
            || !double.IsFinite(Z) || !double.IsFinite(YawDeg) || Z < MinimumHeightM)
            throw new InvalidDataException("Course objects need finite coordinates and yaw and must stay above ground.");
    }
}
