using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ManeuverStudio;

internal sealed record CameraDropout(double StartS, double EndS);

internal sealed record StudioScenario(double[] InitialOffsetM, CameraDropout? CameraDropout)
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

internal sealed record AprilTagAttachment(int MarkerId, double SizeM, string Mount)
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

internal sealed record CourseObject(string Kind, double X, double Y, double Z,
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

internal sealed record StudioBatteryAttachment(string ComponentId, string DefinitionRef, string DefinitionSha256,
    double X, double Y, double Z)
{
    [JsonIgnore]
    public double[] PositionM => [X, Y, Z];

    public void Validate()
    {
        if (ComponentId is null || !Regex.IsMatch(ComponentId, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z")
            || (DefinitionRef != $"components/batteries/{ComponentId}.json"
                && DefinitionRef != $"user/components/batteries/{ComponentId}.json")
            || DefinitionSha256 is not { Length: 64 } || !DefinitionSha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid pinned battery definition.");
        if (!PositionM.All(double.IsFinite))
            throw new InvalidDataException("Battery position must contain three finite coordinates.");
    }

    public string ResolveDefinition(string root)
    {
        Validate();
        var path = DefinitionRef.StartsWith("user/", StringComparison.Ordinal)
            ? Path.Combine(StudioWorkspace.UserBatteries, ComponentId + ".json")
            : Path.Combine(root, DefinitionRef);
        var bytes = File.ReadAllBytes(path);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(DefinitionSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Pinned battery definition has changed: {ComponentId}");
        using var document = JsonDocument.Parse(bytes);
        if (!document.RootElement.TryGetProperty("component_id", out var id) || id.GetString() != ComponentId)
            throw new InvalidDataException($"Battery component identity does not match: {ComponentId}");
        return path;
    }

    public void AddWorkerArguments(ProcessStartInfo start, string root)
    {
        start.ArgumentList.Add("--battery");
        start.ArgumentList.Add(ResolveDefinition(root));
        start.ArgumentList.Add("--battery-position-m");
        foreach (var axis in PositionM)
            start.ArgumentList.Add(axis.ToString("R", CultureInfo.InvariantCulture));
    }
}

internal sealed record StudioRobotConfiguration(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? TotalMassKg,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StudioBatteryAttachment? Battery = null)
{
    public static bool IsValidMass(double mass) => double.IsFinite(mass) && mass > 0;

    public void Validate()
    {
        if (TotalMassKg is double mass && !IsValidMass(mass))
            throw new InvalidDataException("Total mass must be finite and greater than zero.");
        if (TotalMassKg is not null && Battery is not null)
            throw new InvalidDataException("Total mass override and battery attachment cannot be combined.");
        Battery?.Validate();
    }

    public void AddWorkerArguments(ProcessStartInfo start, string root)
    {
        Validate();
        Battery?.AddWorkerArguments(start, root);
        if (TotalMassKg is not double mass) return;
        start.ArgumentList.Add("--total-mass-kg");
        start.ArgumentList.Add(mass.ToString("R", CultureInfo.InvariantCulture));
    }
}

internal sealed record StudioExecution(string Mode, bool ForwardCamera = false)
{
    public const string NativeCpp17 = "native_cpp17";
    public const string TelloSdk = "tello_sdk";
    public const string PythonScript = "python_script";

    public void Validate(string source)
    {
        if (Mode is TelloSdk or PythonScript)
        {
            if (!string.Equals(Path.GetExtension(source), ".py", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Python execution requires a .py file.");
        }
        else if (Mode != NativeCpp17 || !IsCppSource(source))
            throw new InvalidDataException("Native C++17 projects require a .cpp, .cc, or .cxx source.");
    }

    public static bool IsCppSource(string? source) =>
        Path.GetExtension(source)?.ToLowerInvariant() is ".cpp" or ".cc" or ".cxx";
}

internal sealed record StudioComponentInstallation(string SlotId, string ComponentId);

internal sealed record StudioTelloConfiguration(int SchemaVersion, string RobotId,
    StudioComponentInstallation[] Installations, string Mode = "realistic",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] JsonElement[]? ExperimentalAttachments = null)
{
    internal const string Tello = "ryze_tello";

    internal static StudioTelloConfiguration Stock(string mode = "realistic") =>
        new(1, Tello, [], mode);

    [JsonIgnore] public bool HasAttachments => Installations.Length > 0 || ExperimentalAttachments is { Length: > 0 };

    internal void Validate(string modelId)
    {
        if (SchemaVersion != 1 || RobotId != Tello || modelId != Tello || Installations is null ||
            Mode is not ("realistic" or "creative"))
            throw new InvalidDataException("Invalid Tello component configuration or mode.");
        if (Mode == "realistic" && ExperimentalAttachments is { Length: > 0 })
            throw new InvalidDataException("Experimental attachments require Creative mode.");

        var occupied = new HashSet<string>();
        foreach (var install in Installations)
        {
            if (install is null || string.IsNullOrWhiteSpace(install.ComponentId) ||
                string.IsNullOrWhiteSpace(install.SlotId) || !occupied.Add(install.SlotId))
                throw new InvalidDataException("The component configuration contains an invalid or occupied slot.");
        }
        int cameras = 0;
        foreach (var attachment in ExperimentalAttachments ?? [])
        {
            if (attachment.ValueKind != JsonValueKind.Object || !attachment.TryGetProperty("module_id", out var module) ||
                module.ValueKind != JsonValueKind.String || module.GetString() is not (SensorMount.Id or SensorMount.CameraId))
                throw new InvalidDataException("Creative mode accepts only supported functional sensor modules.");
            bool camera = module.GetString() == SensorMount.CameraId;
            if (camera && ++cameras > 1)
                throw new InvalidDataException("Only one experimental camera can be installed.");
            string? id = !attachment.TryGetProperty("sensor_id", out var sensorId) ? module.GetString()
                : sensorId.ValueKind == JsonValueKind.String ? sensorId.GetString() : null;
            if (!SensorMount.IsValidId(id) || !occupied.Add(id!))
                throw new InvalidDataException("The module has an invalid or duplicate sensor ID.");
            if (attachment.TryGetProperty("sample_rate_hz", out var rate)
                && (rate.ValueKind != JsonValueKind.Number || !rate.TryGetInt32(out int hz)
                    || hz is not (1 or 2 or 5) || (camera && hz != 5)))
                throw new InvalidDataException("The module sampling rate is unsupported.");
        }
    }
}

internal sealed record StudioProject(int Version, string Mission, StudioScenario Scenario, CourseObject[]? Course = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StudioRobotConfiguration? Robot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StudioExecution? Execution = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WorldPreset = null,
    string RobotModelId = "",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] StudioTelloConfiguration? TelloComponents = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LabObject[]? LaboratoryObjects = null, WorldRobotPose? RobotPose=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorldDecal[]? Decals=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PlanarMirror? Mirror=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LabGroup[]? Groups=null)
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
    };

    public const int CurrentVersion = 9;
    public const string EmptyWorld = "empty";
    public const string LaboratoryWorld = "tello_laboratory";

    public static StudioProject Load(string path, StudioRobotRegistry registry)
    {
        var saved = JsonSerializer.Deserialize<StudioProject>(File.ReadAllText(path), JsonOptions);
        if (saved is not { Version: CurrentVersion, Scenario: not null } || string.IsNullOrWhiteSpace(saved.Mission))
            throw new InvalidDataException("Unsupported or incomplete Maneuver Studio project.");
        if (string.IsNullOrWhiteSpace(saved.RobotModelId))
            throw new InvalidDataException("A project requires a robot model ID.");
        RequireWorldPreset(saved.WorldPreset,saved.RobotModelId);
        var model = registry.Get(saved.RobotModelId);
        saved.Execution?.Validate(saved.Mission);
        ValidateProjectData(saved.Scenario, saved.Course, saved.RobotPose);
        model.RequireConfiguration(saved.Robot);
        model.RequireExecution(saved.Execution);
        model.RequireScenario(saved.Scenario);
        saved.Robot?.Validate();
        saved.TelloComponents?.Validate(model.ModelId);
        saved.Mirror?.Validate();
        LabGeometry.Require(saved.LaboratoryObjects,saved.WorldPreset);
        LabGroup.Require(saved.Groups, saved.LaboratoryObjects, saved.WorldPreset);
        var source = saved.ResolveMission(path);
        if (!File.Exists(source))
            throw new FileNotFoundException($"Project mission file was not found: {source}", source);
        if(saved.Decals is {Length:>0} decals)
        {
            if(saved.WorldPreset!=LaboratoryWorld) throw new InvalidDataException("Decals require a laboratory scene.");
            saved=saved with {Decals=WorldDecal.Read(decals,saved.LaboratoryObjects??[],path)};
        }
        return saved;
    }

    public string ResolveMission(string projectPath) =>
        Path.GetFullPath(Mission, Path.GetDirectoryName(Path.GetFullPath(projectPath))!);

    private static void RequireWorldPreset(string? preset,string modelId)
    {
        if (preset is not (null or EmptyWorld or LaboratoryWorld) ||
            preset == LaboratoryWorld && modelId != StudioTelloConfiguration.Tello)
            throw new InvalidDataException("Unsupported world preset.");
    }

    private static void ValidateProjectData(StudioScenario scenario, CourseObject[]? course, WorldRobotPose? pose)
    {
        scenario.Validate();
        foreach (var item in course ?? [])
        {
            if (item is null) throw new InvalidDataException("A course entry is missing.");
            item.Validate();
        }
        if (pose is not null && (!double.IsFinite(pose.Heading) ||
            !(pose.X is > -8 and < 8 && pose.Y is > -8 and < 8 && pose.Z is > 0 and < 5.4)))
            throw new InvalidDataException("The saved robot pose must be finite and inside the laboratory.");
    }

    public static void Save(string path, string mission, StudioScenario scenario, CourseObject[] course,
        StudioRobotModel model, StudioRobotConfiguration? robot = null, StudioExecution? execution = null,
        string? worldPreset = null, bool overwrite = true, StudioTelloConfiguration? telloComponents = null,
        LabObject[]? laboratoryObjects = null, WorldRobotPose? robotPose=null, WorldDecal[]? decals=null,
        PlanarMirror? mirror=null, LabGroup[]? groups=null)
    {
        RequireWorldPreset(worldPreset,model.ModelId);
        ValidateProjectData(scenario, course, robotPose);
        if (!File.Exists(mission))
            throw new FileNotFoundException($"Project mission file was not found: {mission}", mission);
        robot?.Validate();
        execution?.Validate(mission);
        if (robot is { TotalMassKg: null, Battery: null }) robot = null;
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        model.RequireConfiguration(robot);
        model.RequireExecution(execution);
        model.RequireScenario(scenario);
        if (model.ModelId == StudioTelloConfiguration.Tello)
            telloComponents ??= StudioTelloConfiguration.Stock();
        telloComponents?.Validate(model.ModelId);
        mirror?.Validate();
        LabGeometry.Require(laboratoryObjects,worldPreset);
        LabGroup.Require(groups, laboratoryObjects, worldPreset);
        if(decals is {Length:>0})
        {
            if(worldPreset!=LaboratoryWorld || decals.Any(d=>d.Image?.Hash!=d.Hash || !d.Valid(Array.Find(laboratoryObjects??[],o=>o.Id==d.Host))))
                throw new InvalidDataException("Cannot save an invalid decal.");
            foreach(var d in decals.DistinctBy(d=>d.Hash)) d.Image!.Store(DecalImage.DirectoryFor(path));
        }
        var project = new StudioProject(CurrentVersion, Path.GetRelativePath(folder, mission), scenario, course,
            robot, execution, worldPreset, model.ModelId, telloComponents,
            laboratoryObjects is { Length: >0 } ? laboratoryObjects : null,robotPose,decals is {Length:>0}?decals:null,mirror,
            groups is { Length: >0 } ? groups : null);
        AtomicTextFile.Write(path, JsonSerializer.Serialize(project, JsonOptions), overwrite);
    }
}
