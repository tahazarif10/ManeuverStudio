using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

internal static class PersistenceProbe
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args[0] == "--test-owner")
        {
            LifecycleProbe.RunOwner(args[1]).GetAwaiter().GetResult();
            return;
        }
        var root = Directory.GetCurrentDirectory();
        var output = Directory.CreateDirectory(args[0]).FullName;
        var registry = StudioRobotRegistry.Load(root);
        SessionProbe.Check(registry, output);
        MainWindow.CheckLayout(output);
        if (args.Length == 3) LifecycleProbe.Check(args[1], args[2]).GetAwaiter().GetResult();
        var options = StudioProject.JsonOptions;
        // Compare against schema 9's original WPF serialization independently of the portable values.
        var originalOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };
        foreach (var vector in new Vector3D[] { default, new(-.0, .125, -1.2345678901234567), new(90, -180, 32) })
        {
            var json = JsonSerializer.Serialize(vector, originalOptions);
            if (JsonSerializer.Serialize(vector.ToProject(), options) != json ||
                JsonSerializer.Deserialize<ProjectVector>(json, options) != vector.ToProject())
                throw new InvalidDataException("Schema-9 vector mismatch.");
        }
        if (JsonSerializer.Deserialize<ProjectVector>("""{"x":1,"length":0,"length_squared":0,"extra":4}""", options)
            != new ProjectVector(1,0,0))
            throw new InvalidDataException("Derived or unknown vector fields affected coordinates.");
        var files = Directory.GetFiles("projects", "*.maneuver.json");
        if (files.Length != 6) throw new InvalidDataException("Expected six tracked fixtures.");

        void Check(string name, StudioProject source, string original)
        {
            string path = Path.Combine(output, name);
            var mission = source.ResolveMission(original);
            StudioProject.Save(path, mission, source.Scenario, source.Course ?? [], registry.Get(source.RobotModelId),
                source.Robot, source.Execution, source.WorldPreset, false, source.TelloComponents,
                source.LaboratoryObjects, source.RobotPose, source.Decals, source.Mirror, source.Groups);
            var saved = StudioProject.Load(path, registry);
            var expected = source with {
                Course = source.Course ?? [],
                Mission = Path.GetRelativePath(output, mission),
                TelloComponents = source.TelloComponents ?? (source.RobotModelId == "ryze_tello" ? StudioTelloConfiguration.Stock() : null)
            };
            if (saved.ResolveMission(path) != mission || saved.Version != 9 ||
                !JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected, options), JsonSerializer.SerializeToNode(saved, options)) ||
                !JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(path)), JsonSerializer.SerializeToNode(saved, options)))
                throw new InvalidDataException(name);
            Console.WriteLine("PASS " + name);
        }

        foreach (var file in files) Check(Path.GetFileName(file), StudioProject.Load(file, registry), file);
        var original = files.Single(f => f.EndsWith("tello-sdk-apriltag.maneuver.json"));
        var tello = StudioProject.Load(original, registry);
        var obj = new LabObject(new Guid(1,0,0,new byte[8]), "box", "Fixture",
            new(1.1234567890123457,-.75,1), new(4,-8,33.125), new(.8,1.25,1), true,false,new(),[]);
        var parent = new LabGroup(new Guid(2,0,0,new byte[8]),"Parent",[]);
        var child = new LabGroup(new Guid(3,0,0,new byte[8]),"Child",[obj.Id],parent.Id,
            new(-.25,.3333333333333333,2),GroupPivot.Custom,true);
        var image = DecalImage.Import("studio/Assets/WorldTemplates/laboratory.png");
        var decal = new WorldDecal(new Guid(4,0,0,new byte[8]),"Print",image.Hash,null,null,
            new(-2,.5,.1),new(0,0,15),.3,.2,true,.01,.02,8) { Image = image };
        var lab = tello with { WorldPreset = StudioProject.LaboratoryWorld, LaboratoryObjects = [obj],
            Groups = [parent,child], RobotPose = new(.25,-.5,.75,42), Mirror = new(), Decals = [decal] };
        Check("lab.json",lab,original);
        new LaboratoryView().CheckWorld(output, registry);
        Check("custom.json", lab with { Mirror = new(Width:31.125,Pitch:-13,Yaw:7),
            Groups = [child with { ParentId = null }], Decals = [decal with { Angle = -65 }] },original);
        var unknown = JsonNode.Parse(File.ReadAllText(Path.Combine(output,"lab.json")))!;
        unknown["extra"] = 1;
        unknown["scenario"]!["extra"] = 2;
        var input = Path.Combine(output,"unknown-input.json");
        File.WriteAllText(input,unknown.ToJsonString());
        Check("unknown.json",StudioProject.Load(input,registry),input);
        if (File.ReadAllText(Path.Combine(output,"unknown.json")).Contains("\"extra\""))
            throw new InvalidDataException("Unknown-field behavior changed.");
    }
}
