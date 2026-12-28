using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ManeuverStudio;

public sealed class SceneTreeItem : TreeViewItem
{
    internal int Index { get; init; } = -1;
    internal string Kind { get; init; } = "";
    private int branchVersion;

    public SceneTreeItem() => SetResourceReference(StyleProperty, "SceneHierarchyNode");

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("HeaderRow") is Grid row)
        {
            row.MouseEnter += (_, _) => Fade("Hover", 1, StudioMotion.HoverMs);
            row.MouseLeave += (_, _) => Fade("Hover", 0, StudioMotion.HoverMs);
        }
        if (GetTemplateChild("Branch") is FrameworkElement branch)
            branch.Visibility = IsExpanded ? Visibility.Visible : Visibility.Collapsed;
        Fade("Selection", IsSelected ? .24 : 0, StudioMotion.SelectionMs);
    }

    protected override void OnSelected(RoutedEventArgs e)
    {
        Fade("Selection", .24, StudioMotion.SelectionMs);
        base.OnSelected(e);
    }

    protected override void OnUnselected(RoutedEventArgs e)
    {
        Fade("Selection", 0, StudioMotion.SelectionMs);
        base.OnUnselected(e);
    }

    protected override void OnExpanded(RoutedEventArgs e)
    {
        base.OnExpanded(e);
        UpdateBranch();
    }

    protected override void OnCollapsed(RoutedEventArgs e)
    {
        base.OnCollapsed(e);
        UpdateBranch();
    }

    private async void UpdateBranch()
    {
        if (GetTemplateChild("Branch") is not FrameworkElement branch) return;
        int version = ++branchVersion;
        branch.IsHitTestVisible = IsExpanded;
        if (IsExpanded)
        {
            if (branch.Visibility != Visibility.Visible)
            {
                branch.Opacity = 0;
                branch.Visibility = Visibility.Visible;
            }
            StudioMotion.Move(branch, OpacityProperty, 1, StudioMotion.SelectionMs);
        }
        else
        {
            StudioMotion.Move(branch, OpacityProperty, 0, StudioMotion.SelectionMs);
            if (StudioMotion.Enabled) await Task.Delay(StudioMotion.SelectionMs);
            if (version == branchVersion) branch.Visibility = Visibility.Collapsed;
        }
    }

    internal void MarkDrop(bool active, bool below = false)
    {
        if (GetTemplateChild("DropEdge") is Border edge)
            edge.BorderThickness = below ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0);
        Fade("DropEdge", active ? 1 : 0, StudioMotion.HoverMs);
    }
    private void Fade(string part, double opacity, int duration)
    {
        if (GetTemplateChild(part) is FrameworkElement element)
            StudioMotion.Move(element, OpacityProperty, opacity, duration);
    }
}

public partial class MainWindow
{
    private bool syncingHierarchy;
    private SceneTreeItem? quadrotorItem;
    private bool quadrotorSelected;
    private readonly Dictionary<int, SceneTreeItem> hierarchyItems = new();
    private Point hierarchyStart;
    private SceneTreeItem? hierarchyDragSource;
    private SceneTreeItem? hierarchyDropTarget;
    private const string HierarchyDragData = "ManeuverStudio.HierarchyIndex";

    private void RefreshHierarchy()
    {
        var expanded = SceneObjects.Items.OfType<SceneTreeItem>().ToDictionary(item => item.Kind, item => item.IsExpanded);
        syncingHierarchy = true;
        SceneObjects.Items.Clear();
        hierarchyItems.Clear();
        quadrotorItem = new SceneTreeItem
        {
            Header = HierarchyRow("vehicle", robotModel?.DisplayName ?? "Robot", ""),
            ToolTip = "The mission controls this vehicle."
        };
        AutomationProperties.SetName(quadrotorItem, robotModel?.DisplayName ?? "Robot");
        Group("vehicle", "Vehicle", 1).Items.Add(quadrotorItem);
        foreach (var (kind, title) in new[] { ("gate", "Gates"), ("obstacle", "Obstacles") })
        {
            var members = course.Select((part, index) => (part, index)).Where(x => x.part.Kind == kind).ToArray();
            var group = Group(kind, title, members.Length);
            for (int order = 0; order < members.Length; order++)
            {
                var (part, index) = members[order];
                var label = part.Name ?? $"{(kind == "gate" ? "Gate" : "Obstacle")} {order + 1:00}";
                var item = new SceneTreeItem
                {
                    Index = index,
                    Kind = kind,
                    Header = HierarchyRow(kind, label, ""),
                    ToolTip = kind == "gate" ? $"Gate order {order + 1}" : "Obstacle"
                };
                AutomationProperties.SetName(item, label);
                item.ContextMenu = CreateHierarchyMenu(item);
                hierarchyItems[index] = item;
                group.Items.Add(item);
            }
        }
        syncingHierarchy = false;
        int gateCount = course.Count(item => item.Kind == "gate");
        int obstacleCount = course.Length - gateCount;
        WorldCounts.Text = $"{gateCount} {(gateCount == 1 ? "gate" : "gates")}   {obstacleCount} {(obstacleCount == 1 ? "obstacle" : "obstacles")}";
        SyncHierarchySelection();

        SceneTreeItem Group(string kind, string title, int count)
        {
            var item = new SceneTreeItem
            {
                Kind = kind, IsExpanded = expanded.GetValueOrDefault(kind, count != 0),
                Header = HierarchyRow("group", title, count.ToString())
            };
            AutomationProperties.SetName(item, $"{title} ({count})");
            SceneObjects.Items.Add(item);
            return item;
        }
    }

