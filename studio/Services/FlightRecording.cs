using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ManeuverStudio;

internal sealed record RecordedImu(double TimeS, bool Valid,
    [property: JsonPropertyName("acceleration_m_s2")] double[]? Acceleration,
    [property: JsonPropertyName("angular_velocity_rad_s")] double[]? AngularVelocity);
internal sealed record RecordedRange(double TimeS, bool Valid, double? DistanceM);
internal sealed record RecordedSensorSample(string SensorId, string Kind, string Unit, int SampleRateHz,
    double TimeS, double? Value, string Status);
internal sealed record RecordedSensors(RecordedImu? Imu, RecordedRange? DownwardRange, RecordedRange? ModuleTof,
    RecordedSensorSample[]? ModuleSensors);

internal sealed record PhysicsStep(double TimeS, double[] RotorCtrl, double[] BodyWrench,
    RecordedSensors? SensorInputs = null)
{
    public IEnumerable<double> Inputs => RotorCtrl.Concat(BodyWrench);
}

internal sealed record RaceEvent(string Kind, int Object, double TimeS);
internal sealed record RaceSample(int GatesPassed, int GateCount, int Collisions, double ElapsedS,
    double? FinishS, RaceEvent[] Events);
internal sealed record GateDetection(int[] Box, double DxPx, double DyPx, double LateralM, double VerticalM)
{
    public bool Matches(GateDetection other) => Box.AsSpan().SequenceEqual(other.Box)
        && DxPx == other.DxPx && DyPx == other.DyPx
        && Math.Abs(LateralM - other.LateralM) < 0.0000005
        && Math.Abs(VerticalM - other.VerticalM) < 0.0000005;
}

internal sealed record ForwardCamera(string Image, GateDetection? Gate)
{
    public bool MatchesDetection(ForwardCamera other) =>
        Gate is null ? other.Gate is null : other.Gate is not null && Gate.Matches(other.Gate);
}

internal sealed record FlightFrame(double TimeS, string? Image, int? DxPx, int? DyPx, double AltitudeM,
    string LandingState, double TargetAltitudeM,
    [property: JsonPropertyName("target_horizontal_velocity_m_s")] double[] TargetHorizontalVelocityMS,
    PhysicsStep[] PhysicsSteps, bool CameraAvailable = true, RaceSample? Race = null,
    ForwardCamera? ForwardCamera = null, string? OverviewImage = null)
{
    public long Tick => (long)Math.Round(TimeS * 1_000_000);
}

internal sealed record RecordedModuleCamera(string SensorId, double TimeS, string Status, string? Image);

internal sealed class FlightRecording(string path, FlightFrame[] frames, string robotModelId, string? componentMode,
    RecordedModuleCamera[] moduleCameraFrames)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public string Name => Path.GetFileName(Path.GetDirectoryName(path)) ?? Path.GetFileName(path);
    public FlightFrame[] Frames { get; } = frames;
    public bool HasModuleCamera => moduleCameraFrames.Length != 0;

    public RecordedModuleCamera? ModuleCameraAt(double time)
    {
        if (time > Frames[^1].TimeS + 1e-6) return null;
        int low = 0, high = moduleCameraFrames.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (moduleCameraFrames[middle].TimeS <= time + 1e-6) low = middle + 1;
            else high = middle;
        }
        if (low == 0) return null;
        var sample = moduleCameraFrames[low - 1];
        return sample.Status != "valid" || time - sample.TimeS <= .45 ? sample : null;
    }
    public string RobotModelId { get; } = robotModelId;
    public string RobotLabel => componentMode switch
    {
        "creative" => $"{RobotModelId} · Creative (experimental)",
        "realistic" => $"{RobotModelId} · Realistic",
        _ => RobotModelId,
    };
    public int RotorCount => Frames[0].PhysicsSteps[0].RotorCtrl.Length;

    public bool CanCompareInputs(FlightRecording other) =>
        RobotModelId == other.RobotModelId && RotorCount == other.RotorCount;
    public string DirectoryPath => Path.GetDirectoryName(path)!;

    public static FlightRecording Load(string path)
    {
        var frames = File.ReadLines(path)
            .Select(line => JsonSerializer.Deserialize<FlightFrame>(line, JsonOptions)
                ?? throw new InvalidDataException("A telemetry row is empty."))
            .ToArray();
        if (frames.Length == 0)
            throw new InvalidDataException("The recording has no completed frames.");
        int? rotorCount = frames[0].PhysicsSteps?.FirstOrDefault()?.RotorCtrl?.Length;
        if (frames.Any(frame => frame.Image == ""
            || frame.PhysicsSteps is not { Length: > 0 }
            || frame.TargetHorizontalVelocityMS is not { Length: 2 }
            || frame.ForwardCamera is { Gate: { Box.Length: not 4 } }
            || frame.PhysicsSteps.Any(step => step.RotorCtrl is null || step.RotorCtrl.Length != rotorCount
                || step.BodyWrench is not { Length: 6 }))
            || frames.Zip(frames.Skip(1)).Any(pair => pair.First.Tick >= pair.Second.Tick))
            throw new InvalidDataException("The telemetry format or timeline is invalid.");
        var sessionPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "session.json");
        var modelId = StudioRobotRegistry.LegacyModelId;
        string? componentMode = null;
        if (File.Exists(sessionPath))
        {
            using var session = JsonDocument.Parse(File.ReadAllText(sessionPath));
            if (session.RootElement.TryGetProperty("robot_model_id", out var value))
                modelId = value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                    ? value.GetString()! : throw new InvalidDataException("The recording has an invalid robot model ID.");
            if (modelId == StudioTelloConfiguration.Tello)
            {
                componentMode = "realistic";
                if (session.RootElement.TryGetProperty("component_configuration", out var config))
                {
                    if (config.ValueKind != JsonValueKind.Object)
                        throw new InvalidDataException("Invalid recorded Tello configuration.");
                    if (config.TryGetProperty("mode", out var mode))
                    {
                        componentMode = mode.ValueKind == JsonValueKind.String ? mode.GetString() : null;
                        if (componentMode is not ("realistic" or "creative"))
                            throw new InvalidDataException("Invalid recorded Tello configuration mode.");
                    }
                }
            }
        }
        var cameraPath = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "module_camera.jsonl");
        var cameraFrames = componentMode == "creative" && File.Exists(cameraPath)
            ? File.ReadLines(cameraPath).Select(line => JsonSerializer.Deserialize<RecordedModuleCamera>(line, JsonOptions)
                ?? throw new InvalidDataException("A module camera row is empty.")).ToArray()
            : [];
        if (cameraFrames.Any(sample => !double.IsFinite(sample.TimeS) || sample.TimeS < 0
                                       || string.IsNullOrWhiteSpace(sample.SensorId))
            || cameraFrames.Zip(cameraFrames.Skip(1)).Any(pair => pair.First.TimeS > pair.Second.TimeS))
            throw new InvalidDataException("The module camera timeline is invalid.");
        return new FlightRecording(path, frames, modelId, componentMode, cameraFrames);
    }

    private byte[] ReadImage(string image) =>
        File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(path)!, "frames", Path.GetFileName(image)));

    public BitmapSource Image(string image) => Decode(ReadImage(image));

    private static BitmapSource Decode(byte[] encoded)
    {
        using var stream = new MemoryStream(encoded);
        var bitmap = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        bitmap.Freeze();
        return bitmap;
    }

    public bool SameImage(string? image, FlightRecording other, string? otherImage)
    {
        if (image is null || otherImage is null) return image == otherImage;
        var left = ReadImage(image);
        var right = other.ReadImage(otherImage);
        return left.AsSpan().SequenceEqual(right) || SamePixels(Decode(left), Decode(right));
    }

    public static bool SamePixels(BitmapSource left, BitmapSource right)
    {
        if (left.PixelWidth != right.PixelWidth || left.PixelHeight != right.PixelHeight)
            return false;
        static byte[] Pixels(BitmapSource source)
        {
            var stride = source.PixelWidth * 4;
            var pixels = new byte[stride * source.PixelHeight];
            new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, stride, 0);
            return pixels;
        }
        return Pixels(left).AsSpan().SequenceEqual(Pixels(right));
    }
}

