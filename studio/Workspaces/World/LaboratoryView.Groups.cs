using System.Windows.Input;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

// Resolve a leaf to the immediate child group at the current editing level.
internal sealed class GroupLevel
{
    private readonly Dictionary<Guid, LabGroup> groups;
    private readonly Dictionary<Guid, Guid> owners = new();
    private readonly Guid? scope;

    internal GroupLevel(LabGroup[] source, Guid? scope)
    {
        this.scope = scope;
        groups = source.ToDictionary(g => g.Id);
        foreach (var group in source)
            foreach (var id in group.ObjectIds)
                owners.Add(id, group.Id);
    }

    internal Guid? Child(Guid id)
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

    internal bool Contains(Guid id) => scope == null || owners.GetValueOrDefault(id) == scope || Child(id) != null;

    internal bool InheritedLock(Guid id)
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

    internal bool CanEdit(LabObject[] items, HashSet<Guid> ids)
    {
        if (ids.Count == 0 || !ids.All(Contains) ||
            items.Count(o => ids.Contains(o.Id) && !o.Locked && !InheritedLock(o.Id)) != ids.Count) return false;
        var roots = ids.Select(Child).OfType<Guid>().ToHashSet();
        foreach (var group in groups.Values.Where(g => g.Locked && g.ObjectIds.IsEmpty))
            for (Guid? current = group.Id; current is Guid id; current = groups[id].ParentId)
                if (roots.Contains(id)) return false;
        return !owners.Keys.Any(id => !ids.Contains(id) && Child(id) is Guid child && roots.Contains(child));
    }

    internal (LabObject[] Items, LabGroup[] Groups)? ToggleLocks(LabObject[] items, IEnumerable<Guid> selection)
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

    internal LabGroup[] CopyGroups(Dictionary<Guid,Guid> ids, Vector3D offset)
    {
        var result = groups.Values.Select(g => g.Id == scope
            ? g with { ObjectIds = g.ObjectIds.AddRange(g.ObjectIds.Where(ids.ContainsKey).Select(id => ids[id])) }
            : g).ToList();
        var delta = Matrix3D.Identity;
        delta.Translate(offset);
        result.AddRange(Remap(SelectedGroups(ids.Keys),ids,groups.Values,delta,scope,true));
        return result.ToArray();
    }

    internal LabGroup[] SelectedGroups(IEnumerable<Guid> ids)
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

    internal static IEnumerable<LabGroup> Remap(LabGroup[] sourceGroups, Dictionary<Guid,Guid> ids,
        IEnumerable<LabGroup> existing, Matrix3D delta, Guid? parent=null, bool rename=false)
    {
        var copies = sourceGroups.ToDictionary(g=>g.Id,_=>Guid.NewGuid());
        var names = existing.Select(g => g.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sourceGroups)
        {
            string name = rename ? source.Name + " copy" : source.Name;
            for (int i=2; !names.Add(name.Trim()); i++) name = $"{source.Name} copy {i}";
            yield return source with {
                Id = copies[source.Id], Name = name,
                Pivot = source.Pivot is Vector3D p ? (Vector3D)delta.Transform((Point3D)p) : null,
                ParentId = source.ParentId is Guid id ? copies[id] : parent,
                ObjectIds = [..source.ObjectIds.Select(key => ids[key])]
            };
        }
    }

    internal static bool? UngroupShortcut(Key key, ModifierKeys modifiers, bool editingText)
    {
        if (editingText || key != Key.G) return null;
        if (modifiers == ModifierKeys.Control) return false;
        return modifiers == (ModifierKeys.Control | ModifierKeys.Shift) ? true : null;
    }

    internal static Key AssemblyShortcut(Key key, ModifierKeys modifiers, bool editingText)
    {
        if (editingText) return Key.None;
        if (modifiers == ModifierKeys.Control && key is Key.D or Key.L) return key;
        return key == Key.Delete && modifiers != ModifierKeys.Control ? key : Key.None;
    }

    internal void Toggle(List<Guid> selection, Guid id, bool extend)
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

    internal LabGroup[]? Change(LabObject[] items, List<Guid> selection, bool ungroup)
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
        LabGroup.Require(next, items, StudioProject.LaboratoryWorld);
        return next;
    }
}

