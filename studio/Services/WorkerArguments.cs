using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Session = ManeuverStudio.SimulationSessionRequest<ManeuverStudio.RobotSettings>;

namespace ManeuverStudio;

internal sealed record RobotSettings(StudioRobotConfiguration? Configuration,
    StudioTelloConfiguration? Components, PlanarMirror? Mirror);

internal static class WorkerArguments
{
    // Default mission mode on SDK-capable robots lets the existing worker identify the script.
    internal static bool UsesSdk(this Session request) =>
        request.ControllerId == ControllerIds.TelloSdk ||
        (request.ControllerId == ControllerIds.PythonMission && request.Robot.SupportsController(ControllerIds.TelloSdk));

    internal static void AddSession(this Session request, ProcessStartInfo start)
    {
        request.Robot.RequireController(request.ControllerId);
        var args = start.ArgumentList;
        args.Add("--interactive-view");
        switch (request.ControllerId)
        {
            case ControllerIds.PythonMission:
            case ControllerIds.TelloSdk:
                bool mission = request.ControllerId == ControllerIds.PythonMission;
                args.Add(mission ? "--mission" : "--tello-sdk");
                args.Add(request.ControllerPath);
                if (mission && request.UsesSdk()) args.Add("--auto-tello");
                if (request.UsesSdk()) args.Add("--tello-video");
                break;
            case ControllerIds.NativeSil1:
            case ControllerIds.NativeSil2:
                args.Add("--native-controller");
                args.Add(request.ControllerPath);
                args.Add("--imu-rate-hz");
                args.Add("100");
                args.Add("--downward-range");
                if (request.ControllerId == ControllerIds.NativeSil2)
                {
                    args.Add("--native-camera-rate-hz");
                    args.Add("25");
                }
                break;
            default:
                throw new InvalidDataException($"No desktop launch mode for {request.ControllerId}.");
        }
        AddWorld(start, request.Robot.ModelId, request.World);
        args.Add("--scenario-json");
        args.Add(JsonSerializer.Serialize(request.Scenario, StudioProject.JsonOptions));
        if (request.Course.Length > 0)
        {
            args.Add("--course-json");
            args.Add(JsonSerializer.Serialize(request.Course, StudioProject.JsonOptions));
        }
        args.Add("--preview-size");
        args.Add(request.PreviewWidth.ToString(CultureInfo.InvariantCulture));
        args.Add(request.PreviewHeight.ToString(CultureInfo.InvariantCulture));
    }

    internal static void AddWorld(ProcessStartInfo start, string modelId, SessionWorld world)
    {
        var args = start.ArgumentList;
        args.Add("--robot-model");
        args.Add(modelId);
        if (world.Preset is null) return;
        args.Add("--world-preset");
        args.Add(world.Preset);
        if (world.Preset != StudioProject.LaboratoryWorld) return;
        if (world.Pose is { } pose)
        {
            args.Add("--robot-pose");
            foreach (double value in new[] { pose.X, pose.Y, pose.Z, pose.Heading })
                args.Add(value.ToString("R", CultureInfo.InvariantCulture));
        }
        args.Add("--laboratory-file");
        args.Add(world.LaboratoryFile ?? throw new InvalidDataException("Missing laboratory export."));
    }

    // Keep pinned battery resolution and mirror validation inside the existing run cleanup scope.
    internal static void AddSettings(this Session request, ProcessStartInfo start, string root)
    {
        request.Settings.Configuration?.AddWorkerArguments(start, root);
        if (request.Robot.ModelId != StudioTelloConfiguration.Tello) return;
        if (request.Settings.Components is { } components)
        {
            start.ArgumentList.Add("--component-configuration-json");
            start.ArgumentList.Add(JsonSerializer.Serialize(components, StudioProject.JsonOptions));
        }
        if (request.Settings.Mirror is { } optic)
        {
            var plane = MirrorGeometry.Mount(optic);
            static double[] Axis(System.Windows.Media.Media3D.Vector3D v) => [v.X, v.Y, v.Z];
            start.ArgumentList.Add("--mirror");
            start.ArgumentList.Add(JsonSerializer.Serialize(new {
                camera = optic.Camera, center = Axis(plane.Origin), normal = Axis(plane.Up),
                width_axis = Axis(plane.Left), width = optic.Width, height = optic.Height
            }));
        }
    }

    internal static void AddOverview(this Session request, ProcessStartInfo start, string name)
    {
        start.ArgumentList.Add("--overview-map");
        start.ArgumentList.Add(name);
        if (request.World.Preset == StudioProject.LaboratoryWorld) start.ArgumentList.Add("--world-poses");
    }
}
