using System.IO;
using System.Text.Json;

namespace ManeuverStudio;

internal static class StudioRobotCompatibility
{
    public static void RequireConfiguration(this StudioRobotModel model, StudioRobotConfiguration? configuration)
    {
        if (model.BuiltInBatteryMassKg is not null &&
            (configuration?.Battery is not null || configuration?.TotalMassKg is not null))
            throw new InvalidDataException($"{model.DisplayName} uses its modeled battery and does not support mass overrides.");
    }

    public static string? RequireExecution(this StudioRobotModel model, StudioExecution? execution)
    {
        // Standalone scripts do not launch a simulation controller.
        if (execution?.Mode == StudioExecution.PythonScript) return null;
        var id = execution?.Mode switch
        {
            null => ControllerIds.PythonMission,
            StudioExecution.TelloSdk => ControllerIds.TelloSdk,
            StudioExecution.NativeCpp17 => execution.ForwardCamera ? ControllerIds.NativeSil2 : ControllerIds.NativeSil1,
            _ => throw new InvalidDataException("Unsupported execution mode.")
        };
        model.RequireController(id);
        return id;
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
