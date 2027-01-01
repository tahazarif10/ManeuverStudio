using System.Windows.Media.Media3D;

namespace ManeuverStudio;

// One immutable edit baseline. Only selected group roots and their descendants
// carry their saved pivot along with the objects.
internal sealed class GroupMotion
{
    private readonly LabObject[] objects;
    private readonly LabGroup[] groups;
    private readonly HashSet<Guid> members;
    private readonly HashSet<Guid> movingGroups;
    internal LabGroup Owner { get; }
    internal Point3D Center { get; }
    internal Point3D Pivot { get; }
    internal bool Editable { get; }

    internal static GroupMotion? Create(LabObject[] items, LabGroup[] groups, List<Guid> selection, Guid? scope)
    {
        if (groups.Length == 0 || selection.Count == 0) return null;
        var level = new GroupLevel(groups, scope);
        var roots = selection.Select(level.Child).OfType<Guid>().ToArray();
        if (roots.Length == 0) return null;
        return new(items, groups, selection, roots, level);
    }

    private GroupMotion(LabObject[] items, LabGroup[] groups, List<Guid> selection, Guid[] roots, GroupLevel level)
    {
        objects = items;
        this.groups = groups;
        members = selection.ToHashSet();
        Owner = groups.First(g => g.Id == roots[^1]);
        movingGroups = level.SelectedGroups(members).Select(g => g.Id).ToHashSet();

        var bounds = Rect3D.Empty;
        var selected = items.Where(o => members.Contains(o.Id)).ToArray();
        Editable = selected.All(o => o.Visible) && level.CanEdit(items, members);
        foreach (var item in selected)
            bounds.Union(new MatrixTransform3D(item.Transform).TransformBounds(item.Asset.Bounds));
        if (bounds.IsEmpty) return;
        Center = bounds.Location + new Vector3D(bounds.SizeX,bounds.SizeY,bounds.SizeZ)/2;
        var active = selected.FirstOrDefault(o => o.Id == selection[^1]);
        Pivot = Owner.PivotMode switch
        {
            GroupPivot.Active when active != null => active.Position.ToPoint(),
            GroupPivot.Custom when Owner.Pivot is { } value => value.ToPoint(),
            _ => Center
        };
    }

    internal Matrix3D NumericRotation(LabObject active, Vector3D target)
    {
        var rotation = active.Frame;
        rotation.OffsetX = rotation.OffsetY = rotation.OffsetZ = 0;
        rotation.Invert();
        rotation.Append((active with { Position = new(), Rotation = target.ToProject() }).Frame);
        rotation.TranslatePrepend(-(Vector3D)Pivot);
        rotation.Translate((Vector3D)Pivot);
        return rotation;
    }

    internal static LabObject Move(LabObject item, Matrix3D delta)
    {
        var linear = delta;
        linear.OffsetX = linear.OffsetY = linear.OffsetZ = 0;
        var frame = (item.Frame * delta).ToWorldTransform();
        return item with { Position = frame.Offset,
            Rotation = linear.IsIdentity ? item.Rotation : frame.Euler(precise:true) };
    }

    internal (LabObject[] Items, LabGroup[] Groups) Apply(Matrix3D delta)
    {
        if (!Editable || delta.IsIdentity) return (objects, groups);
        var transform = delta.ToWorldTransform();
        var moved = groups.Select(g => movingGroups.Contains(g.Id) && g.Pivot is { } p
            ? g with { Pivot = transform.TransformPoint(p) } : g).ToArray();
        return (objects.Select(item => members.Contains(item.Id) ? Move(item,delta) : item).ToArray(), moved);
    }
}
