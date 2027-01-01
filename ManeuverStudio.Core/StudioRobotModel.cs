namespace ManeuverStudio;

public static class ControllerIds
{
    public const string PythonMission = "python_mission";
    public const string PythonDirectRotor = "python_direct_rotor";
    public const string TelloSdk = "tello_sdk";
    public const string NativeSil1 = "native_sil1";
    public const string NativeSil2 = "native_sil2";
}

public sealed record StudioRobotModel(string ModelId, string DisplayName, string Manifest, string Scene,
    string[] CameraRoles, string[] Sensors, string[] ControllerInterfaces, bool Experimental = false,
    string? StarterMission = null, double? BuiltInBatteryMassKg = null, double[]? DimensionsMm = null,
    string[]? BuiltInSensors = null)
{
    public override string ToString() => Experimental ? $"{DisplayName} · Experimental" : DisplayName;

    public bool SupportsController(string id) =>
        ControllerInterfaces.Contains(id, StringComparer.Ordinal) &&
        (id != ControllerIds.NativeSil2 || CameraRoles.Contains("forward", StringComparer.Ordinal));

    public void RequireController(string id)
    {
        if (SupportsController(id)) return;
        if (id == ControllerIds.NativeSil2 && ControllerInterfaces.Contains(id, StringComparer.Ordinal))
            throw new InvalidDataException($"{DisplayName} does not support a forward camera for SIL2.");
        throw new InvalidDataException($"{DisplayName} does not support controller interface {id}.");
    }

    public void RequireScenario(StudioScenario scenario)
    {
        if (scenario.CameraDropout is not null && !CameraRoles.Contains("downward", StringComparer.Ordinal))
            throw new InvalidDataException($"{DisplayName} does not support downward camera dropout.");
    }
}
