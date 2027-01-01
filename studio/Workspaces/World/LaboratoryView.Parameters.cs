using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private string? highlight;
    private Guid? inspected;
    private bool editingDimensions=>GeometrySection.IsExpanded && ShowDimensions.IsChecked==true && selected.Count==1;

    private static double Installed(LabObject item,AssetParameter field)=>item.Value(field.Key)*field.Multiplier(item.Scale);
    private static string Formatted(LabObject item,AssetParameter field)
    {
        double n=Installed(item,field);
        string format=field.Unit switch {"m"=>"0.00####","mm"=>"0.###","°"=>"0.0##",_=>"0"};
        return n.ToString(format,CultureInfo.InvariantCulture);
    }

    private static DockPanel PropertyLine(string title,FrameworkElement editor,double width=108)
    {
        var row=new DockPanel {Margin=new Thickness(1,2,1,2),MinHeight=27};
        editor.Width=width;
        DockPanel.SetDock(editor,Dock.Right);
        row.Children.Add(editor);
        row.Children.Add(new TextBlock {Text=title,FontSize=13.5,VerticalAlignment=VerticalAlignment.Center,
            TextTrimming=TextTrimming.CharacterEllipsis,ToolTip=title});
        return row;
    }

    private void ToggleMoreDimensions(object sender,RoutedEventArgs e)
    {
        bool open=MoreRows.Visibility!=Visibility.Visible;
        MoreRows.Visibility=open ? Visibility.Visible : Visibility.Collapsed;
        MoreGeometry.Content=open ? "Less" : "More";
        if (open) StudioMotion.Reveal(MoreRows,200);
    }

    private void GeometryFields(LabObject item)
    {
        if (inspected!=item.Id)
        {
            RestorePicker();
            PickerPanel.Visibility=Visibility.Collapsed;
            MoreRows.Visibility=Visibility.Collapsed;
            MoreGeometry.Content="More";
            inspected=item.Id;
            InspectorScroll.ScrollToTop();
            highlight=null;
            animateDimensions=true;
        }
        bool custom=item.Parameters!=null || item.Colors.Count>0 || item.Finishes?.Count>0 ||
            item.Markers.Length>0 || item.Scale!=new ProjectVector(1,1,1);
        CustomBadge.Visibility=custom ? Visibility.Visible : Visibility.Collapsed;
        ObjectCategory.Visibility=selected.Count>1 ? Visibility.Visible : Visibility.Collapsed;
        highlight=null;
        ParamRows.Children.Clear();
        MoreRows.Children.Clear();
        GeometryNote.Text=item.Scale==new ProjectVector(1,1,1) ? "" :
            $"Installed lengths · local scale {item.Scale.X:0.##} × {item.Scale.Y:0.##} × {item.Scale.Z:0.##}. Shared diameters use X.";
        GeometryNote.Visibility=string.IsNullOrEmpty(GeometryNote.Text) ? Visibility.Collapsed : Visibility.Visible;
        foreach (var f in Equipment.Fields(item.AssetId))
        {
            if (item.AssetId=="pad" && ((f.Key=="length" && item.Value("circle")==1) ||
                (f.Key=="number" && item.Value("symbol")!=1))) continue;
            if (f.Key=="band" && item.Value("bands")==0) continue;
            FrameworkElement editor;
            if (f.Options!=null)
            {
                var combo=new ComboBox {ItemsSource=f.Options,SelectedIndex=(int)item.Value(f.Key),MinHeight=28};
                AutomationProperties.SetAutomationId(combo,"Param_"+f.Key);
                combo.SelectionChanged+=(_,_)=>{ if (!syncing && combo.SelectedIndex>=0) ResizeItem(item,f,combo.SelectedIndex); };
                editor=combo;
            }
            else editor=ParameterInput(item,f);
            var row=PropertyLine(f.Label,editor,105);
            row.MouseEnter+=(_,_)=>{ highlight=f.Key; DrawTools(); };
            row.MouseLeave+=(_,_)=>{ if (highlight==f.Key) { highlight=null; DrawTools(); } };
            (f.Advanced ? MoreRows : ParamRows).Children.Add(row);
        }
        MoreGeometry.Visibility=MoreRows.Children.Count==0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private Grid ParameterInput(LabObject item,AssetParameter f)
    {
        var input=new TextBox {Style=(Style)Resources["LabField"],Text=Formatted(item,f),FontSize=13,
            Padding=new Thickness(7,3,44,3),MinHeight=29,Tag=f};
        AutomationProperties.SetAutomationId(input,"Param_"+f.Key);
        AutomationProperties.SetName(input,f.Label+" "+f.Unit);
        var holder=new Grid();
        holder.Children.Add(input);
        holder.Children.Add(new TextBlock {Text=f.Unit,IsHitTestVisible=false,FontSize=12,Margin=new Thickness(0,0,20,0),
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center});
        var arrows=new StackPanel {HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,4,0)};
        foreach (int sign in new[]{1,-1})
        {
            var arrow=new Button {Style=(Style)Resources["Tool"],Width=13,MinHeight=0,Height=12,Margin=new Thickness(),Focusable=false,
                Content=new System.Windows.Shapes.Path { Stroke=Brushes.White,StrokeThickness=1,Data=Geometry.Parse(sign>0 ? "M0,3 L3,0 6,3":"M0,0 L3,3 6,0") }};
            AutomationProperties.SetName(arrow,(sign>0 ? "Increase " : "Decrease ")+f.Label);
            arrow.Click+=(_,_)=>ResizeItem(item,f,Installed(item,f)+sign*(f.Unit=="m"?.01:1));
            arrows.Children.Add(arrow);
        }
        holder.Children.Add(arrows);
        input.GotKeyboardFocus+=(_,_)=>input.SelectAll();
        input.LostKeyboardFocus+=(_,_)=>{ if (!syncing && Active==item) ApplyDimension(input,item,f); };
        input.KeyDown+=DimensionKey;
        input.TextChanged+=(_,_)=>PreviewDimension(input,item,f);
        return holder;
    }

    private void PreviewDimension(TextBox input,LabObject item,AssetParameter f)
    {
        if (syncing || !input.IsKeyboardFocused || Active!=item) return;
        if (ReadNumber(input,out var n) && n>=f.Min*f.Multiplier(item.Scale) && n<=f.Max*f.Multiplier(item.Scale))
        {
            var next=Replace(item.Resize(f,n));
            var error=Check(next);
            if (error==null)
            {
                RenderScene(next);
                DrawTools(next.First(o=>o.Id==item.Id));
                StatusText=f.Label+" · "+input.Text+" "+f.Unit;
                return;
            }
            StatusText=error;
        }
        else StatusText="Enter a valid "+f.Label.ToLowerInvariant()+".";
        RenderScene();
    }

    private void DimensionKey(object sender,KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        e.Handled=true;
        if (e.Key==Key.Escape && sender is TextBox {Tag:AssetParameter f} input && Active is {} item)
            input.Text=Formatted(item,f);
        Stage.Focus();
    }

    private void DimensionLost(object sender,RoutedEventArgs e)
    {
        DirectValue.Visibility=Visibility.Collapsed;
        if (DirectValue.Tag is AssetParameter f && Active is {} item && item.Id==inspected)
            ApplyDimension(DirectValue,item,f);
        DirectValue.Tag=null;
    }

    private void ApplyDimension(TextBox input,LabObject item,AssetParameter f)
    {
        if (input.Text==Formatted(item,f)) { RenderScene(); return; }
        if (ReadNumber(input,out double n)) ResizeItem(item,f,n);
        else { StatusText="Enter a finite value."; RenderScene(); RefreshInspector(); }
    }

    private void ResizeItem(LabObject item,AssetParameter f,double n)
    {
        if (Active!=item || item.Locked) return;
        if (!(n>=f.Min*f.Multiplier(item.Scale) && n<=f.Max*f.Multiplier(item.Scale)))
        {
            StatusText=$"{f.Label} must be {f.Min*f.Multiplier(item.Scale):G4}–{f.Max*f.Multiplier(item.Scale):G4} {f.Unit}.";
            RenderScene();
            RefreshInspector();
            return;
        }
        EditOne(item.Resize(f,n),f.Label+" updated");
    }

    private void DimensionsChanged(object sender,RoutedEventArgs e)
    {
        animateDimensions=true;
        DrawTools();
    }

    private void SectionClosed(object sender,RoutedEventArgs e)
    {
        if (editingReady) DrawTools();
    }

    private void Swatches(LabObject item)
    {
        RegionRows.Children.Clear();
        FinishRows.Children.Clear();
        foreach (string key in regions)
        {
            int index=Array.IndexOf(regions,key);
            string title=(string)PaintRegion.Items[index];
            var swatch=new Border {Width=42,Height=17,CornerRadius=new CornerRadius(3),BorderBrush=Brushes.White,
                BorderThickness=new Thickness(.7),Background=new SolidColorBrush((Color)ColorConverter.ConvertFromString(item.ColorFor(key)))};
            var panel=new StackPanel {Orientation=Orientation.Horizontal};
            panel.Children.Add(swatch);
            panel.Children.Add(new System.Windows.Shapes.Path {Data=Geometry.Parse("M0,0 L5,5 10,0"),Stroke=Brushes.White,
                StrokeThickness=1.5,Margin=new Thickness(11,6,0,0)});
            var button=new Button {Style=(Style)Resources["MiniAction"],Content=panel,Padding=new Thickness(4,2,4,2)};
            AutomationProperties.SetName(button,title+" color");
            AutomationProperties.SetAutomationId(button,"Swatch"+index);
            button.Click+=(_,_)=>{
                bool fromCard=PaintingCard;
                RestorePicker();
                bool close=PickerPanel.IsVisible && PaintRegion.SelectedIndex==index;
                PaintRegion.SelectedIndex=index;
                if (fromCard) { syncing=true; ReadPaint(); syncing=false; }
                PickerPanel.Visibility=close ? Visibility.Collapsed : Visibility.Visible;
                if (!close) { StudioMotion.Reveal(PickerPanel,190); PickerPanel.BringIntoView(); }
            };
            RegionRows.Children.Add(PropertyLine(title,button,85));
            var combo=new ComboBox {ItemsSource=Equipment.Finishes,SelectedItem=item.Finishes?.GetValueOrDefault(key)??"Default",MinHeight=28};
            AutomationProperties.SetName(combo,title+" material");
            AutomationProperties.SetAutomationId(combo,"Material"+index);
            combo.SelectionChanged+=(_,_)=>{
                if (syncing || combo.SelectedItem is not string value) return;
                var finishes=new Dictionary<string,string>(item.Finishes??[]);
                if (value=="Default") finishes.Remove(key); else finishes[key]=value;
                EditOne(item with {Finishes=finishes,Parameters=item.AssetId=="box" ? item.Parameters??new() : item.Parameters},"Finish updated");
            };
            FinishRows.Children.Add(PropertyLine(title,combo,130));
        }
    }
}