internal sealed record ReplayMoment(long Tick, FlightFrame? Before, FlightFrame? After)
{
    public double Time => Tick / 1_000_000d;
    public bool Dropout => Before is { Image: not null, CameraAvailable: false }
        || After is { Image: not null, CameraAvailable: false };

    public static ReplayMoment[] Align(FlightRecording before, FlightRecording? after)
    {
        var left = before.Frames.ToDictionary(frame => frame.Tick);
        var right = after?.Frames.ToDictionary(frame => frame.Tick) ?? [];
        return left.Keys.Union(right.Keys).Order()
            .Select(tick => new ReplayMoment(tick, left.GetValueOrDefault(tick), right.GetValueOrDefault(tick)))
            .ToArray();
    }
}

internal sealed record FrameDelta(int? Dx, int? Dy, double Altitude, double TargetAltitude,
    double[] Velocity, double[]? LastInputs, double[]? PeakInputs, bool Changed)
{
    public static FrameDelta Between(FlightFrame before, FlightFrame after, bool compareInputs)
    {
        const double tolerance = 0.0000005;
        var altitude = after.AltitudeM - before.AltitudeM;
        var target = after.TargetAltitudeM - before.TargetAltitudeM;
        static double[] Subtract(IEnumerable<double> a, IEnumerable<double> b) =>
            a.Zip(b, (original, rerun) => rerun - original).ToArray();
        var velocity = Subtract(before.TargetHorizontalVelocityMS, after.TargetHorizontalVelocityMS);
        var last = compareInputs ? Subtract(before.PhysicsSteps[^1].Inputs, after.PhysicsSteps[^1].Inputs) : null;
        double[]? peak = null;
        if (last is not null && before.PhysicsSteps.Length == after.PhysicsSteps.Length)
        {
            peak = new double[last.Length];
            foreach (var (a, b) in before.PhysicsSteps.Zip(after.PhysicsSteps))
            {
                var inputs = Subtract(a.Inputs, b.Inputs);
                for (int i = 0; i < inputs.Length; ++i)
                    peak[i] = Math.Max(peak[i], Math.Abs(inputs[i]));
            }
        }
        var changed = before.DxPx != after.DxPx || before.DyPx != after.DyPx
            || before.CameraAvailable != after.CameraAvailable || before.LandingState != after.LandingState
            || Math.Abs(altitude) >= tolerance || Math.Abs(target) >= tolerance
            || velocity.Any(value => Math.Abs(value) >= tolerance)
            || peak is null || peak.Any(value => value >= tolerance);
        return new FrameDelta(after.DxPx - before.DxPx, after.DyPx - before.DyPx,
            altitude, target, velocity, last, peak, changed);
    }
}
