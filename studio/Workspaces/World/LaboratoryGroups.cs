using System.Collections.Immutable;
using System.IO;
using System.Text.Json.Serialization;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

// Editor metadata only. Object poses and the optional pivot are in world metres.
internal sealed record LabGroup(Guid Id, string Name, ImmutableArray<Guid> ObjectIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ParentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Vector3D? Pivot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] GroupPivot PivotMode = GroupPivot.Center,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Locked = false)
{
    internal static void Require(LabGroup[]? groups, LabObject[]? objects, string? preset)
    {
        if (groups is not { Length: > 0 }) return;
        if (preset != StudioProject.LaboratoryWorld)
            throw new InvalidDataException("Groups require a laboratory scene.");

        var available = (objects ?? []).Select(o => o.Id).ToHashSet();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parents = new Dictionary<Guid, Guid?>();
        foreach (var group in groups)
        {
            if (group is null || group.Id == Guid.Empty || !parents.TryAdd(group.Id, group.ParentId))
                throw new InvalidDataException("Missing or duplicate group identifier.");
            if (string.IsNullOrWhiteSpace(group.Name) || !names.Add(group.Name.Trim()))
                throw new InvalidDataException("Group names must be nonempty and unique.");
            if (!Enum.IsDefined(group.PivotMode) || group.PivotMode == GroupPivot.Custom && group.Pivot == null ||
                group.Pivot is { } p && !(double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z)))
                throw new InvalidDataException($"Invalid pivot for group '{group.Name}'.");
            if (group.ObjectIds.IsDefault)
                throw new InvalidDataException($"Missing membership list for group '{group.Name}'.");
            foreach (var id in group.ObjectIds)
                if (!available.Remove(id))
                    throw new InvalidDataException($"Unknown or repeated object {id} in group '{group.Name}'.");
        }

        // Walk each parent chain once, without recursion on untrusted project data.
        var pending = parents.Keys.ToHashSet();
        var path = new HashSet<Guid>();
        foreach (var group in groups)
        {
            path.Clear();
            Guid? current = group.Id;
            while (current is Guid id)
            {
                if (!parents.TryGetValue(id, out current))
                    throw new InvalidDataException($"Unknown parent group {id}.");
                if (!path.Add(id))
                    throw new InvalidDataException($"Circular group membership at {id}.");
                if (!pending.Remove(id)) break;
            }
        }
    }

    internal static LabGroup[] RetainObjects(LabGroup[] groups, LabObject[] items)
    {
        if (groups.Length == 0) return groups;
        var ids = items.Select(o => o.Id).ToHashSet();
        var index = groups.ToDictionary(g => g.Id);
        var affected = new HashSet<Guid>();
        var live = new HashSet<Guid>();
        void MarkAncestors(Guid? id, HashSet<Guid> marked)
        {
            while (id is Guid key && marked.Add(key)) id = index[key].ParentId;
        }
        foreach (var group in groups)
        {
            if (group.ObjectIds.Any(ids.Contains)) MarkAncestors(group.Id, live);
            if (!group.ObjectIds.All(ids.Contains)) MarkAncestors(group.Id, affected);
        }
        // Include previously empty subgroups of a removed assembly, leaving unrelated groups intact.
        affected.ExceptWith(live);
        var children = groups.ToLookup(g => g.ParentId);
        var removed = new Queue<Guid>(affected);
        while (removed.TryDequeue(out var id))
            foreach (var child in children[id])
                if (affected.Add(child.Id)) removed.Enqueue(child.Id);
        return groups.Where(g => !affected.Contains(g.Id)).Select(g => g.ObjectIds.All(ids.Contains) ? g :
            g with { ObjectIds = g.ObjectIds.Where(ids.Contains).ToImmutableArray() }).ToArray();
    }
}
