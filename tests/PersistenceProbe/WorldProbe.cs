using System.IO;
using System.Text.Json;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    internal void CheckWorld(string output, StudioRobotRegistry registry)
    {
        static void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidDataException(name);
        }

        var path = Path.Combine(output, "lab.json");
        var project = StudioProject.Load(path, registry);
        var a = project.LaboratoryObjects!.Single() with { Position = new(-2,0,1) };
        var b = a with { Id = new Guid(10,0,0,new byte[8]), Position = new(2,0,1), Name = "Other" };
        var pose = project.RobotPose;
        LoadScene([a,b], pose, project.Decals);
        selected.AddRange([a.Id,b.Id]);
        ChangeGroup(false);
        var group = Groups.Single();
        Check(group.ObjectIds.SequenceEqual(selected), "group membership");
        SetPivot(group with { PivotMode = GroupPivot.Custom, Pivot = new(0,0,1) });
        var motion = GroupMotion.Create(Objects, Groups, selected, null)!;
        Check(motion.Editable && motion.Pivot == new Point3D(0,0,1), "custom pivot");
        var delta = Matrix3D.Identity;
        delta.RotateAt(new Quaternion(new Vector3D(0,0,1),90), motion.Pivot);
        delta.Translate(new(.25,0,0));
        var moved = motion.Apply(delta);
        var folder = Directory.CreateDirectory(Path.Combine(output, "compiled")).FullName;
        var first = LaboratoryExport.WriteSnapshot(folder, Objects, Decals);
        var original = File.ReadAllBytes(first);
        Check(Commit(moved.Items, [..selected], "move", movedGroups:moved.Groups), StatusText);
        Check(Math.Abs(Objects[0].Position.Y+2)<1e-12 && Groups.Single().Pivot!.Value.X == .25, "rotation and pivot");
        var second = LaboratoryExport.WriteSnapshot(folder, Objects, Decals);
        Check(second != first && original.SequenceEqual(File.ReadAllBytes(first)), "snapshot isolation");
        File.WriteAllText(Path.Combine(output,"motion.json"), JsonSerializer.Serialize(new {
            Objects, Pivot = Groups.Single().Pivot, First = Path.GetFileName(first), Second = Path.GetFileName(second)
        }, StudioProject.JsonOptions));
        History(false);
        Check(Objects[0] == a && CanRedo && Groups.Single().Pivot!.Value.X == 0, "undo transform");
        History(true);
        Check(Objects[0] == moved.Items[0] && !CanRedo && selected.SequenceEqual(new[] { a.Id,b.Id }), "redo transform");
        ChangeGroup(true);
        Check(Groups.Length == 0, "ungroup");
        History(false);
        Check(Groups.Single().Id == group.Id, "undo ungroup");
        SetRobot(null, "remove");
        Check(RobotPose == null && !CanRedo, "robot removal and history branch");
        History(false);
        Check(RobotPose == pose && pose != null && Decals.Single().Image!.Hash == project.Decals!.Single().Hash,
            "robot pose and image restoration");
        var nested = project.Groups!;
        var level = new GroupLevel(nested, null);
        Check(level.Child(a.Id) == nested[0].Id && level.InheritedLock(a.Id)
            && level.Change([a], [a.Id], true) == null, "nested lock");
        Check(LabGroup.RetainObjects(nested, [b]).Length == 0, "hierarchy pruning");
        var mount = new PlanarMount(PlanarMount.Whole, 1, new(.5,.5,1), new(0,0,1));
        var marked = a with { Markers = [new GateMarker(42,.04,0,2,0,0,Mount:mount)] };
        var attached = Decals.Single() with { Host = b.Id, Mount = mount, Width = .08, Height = .04, U = 0, V = 0 };
        var prefab = AssemblyPrefab.Create("Pair", new(0,0,1), [marked,b], [group with
            { PivotMode = GroupPivot.Custom, Pivot = new(0,0,1) }], [attached], [a.Id,b.Id]);
        var archive = Path.Combine(output, "pair.maneuverprefab");
        prefab.Save(archive);
        var copy = AssemblyPrefab.Load(archive).Instantiate(new(1,0,1), new(0,0,90), Groups);
        Check(copy.Groups.Single().Id != group.Id && copy.Groups.Single().Pivot == new ProjectVector(1,0,1)
            && copy.Groups.Single().ObjectIds.SequenceEqual(copy.Items.Select(o => o.Id))
            && copy.Items[0].Markers.Single().Mount == mount && copy.Decals.Single().Host == copy.Items[1].Id
            && copy.Decals.Single().Image?.Hash == attached.Hash, "prefab placement and remapping");
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var portable = JsonSerializer.Deserialize<DecalData>(JsonSerializer.Serialize(attached, options), options)!;
        Check(portable.Hash == attached.Hash && portable.Mount == mount && portable.Host == b.Id, "portable decal");
        var named = new GroupLevel([group], null);
        Check(named.Change([a,b], [a.Id], true) == null, "partial group selection");
        var locked = named.ToggleLocks([a,b], [a.Id,b.Id])!.Value;
        Check(locked.Groups.Single().Locked && !locked.Items.Any(o => o.Locked), "group lock");
        try
        {
            LabGroup.Require([group with { ParentId = group.Id }], [a,b], StudioProject.LaboratoryWorld);
            throw new Exception("Accepted group cycle");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS history, pivots, hierarchy, pose, prefab, mounted assets and compiled isolation");
    }
}
