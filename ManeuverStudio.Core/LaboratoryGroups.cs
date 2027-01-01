using System.Collections.Immutable;
using System.IO;
using System.Text.Json.Serialization;

namespace ManeuverStudio;

public enum GroupPivot { Center, Active, Custom }

// Editor metadata only. Object poses and the optional pivot are in world metres.
public sealed record LabGroup(Guid Id, string Name, ImmutableArray<Guid> ObjectIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ParentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProjectVector? Pivot = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] GroupPivot PivotMode = GroupPivot.Center,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Locked = false)
{
    public const string LaboratoryWorld = "tello_laboratory";

    public static void Require(LabGroup[]? groups, LabObject[]? objects, string? preset)
    {
        if (groups is not { Length: > 0 }) return;
        if (preset != LaboratoryWorld)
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

    public static LabGroup[] RetainObjects(LabGroup[] groups, LabObject[] items)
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

// Resolve a leaf to the immediate child group at the current editing level.
public sealed class GroupLevel
{
    private readonly Dictionary<Guid, LabGroup> groups;
    private readonly Dictionary<Guid, Guid> owners = new();
    private readonly Guid? scope;

    public GroupLevel(LabGroup[] source, Guid? scope)
    {
        this.scope = scope;
        groups = source.ToDictionary(g => g.Id);
        foreach (var group in source)
            foreach (var id in group.ObjectIds)
                owners.Add(id, group.Id);
    }

    public Guid? Child(Guid id)
    {
        if (!owners.TryGetValue(id, out var owner) || owner == scope) return null;
        var group = groups[owner];
        while (group.ParentId != scope)
        {
            if (group.ParentId is not Guid parent) return null;
            group = groups[parent];
        }
        return group.Id;
    }

    public bool Contains(Guid id) => scope == null || owners.GetValueOrDefault(id) == scope || Child(id) != null;

    public bool InheritedLock(Guid id)
    {
        if (!owners.TryGetValue(id, out var owner)) return false;
        return LockedChain(owner);
    }

    private bool LockedChain(Guid? id)
    {
        while (id is Guid key)
        {
            var group = groups[key];
            if (group.Locked) return true;
            id = group.ParentId;
        }
        return false;
    }

    public bool CanEdit(LabObject[] items, HashSet<Guid> ids)
    {
        if (ids.Count == 0 || !ids.All(Contains) ||
            items.Count(o => ids.Contains(o.Id) && !o.Locked && !InheritedLock(o.Id)) != ids.Count) return false;
        var roots = ids.Select(Child).OfType<Guid>().ToHashSet();
        foreach (var group in groups.Values.Where(g => g.Locked && g.ObjectIds.IsEmpty))
            for (Guid? current = group.Id; current is Guid id; current = groups[id].ParentId)
                if (roots.Contains(id)) return false;
        return !owners.Keys.Any(id => !ids.Contains(id) && Child(id) is Guid child && roots.Contains(child));
    }

    public (LabObject[] Items, LabGroup[] Groups)? ToggleLocks(LabObject[] items, IEnumerable<Guid> selection)
    {
        var ids = selection.ToHashSet();
        if (ids.Count == 0 || !ids.All(Contains) || LockedChain(scope)) return null;
        var roots = ids.Select(Child).OfType<Guid>().ToHashSet();
        ids.RemoveWhere(id => Child(id) != null);
        var direct = items.Where(o => ids.Contains(o.Id)).ToArray();
        if (direct.Length != ids.Count) return null;
        bool value = roots.Any(id => !groups[id].Locked) || direct.Any(o => !o.Locked);
        return (items.Select(o => ids.Contains(o.Id) ? o with { Locked = value } : o).ToArray(),
            groups.Values.Select(g => roots.Contains(g.Id) ? g with { Locked = value } : g).ToArray());
    }

    public LabGroup[] CopyGroups(Dictionary<Guid,Guid> ids, ProjectVector offset)
    {
        var result = groups.Values.Select(g => g.Id == scope
            ? g with { ObjectIds = g.ObjectIds.AddRange(g.ObjectIds.Where(ids.ContainsKey).Select(id => ids[id])) }
            : g).ToList();
        result.AddRange(Remap(SelectedGroups(ids.Keys),ids,groups.Values,p => p + offset,scope,true));
        return result.ToArray();
    }

    public LabGroup[] SelectedGroups(IEnumerable<Guid> ids)
    {
        var children = groups.Values.ToLookup(g => g.ParentId);
        var pending = new Queue<Guid>(ids.Select(Child).OfType<Guid>().Distinct());
        var result = new List<LabGroup>();
        while (pending.TryDequeue(out var id))
        {
            var group = groups[id];
            result.Add(group.ParentId == scope ? group with { ParentId = null } : group);
            foreach (var child in children[id]) pending.Enqueue(child.Id);
        }
        return result.ToArray();
    }

    public static IEnumerable<LabGroup> Remap(LabGroup[] sourceGroups, Dictionary<Guid,Guid> ids,
        IEnumerable<LabGroup> existing, Func<ProjectVector, ProjectVector> transform, Guid? parent=null, bool rename=false)
    {
        var copies = sourceGroups.ToDictionary(g=>g.Id,_=>Guid.NewGuid());
        var names = existing.Select(g => g.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sourceGroups)
        {
            string name = rename ? source.Name + " copy" : source.Name;
            for (int i=2; !names.Add(name.Trim()); i++) name = $"{source.Name} copy {i}";
            yield return source with {
                Id = copies[source.Id], Name = name,
                Pivot = source.Pivot is { } p ? transform(p) : null,
                ParentId = source.ParentId is Guid id ? copies[id] : parent,
                ObjectIds = [..source.ObjectIds.Select(key => ids[key])]
            };
        }
    }

    public void Toggle(List<Guid> selection, Guid id, bool extend)
    {
        if (!extend) selection.Clear();
        bool remove = selection.Contains(id);
        if (Child(id) is Guid child)
        {
            var members = owners.Keys.Where(key => Child(key) == child).ToHashSet();
            selection.RemoveAll(members.Contains);
            if (!remove) selection.AddRange(members.Where(key => key != id));
        }
        if (remove) selection.Remove(id);
        else selection.Add(id); // Keep the clicked leaf active for the existing Inspector.
    }

    public LabGroup[]? Change(LabObject[] items, List<Guid> selection, bool ungroup)
    {
        var ids = selection.ToHashSet();
        if (ids.Count != selection.Count || !CanEdit(items,ids) ||
            items.Any(o => ids.Contains(o.Id) && !o.Visible)) return null;
        var children = ids.Select(Child).OfType<Guid>().ToHashSet();
        var direct = ids.Where(id => Child(id) == null).ToHashSet();
        var result = groups.Values.ToList();
        if (ungroup)
        {
            if (children.Count == 0) return null;
            var released = children.SelectMany(id => groups[id].ObjectIds).ToArray();
            result.RemoveAll(g => children.Contains(g.Id));
            for (int i = 0; i < result.Count; i++)
            {
                var group = result[i];
                if (group.Id == scope) result[i] = group with { ObjectIds = group.ObjectIds.AddRange(released) };
                else if (group.ParentId is Guid parent && children.Contains(parent))
                    result[i] = group with { ParentId = scope };
            }
        }
        else
        {
            if (direct.Count + children.Count < 2) return null;
            var names = groups.Values.Select(g => g.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            int number = 1;
            while (names.Contains($"Group {number}")) number++;
            var created = new LabGroup(Guid.NewGuid(), $"Group {number}", [..direct], scope);
            for (int i = 0; i < result.Count; i++)
            {
                var group = result[i];
                if (group.Id == scope) result[i] = group with { ObjectIds = group.ObjectIds.RemoveAll(direct.Contains) };
                else if (children.Contains(group.Id)) result[i] = group with { ParentId = created.Id };
            }
            result.Add(created);
        }
        var next = result.ToArray();
        LabGroup.Require(next, items, LabGroup.LaboratoryWorld);
        return next;
    }
}