    private DockPanel HierarchyRow(string kind, string label, string status)
    {
        var row = new DockPanel();
        var meta = new TextBlock { Text = status, Foreground = (Brush)FindResource("Muted"), FontSize = 11, Margin = new Thickness(4, 0, 0, 0) };
        DockPanel.SetDock(meta, Dock.Right);
        row.Children.Add(meta);
        var (shape, ink) = kind switch
        {
            "gate" => ("M2,13 V2 H12 V13 M4,13 V4 H10 V13", "Accent"),
            "obstacle" => ("M1,4 L7,1 13,4 13,10 7,13 1,10 Z M1,4 L7,7 13,4 M7,7 V13", "Muted"),
            "vehicle" => ("M2,2 L12,12 M12,2 L2,12 M7,4 L10,7 7,10 4,7 Z M1,2 H4 M10,2 H13 M1,12 H4 M10,12 H13", "Accent"),
            _ => ("M1,3 H5 L7,5 H13 V12 H1 Z", "Muted")
        };
        var icon = new Path { Data = Geometry.Parse(shape), Width = 14, Height = 14, Stroke = (Brush)FindResource(ink),
            StrokeThickness = 1, Margin = new Thickness(0, 0, 6, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis });
        return row;
    }

    private void SyncHierarchySelection()
    {
        syncingHierarchy = true;
        if (quadrotorSelected && quadrotorItem is not null)
            quadrotorItem.IsSelected = true;
        else if (selectedCourseObject is int index && hierarchyItems.TryGetValue(index, out var item))
        {
            if (!item.IsSelected && ItemsControl.ItemsControlFromItemContainer(item) is SceneTreeItem parent)
                parent.IsExpanded = true;
            item.IsSelected = true;
        }
        else if (SceneObjects.SelectedItem is SceneTreeItem { Index: >= 0 } previous)
            previous.IsSelected = false;
        syncingHierarchy = false;
    }

    private async void SelectSceneItem(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (syncingHierarchy || !CanEditHierarchy) return;
        if (ReferenceEquals(e.NewValue, quadrotorItem))
        {
            await SwitchWorkspace(Workspace.Robot);
            SyncHierarchySelection();
        }
        else
        {
            bool wasQuadrotorSelected = quadrotorSelected;
            quadrotorSelected = false;
            if (e.NewValue is SceneTreeItem { Index: >= 0 } item && selectedCourseObject != item.Index)
            {
                if (!ConfirmPropertyDraft())
                {
                    SyncHierarchySelection();
                    return;
                }
                BeginCourseChange();
                SendViewportCommand(new { command = "select_index", selected = item.Index });
            }
            else if (wasQuadrotorSelected)
                InspectPart(null, changed: true, dimensions: null);
        }
    }

    private bool CanEditHierarchy => coursePreview is not null && !closingEditor && CourseTools.IsEnabled && !objectDrag && !awaitingCourseEdit;