public partial class LaboratoryView
{
    private Guid? editingGroup;
    private readonly HashSet<Guid> groupLocked = new();
    private bool IsLocked(LabObject item) => item.Locked || groupLocked.Contains(item.Id);

    private void RefreshGroupLocks()
    {
        groupLocked.Clear();
        if (!Groups.Any(g => g.Locked)) return;
        var level = new GroupLevel(Groups, editingGroup);
        foreach (var item in Objects)
            if (level.InheritedLock(item.Id)) groupLocked.Add(item.Id);
    }

    private void ToggleLocks(IEnumerable<Guid> ids)
    {
        CancelGesture();
        var level = new GroupLevel(Groups, editingGroup);
        if (level.ToggleLocks(Objects, ids) is not {} next)
        {
            StatusText = "Select the group at its parent level to change its lock.";
            return;
        }
        var before = Capture();
        undo.Push(before);
        redo.Clear();
        Restore(before with { Items = next.Items, Groups = next.Groups }, "Lock changed");
    }
    private GroupMotion? groupMotion;
    private LabGroup[]? pendingGroups;

    private void RefreshPivot()
    {
        groupMotion = GroupMotion.Create(Objects, Groups, selected, editingGroup);
        PivotChoice.Visibility = groupMotion == null ? Visibility.Collapsed : Visibility.Visible;
        PivotChoice.SelectedIndex = groupMotion == null ? -1 : (int)groupMotion.Owner.PivotMode;
        PivotLabel.Visibility = PivotX.Visibility = PivotY.Visibility = PivotZ.Visibility =
            groupMotion?.Owner.PivotMode == GroupPivot.Custom ? Visibility.Visible : Visibility.Collapsed;
        if (groupMotion != null)
        {
            PivotX.Text = Number(groupMotion.Pivot.X);
            PivotY.Text = Number(groupMotion.Pivot.Y);
            PivotZ.Text = Number(groupMotion.Pivot.Z);
        }
        for (int i=6; i<9; i++) ((Grid)fields[i].Parent).IsEnabled = groupMotion == null;
        GeometrySection.IsEnabled = groupMotion == null;
    }

    private void PivotChanged(object sender, SelectionChangedEventArgs e)
    {
        if (syncing || groupMotion is not { Editable:true } motion || PivotChoice.SelectedIndex < 0) return;
        var mode = (GroupPivot)PivotChoice.SelectedIndex;
        var point = motion.Owner.Pivot;
        if (mode == GroupPivot.Custom) point ??= (Vector3D)motion.Center;
        SetPivot(motion.Owner with { PivotMode = mode, Pivot = point });
    }

    private void PivotEdited(object sender, RoutedEventArgs e)
    {
        if (syncing || groupMotion is not { Editable:true } motion || motion.Owner.PivotMode != GroupPivot.Custom) return;
        var field = (TextBox)sender;
        var point = (Vector3D)motion.Pivot;
        int index = field == PivotX ? 0 : field == PivotY ? 1 : 2;
        if (field.Text == Number(Component(point,index))) return;
        if (!ReadNumber(field,out double value)) { RefreshInspector(); return; }
        point += Unit(index)*(value-Component(point,index));
        SetPivot(motion.Owner with { Pivot = point });
    }

    private void SetPivot(LabGroup value)
    {
        if (value == groupMotion?.Owner) return;
        var before = Capture();
        undo.Push(before);
        redo.Clear();
        Restore(before with { Groups = Groups.Select(g => g.Id == value.Id ? value : g).ToArray() }, "Pivot changed");
    }

    private void ChangeGroup(bool ungroup)
    {
        CancelGesture();
        var next = new GroupLevel(Groups, editingGroup).Change(Objects, selected, ungroup);
        if (next == null)
        {
            StatusText = ungroup ? "Select an unlocked, visible group." : "Select at least two visible, unlocked items.";
            return;
        }
        var before = Capture();
        undo.Push(before);
        redo.Clear();
        Restore(before with { Groups = next }, ungroup ? "Ungrouped" : "Grouped");
    }

    private void ExitGroup()
    {
        if (editingGroup is not Guid id) return;
        var level = new GroupLevel(Groups, id);
        var member = Objects.FirstOrDefault(o => o.Visible && level.Contains(o.Id));
        editingGroup = Groups.First(g => g.Id == id).ParentId;
        if (member != null) Select(member.Id);
    }
}
