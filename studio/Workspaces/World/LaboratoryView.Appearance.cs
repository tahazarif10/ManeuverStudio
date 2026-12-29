using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private string[] regions=[];
    private string? Region => regions.ElementAtOrDefault(PaintRegion.SelectedIndex);
    private readonly List<string> lastColors=[];
    private double saturation,value;
    private bool picking;

    private void InitializeColors()
    {
        foreach (var color in new[]{"#23D5B4","#4D89FA","#FF7735","#F2BA42","#EB516C","#BB87FF","#EEEEEE","#393F49"})
            AddSwatch(Presets,color);
        foreach (var color in lastColors) AddSwatch(RecentPaint,color);
        Hue.PreviewMouseLeftButtonUp+=(_,_)=>FinishColor();
        Hue.LostMouseCapture+=(_,_)=>FinishColor();
    }

    private void AddSwatch(Panel panel,string color)
    {
        var button=new Button {Style=(Style)Resources["Tool"],Width=23,Height=23,MinHeight=23,
            Margin=new Thickness(2),ToolTip=color,Background=new SolidColorBrush((Color)ColorConverter.ConvertFromString(color))};
        System.Windows.Automation.AutomationProperties.SetName(button,color);
        button.Click+=(_,_)=>ApplyPaint(color);
        panel.Children.Add(button);
    }

    private void UpdateColors(LabObject item)
    {
        bool card=item.AssetId==GateMarker.CardAsset;
        Appearance.Visibility=MaterialSection.Visibility=card ? Visibility.Collapsed : Visibility.Visible;
        string? previous=Region;
        regions=item.Regions().OrderBy(key=>key switch {"#50545B"=>3,"#3D4146"=>2,"#FAFCFF" or "#9DB1C9"=>1,_=>0}).ToArray();
        PaintRegion.ItemsSource=regions.Select((key,index)=>key switch
        {
            "#23D5B4"=>"Frame", "#50545B"=>"Feet", "#FF7819"=>item.AssetId=="ring" ? "Ring" : "Body",
            "#3D4146"=>item.AssetId=="cone" ? "Base" : "Supports", "#2763B9"=>"Exterior", "#9DB1C9"=>"Ribs",
            "#112D61"=>"Interior", "#FAFCFF"=>item.AssetId=="pad" ? "Marking" : "Stripes",
            "#FFFFFF" when item.StandaloneMarker=>"Background",
            "#000000" when item.StandaloneMarker=>"Pattern",
            _=>key.StartsWith('#') ? "Body" : key
        }).ToArray();
        PaintRegion.SelectedIndex=Math.Max(0,Array.IndexOf(regions,previous));
        ReadPaint();
    }

    private void RegionSelected(object sender,SelectionChangedEventArgs e)
    {
        if (syncing) return;
        syncing=true;
        ReadPaint();
        syncing=false;
    }

    private bool PaintingCard => PickerPanel.Parent==CardPickerHost && CurrentMarker?.CardColor!=null;

    private string? SelectedPaint => PaintingCard ? CurrentMarker!.CardColor :
        Region is {} key ? Active?.ColorFor(key) : null;

    private void RestorePicker()
    {
        if (PickerPanel.Parent!=CardPickerHost) return;
        PickerPanel.Visibility=Visibility.Collapsed;
        CardPickerHost.Children.Remove(PickerPanel);
        PaintHost.Children.Add(PickerPanel);
        PaintRegion.Visibility=Visibility.Visible;
    }

    private void ChooseCardColor(object sender,RoutedEventArgs e)
    {
        if (PaintingCard) { RestorePicker(); return; }
        PaintHost.Children.Remove(PickerPanel);
        CardPickerHost.Children.Add(PickerPanel);
        PaintRegion.Visibility=Visibility.Collapsed;
        PickerPanel.Visibility=Visibility.Visible;
        syncing=true;
        ReadPaint();
        syncing=false;
        PickerPanel.BringIntoView();
    }

    private void ReadPaint()
    {
        if (SelectedPaint is not {} hex) return;
        var color=(Color)ColorConverter.ConvertFromString(hex);
        double r=color.R/255d,g=color.G/255d,b=color.B/255d;
        value=Math.Max(r,Math.Max(g,b));
        double range=value-Math.Min(r,Math.Min(g,b));
        saturation=value==0 ? 0 : range/value;
        if (range!=0)
            Hue.Value=(360+60*(value==r ? (g-b)/range : value==g ? (b-r)/range+2 : (r-g)/range+4))%360;
        PaintFields(color);
    }

    private Color Hsv(double s,double v)
    {
        double h=Hue.Value/60;
        byte Channel(int n)
        {
            double k=(n+h)%6;
            return (byte)Math.Round(255*v*(1-s*Math.Clamp(Math.Min(k,4-k),0,1)));
        }
        return Color.FromRgb(Channel(5),Channel(3),Channel(1));
    }

    private void PaintFields(Color c)
    {
        PaintHex.Text=LabObject.Hex(c);
        PaintRed.Text=c.R.ToString();
        PaintGreen.Text=c.G.ToString();
        PaintBlue.Text=c.B.ToString();
        Palette.Background=new SolidColorBrush(Hsv(1,1));
        PickerPoint.Margin=new Thickness(saturation*Math.Max(0,Palette.ActualWidth-9),(1-value)*79,0,0);
    }

    private LabObject Painted(LabObject item,string hex)
    {
        if (PaintingCard)
        {
            var tags=item.Markers.ToArray();
            tags[markerSelection]=tags[markerSelection] with {CardColor=hex};
            return item with {Markers=tags};
        }
        var colors=new Dictionary<string,string>(item.Colors);
        if (hex==Region) colors.Remove(Region!);
        else colors[Region!]=hex;
        return item with {Colors=colors,Parameters=item.AssetId=="box" ? item.Parameters??new() : item.Parameters};
    }

    private void ApplyPaint(string hex)
    {
        if (Active is not {Locked:false} item || SelectedPaint is not {} current) return;
        if (current==hex) { RenderScene(); return; }
        EditOne(Painted(item,hex),"Color applied");
        lastColors.Remove(hex);
        lastColors.Insert(0,hex);
        if (lastColors.Count>8) lastColors.RemoveAt(8);
        SavePreferences();
        RecentPaint.Children.Clear();
        foreach (string color in lastColors) AddSwatch(RecentPaint,color);
    }

    private void ResetPaint(object sender,RoutedEventArgs e)
    {
        if (PaintingCard) ApplyPaint("#FF0000");
        else if (Active is {} item && item.Colors.Count!=0) EditOne(item with {Colors=new()},"Colors restored");
    }

    private void PaintEdited(object sender,RoutedEventArgs e)
    {
        if (syncing || SelectedPaint==null) return;
        string hex=PaintHex.Text.Trim().ToUpperInvariant();
        if (sender!=PaintHex)
        {
            if (byte.TryParse(PaintRed.Text,out byte r) && byte.TryParse(PaintGreen.Text,out byte g) && byte.TryParse(PaintBlue.Text,out byte b))
                hex=LabObject.Hex(Color.FromRgb(r,g,b));
            else hex="";
        }
        if (hex.Length==7 && hex[0]=='#' && hex.Skip(1).All(Uri.IsHexDigit)) ApplyPaint(hex);
        else { StatusText="Use #RRGGBB or channels 0–255."; RefreshInspector(); }
    }

    private void HueChanged(object sender,RoutedPropertyChangedEventArgs<double> e)
    {
        if (syncing || !editingReady) return;
        PreviewColor();
        if (!Hue.IsMouseCaptureWithin && Mouse.LeftButton!=MouseButtonState.Pressed) FinishColor();
    }

    private void PickColor(object sender,MouseButtonEventArgs e)
    {
        Palette.CaptureMouse();
        PickMove(sender,e);
    }

    private void PickMove(object sender,MouseEventArgs e)
    {
        if (!Palette.IsMouseCaptured) return;
        var pt=e.GetPosition(Palette);
        saturation=Math.Clamp(pt.X/Palette.ActualWidth,0,1);
        value=1-Math.Clamp(pt.Y/Palette.ActualHeight,0,1);
        PreviewColor();
    }

    private void PreviewColor()
    {
        if (Active is not {} item || SelectedPaint==null) return;
        picking=true;
        var color=Hsv(saturation,value);
        PaintFields(color);
        if (PaintingCard) CardPreview.Background=new SolidColorBrush(color);
        RenderScene(Replace(Painted(item,LabObject.Hex(color))));
    }

    private void EndPick(object sender,MouseButtonEventArgs e)
    {
        Palette.ReleaseMouseCapture();
        FinishColor();
    }

    private void FinishColor()
    {
        if (!picking) return;
        picking=false;
        ApplyPaint(PaintHex.Text);
    }
}
