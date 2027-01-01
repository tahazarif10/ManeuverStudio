using System.Windows.Input;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class LaboratoryView
{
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
        if (mode == GroupPivot.Custom) point ??= motion.Center.ToProject();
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
        SetPivot(motion.Owner with { Pivot = point.ToProject() });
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
