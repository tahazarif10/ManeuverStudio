using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ManeuverStudio;

internal static class SessionProbe
{
    internal static void Check(StudioRobotRegistry registry, string output)
    {
        var quad = registry.Get("quadrotor");
        var tello = registry.Get("ryze_tello");
        string[] ids = ["python_mission", "tello_sdk", "python_direct_rotor", "native_sil1", "native_sil2"];
        CheckCapabilities(quad, ["python_mission", "python_direct_rotor", "native_sil1", "native_sil2"]);
        CheckCapabilities(tello, ["python_mission", "tello_sdk"]);
        CheckCapabilities(quad with { CameraRoles = ["downward"] },
            ["python_mission", "python_direct_rotor", "native_sil1"]);
        if (quad.RequireExecution(new(StudioExecution.NativeCpp17)) != "native_sil1" ||
            quad.RequireExecution(new(StudioExecution.NativeCpp17, true)) != "native_sil2" ||
            tello.RequireExecution(new(StudioExecution.PythonScript)) != null)
            throw new InvalidDataException("Execution mode mapping changed.");

        Reject(tello, new(StudioExecution.NativeCpp17));
        Reject(tello, new(StudioExecution.NativeCpp17, true));
        Reject(quad, new(StudioExecution.TelloSdk));
        Reject(quad with { CameraRoles = [] }, new(StudioExecution.NativeCpp17, true));
        Reject(quad, new("unknown"));
        Console.WriteLine("PASS registry capabilities, execution mapping and rejection");

        static void Reject(StudioRobotModel robot, StudioExecution execution)
        {
            try { robot.RequireExecution(execution); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException($"{robot.ModelId} accepted {execution}.");
        }

        void CheckCapabilities(StudioRobotModel robot, string[] allowed)
        {
            foreach (var id in ids.Append("unknown"))
            {
                bool expected = allowed.Contains(id);
                if (robot.SupportsController(id) != expected)
                    throw new InvalidDataException($"{robot.ModelId}: {id}");
                try { robot.RequireController(id); }
                catch (InvalidDataException) when (!expected) { continue; }
                if (!expected) throw new InvalidDataException($"Accepted unsupported controller {id}.");
            }
        }

        var baseline = JsonSerializer.Deserialize<Dictionary<string, string[]>>(
            File.ReadAllText("tests/PersistenceProbe/LaunchArguments.json"))!;
        Capture("mission", quad, null, null);
        Capture("sil1", quad, new(StudioExecution.NativeCpp17), "native controller.exe");
        Capture("sil2", quad, new(StudioExecution.NativeCpp17, true), "native controller.exe");
        Capture("auto", tello, null, null);
        Capture("sdk", tello, new(StudioExecution.TelloSdk), null);
        Capture("lab", tello, new(StudioExecution.TelloSdk, true), null);

        void Capture(string name, StudioRobotModel robotModel, StudioExecution? execution, string? executable)
        {
            var start = new ProcessStartInfo();
            const string missionFile = "test mission.py";
            bool lab = name == "lab";
            string? worldPreset = lab ? StudioProject.LaboratoryWorld : name == "sdk" ? "empty" : null;
            WorldRobotPose? poseInput = lab ? new(.125, -1.5, .25, 45) : null;
            string? laboratoryFile = lab ? "lab export.json" : null;
            StudioScenario scenario = new([.1,-.25], name == "mission" ? new(1,2) : null);
            CourseObject[] course = name == "mission" ? [new("gate",1,2,1)] : [];
            StudioRobotConfiguration? robotConfiguration = name == "sil1" ? new(.35) : null;
            StudioTelloConfiguration? telloConfiguration = lab ? StudioTelloConfiguration.Stock() : null;
            PlanarMirror? mirror = lab ? new() : null;
            int[] overviewSize = [960,540];
            string project = Directory.GetCurrentDirectory();

            var request = new SimulationSessionRequest<RobotSettings>(
                robotModel, robotModel.RequireExecution(execution)!, executable ?? missionFile,
                scenario, course, new(worldPreset, poseInput, laboratoryFile), overviewSize[0], overviewSize[1],
                new(robotConfiguration, telloConfiguration, mirror));
            request.AddSession(start);
            request.AddSettings(start, project);
            // The live feed adds its allocated name between settings and overview.
            if (request.UsesSdk() && lab)
            {
                start.ArgumentList.Add("--forward-map");
                start.ArgumentList.Add("forward");
            }
            request.AddOverview(start, "overview");
            if (!start.ArgumentList.SequenceEqual(baseline[name]))
                throw new InvalidDataException($"Launch arguments changed for {name}.");
            Console.WriteLine("PASS " + name + " arguments");
            File.WriteAllText(Path.Combine(output, name + ".args.json"),
                JsonSerializer.Serialize(start.ArgumentList, StudioProject.JsonOptions));
        }
    }
}
