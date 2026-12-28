using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private bool gridVisible=true;
    private Model3DGroup? plainFloor;
    private readonly List<(Polygon Face,TextBlock Label,Vector3D Axis,Vector3D U,Vector3D V)> faces=[];
    private readonly List<TextBlock> ticks=[];

    private void SelectRoom(object sender,RoutedEventArgs e)
    {
        UpdateTool();
        Tiles.SelectedItem=null;
        RoomNode.BorderBrush=(Brush)Resources["Mint"];
        RoomSize.Visibility=Visibility.Visible;
        NoSelection.Visibility=Visibility.Collapsed;
        Stage.Focus();
    }

    private void ToggleGrid(object sender,RoutedEventArgs e)
    {
        var floor=sides["lab_floor"];
        EnsurePlainFloor();
        gridVisible=!gridVisible;
        sides["lab_floor"]=(floor.Visual,gridVisible ? gridFloor! : plainFloor!);
        LabGrid.Foreground=gridVisible ? (Brush)Resources["Mint"] : Brushes.White;
        Apply();
    }

    private void EnsurePlainFloor()
    {
        if (plainFloor==null)
        {
            var original=(GeometryModel3D)sides["lab_floor"].Geometry.Children[0];
            plainFloor=new Model3DGroup();
            plainFloor.Children.Add(new GeometryModel3D(original.Geometry,RoomMaterials.Value["lab_plain"]));
            foreach(var layer in sides["lab_floor"].Geometry.Children.Skip(1)) plainFloor.Children.Add(layer);
            plainFloor.Freeze();
        }
    }

    private Model3DGroup? gridFloor;

    private void BuildGuides()
    {
        gridFloor=sides["lab_floor"].Geometry;
        Vector3D[] axes=[new(1,0,0),new(0,1,0),new(0,0,1)];
        Brush[] colors=[Brushes.LightCoral,Brushes.Aquamarine,Brushes.LightSkyBlue];
        for (int i=0;i<3;i++)
        foreach (int side in new[]{1,-1})
        {
            int preset=3-i;
            var face=new Polygon
            {
                Stroke=Brushes.LightGray, Fill=new SolidColorBrush(Color.FromArgb(230,19,28,40)),
                Cursor=Cursors.Hand, Points=new PointCollection([new(),new(),new(),new()])
            };
            face.MouseLeftButtonDown+=(_,_)=>LabAngle.SelectedIndex=preset;
            var label=new TextBlock { Text="XYZ"[i].ToString(), Foreground=colors[i], FontWeight=FontWeights.Bold,
                IsHitTestVisible=false, FontSize=14 };
            Cube.Children.Add(face);
            Cube.Children.Add(label);
            faces.Add((face,label,axes[i]*side,axes[(i+1)%3],axes[(i+2)%3]));
        }
        Ruler.Children.Add(new Line { Stroke=Brushes.White,Y1=23,Y2=23 });
        for (int i=0;i<=5;i++)
        {
            var label=new TextBlock { FontSize=11,Foreground=Brushes.White, FontWeight=FontWeights.SemiBold };
            ticks.Add(label);
            Ruler.Children.Add(label);
            Ruler.Children.Add(new Line { Stroke=Brushes.White,Y1=19,Y2=27 });
        }
    }

    private void UpdateGuides(Vector3D forward)
    {
        if (ticks.Count==0) return;
        // Keep the cube's top face reachable even at eye level.
        forward=Forward(current with { Pitch=25+current.Pitch*65/90 });
        var right=Vector3D.CrossProduct(forward,new(0,0,1));
        right.Normalize();
        var up=Vector3D.CrossProduct(right,forward);
        Point Project(Vector3D p) => new(31+20*(Vector3D.DotProduct(right, p)),32-20*(Vector3D.DotProduct(up, p)));
        foreach (var (face,label,axis,u,v) in faces)
        {
            double facing=-Vector3D.DotProduct(axis, forward);
            face.Visibility=facing>0 ? Visibility.Visible : Visibility.Hidden;
            label.Visibility=facing>.24 ? Visibility.Visible : Visibility.Hidden;
            if (facing<=0) continue;
            face.Points[0]=Project(axis-u-v);
            face.Points[1]=Project(axis+u-v);
            face.Points[2]=Project(axis+u+v);
            face.Points[3]=Project(axis-u+v);
            var p=Project(axis);
            Canvas.SetLeft(label,p.X-5);
            Canvas.SetTop(label,p.Y-10);
        }

        // Horizontal scale on the plane through the orbit target.
        double pixels=Stage.ActualWidth/(2*current.Distance*Math.Tan(Lens.FieldOfView*Math.PI/360));
        double step=1;
        if (pixels<=0) return;
        while (pixels*step>66) step/=2;
        while (pixels*step<33) step*=2;
        ((Line)Ruler.Children[0]).X2=5*step*pixels;
        for (int i=0;i<ticks.Count;i++)
        {
            double x=i*step*pixels;
            string text=(i*step).ToString("0.###")+(i==5 ? " m" : "");
            if (ticks[i].Text!=text) ticks[i].Text=text;
            Canvas.SetLeft(ticks[i],x-3);
            var line=(Line)Ruler.Children[2*i+2];
            line.X1=line.X2=x;
        }
    }

    private void ViewportResized(object sender, SizeChangedEventArgs e)
    {
        double threshold=assetsOpen ? 575 : 750;
        ViewTools.Margin=new Thickness(0,e.NewSize.Width<threshold ? 62 : 10,0,0);
        if (ticks.Count>0) { UpdateGuides(Forward(current)); DrawTools(); }
    }
}
