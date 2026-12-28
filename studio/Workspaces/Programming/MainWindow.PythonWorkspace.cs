using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace ManeuverStudio;

public partial class MainWindow
{
    private sealed record CodeLayout(double Left=18,double Right=19,bool HideLeft=false,bool HideRight=false,bool Max=false,double OutputHeight=158,bool OutputOpen=true);
    private CodeLayout codeLayout=new();
    private static string CodeLayoutPath=>Path.Combine(StudioWorkspace.StateDirectory,"programming-layout.json");
    private readonly DispatcherTimer outlineDelay=new(){Interval=TimeSpan.FromMilliseconds(180)};
    private MissionCodeEditor? outlineSource;
    private Panel? toolbarParent;
    private bool codeInitialized,outputMax;
    private sealed record OutlineEntry(string Name,int Start,string Icon);
    private sealed record SdkEntry(string Signature,string Description,string Range,string Example)
    {
        public override string ToString()=>Signature;
    }
    private readonly List<SdkEntry> sdkEntries=[];

    private async void ConfigureCodeWorkspace(bool visible)
    {
        if(!visible)
        {
            if(toolbarParent!=null && CodeSettingsHost.Content==ProgrammingToolbar)
            {
                CodeSettingsHost.Content=null;
                toolbarParent.Children.Add(ProgrammingToolbar);
            }
            return;
        }
        if(!codeInitialized)
        {
            codeInitialized=true;
            try { if(File.Exists(CodeLayoutPath)) codeLayout=JsonSerializer.Deserialize<CodeLayout>(File.ReadAllText(CodeLayoutPath))??new(); }
            catch(Exception e) when(e is IOException or JsonException or UnauthorizedAccessException) { codeLayout=new(); }
            missionOutputExpanded=codeLayout.OutputOpen;
            outputHeight=Math.Clamp(codeLayout.OutputHeight,60,800);
            outlineDelay.Tick+=(_,_)=>{outlineDelay.Stop(); RefreshOutline();};
            Closed+=(_,_)=>PersistCodeLayout();
            LoadSdkReference();
        }
        toolbarParent??=ProgrammingToolbar.Parent as Panel;
        toolbarParent?.Children.Remove(ProgrammingToolbar);
        CodeSettingsHost.Content=ProgrammingToolbar;
        MissionStatusBar.Visibility=Visibility.Collapsed;
        ApplyCodeLayout(false);
        RefreshOutline();
        CodeRobot.Content=null;
        if(project==null || robotModel?.ModelId!="ryze_tello") return;
        var config=telloConfiguration??StudioTelloConfiguration.Stock();
        CodeRobotName.Text=robotModel.DisplayName;
        CodeMode.Text=System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(config.Mode);
        CodeSensors.Children.Clear();
        foreach(var camera in robotModel.CameraRoles) AddSensor(camera+" camera",true);
        foreach(var sensor in robotModel.BuiltInSensors??[]) AddSensor(sensor.Replace("_"," "),false);
        foreach(var mount in config.ExperimentalAttachments??[])
        {
            string model=mount.GetProperty("module_id").GetString()!;
            var id=SensorId(mount);
            string label=model switch
            {
                "pololu-3415"=>"VL53L1X ToF",
                "raspberry-pi-camera-3"=>"Camera Module 3",
                _=>model
            };
            AddSensor(id==model ? label : $"{label} · {id}",model.Contains("camera",StringComparison.OrdinalIgnoreCase));
        }
        try
        {
            string interpreter=CreateWorkerStart(project).FileName;
            string version=FileVersionInfo.GetVersionInfo(interpreter).ProductVersion??"";
            CodeRuntime.Text=$"Python {version.Split(' ')[0]}  ·  {Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(interpreter)))}";
            CodeRuntime.ToolTip=interpreter;
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or System.ComponentModel.Win32Exception){CodeRuntime.Text="Python environment unavailable";}
        await LabEditor.ConfigureRobot(project,config);
        if(missionEditorVisible) { CodeRobot.Content=LabEditor.RobotThumbnail.Content; StudioMotion.Reveal(CodeSensors,180); }
    }

    private void AddSensor(string label,bool camera)
    {
        label=label switch{"downward range"=>"Downward ToF","forward camera"=>"Forward camera",_=>label};
        var row=new StackPanel{Orientation=Orientation.Horizontal,Margin=new Thickness(9,8,0,8)};
        row.Children.Add(new System.Windows.Shapes.Path{Data=Geometry.Parse(camera?"M1,5 H5 L7,2 H13 L15,5 H19 V16 H1 Z M13,10 A3,3 0 1 1 7,10 A3,3 0 1 1 13,10":"M5,3 Q0,9 5,15 M8,5 Q4,9 8,13 M12,5 Q16,9 12,13 M15,3 Q20,9 15,15"),Width=22,Height=18,Stretch=Stretch.Uniform,Stroke=camera?Brushes.DeepSkyBlue:label=="Downward ToF"?Brushes.Gold:Brushes.Turquoise,StrokeThickness=1.5});
        row.Children.Add(new TextBlock{Text=label,Foreground=(Brush)FindResource("Text"),Margin=new Thickness(10,0,0,0)});
        CodeSensors.Children.Add(new Border { Child=row, BorderBrush=Brushes.DarkSlateGray, BorderThickness=new Thickness(0,0,0,.7) });
    }

