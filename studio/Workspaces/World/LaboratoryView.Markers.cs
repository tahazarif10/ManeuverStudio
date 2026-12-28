using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private int markerSelection;
    private Point3D? markerPoint;
    private Point? markerDragStart;
    private GateMarker? CurrentMarker => Active?.Markers.ElementAtOrDefault(markerSelection);
    private readonly Dictionary<(string Family,int Id),BitmapSource> markerPreviews=new();

    private void UpdateMarkers(LabObject item)
    {
        Markers.Header=$"Markers ({item.Markers.Length})";
        RailOptions.Visibility=item.AssetId=="pad" || item.StandaloneMarker ? Visibility.Collapsed : Visibility.Visible;
        MarkerMountActions.Visibility=item.StandaloneMarker ? Visibility.Collapsed : Visibility.Visible;
        MoveTag.Visibility=MarkerMountActions.Visibility;
        TagU.IsEnabled=TagV.IsEnabled=TagAngle.IsEnabled=!item.StandaloneMarker;
        Markers.Visibility=item.StandaloneMarker || item.AssetId is "gate" or "pad" ? Visibility.Visible : Visibility.Collapsed;
        markerSelection=Math.Clamp(markerSelection,0,Math.Max(0,item.Markers.Length-1));
        MarkerList.ItemsSource=item.Markers.Select((t,i)=>$"{i+1}   ·   {t.Family}   #{t.Id}").ToArray();
        MarkerList.SelectedIndex=item.Markers.Length==0 ? -1 : markerSelection;
        MarkerList.Visibility=item.Markers.Length==0 ? Visibility.Collapsed : Visibility.Visible;
        ShowMarker();
    }

    private void MarkerSelected(object sender,SelectionChangedEventArgs e)
    {
        if (syncing || MarkerList.SelectedIndex<0) return;
        markerSelection=MarkerList.SelectedIndex;
        syncing=true;
        ShowMarker();
        syncing=false;
    }

    private void ShowMarker()
    {
        var tag=CurrentMarker;
        MarkerFields.Visibility=tag==null ? Visibility.Collapsed : Visibility.Visible;
        CopyTag.IsEnabled=RemoveTag.IsEnabled=tag!=null;
        if (tag==null) return;
        Rail.SelectedIndex=tag.Rail;
        Face.SelectedIndex=tag.Face;
        TagFamily.ItemsSource ??= MarkerPatterns.Families;
        TagFamily.SelectedItem=tag.Family;
        TagId.Text=tag.Id.ToString();
        TagSize.Text=Number(tag.Size);
        TagU.Text=Number(tag.U);
        TagV.Text=Number(tag.V);
        TagAngle.Text=Number(tag.Angle);
        TagMargin.Text=Number(tag.Margin);
        Plate.IsChecked=tag.Plate;
        TagMargin.IsEnabled=tag.Plate;
        TagWarning.Text=Objects.SelectMany(o=>o.Markers).Count(m=>m.Family==tag.Family && m.Id==tag.Id)>1 ? "Duplicate marker ID in this family" : "";
        MarkerPreviewChanged(TagId,null);
    }

    private void MarkerPreviewChanged(object sender, TextChangedEventArgs? e)
    {
        if (TagFamily?.SelectedItem is not string family || TagPreview is null) return;
        int count=MarkerPatterns.Definition(family).Count;
        TagIdRange.Text=$"ID (0–{count-1})";
        if (!int.TryParse(TagId.Text,out int id) || id<0 || id>=count)
        {
            TagPreview.Source=null;
            return;
        }
        if (!markerPreviews.TryGetValue((family,id),out var bitmap))
        {
            var rows=MarkerPatterns.Read(family,id);
            int width=rows.Length+2;
            var pixels=Enumerable.Repeat((byte)255,width*width).ToArray();
            for (int row=0; row<rows.Length; row++)
            for (int column=0; column<rows.Length; column++)
                pixels[(row+1)*width+column+1]=(rows[row] & (128>>column))!=0 ? (byte)255 : (byte)0;
            bitmap=BitmapSource.Create(width,width,96,96,PixelFormats.Gray8,null,pixels,width);
            bitmap.Freeze();
            if (markerPreviews.Count>=128) markerPreviews.Clear();
            markerPreviews.Add((family,id),bitmap);
        }
        TagPreview.Source=bitmap;
    }

    private bool PickMarker(LabObject gate,Point mouse)
    {
        if (gate.StandaloneMarker || gate.Markers.Length==0) return false;
        var (eye,ray)=RayAt(mouse);
        for (int i=0;i<gate.Markers.Length;i++)
        {
            var tag=gate.Markers[i];
            var inverse=gate.MarkerFrame(tag);
            inverse.Invert();
            var origin=inverse.Transform(eye);
            var direction=inverse.Transform(ray);
            if (direction.Z>=-1e-8 || origin.Z<=0) continue;
            var local=origin-direction*(origin.Z/direction.Z);
            if (Math.Max(Math.Abs(local.X),Math.Abs(local.Y))>tag.Size*(.5+1d/MarkerPatterns.Definition(tag.Family).Cells)) continue;
            markerSelection=i;
            syncing=true;
            MarkerList.SelectedIndex=i;
            ShowMarker();
            syncing=false;
            Markers.IsExpanded=true;
            markerDragStart=mouse;
            return true;
        }
        return false;
    }

    private void NewMarker(object sender,RoutedEventArgs e)
    {
        if (Active is not {AssetId:"gate" or "pad",Locked:false,Visible:true} gate) return;
        CancelGesture();
        if (sender!=MoveTag && sender!=MarkerList && Objects.Sum(o=>o.Markers.Length)>=MarkerPatterns.Limit)
        {
            StatusText=$"The environment supports up to {MarkerPatterns.Limit} markers.";
            return;
        }
        var family=CurrentMarker?.Family??MarkerPatterns.AprilTag;
        var used=Objects.SelectMany(o=>o.Markers).Where(t=>t.Family==family).Select(t=>t.Id).ToHashSet();
        int id=Enumerable.Range(0,MarkerPatterns.Definition(family).Count).FirstOrDefault(i=>!used.Contains(i));
        pendingMarker=sender==AddTag ? new(id,.16,gate.AssetId=="pad" ? 0 : 3,gate.AssetId=="pad" ? 2 : 0,0,0,Family:family) : CurrentMarker;
        replaceMarker=sender==MoveTag || sender==MarkerList ? markerSelection : -1;
        markerPoint=null;
        Stage.Focus();
        Stage.Cursor=System.Windows.Input.Cursors.Cross;
        // Hide interactive callouts before the first pick, even if the pointer
        // enters directly over the label at the center of the landing pad.
        DrawTools();
        StatusText="Pick a mounting surface · Esc to cancel";
    }

    private void PreviewMarker(Hit hit)
    {
        if (Active is not {} gate || pendingMarker==null) return;
        int rail=gate.AssetId=="pad" ? (hit.Normal.Z>.99 ? 0 : -1) : hit.Part-gate.Asset.Geometry.CollisionHulls.Count+4;
        if (hit.Item!=gate || rail<0)
        {
            valid=false;
            pending=null;
            markerPoint=null;
            RenderScene();
            StatusText="Choose the selected frame or pad top.";
            return;
        }
        int face=Enumerable.Range(0,6).MaxBy(i=>Vector3D.DotProduct(gate.Surface(rail,i).Normal,hit.Normal));
        var s=gate.Surface(rail,face);
        var inverse=gate.Transform;
        inverse.Invert();
        var offset=inverse.Transform(hit.Point)-s.Origin;
        var tag=pendingMarker with {Rail=rail,Face=face,U=Vector3D.DotProduct(offset,s.Right),V=Vector3D.DotProduct(offset,s.Up)};
        var markers=gate.Markers.ToList();
        if (replaceMarker<0) markers.Add(tag);
        else markers[replaceMarker]=tag;
        var next=gate with {Markers=[..markers]};
        markerPoint=hit.Point;
        pending=Replace(next);
        var error=Check(pending);
        valid=error==null;
        StatusText=error??$"Tag {tag.Id} · U {tag.U:F3} · V {tag.V:F3} m";
        RenderScene(pending);
    }

    private void RemoveMarker(object sender,RoutedEventArgs e)
    {
        if (Active is not {} gate || CurrentMarker==null) return;
        EditOne(gate with {Markers=gate.Markers.Where((_,i)=>i!=markerSelection).ToArray()},"Marker removed");
    }

    private void MarkerOption(object sender,RoutedEventArgs e) => MarkerEdited(sender,e);

    private void MarkerEdited(object sender,RoutedEventArgs e)
    {
        if (syncing || Active is not {} gate || CurrentMarker is not {} current) return;
        if (!int.TryParse(TagId.Text,out int id) || !ReadNumber(TagSize,out double size) ||
            !ReadNumber(TagU,out double u) || !ReadNumber(TagV,out double v) ||
            !ReadNumber(TagAngle,out double angle) || !ReadNumber(TagMargin,out double margin))
        {
            StatusText="Check marker numbers.";
            RefreshInspector();
            return;
        }
        string family=TagFamily.SelectedItem as string ?? current.Family;
        int max=MarkerPatterns.Definition(family).Count-1;
        if (sender==TagFamily) id=Math.Clamp(id,0,max);
        else if (id<0 || id>max)
        {
            StatusText=$"{family} IDs range from 0 to {max}.";
            RefreshInspector();
            return;
        }
        bool newRail=Rail.SelectedIndex!=current.Rail || Face.SelectedIndex!=current.Face;
        double Keep(double value,double old) => Number(value)==Number(old) ? old : value;
        var tag=new GateMarker(id,size,Rail.SelectedIndex,Face.SelectedIndex,newRail ? 0 : Keep(u,current.U),
            newRail ? 0 : Keep(v,current.V),angle,Plate.IsChecked==true,margin,family);
        if (tag==current) return;
        var tags=gate.Markers.ToArray();
        tags[markerSelection]=tag;
        EditOne(gate with {Markers=tags},"Marker updated");
    }
}
