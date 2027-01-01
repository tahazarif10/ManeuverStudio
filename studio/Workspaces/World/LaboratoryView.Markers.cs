using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private int markerSelection;
    private Guid markerDestination;
    private int destinationIndex;
    private Point3D? markerPoint;
    private Point? markerDragStart;
    private GateMarker? CurrentMarker => Active?.Markers.ElementAtOrDefault(markerSelection);
    private readonly Dictionary<(string Family,int Id),BitmapSource> markerPreviews=new();

    private void UpdateMarkers(LabObject item)
    {
        Markers.Header=item.AssetId==GateMarker.CardAsset ? "Color Card" : $"Markers ({item.Markers.Length})";
        RailOptions.Visibility=item.AssetId=="pad" || item.StandaloneMarker ? Visibility.Collapsed : Visibility.Visible;
        MarkerMountActions.Visibility=item.StandaloneMarker ? Visibility.Collapsed : Visibility.Visible;
        MoveTag.Content=item.StandaloneMarker ? "Attach to surface" : "Reposition on surface";
        TagU.IsEnabled=TagV.IsEnabled=TagAngle.IsEnabled=!item.StandaloneMarker || CurrentMarker?.Mount!=null;
        Markers.Visibility=item.AssetId=="sphere" ? Visibility.Collapsed : Visibility.Visible;
        markerSelection=Math.Clamp(markerSelection,0,Math.Max(0,item.Markers.Length-1));
        MarkerList.ItemsSource=item.Markers.Select((t,i)=>t.CardColor!=null ? $"{i+1}   ·   Color Card   {t.CardColor}" : $"{i+1}   ·   {t.Family}   #{t.Id}").ToArray();
        MarkerList.SelectedIndex=item.Markers.Length==0 ? -1 : markerSelection;
        MarkerList.Visibility=item.AssetId==GateMarker.CardAsset || item.Markers.Length==0 ? Visibility.Collapsed : Visibility.Visible;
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
        if (tag?.CardColor==null) RestorePicker();
        if (tag==null) return;
        bool card=tag.CardColor!=null;
        CardPaint.Visibility=CardPreview.Visibility=card ? Visibility.Visible : Visibility.Collapsed;
        TagIdRange.Visibility=TagId.Visibility=TagFamily.Visibility=TagPreview.Visibility=
            QuietModeLabel.Visibility=TagQuietMode.Visibility=Plate.Visibility=PlateRimLabel.Visibility=TagMargin.Visibility=
                card ? Visibility.Collapsed : Visibility.Visible;
        PrintSizeLabel.Text=card ? "Card Size (m)" : "Marker Size (m)";
        RailOptions.Visibility=Active?.AssetId=="gate" && tag.Mount==null ? Visibility.Visible : Visibility.Collapsed;
        DetachTag.Visibility=Active?.StandaloneMarker==false || tag.Mount!=null ? Visibility.Visible : Visibility.Collapsed;
        TagU.IsEnabled=TagV.IsEnabled=TagAngle.IsEnabled=Active?.StandaloneMarker==false || tag.Mount!=null;
        Rail.SelectedIndex=tag.Rail;
        Face.SelectedIndex=tag.Face;
        TagFamily.ItemsSource ??= MarkerPatterns.Families;
        TagFamily.SelectedItem=tag.Family;
        TagId.Text=tag.Id?.ToString()??"";
        TagSize.Text=Number(tag.Size);
        TagQuietMode.SelectedIndex=tag.QuietZone.HasValue ? 1 : 0;
        TagQuietZone.Text=Number(tag.WhiteMargin);
        TagQuietZone.IsEnabled=tag.QuietZone.HasValue;
        TagTotalSize.Text=Number(tag.TotalSize);
        TagPreview.Width=TagPreview.Height=82*(tag.Size/tag.TotalSize);
        TagU.Text=Number(tag.U);
        TagV.Text=Number(tag.V);
        TagAngle.Text=Number(tag.Angle);
        TagMargin.Text=Number(tag.Margin);
        Plate.IsChecked=tag.Plate;
        TagMargin.IsEnabled=tag.Plate;
        if (tag.CardColor is {} rgb)
        {
            CardPreview.Width=CardPreview.Height=TagPreview.Width;
            CardPreview.Background=new SolidColorBrush((Color)ColorConverter.ConvertFromString(rgb));
            TagWarning.Text="";
            if (PaintingCard) ReadPaint();
            return;
        }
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
            int width=rows.Length;
            var pixels=new byte[width*width];
            for (int row=0; row<rows.Length; row++)
            for (int column=0; column<rows.Length; column++)
                pixels[row*width+column]=(rows[row] & (128>>column))!=0 ? (byte)255 : (byte)0;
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
            if (Math.Max(Math.Abs(local.X),Math.Abs(local.Y))>tag.OuterRadius) continue;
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
        if (Active is not {Locked:false,Visible:true} gate) return;
        CancelGesture();
        if (sender!=MoveTag && sender!=MarkerList && Objects.Sum(o=>o.Markers.Length)>=MarkerPatterns.Limit)
        {
            StatusText=$"The environment supports up to {MarkerPatterns.Limit} markers.";
            return;
        }
        pendingMarker=CurrentMarker;
        if (sender==AddTag)
        {
            var family=CurrentMarker?.Family??MarkerPatterns.AprilTag;
            var used=Objects.SelectMany(o=>o.Markers).Where(t=>t.Family==family).Select(t=>t.Id).ToHashSet();
            int id=Enumerable.Range(0,MarkerPatterns.Definition(family).Count).FirstOrDefault(i=>!used.Contains(i));
            pendingMarker=new(id,.16,gate.AssetId=="pad" ? 0 : 3,gate.AssetId=="pad" ? 2 : 0,0,0,Family:family);
        }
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
        valid=false;
        pending=null;
        markerPoint=null;
        if (Active is not {} source || pendingMarker is not {} original) return;
        LabObject? host=hit.Item;
        if (host!=null && (IsLocked(host) || host.StandaloneMarker))
        {
            StatusText="Choose an unlocked planar surface.";
            RenderScene();
            return;
        }
        var tag=original with {U=0,V=0,Rail=0,Face=2};
        var items=Objects.ToList();
        if (replaceMarker>=0)
        {
            if (source.StandaloneMarker) items.Remove(source);
            else items[items.IndexOf(source)]=source with {Markers=source.Markers.Where((_,i)=>i!=replaceMarker).ToArray()};
        }
        if (host==null)
        {
            var n=hit.Normal;
            var rotation=new Vector3D(-Math.Asin(Math.Clamp(n.Y,-1,1))*180/Math.PI, Math.Atan2(n.X,n.Z)*180/Math.PI,0);
            var room=Standalone(tag with {Mount=new(PlanarMount.Room,0,default,n.ToProject())},(Vector3D)hit.Point,rotation);
            if (source.StandaloneMarker && replaceMarker>=0) room=room with {Id=source.Id,Name=source.Name};
            items.Add(room);
            markerDestination=room.Id;
            destinationIndex=0;
        }
        else
        {
            var inverse=host.Transform;
            inverse.Invert();
            var point=inverse.Transform(hit.Point);
            int rail=hit.Part-host.Asset.Geometry.CollisionHulls.Count+4;
            if (source==host && replaceMarker>=0 && original.Mount==null &&
                (host.AssetId=="gate" && rail>=0 || host.AssetId=="pad" && hit.Normal.Z>.999999))
            {
                if (host.AssetId=="pad") rail=0;
                int face=Enumerable.Range(0,6).MaxBy(i=>Vector3D.DotProduct(host.Surface(rail,i).Normal,hit.Normal));
                var s=host.Surface(rail,face);
                tag=tag with {Rail=rail,Face=face,U=Vector3D.DotProduct(point-s.Origin,s.Right),V=Vector3D.DotProduct(point-s.Origin,s.Up)};
            }
            else
            {
                var mount=PlanarMount.Pick(host,hit.Part,point,hit.Normal,hit.Triangle,hit.A,hit.B);
                if (mount==null) { StatusText="Choose a flat mounting face."; RenderScene(); return; }
                tag=tag with {Mount=mount};
            }
            int index=items.FindIndex(o=>o.Id==host.Id);
            var tags=items[index].Markers.ToList();
            destinationIndex=host==source && replaceMarker>=0 ? replaceMarker : tags.Count;
            tags.Insert(destinationIndex,tag);
            items[index]=host with {Markers=tags.ToArray()};
            markerDestination=host.Id;
        }
        markerPoint=hit.Point;
        pending=items.ToArray();
        var error=Check(pending);
        valid=error==null;
        StatusText=error??(tag.CardColor!=null ? "Color Card · click to mount" : $"Marker {tag.Id} · click to mount");
        if (valid) RenderScene(pending); else RenderScene();
    }

    private static LabObject Standalone(GateMarker tag,Vector3D position,Vector3D rotation)
    {
        var asset=WorldAsset.Library.First(a=>tag.CardColor!=null ? a.Id==GateMarker.CardAsset : MarkerPatterns.ForAsset(a.Id)==tag.Family);
        return LabObject.Create(asset,position) with {Rotation=rotation.ToProject(),Markers=[tag]};
    }

    private void DetachMarker(object sender,RoutedEventArgs e)
    {
        if (Active is not {Locked:false} host || CurrentMarker is not {} tag) return;
        var free=Detached(host,tag);
        var items=Objects.ToList();
        if (host.StandaloneMarker) { items.Remove(host); free=free with {Id=host.Id,Name=host.Name}; }
        else items[items.IndexOf(host)]=host with {Markers=host.Markers.Where((_,i)=>i!=markerSelection).ToArray()};
        items.Add(free);
        Commit(items.ToArray(),[free.Id],"Marker detached");
    }

    internal static LabObject Detached(LabObject host,GateMarker tag)
    {
        var frame=host.MarkerFrame(tag);
        return Standalone(tag with {Mount=null,U=0,V=0,Angle=0,Rail=0,Face=2},
            new(frame.OffsetX,frame.OffsetY,frame.OffsetZ),frame.ToWorldTransform().Euler().ToVector());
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
        double quiet=0;
        int id=0;
        if (TagQuietMode.SelectedIndex==1 && !ReadNumber(TagQuietZone,out quiet) ||
            current.CardColor==null && !int.TryParse(TagId.Text,out id) || !ReadNumber(TagSize,out double size) ||
            !ReadNumber(TagU,out double u) || !ReadNumber(TagV,out double v) ||
            !ReadNumber(TagAngle,out double angle) || !ReadNumber(TagMargin,out double margin))
        {
            StatusText="Check marker numbers.";
            RefreshInspector();
            return;
        }
        string? family=TagFamily.SelectedItem as string ?? current.Family;
        int max=family==null ? 0 : MarkerPatterns.Definition(family).Count-1;
        if (sender==TagFamily) id=Math.Clamp(id,0,max);
        else if (id<0 || id>max)
        {
            StatusText=$"{family} IDs range from 0 to {max}.";
            RefreshInspector();
            return;
        }
        bool newRail=Rail.SelectedIndex!=current.Rail || Face.SelectedIndex!=current.Face;
        double Keep(double value,double old) => Number(value)==Number(old) ? old : value;
        double? custom=TagQuietMode.SelectedIndex==1 ? Keep(quiet,current.WhiteMargin) : null;
        var tag=new GateMarker(current.CardColor==null ? id : null,Keep(size,current.Size),Rail.SelectedIndex,Face.SelectedIndex,newRail ? 0 : Keep(u,current.U),
            newRail ? 0 : Keep(v,current.V),Keep(angle,current.Angle),Plate.IsChecked==true,Keep(margin,current.Margin),family,current.Mount,custom,current.CardColor);
        if (tag==current) return;
        var tags=gate.Markers.ToArray();
        tags[markerSelection]=tag;
        EditOne(gate with {Markers=tags},"Marker updated");
    }
}
