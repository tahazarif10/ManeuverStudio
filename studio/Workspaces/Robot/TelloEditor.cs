using System.Text.Json;

namespace ManeuverStudio;

// Proposals are applied only when the preview worker returns the accepted configuration.
internal sealed class TelloEditor
{
    private readonly Dictionary<string, StudioTelloConfiguration> modes = new();
    private string? requestedFile;
    private string? requestedSelection;
    internal StudioTelloConfiguration? Configuration { get; private set; }
    internal string? FileName { get; set; }
    internal string? Pending { get; private set; }
    internal string? Module { get; private set; }
    private SensorMount? Original { get; set; }
    internal SensorMount? Draft { get; private set; }
    internal int Revision { get; private set; }
    internal bool Blocked { get; private set; }

    internal void Load(StudioTelloConfiguration? configuration)
    {
        Configuration = configuration;
        FileName = null;
        modes.Clear();
        CancelRequest();
        ClearDraft();
    }

    internal StudioTelloConfiguration ForMode(string mode) =>
        modes.GetValueOrDefault(mode) ?? StudioTelloConfiguration.Stock(mode);

    internal void CancelRequest()
    {
        Pending = requestedFile = requestedSelection = null;
    }

    internal string Accept(StudioTelloConfiguration configuration, bool reply, string? selected)
    {
        Configuration = modes[configuration.Mode] = configuration;
        if (reply) FileName = Pending == "open" ? requestedFile : null;
        var wanted = requestedSelection ?? selected ?? "ryze-tello-forward-camera";
        CancelRequest();
        return wanted;
    }

    internal object Request(object configuration, string request, string? file, SensorMount? placement)
    {
        if (Pending != null) throw new InvalidOperationException("Configuration already pending.");
        var data = JsonSerializer.SerializeToElement(configuration, StudioProject.JsonOptions);
        var mount = placement is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(placement, StudioProject.JsonOptions);
        Pending = request;
        requestedFile = file;
        return new { command = "component_configuration", configuration = data, placement = mount,
            validate_assembly = request == "open" };
    }

    internal void BeginDraft(string module, SensorMount? original)
    {
        Module = module;
        Original = original;
    }

    internal int Revise()
    {
        Draft = null;
        Blocked = false;
        return ++Revision;
    }

    internal void ClearDraft()
    {
        Revise();
        Module = null;
        Original = null;
    }

    internal bool CanUseId(string id, IEnumerable<string> slots, IEnumerable<string?> mounted) =>
        SensorMount.IsValidId(id) && !slots.Contains(id) && (id == Original?.SensorId || !mounted.Contains(id));

    internal SensorMount Place(double[] values, string id, int rate) =>
        Draft = new SensorMount(Module!, values[..3].Select(value => value / 1000).ToArray(),
            SensorMount.Quaternion(values[3..]), id, rate);

    internal bool Validate(int revision, string? message)
    {
        if (Draft == null || revision != Revision) return false;
        Blocked = message != null;
        return true;
    }

    internal static string SelectionKey(string id) => $"sensor:{id}";

    internal static string SensorId(JsonElement item) =>
        item.TryGetProperty("sensor_id", out var id) ? id.GetString()! : item.GetProperty("module_id").GetString()!;

    internal StudioTelloConfiguration Restore(string slot) => Configuration! with
    {
        Installations = Configuration.Installations.Where(item => item.SlotId != slot).ToArray()
    };

    private StudioTelloConfiguration Editable => Configuration is { Mode: "creative" } config && Pending == null
        ? config : throw new InvalidOperationException("Cannot edit sensor mounts.");

    internal StudioTelloConfiguration Install(SensorMount mount)
    {
        var config = Editable;
        var mounts = config.ExperimentalAttachments ?? [];
        var replacement = JsonSerializer.SerializeToElement(mount, StudioProject.JsonOptions);
        requestedSelection = SelectionKey(mount.SensorId);
        return config with
        {
            ExperimentalAttachments = mounts.Any(item => SensorId(item) == mount.SensorId)
                ? mounts.Select(item => SensorId(item) == mount.SensorId ? replacement : item).ToArray()
                : [.. mounts, replacement]
        };
    }

    internal StudioTelloConfiguration Remove(SensorMount mount)
    {
        var config = Editable;
        requestedSelection = mount.ModuleId == SensorMount.CameraId ? "new-camera-mount" : "new-tof-mount";
        return config with
        {
            ExperimentalAttachments = (config.ExperimentalAttachments ?? [])
                .Where(item => SensorId(item) != mount.SensorId).ToArray()
        };
    }
}