    private void LoadSdkReference()
    {
        using var stream=typeof(MainWindow).Assembly.GetManifestResourceStream("TelloSdkReference")!;
        using var reader=new StreamReader(stream);
        while(reader.ReadLine() is {} line)
        {
            var cells=line.Split('|');
            if(cells.Length!=6 || !Regex.IsMatch(cells[4],@"^\s*`\w+\((x)?\)`\s*$")) continue;
            var sig=cells[4].Trim().Trim('`');
            sdkEntries.Add(new(sig,cells[3].Trim().Replace("`",""),cells[2].Trim(),"drone."+sig.Replace("(x)",sig.StartsWith("rotate")?"(90)":"(80)")));
        }
        SearchSdk(this,new RoutedEventArgs());
        SdkMatches.SelectedItem=sdkEntries.Find(c=>c.Signature=="move_forward(x)");
    }
    private void SearchSdk(object sender,RoutedEventArgs e)
    {
        if(SdkMatches==null)return;
        SdkMatches.ItemsSource=sdkEntries.Where(c=>(c.Signature+" "+c.Description).Contains(SdkSearch.Text,StringComparison.OrdinalIgnoreCase)).ToList();
        SdkMatches.SelectedIndex=0;
    }
    private void ShowSdk(object sender,RoutedEventArgs e)
    {
        if(SdkCopy==null)return;
        var entry=SdkMatches.SelectedItem as SdkEntry;
        SdkDescription.Text=entry?.Description??"No matching commands";
        SdkRange.Text=entry?.Range??"";
        var sample=entry?.Example??"";
        int paren=sample.IndexOf('(');
        SdkPrefix.Text=paren<0?"":"drone.";
        SdkMethod.Text=paren<0?"":sample[6..paren];
        SdkArgument.Text=paren<0?"":sample[paren..];
        SdkCopy.IsEnabled=entry!=null;
        StudioMotion.Reveal(SdkCard,170);
    }
    private void CopySdk(object sender,RoutedEventArgs e)
    {
        if(SdkMatches.SelectedItem is SdkEntry entry)
            try{Clipboard.SetText(entry.Example); StudioMotion.Reveal(SdkCopy,180,.2); Status.Text="Example copied";}catch(System.Runtime.InteropServices.COMException){Status.Text="Clipboard busy. Try again.";}
    }