    private ContextMenu CreateHierarchyMenu(SceneTreeItem item)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("SceneHierarchyMenu") };
        Add("Rename", "F2", (_, _) => RenameHierarchyItem(item));
        Add("Duplicate", "Ctrl+D", DuplicateViewportObject);
        Add("Delete", "Delete", DeleteViewportObject);
        menu.Opened += (_, _) =>
        {
            if (!item.IsSelected) item.IsSelected = true;
        };
        foreach (var button in menu.Items.OfType<MenuItem>())
        {
            button.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsEnabled") { Source = CourseTools });
        }
        return menu;

        void Add(string header, string gesture, RoutedEventHandler action)
        {
            var entry = new MenuItem { Header = header, InputGestureText = gesture };
            entry.Click += action;
            menu.Items.Add(entry);
        }
    }

    private void RenameHierarchyItem(SceneTreeItem item)
    {
        if (!CanEditHierarchy || item.Index != selectedCourseObject || item.Header is not DockPanel row ||
            row.Children[^1] is not TextBlock label) return;
        var editor = new TextBox { Text = label.Text, MaxLength = 96, Padding = new Thickness(2, 0, 2, 0) };
        row.Children.Remove(label);
        row.Children.Add(editor);
        void End(bool apply)
        {
            if (!row.Children.Contains(editor)) return;
            var text = editor.Text.Trim();
            row.Children.Remove(editor);
            row.Children.Add(label);
            if (!apply || text.Length == 0 || text == label.Text || !CanEditHierarchy) return;
            var updated = (CourseObject[])course.Clone();
            updated[item.Index] = updated[item.Index] with { Name = text };
            ReplaceViewportCourse(updated, item.Index, "Rename part");
        }
        editor.LostKeyboardFocus += (_, _) => End(false);
        editor.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            End(e.Key == Key.Enter);
        };
        editor.Focus();
        editor.SelectAll();
    }

    private void HierarchyKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox || !CanEditHierarchy ||
            SceneObjects.SelectedItem is not SceneTreeItem { Index: >= 0 } item || selectedCourseObject != item.Index) return;
        if (e.Key == Key.F2) RenameHierarchyItem(item);
        else if (e.Key == Key.Delete) DeleteViewportObject(sender, e);
        else if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Control) DuplicateViewportObject(sender, e);
        else return;
        e.Handled = true;
    }

    private static SceneTreeItem? HierarchyItemFrom(object source)
    {
        for (var node = source as Visual; node is not null; node = VisualTreeHelper.GetParent(node) as Visual)
            if (node is SceneTreeItem item) return item;
        return null;
    }

    private void HierarchyPointerDown(object sender, MouseButtonEventArgs e)
    {
        hierarchyStart = e.GetPosition(SceneObjects);
        hierarchyDragSource = e.OriginalSource is TextBox ? null : HierarchyItemFrom(e.OriginalSource);
    }

    private void HierarchyPointerMove(object sender, MouseEventArgs e)
    {
        if (!CanEditHierarchy || e.LeftButton != MouseButtonState.Pressed ||
            hierarchyDragSource is not { Index: >= 0 } item) return;
        var delta = e.GetPosition(SceneObjects) - hierarchyStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        hierarchyDragSource = null;
        DragDrop.DoDragDrop(item, new DataObject(HierarchyDragData, item.Index), DragDropEffects.Move);
        ClearHierarchyDrop();
    }

    private SceneTreeItem? ValidDrop(DragEventArgs e, out int from)
    {
        from = -1;
        if (!CanEditHierarchy || e.Data.GetData(HierarchyDragData) is not int index ||
            !hierarchyItems.TryGetValue(index, out var source) ||
            HierarchyItemFrom(e.OriginalSource) is not { Index: >= 0 } target ||
            target.Index == index || target.Kind != source.Kind) return null;
        from = index;
        return target;
    }

    private void HierarchyDragOver(object sender, DragEventArgs e)
    {
        var target = ValidDrop(e, out int from);
        if (target != hierarchyDropTarget)
        {
            ClearHierarchyDrop();
            hierarchyDropTarget = target;
            if (target is not null) target.MarkDrop(true, below: from < target.Index);
        }
        e.Effects = target is null ? DragDropEffects.None : DragDropEffects.Move;
        e.Handled = true;
    }

    private void HierarchyDragLeave(object sender, DragEventArgs e) => ClearHierarchyDrop();

    private void ClearHierarchyDrop()
    {
        hierarchyDropTarget?.MarkDrop(false);
        hierarchyDropTarget = null;
    }

    private void HierarchyDrop(object sender, DragEventArgs e)
    {
        ClearHierarchyDrop();
        if (ValidDrop(e, out int from) is not { } target) return;
        var slots = hierarchyItems.Values.Where(item => item.Kind == target.Kind).Select(item => item.Index).Order().ToArray();
        var ordered = slots.Select(index => course[index]).ToList();
        var source = course[from];
        ordered.RemoveAt(Array.IndexOf(slots, from));
        ordered.Insert(Array.IndexOf(slots, target.Index), source);
        var replacement = (CourseObject[])course.Clone();
        for (int i = 0; i < slots.Length; i++) replacement[slots[i]] = ordered[i];
        ReplaceViewportCourse(replacement, target.Index, $"Reorder {target.Kind}s");
        e.Handled = true;
    }
}
