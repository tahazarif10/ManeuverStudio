using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    // This view owns the editable document. Updates replace records and arrays so
    // history can retain prior versions without maintaining a second live scene.
    internal LabObject[] Objects { get; private set; }=[];
    internal LabGroup[] Groups { get; private set; }=[];
    internal string SceneKey { get; private set; }="";
    internal event Action? SceneChanged;
    public static readonly DependencyProperty CanUndoProperty=DependencyProperty.Register(nameof(CanUndo),typeof(bool),typeof(LaboratoryView));
    public static readonly DependencyProperty CanRedoProperty=DependencyProperty.Register(nameof(CanRedo),typeof(bool),typeof(LaboratoryView));
    public static readonly DependencyProperty SceneCountProperty=DependencyProperty.Register(nameof(SceneCount),typeof(string),typeof(LaboratoryView),new PropertyMetadata("0 objects"));
    public bool CanUndo => undo.Count>0;
    public bool CanRedo => redo.Count>0;
    public string SceneCount => (Objects.Length+(RobotPose==null ? 0 : 1)) switch {1=>"1 object",var count=>$"{count} objects"};
    private sealed record Snapshot(LabObject[] Items,Guid[] Selection,WorldRobotPose? Pose,bool RobotSelected,WorldDecal[] Decals,LabGroup[] Groups,Guid? EditingGroup);
    private readonly Stack<Snapshot> undo=new(), redo=new();
    private readonly List<Guid> selected=[];
    private readonly Dictionary<Guid,(LabObject Item,ModelVisual3D Visual)> instances=[];
    private LabObject? Active => selected.Count==0 ? null : Objects.FirstOrDefault(o=>o.Id==selected[^1]);
    private bool syncing, editingReady;
    private readonly TextBox[] fields=new TextBox[9];
    private readonly string[] axisNames=["X","Y","Z"];
    private readonly Brush[] axes=[Brushes.Tomato,Brushes.LimeGreen,Brushes.DodgerBlue];
    private enum Tool { Select, Move, Rotate, Scale }
    private Tool tool=Tool.Move;
    private double Step => new[]{.01,.1,.25,.5}[Math.Max(0,SnapStep.SelectedIndex)];
    private double AngleIncrement => new[]{5,15,45,90}[AngleStep.SelectedIndex];
    private double ScaleIncrement => new[]{.01,.1,.25}[ScaleStep.SelectedIndex];
    private static double Component(Vector3D v,int i) => i switch {0=>v.X,1=>v.Y,_=>v.Z};
    private static Vector3D Unit(int i) => i switch {0=>new(1,0,0),1=>new(0,1,0),_=>new(0,0,1)};
    private static string Number(double n) => n.ToString("0.00####",CultureInfo.InvariantCulture);
    private static bool ReadNumber(TextBox field,out double n) =>
        double.TryParse(field.Text,NumberStyles.Float,CultureInfo.InvariantCulture,out n) && double.IsFinite(n);

    private void InitializeEditing()
    {
        editingReady=true;
        var titles=new[]{"Position (m)","Rotation (°)","Scale"};
        for (int i=0;i<9;i++)
        {
            int row=i/3+1;
            if (i%3==0)
            {
                var title=new TextBlock {Text=titles[row-1],FontSize=11,VerticalAlignment=VerticalAlignment.Center};
                Grid.SetRow(title,row);
                NumbersGrid.Children.Add(title);
            }
            var input=new TextBox { Style=(Style)Resources["LabField"],Tag=i };
            fields[i]=input;
            AutomationProperties.SetAutomationId(input,new[]{"Position","Rotation","Scale"}[row-1]+axisNames[i%3]);
            AutomationProperties.SetName(input,titles[row-1]+" "+axisNames[i%3]);
            input.LostKeyboardFocus+=TransformEdited;
            input.KeyDown+=FieldKey;
            input.PreviewMouseWheel+=Nudge;
            var holder=new Grid();
            Grid.SetRow(holder,row);
            Grid.SetColumn(holder,i%3+1);
            input.Padding=new Thickness(3,2,12,2);
            holder.Children.Add(input);
            var arrows=new StackPanel { HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,3,0) };
            foreach (int sign in new[]{1,-1})
            {
                var arrow=new Button { Style=(Style)Resources["Tool"],Width=13,MinHeight=0,Height=11,Margin=new Thickness(),Focusable=false,
                    Content=new System.Windows.Shapes.Path { Stroke=Brushes.White,StrokeThickness=1,Data=Geometry.Parse(sign>0 ? "M0,3 L3,0 6,3":"M0,0 L3,3 6,0") }};
                AutomationProperties.SetName(arrow,(sign>0 ? "Increase " : "Decrease ")+AutomationProperties.GetName(input));
                arrow.Click+=(_,_)=>StepField(input,sign);
                arrows.Children.Add(arrow);
            }
            holder.Children.Add(arrows);
            NumbersGrid.Children.Add(holder);
        }
        Space.SelectionChanged+=(_,_)=>DrawTools();
        Snap.Click+=(_,_)=>UpdateTool();
        PreviewKeyDown+=EditKeys;
        Stage.LostMouseCapture+=(_,_)=>{ if (handle!=null) CancelGesture(); };
        InitializeDrag();
        DirectValue.TextChanged+=(_,_)=>{
            if (DirectValue.Tag is AssetParameter field && Active is {} item) PreviewDimension(DirectValue,item,field);
        };
        InitializeColors();
        RefreshInspector();
        UpdateTool();
    }

    internal void LoadScene(LabObject[] items,WorldRobotPose? pose=null,WorldDecal[]? decals=null,LabGroup[]? groups=null)
    {
        CancelGesture();
        undo.Clear();
        redo.Clear();
        selected.Clear();
        Objects=items;
        Groups=groups??[];
        editingGroup=null;
        RefreshGroupLocks();
        Decals=decals??[];
        RobotPose=pose;
        robotSelected=false;
        RefreshState();
        if (editingReady) { RenderScene(); RefreshInspector(); }
    }

    private void RefreshState()
    {
        SceneKey=(Objects.Length==0 ? "" : JsonSerializer.Serialize(Objects))+JsonSerializer.Serialize(RobotPose)+(Decals.Length==0?"":JsonSerializer.Serialize(Decals));
        if (Groups.Length>0) SceneKey+=JsonSerializer.Serialize(Groups);
        SetValue(SceneCountProperty,SceneCount);
        SetValue(CanUndoProperty,CanUndo);
        SetValue(CanRedoProperty,CanRedo);
    }

    private Snapshot Capture() => new(Objects,[..selected],RobotPose,robotSelected,Decals,Groups,editingGroup);
    internal void History(bool forward)
    {
        CancelGesture();
        if (!(forward ? redo : undo).TryPop(out var snapshot)) return;
        (forward ? undo : redo).Push(Capture());
        Restore(snapshot,forward ? "Redone" : "Undone");
    }

    private void Restore(Snapshot snapshot,string message)
    {
        Objects=snapshot.Items;
        Groups=snapshot.Groups;
        editingGroup=snapshot.EditingGroup;
        RefreshGroupLocks();
        Decals=snapshot.Decals;
        RobotPose=snapshot.Pose;
        robotSelected=snapshot.RobotSelected;
        selected.Clear();
        selected.AddRange(snapshot.Selection);
        if (editingGroup is Guid scope && !Groups.Any(g=>g.Id==scope)) editingGroup=null;
        if (Groups.Length>0)
        {
            var level=new GroupLevel(Groups,editingGroup);
            if (editingGroup!=null && (!Objects.Any(o=>level.Contains(o.Id)) || selected.Any(id=>!level.Contains(id))))
            {
                editingGroup=null;
                level=new GroupLevel(Groups,null);
            }
            if (selected.Count==1 && level.Child(selected[0])!=null) level.Toggle(selected,selected[0],false);
        }
        StatusText=message;
        RefreshState();
        RenderScene();
        RefreshInspector();
        SceneChanged?.Invoke();
    }

    private string? Check(LabObject[] next)
    {
        if (!MarkerPatterns.AllowsCount(Objects.Sum(o=>o.Markers.Length),next.Sum(o=>o.Markers.Length)))
            return $"The environment supports up to {MarkerPatterns.Limit} markers.";
        var changed=new HashSet<Guid>();
        foreach (var item in next)
        {
            if (Objects.Contains(item)) continue;
            var problem=LabGeometry.Validate(item,checkAutoFootprint:true);
            if (problem!=null) return problem;
            changed.Add(item.Id);
        }
        var collision=changed.Count==0 ? null : LabGeometry.Intersection(next,changed);
        if(collision!=null || RobotPose==null || assembly==null) return collision;
        return ValidateRobot(RobotPose,next);
    }

    private bool Commit(LabObject[] items,Guid[] selection,string message,WorldDecal[]? decals=null,LabGroup[]? movedGroups=null)
    {
        decals??=Decals.Where(d=>d.Host==null || Array.Exists(items,o=>o.Id==d.Host)).ToArray();
        bool Protected(WorldDecal d)=>d.Host is Guid id && groupLocked.Contains(id);
        if (groupLocked.Count>0 && (!Objects.Where(o=>groupLocked.Contains(o.Id)).SequenceEqual(items.Where(o=>groupLocked.Contains(o.Id))) ||
            !Decals.Where(Protected).SequenceEqual(decals.Where(Protected))))
        {
            StatusText="Unlock the parent group first.";
            RenderScene();
            RefreshInspector();
            return false;
        }
        if (Objects.SequenceEqual(items) && Decals.SequenceEqual(decals) && (movedGroups==null || Groups.SequenceEqual(movedGroups))) { RenderScene(); RefreshInspector(); return false; }
        var error=Check(items);
        if(error==null && decals.Any(d=>!d.Valid(Array.Find(items,o=>o.Id==d.Host))))
            error="A decal no longer fits its surface. Resize, move or detach it first.";
        if (error!=null)
        {
            StatusText=error;
            RenderScene();
            RefreshInspector();
            return false;
        }
        undo.Push(Capture());
        redo.Clear();
        var groups=movedGroups ?? (items.Length<Objects.Length ? LabGroup.RetainObjects(Groups,items) : Groups);
        Restore(new(items,selection,RobotPose,false,decals,groups,editingGroup),message);
        return true;
    }

    private LabObject[] Replace(LabObject value) => Objects.Select(o=>o.Id==value.Id ? value : o).ToArray();
    private void EditOne(LabObject value,string message)
    {
        if (Active is {Locked:false} item && item.Id==value.Id) Commit(Replace(value),[..selected],message);
    }

    private void BrowseCatalog()
    {
        if (!editingReady) return;
        var start=dragStart;
        robotSelected=false;
        RobotInspector.Visibility=Visibility.Collapsed;
        CancelGesture();
        if (dragSource==Tiles) dragStart=start;
        selected.Clear();
        EditPanel.Visibility=Visibility.Collapsed;
        InspectorScroll.ScrollToTop();
        InspectorTitle.Text="Asset preview";
        RefreshHierarchy();
        DrawTools();
    }

    private bool Select(Guid id,bool extend=false,bool enter=false)
    {
        CancelGesture();
        robotSelected=false;
        var level=new GroupLevel(Groups,editingGroup);
        if (!level.Contains(id))
        {
            if (extend) return false;
            editingGroup=null;
            level=new GroupLevel(Groups,null);
        }
        bool entered=false;
        if (enter && level.Child(id) is Guid child)
        {
            editingGroup=child;
            level=new GroupLevel(Groups,child);
            entered=true;
        }
        level.Toggle(selected,id,extend && !entered);
        if (Active is {} active && Tiles.Items.Contains(active.Asset))
        {
            refreshing=true;
            Tiles.SelectedItem=active.Asset;
            refreshing=false;
        }
        if (Objects.Length>=16) RenderScene();
        if (!inspectorOpen) ToggleInspector(Stage,new RoutedEventArgs());
        RefreshInspector();
        Stage.Focus();
        StatusText="Ready";
        StudioMotion.Reveal(EditPanel,200);
        RevealTools();
        return entered;
    }

    private void RefreshInspector()
    {
        if (!editingReady) return;
        syncing=true;
        if (inspected!=Active?.Id)
        {
            DirectValue.Tag=null;
            DirectValue.Visibility=Visibility.Collapsed;
        }
        bool entering=EditPanel.Visibility!=Visibility.Visible;
        var item=Active;
        bool active=item!=null;
        RefreshPivot();
        RefreshDecals();
        RefreshRobotInspector();
        EditPanel.Visibility=active ? Visibility.Visible : Visibility.Collapsed;
        Detail.Visibility=!active && !robotSelected && Tiles.SelectedItem!=null ? Visibility.Visible : Visibility.Collapsed;
        InspectorTitle.Text=active || robotSelected ? "Inspector" : "Asset preview";
        NoSelection.Visibility=Visibility.Collapsed;
        RoomNode.Visibility=Objects.Length==0 ? Visibility.Visible : Visibility.Collapsed;
        RoomSize.Visibility=Visibility.Collapsed;
        if (item!=null)
        {
            if (entering) InspectorScroll.ScrollToTop();
            if (entering) StudioMotion.Reveal(EditPanel,200);
            ObjectName.Text=item.Name;
            ObjectName.IsReadOnly=IsLocked(item);
            ObjectCategory.Text=selected.Count>1 ? $"{selected.Count} selected" : item.Asset.Category;
            Editable.IsEnabled=groupMotion?.Editable ?? !Objects.Any(o=>selected.Contains(o.Id) && IsLocked(o));
            UpdateValues(item);
            GeometryFields(item);
            UpdateColors(item);
            Swatches(item);
            UpdateMarkers(item);
            FavoriteStar.Fill=favorites.Contains(item.AssetId) ? Brushes.Gold : Brushes.Transparent;
            FavoriteAsset.IsEnabled=true;
        }
        RefreshHierarchy();
        syncing=false;
        DrawTools();
    }

    private void UpdateValues(LabObject item)
    {
        ProjectVector[] vectors=[item.Position,item.Rotation,item.Scale];
        for (int i=0;i<9;i++) fields[i].Text=Number(Component(vectors[i/3].ToVector(),i%3));
        var b=item.Asset.Bounds;
        LiveSize.Text=$"{b.SizeX*item.Scale.X:F2} × {b.SizeY*item.Scale.Y:F2} × {b.SizeZ*item.Scale.Z:F2} m";
    }

    private void RefreshHierarchy()
    {
        Hierarchy.Children.Clear();
        AppendRobotNode();
        foreach (var item in Objects)
        {
            var row=new DockPanel();
            var border=new Border {Child=row,CornerRadius=new CornerRadius(5), BorderThickness=new Thickness(1),
                BorderBrush=selected.Contains(item.Id) ? (Brush)Resources["Mint"] : Brushes.Transparent,
                Background=selected.Contains(item.Id) ? new SolidColorBrush(Color.FromArgb(48,43,225,171)) : Brushes.Transparent};
            Hierarchy.Children.Add(border);
            Button ButtonFor(string action,string path)
            {
                var button=new Button {Style=(Style)Resources["Tool"],Width=27,Margin=new Thickness(),ToolTip=action};
                AutomationProperties.SetName(button,action+" "+item.Name);
                button.Content=new System.Windows.Shapes.Path { Data=Geometry.Parse(path),Style=(Style)FindResource("StudioLineIcon"),Width=15,Height=15 };
                DockPanel.SetDock(button,Dock.Right);
                row.Children.Add(button);
                return button;
            }
            var locked=ButtonFor(IsLocked(item) ? "Unlock":"Lock",IsLocked(item) ?
                "M4,10 H20 V22 H4 Z M7,10 V6 A5,5 0 0 1 17,6 V10 M12,14 V18" :
                "M4,10 H20 V22 H4 Z M7,10 V6 A5,5 0 0 1 17,6 M12,14 V18");
            locked.Click+=(_,_)=>ToggleLocks([item.Id]);
            var eye=ButtonFor(item.Visible ? "Hide":"Show","M1,12 Q12,-4 23,12 Q12,28 1,12 Z M15,12 A3,3 0 1 1 14.99,12"+(item.Visible ? "" : " M2,2 L22,22"));
            eye.Click+=(_,_)=>Commit(Replace(item with {Visible=!item.Visible}),[..selected],"Visibility changed");
            var symbol=new System.Windows.Shapes.Path { Style=(Style)FindResource("StudioLineIcon"),
                Data=Geometry.Parse("M2,6 L12,1 22,6 12,11 Z M2,11 L12,16 22,11 M2,16 L12,21 22,16"),Width=16,Height=16,Margin=new Thickness(5,0,1,0) };
            row.Children.Add(symbol);
            var entry=new Button { Style=(Style)Resources["Tool"],Width=double.NaN,HorizontalContentAlignment=HorizontalAlignment.Left,
                Content=new TextBlock {Text="  "+item.Name,TextTrimming=TextTrimming.CharacterEllipsis,FontSize=13},ToolTip=item.Name };
            AutomationProperties.SetAutomationId(entry,"SceneItem"+Hierarchy.Children.Count);
            AutomationProperties.SetName(entry,item.Name);
            entry.Click+=(_,_)=>{
                Select(item.Id,Extend);
                if (editingDimensions && item.Visible && Active==item) FocusObject(item);
            };
            entry.PreviewMouseLeftButtonDown+=(_,e)=>{
                if (e.ClickCount!=2) return;
                e.Handled=true;
                if (!Select(item.Id,enter:true)) FocusObject(item);
            };
            row.Children.Add(entry);
        }
    }

    private static bool Extend => (Keyboard.Modifiers & (ModifierKeys.Control|ModifierKeys.Shift))!=0;

    private void TransformEdited(object sender,RoutedEventArgs e)
    {
        if (syncing || Active is not {} item || IsLocked(item)) return;
        var input=(TextBox)sender;
        int i=(int)input.Tag;
        var old=i<3 ? item.Position : i<6 ? item.Rotation : item.Scale;
        if (input.Text==Number(Component(old.ToVector(),i%3))) return;
        if (!ReadNumber(input,out double value)) { StatusText="Enter a finite value."; UpdateValues(item); return; }
        var change=Unit(i%3)*(value-Component(old.ToVector(),i%3));
        if (groupMotion is {} motion)
        {
            if (!motion.Editable || i>=6 || change.LengthSquared==0) { UpdateValues(item); return; }
            var delta=Matrix3D.Identity;
            if (i<3) delta.Translate(change);
            else delta=motion.NumericRotation(item,item.Rotation.ToVector()+change);
            var moved=motion.Apply(delta);
            Commit(moved.Items,[..selected],"Transform applied",movedGroups:moved.Groups);
            return;
        }
        LabObject ApplyField(LabObject o) => i switch
        {
            <3 => o with {Position=o.Position+change.ToProject()},
            <6 => o with {Rotation=o.Rotation+change.ToProject()},
            _ => o with {Scale=o.Scale+change.ToProject()}
        };
        Commit(Objects.Select(o=>selected.Contains(o.Id) ? ApplyField(o) : o).ToArray(),[..selected],"Transform applied");
    }

    private void Nudge(object sender,MouseWheelEventArgs e)
    {
        if (sender is not TextBox {IsKeyboardFocused:true} input) return;
        StepField(input,Math.Sign(e.Delta));
        e.Handled=true;
    }

    private void StepField(TextBox input,int sign)
    {
        if (!ReadNumber(input,out double value)) return;
        int index=(int)input.Tag;
        input.Text=Number(value+sign*(index<3 ? Step : index<6 ? AngleIncrement : ScaleIncrement));
        TransformEdited(input,new RoutedEventArgs());
    }

    private void ExpandEditor(object sender,RoutedEventArgs e)
    {
        if (!editingReady || sender is not Expander expander) return;
        if (e.OriginalSource!=expander) return;
        if (expander==TransformSection) GeometrySection.IsExpanded=false;
        if (expander==Markers && Markers.IsExpanded && !PaintingCard) PickerPanel.Visibility=Visibility.Collapsed;
        if (expander==GeometrySection)
        {
            TransformSection.IsExpanded=false;
            animateDimensions=true;
            if (Active is {} item && !syncing) FocusObject(item);
        }
        DrawTools();
        if (expander.Content is FrameworkElement body) StudioMotion.Reveal(body,200);
    }

    private void FieldKey(object sender,KeyEventArgs e)
    {
        if (e.Key==Key.Escape) RefreshInspector();
        else if (e.Key!=Key.Enter) return;
        Stage.Focus();
        e.Handled=true;
    }

    private void NameEdited(object sender,RoutedEventArgs e)
    {
        if (!syncing && Active is {Locked:false} item && ObjectName.Text!=item.Name)
            EditOne(item with {Name=ObjectName.Text.Trim()},"Renamed");
    }

    private void Duplicate(object sender,RoutedEventArgs e)
    {
        CancelGesture();
        var level=new GroupLevel(Groups,editingGroup);
        if (!level.CanEdit(Objects,selected.ToHashSet())) { StatusText="Select unlocked items first."; return; }
        var group=Objects.Where(o=>selected.Contains(o.Id)).ToArray();
        for (int i=1;i<=32;i++)
        foreach (int side in new[]{1,-1})
        {
            var offset=new Vector3D(i*.25*side,0,0);
            var copies=group.Select(o=>CopyObject(o,offset)).ToArray();
            LabObject[] next=[..Objects,..copies];
            if (Check(next)!=null) continue;
            var ids=group.Zip(copies).ToDictionary(pair=>pair.First.Id,pair=>pair.Second.Id);
            var groups=level.CopyGroups(ids,offset.ToProject());
            LabGroup.Require(groups,next,StudioProject.LaboratoryWorld);
            Commit(next,selected.Select(id=>ids[id]).ToArray(),"Duplicated",[..Decals,..CopyDecals(Decals,ids)],groups);
            return;
        }
        StatusText="No clear space beside selection.";
    }

    internal static LabObject CopyObject(LabObject o,Vector3D offset,bool rename=true) => o with {
        Id=Guid.NewGuid(),Name=rename ? o.Name[..Math.Min(57,o.Name.Length)]+" copy" : o.Name,
        Position=o.Position+offset.ToProject(),Colors=new(o.Colors),Markers=[..o.Markers],
        Parameters=o.Parameters==null?null:new(o.Parameters),Finishes=o.Finishes==null?null:new(o.Finishes)
    };

    internal static IEnumerable<WorldDecal> CopyDecals(WorldDecal[] decals,Dictionary<Guid,Guid> ids) =>
        decals.Where(d=>d.Host is Guid id && ids.ContainsKey(id)).Select(d=>d with {Id=Guid.NewGuid(),Host=ids[d.Host!.Value]});

    private void Delete(object sender,RoutedEventArgs e)
    {
        CancelGesture();
        if (!new GroupLevel(Groups,editingGroup).CanEdit(Objects,selected.ToHashSet())) { StatusText="Unlock selection first."; return; }
        Commit(Objects.Where(o=>!selected.Contains(o.Id)).ToArray(),[],"Deleted");
    }

    private void SetTool(object sender,RoutedEventArgs e)
    {
        if (Active!=null) TransformSection.IsExpanded=true;
        tool=sender==LabPan ? Tool.Move : sender==LabFit ? Tool.Scale : sender==LabReset ? Tool.Rotate : Tool.Select;
        UpdateTool();
        Stage.Focus();
        RevealTools();
    }

    private void UpdateTool()
    {
        Button[] buttons=[LabSelect,LabPan,LabReset,LabFit];
        for (int i=0;i<buttons.Length;i++)
        {
            buttons[i].Background=(int)tool==i ? (Brush)Resources["Mint"] : Brushes.Transparent;
            buttons[i].Foreground=(int)tool==i ? Brushes.Black : Brushes.White;
        }
        LabSnap.Foreground=Snap.IsChecked==true ? (Brush)Resources["Mint"] : Brushes.White;
        Space.IsEnabled=tool!=Tool.Scale;
        Space.ToolTip=tool==Tool.Scale ? "Scale follows the object axes. Drag the center to scale uniformly." : "Gizmo coordinates";
        if (tool==Tool.Scale) StatusText="Local scale · center scales all axes";
        DrawTools();
    }

    private void ToggleSnap(object sender,RoutedEventArgs e)
    {
        Snap.IsChecked=Snap.IsChecked!=true;
        UpdateTool();
        StatusText=Snap.IsChecked==true ? $"Snap {Step} m" : "Snapping off";
    }

    private void EditKeys(object sender,KeyEventArgs e)
    {
        if (e.Handled) return;
        bool editingText=Keyboard.FocusedElement is TextBoxBase or PasswordBox;
        var shortcut=AssemblyShortcut(e.Key,Keyboard.Modifiers,editingText);
        if (UngroupShortcut(e.Key,Keyboard.Modifiers,editingText) is bool ungroup)
            ChangeGroup(ungroup);
        else if (editingText) return;
        else if (shortcut==Key.D) Duplicate(sender,e);
        else if (shortcut==Key.L) { if (!e.IsRepeat) ToggleLocks(selected); }
        else if (shortcut==Key.Delete) Delete(sender,e);
        else if (Keyboard.Modifiers==ModifierKeys.Control)
        {
            if (e.Key is Key.Z or Key.Y) History(e.Key==Key.Y);
            else return;
        }
        else if (e.Key==Key.Escape)
        {
            bool dragging=handle!=null;
            EndCameraDrag();
            CancelGesture();
            if (!dragging) ExitGroup();
            StatusText="Ready";
        }
        else if (e.Key==Key.F && Active is {} item) FocusObject(item);
        else if (e.Key is Key.W or Key.E or Key.R or Key.Q)
            SetTool(e.Key switch { Key.W=>LabPan, Key.E=>LabReset,Key.R=>LabFit,_=>LabSelect },e);
        else return;
        e.Handled=true;
    }

    private void FocusObject(LabObject item)
    {
        var b=item.Asset.Bounds;
        var center=item.Transform.Transform(new Point3D(0,0,b.SizeZ/2));
        double size=Math.Max(b.SizeX*item.Scale.X,Math.Max(b.SizeY*item.Scale.Y,b.SizeZ*item.Scale.Z));
        bool close=editingDimensions;
        double yaw=item.Rotation.Z+(close ? item.AssetId switch {"tunnel"=>131,"ramp"=>110,_=>99} : 112);
        double pitch=close ? item.AssetId switch {"pad"=>56,"tunnel"=>22,"ramp"=>24,_=>9} : 9;
        Choose(-1,new(center,yaw,pitch,size*(close ? item.AssetId=="gate" ? .97 : 1.07 : 1.55)*Math.Max(1,Stage.ActualWidth/Stage.ActualHeight)));
    }
}
