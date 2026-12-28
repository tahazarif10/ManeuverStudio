using System.IO;
using System.Text.Json;

namespace ManeuverStudio;

internal sealed record StudioRobotModel(string ModelId, string DisplayName, string Manifest, string Scene,
    string[] CameraRoles, string[] Sensors, string[] ControllerInterfaces, bool Experimental = false,
    string? StarterMission = null, double? BuiltInBatteryMassKg = null, double[]? DimensionsMm = null,
    string[]? BuiltInSensors = null)
{
    public override string ToString() => Experimental ? $"{DisplayName} · Experimental" : DisplayName;

    public void RequireConfiguration(StudioRobotConfiguration? configuration)
    {
        if (BuiltInBatteryMassKg is not null &&
            (configuration?.Battery is not null || configuration?.TotalMassKg is not null))
            throw new InvalidDataException($"{DisplayName} uses its modeled battery and does not support mass overrides.");
    }

    public void RequireExecution(StudioExecution? execution)
    {
        if (execution?.Mode == StudioExecution.PythonScript) return;
        var controller = execution?.Mode switch
        {
            null => "python_mission",
            StudioExecution.TelloSdk => "tello_sdk",
            StudioExecution.NativeCpp17 => execution.ForwardCamera ? "native_sil2" : "native_sil1",
            _ => throw new InvalidDataException("Unsupported execution mode.")
        };
        if (!ControllerInterfaces.Contains(controller, StringComparer.Ordinal))
            throw new InvalidDataException($"{DisplayName} does not support controller interface {controller}.");
        if (controller == "native_sil2" && !CameraRoles.Contains("forward", StringComparer.Ordinal))
            throw new InvalidDataException($"{DisplayName} does not support a forward camera for SIL2.");
    }

    public void RequireScenario(StudioScenario scenario)
    {
        if (scenario.CameraDropout is not null && !CameraRoles.Contains("downward", StringComparer.Ordinal))
            throw new InvalidDataException($"{DisplayName} does not support downward camera dropout.");
    }
}

internal sealed record StudioRobotRegistry(string DefaultModelId, StudioRobotModel[] Models)
{
    public const string LegacyModelId = "quadrotor";

    public static StudioRobotRegistry Load(string root)
    {
        var path = Path.Combine(root, "robots", "registry.json");
        var registry = JsonSerializer.Deserialize<StudioRobotRegistry>(File.ReadAllText(path), StudioProject.JsonOptions);
        if (registry?.Models is not { Length: > 0 } ||
            registry.Models.Select(model => model.ModelId).Distinct(StringComparer.Ordinal).Count() != registry.Models.Length)
            throw new InvalidDataException("Invalid robot registry.");
        registry.Get(registry.DefaultModelId);
        registry.Get(LegacyModelId);
        return registry;
    }

    public StudioRobotModel Get(string modelId) =>
        Models.FirstOrDefault(model => string.Equals(model.ModelId, modelId, StringComparison.Ordinal))
        ?? throw new InvalidDataException($"Unsupported robot model ID: {modelId}.");
}
