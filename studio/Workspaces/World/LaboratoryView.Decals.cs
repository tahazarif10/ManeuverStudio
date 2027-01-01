using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Media3D;
using Microsoft.Win32;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    internal WorldDecal[] Decals {get;private set;}=[];
    private readonly ModelVisual3D decalVisual=new();
    private WorldDecal[]? shownDecals;
    private LabObject[]? shownHosts;
    private WorldDecal? placingDecal;
    private Guid? selectedDecal;

    private void PresentDecals(LabObject[] hosts)
    {
        if(ReferenceEquals(Decals,shownDecals) && ReferenceEquals(hosts,shownHosts)) return;
        shownDecals=Decals;
        shownHosts=hosts;
        if(Decals.Length==0){Scene.Children.Remove(decalVisual);decalVisual.Content=null;return;}
        var group=new Model3DGroup();
        foreach(var (d,frame) in WorldDecal.Visible(Decals,hosts)) group.Children.Add(d.Model(frame));
        group.Freeze();
        decalVisual.Content=group;
        if(!Scene.Children.Contains(decalVisual)) Scene.Children.Add(decalVisual);
    }

    private void RefreshDecals()
    {
        DecalList.ItemsSource=Decals;
        DecalList.SelectedItem=Array.Find(Decals,d=>d.Id==selectedDecal);
        ShowDecal();
    }

    private void ShowDecal()
    {
        var d=placingDecal??DecalList.SelectedItem as WorldDecal;
        DecalFields.Visibility=d==null?Visibility.Collapsed:Visibility.Visible;
        if(d==null)return;
        DecalWidth.Text=Number(d.Width);DecalHeight.Text=Number(d.Height);
        DecalU.Text=Number(d.U);DecalV.Text=Number(d.V);DecalAngle.Text=Number(d.Angle);
        DecalAspect.IsChecked=d.LockAspect;
        DecalActions.IsEnabled=placingDecal==null;
        DetachImage.IsEnabled=d.Host!=null || d.Mount!=null;
        DecalFields.IsEnabled=!Array.Exists(Objects,o=>o.Id==d.Host && IsLocked(o));
    }

    private void DecalSelected(object sender,SelectionChangedEventArgs e)
    {
        if(syncing)return;
        selectedDecal=(DecalList.SelectedItem as WorldDecal)?.Id;
        ShowDecal();
    }

    private void BeginDecal(WorldDecal d)
    {
        CancelGesture();
        placingDecal=d;
        ShowDecal();
        Stage.Focus(); Stage.Cursor=Cursors.Cross;
        StatusText="Click a planar surface to place the decal · Esc to cancel";
    }

    private void ImportDecal(object sender,RoutedEventArgs e)
    {
        var picker=new OpenFileDialog{Title="Import image decal",Filter="PNG or JPEG|*.png;*.jpg;*.jpeg"};
        if(picker.ShowDialog(Window.GetWindow(this))!=true)return;
        try
        {
            var image=DecalImage.Import(picker.FileName);
            image=Array.Find(Decals,d=>d.Hash==image.Hash)?.Image??image;
            double width=.2*Math.Min(1,image.Aspect);
            BeginDecal(new WorldDecal(Guid.NewGuid(),Path.GetFileName(picker.FileName),image.Hash,null,null,
                default,default,width,width/image.Aspect,true){Image=image});
        }
        catch(Exception ex) when(ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {StatusText=ex.Message;}
    }

    private void MoveDecal(object sender,RoutedEventArgs e)
    {
        if(DecalList.SelectedItem is WorldDecal d) BeginDecal(d with {U=0,V=0});
    }

    private void PlaceDecal(Point point)
    {
        if(placingDecal is not {} d || !new Rect(Stage.RenderSize).Contains(point) || Pick(point) is not {} hit)return;
        PlanarMount? mount=null;
        Vector3D position=default,rotation=default;
        if(hit.Item is {} host)
        {
            var inv=host.Transform;inv.Invert();
            if(IsLocked(host) || (mount=PlanarMount.Pick(host,hit.Part,inv.Transform(hit.Point),hit.Normal,hit.Triangle,hit.A,hit.B))==null)
            {StatusText="Choose an unlocked flat face.";return;}
        }
        else
        {
            position=(Vector3D)hit.Point;
            rotation=new(-Math.Asin(Math.Clamp(hit.Normal.Y,-1,1))*180/Math.PI,Math.Atan2(hit.Normal.X,hit.Normal.Z)*180/Math.PI,0);
            mount=new(PlanarMount.Room,0,default,hit.Normal.ToProject());
        }
        var placed=d with {Host=hit.Item?.Id,Mount=mount,Position=position.ToProject(),Rotation=rotation.ToProject()};
        if(!placed.Valid(hit.Item)){StatusText="The decal does not fit this face.";return;}
        CancelGesture();
        ReplaceDecal(placed,"Decal placed");
    }

    private void ReplaceDecal(WorldDecal d,string message)
    {
        var items=Decals.ToList();
        int at=items.FindIndex(old=>old.Id==d.Id);
        if(at>=0)items[at]=d;else items.Add(d);
        selectedDecal=d.Id;
        Commit(Objects,[..selected],message,items.ToArray());
    }

    private void EditDecal(object sender,RoutedEventArgs e)
    {
        if(syncing || (placingDecal??DecalList.SelectedItem as WorldDecal) is not {} d)return;
        if(!ReadNumber(DecalWidth,out var w)||!ReadNumber(DecalHeight,out var h)||!ReadNumber(DecalU,out var u)||
           !ReadNumber(DecalV,out var v)||!ReadNumber(DecalAngle,out var a)||w<=0||h<=0)
        {StatusText="Enter positive dimensions and finite offsets.";ShowDecal();return;}
        double Keep(TextBox field,double input,double old)=>field.Text==Number(old)?old:input;
        w=Keep(DecalWidth,w,d.Width);h=Keep(DecalHeight,h,d.Height);
        bool locked=DecalAspect.IsChecked==true;
        if(locked && (w!=d.Width || h!=d.Height || !d.LockAspect))
        {
            if(sender==DecalHeight) w=h*d.Image!.Aspect;
            else h=w/d.Image!.Aspect;
        }
        var next=d with {Width=w,Height=h,LockAspect=locked,U=Keep(DecalU,u,d.U),V=Keep(DecalV,v,d.V),Angle=Keep(DecalAngle,a,d.Angle)};
        if(placingDecal!=null){placingDecal=next;ShowDecal();}
        else ReplaceDecal(next,"Decal updated");
    }

    private void DetachDecal(object sender,RoutedEventArgs e)
    {
        if(DecalList.SelectedItem is not WorldDecal d)return;
        ReplaceDecal(d.Detached(Array.Find(Objects,o=>o.Id==d.Host)),"Decal detached");
    }

    private void CopyDecal(object sender,RoutedEventArgs e)
    {
        if(DecalList.SelectedItem is WorldDecal d) BeginDecal(d with {Id=Guid.NewGuid(),U=0,V=0});
    }

    private void DeleteDecal(object sender,RoutedEventArgs e)
    {
        if(DecalList.SelectedItem is WorldDecal d)
            Commit(Objects,[..selected],"Decal deleted",Decals.Where(item=>item.Id!=d.Id).ToArray());
    }
}