    private void UpdateCodeFormat(MissionDocument document)
    {
        string encoding="UTF-8";
        try
        {
            using var reader=new StreamReader(document.Path,true);
            reader.Peek();
            encoding=reader.CurrentEncoding.WebName.ToUpperInvariant();
        }
        catch(IOException){encoding="Encoding unknown";}
        var leading=Regex.Match(document.Editor.Text,@"(?m)^([ \t]+)\S");
        string indentation=leading.Success?(leading.Groups[1].Value.Contains('\t')?"Tabs":"Spaces: "+leading.Groups[1].Length):"Indentation unset";
        CodeFormat.Text=indentation+"   |   "+encoding;
    }
    private void SaveWorkspaceHeader(object sender,RoutedEventArgs e)
    {
        if(missionEditorVisible && activeMissionDocument is {} document && !SaveMissionDocument(document)) return;
        SaveStudioProject(sender,e);
    }
    private void CodeLayoutClick(object sender,RoutedEventArgs e)
    {
        if(sender==MaxCode)codeLayout=codeLayout with{Max=!codeLayout.Max};
        else if(sender!=ToggleCodeInspector)codeLayout=codeLayout with{HideLeft=!codeLayout.HideLeft,Max=false};
        else codeLayout=codeLayout with{HideRight=!codeLayout.HideRight,Max=false};
        ApplyCodeLayout(true);PersistCodeLayout();
    }
    private sealed class ColumnMotion:AnimationTimeline
    {
        public double From,To;
        public override Type TargetPropertyType=>typeof(GridLength);
        protected override Freezable CreateInstanceCore()=>new ColumnMotion{From=From,To=To};
        public override object GetCurrentValue(object defaultOriginValue,object defaultDestinationValue,AnimationClock clock)
        {
            double t=1-Math.Pow(1-(clock.CurrentProgress??1),3);
            return new GridLength(Math.Max(0,From+(To-From)*t),GridUnitType.Star);
        }
    }
    private void ApplyCodeLayout(bool animate)
    {
        void Width(ColumnDefinition col,double target)
        {
            var from=col.Width.Value;
            col.BeginAnimation(ColumnDefinition.WidthProperty,null);
            col.Width=new GridLength(target,GridUnitType.Star);
            if(animate && StudioMotion.Enabled && from!=target)
                col.BeginAnimation(ColumnDefinition.WidthProperty,new ColumnMotion{From=from,To=target,Duration=TimeSpan.FromMilliseconds(230),FillBehavior=FillBehavior.Stop});
        }
        Width(CodeLeft,codeLayout.Max||codeLayout.HideLeft?0:codeLayout.Left);
        Width(CodeRight,codeLayout.Max||codeLayout.HideRight?0:codeLayout.Right);
        DisplayMissionOutput(!codeLayout.Max && missionOutputExpanded,false);
        MissionOutputChrome.Visibility=codeLayout.Max?Visibility.Collapsed:Visibility.Visible;
    }
    private void RememberProgrammingLayout(object sender,DragCompletedEventArgs e)
    {
        if(CodeCenter.ActualWidth<=0)return;
        codeLayout=codeLayout with{Left=CodeLeft.ActualWidth>0?63*CodeLeft.ActualWidth/CodeCenter.ActualWidth:codeLayout.Left,Right=CodeRight.ActualWidth>0?63*CodeRight.ActualWidth/CodeCenter.ActualWidth:codeLayout.Right};
        CodeCenter.Width=new GridLength(63,GridUnitType.Star);ApplyCodeLayout(false);PersistCodeLayout();
    }
    private void PersistCodeLayout()
    {
        if(!codeInitialized)return;
        try{Directory.CreateDirectory(StudioWorkspace.StateDirectory);File.WriteAllText(CodeLayoutPath,JsonSerializer.Serialize(codeLayout with{OutputHeight=outputHeight,OutputOpen=missionOutputExpanded}));}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException){Status.Text="Layout preferences could not be saved.";}
    }
    private void MaxOutput(object sender,RoutedEventArgs e)
    {
        outputMax=!outputMax;
        MissionOutputRow.MaxHeight=outputMax?double.PositiveInfinity:Math.Max(60,MissionPane.ActualHeight*.45);
        missionOutputExpanded=true;DisplayMissionOutput(true,false);
        if(outputMax)MissionOutputRow.Height=new GridLength(Math.Max(60,MissionPane.ActualHeight-130));
    }

    private void QueueOutline(object? sender,EventArgs e){outlineDelay.Stop();outlineDelay.Start();}
    private void RefreshOutline()
    {
        var source=missionEditorVisible?activeMissionDocument?.Editor:null;
        if(outlineSource!=source)
        {
            if(outlineSource!=null)outlineSource.TextChanged-=QueueOutline;
            outlineSource=source;
            if(source!=null)source.TextChanged+=QueueOutline;
        }
        if(CodeOutline==null)return;
        CodeOutline.ItemsSource=source==null?null:Regex.Matches(source.Text,@"(?m)^[ \t]*(?:async[ ]+)?(def|class)[ ]+(\w+)").Select(m=>new OutlineEntry(m.Groups[2].Value,m.Index,m.Groups[1].Value=="class"?"◇":"ƒ")).ToList();
    }
    private void SelectOutline(object sender,RoutedEventArgs e)
    {
        if(CodeOutline.SelectedItem is not OutlineEntry entry||outlineSource==null)return;
        outlineSource.CaretOffset = Math.Min(entry.Start,outlineSource.Document.TextLength);
        outlineSource.ScrollToLine(outlineSource.TextArea.Caret.Line);
        outlineSource.TextArea.Focus();
    }

    private void FoldCode(object sender,RoutedEventArgs e) => activeMissionDocument?.Editor.ToggleRegion();

    private void ExplorerMotion(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not SceneTreeItem item) return;
        if (item.Template?.FindName("Branch",item) is FrameworkElement branch && item.IsExpanded)
            StudioMotion.Reveal(branch,180);
    }

    private void InitializeChevron(object sender,RoutedEventArgs e)
    {
        if (sender is System.Windows.Shapes.Path {TemplatedParent:ToggleButton button} arrow)
        {
            arrow.RenderTransform=new RotateTransform(button.IsChecked==true?90:0);
        }
    }

    private void TurnCodeChevron(object sender,RoutedEventArgs e)
    {
        if (sender is ToggleButton {IsLoaded:true} button && button.Template?.FindName("Arrow",button) is System.Windows.Shapes.Path arrow &&
            arrow.RenderTransform is RotateTransform {IsFrozen:false} rotate)
            StudioMotion.Move(rotate,RotateTransform.AngleProperty,button.IsChecked==true?90:0,180);
    }

    private void SectionRevealed(object sender,RoutedEventArgs e)
    {
        if(sender is FrameworkElement element) StudioMotion.Reveal(element,180);
    }

    private void MoveCodeIndicator()
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (activeMissionDocument?.Tab is not { IsVisible:true } tab)
            {
                TabAccent.Visibility = Visibility.Collapsed;
                return;
            }
            TabAccent.Visibility = Visibility.Visible;
            StudioMotion.Move(TabOffset,TranslateTransform.XProperty,tab.TranslatePoint(new Point(),MissionFileTabs).X,180);
            StudioMotion.Move(TabAccent,WidthProperty,tab.ActualWidth,180);
        },DispatcherPriority.Loaded);

    }
}
