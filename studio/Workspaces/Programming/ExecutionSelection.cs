using System.IO;

namespace ManeuverStudio;

// Order matches the existing execution selector. The registry owns compatibility.
internal static class ExecutionSelection
{
    internal static StudioExecution? Read(int index, bool nativeCamera, bool sdkVideo) => index switch
    {
        1 => new(StudioExecution.NativeCpp17, nativeCamera),
        2 => new(StudioExecution.TelloSdk, sdkVideo),
        3 => new(StudioExecution.PythonScript),
        _ => null
    };

    internal static int Index(StudioExecution? execution) => execution?.Mode switch
    {
        StudioExecution.NativeCpp17 => 1,
        StudioExecution.TelloSdk => 2,
        StudioExecution.PythonScript => 3,
        _ => 0
    };

    internal static bool SupportsSdk(StudioRobotModel? model) =>
        model?.SupportsController(ControllerIds.TelloSdk) == true;

    internal static (bool Native, bool Sdk, bool Script, bool NativeAvailable) Controls(
        StudioRobotModel? model, int index) =>
        (index == 1, index == 2 || (index == 0 && SupportsSdk(model)), index == 3,
            model?.SupportsController(ControllerIds.NativeSil1) == true);

    internal static string? SourceError(StudioExecution? execution, string? file)
    {
        bool native = execution?.Mode == StudioExecution.NativeCpp17;
        if (file != null && (native ? StudioExecution.IsCppSource(file)
                : Path.GetExtension(file).Equals(".py", StringComparison.OrdinalIgnoreCase))) return null;
        return native ? "Open a C++ controller source." : "Open a Python controller source.";
    }
}
