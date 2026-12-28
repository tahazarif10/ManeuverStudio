using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace ManeuverStudio;

public partial class MainWindow
{
    private readonly Dictionary<FrameworkElement, (Panel Parent,int Index)> flightParents = new();

    private void PlaceFlightShell(bool show)
    {
        void Place(FrameworkElement element, Border host)
        {
            if (show)
            {
                var parent = (Panel)element.Parent;
                flightParents[element] = (parent,parent.Children.IndexOf(element));
                parent.Children.Remove(element);
                host.Child = element;
            }
            else
            {
                host.Child = null;
                var (parent,index) = flightParents[element];
                parent.Children.Insert(Math.Min(index,parent.Children.Count),element);
                flightParents.Remove(element);
            }
        }
        Place(SimulationCanvas,FlightStage);
        Place(SimulationSideRail,FlightSide);
        Place(SimulationRailGrip,FlightResize);
        Place(SimulationOutputPanel,FlightDrawer);
        Place(ScenarioStrip,FlightScenario);
        Place(SimulationFloatingTools,FlightOptions);
        ObserverTools.HorizontalAlignment = show ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        ObserverTools.CornerRadius = new(show ? 8 : 2);
        foreach (var button in ViewControls.Children.OfType<Button>())
        {
            if (show)
            {
                button.Background=Brushes.Transparent;
                button.BorderThickness=new Thickness(0);
                button.Padding=new Thickness(10,4,10,4);
            }
            else
            {
                button.ClearValue(BackgroundProperty);
                button.ClearValue(BorderThicknessProperty);
                button.ClearValue(PaddingProperty);
            }
        }
        ObserverTools.Background = show ? new SolidColorBrush(Color.FromArgb(242,9,16,26)) : (Brush)FindResource("Panel");
        AxesPanel.Visibility = CameraCaption.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        if (show)
        {
            OrbitHint.Visibility = Visibility.Collapsed;
            RecordingBadge.Visibility = Visibility.Collapsed;
            StudioMotion.Reveal(ObserverTools, StudioMotion.PanelMs);
            StudioMotion.Reveal(FlightShell, StudioMotion.WorkspaceMs);
        }
        else OrbitHint.ClearValue(VisibilityProperty);
        SimulationCameraCard.Background = TelemetryPanel.Background = (Brush)FindResource(show ? "StudioBackground" : "Panel");
        SimulationCameraCard.BorderThickness = TelemetryPanel.BorderThickness = new(show ? 0 : 1);
        FlightCube.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private double lastCubeYaw = double.NaN, lastCubePitch;
    private void UpdateFlightCube(double yaw, double pitch)
    {
        if (Math.Abs(yaw-lastCubeYaw)+Math.Abs(pitch-lastCubePitch)<.001) return;
        lastCubeYaw=yaw;
        lastCubePitch=pitch;
        pitch = .44 - pitch*.72;
        Vector3D forward = new(Math.Cos(yaw)*Math.Cos(pitch), Math.Sin(yaw)*Math.Cos(pitch), -Math.Sin(pitch));
        Vector3D right = new(Math.Sin(yaw),-Math.Cos(yaw),0);
        var up = Vector3D.CrossProduct(right,forward);
        Point Project(Vector3D p) => new(33+19*Vector3D.DotProduct(right,p),33-19*Vector3D.DotProduct(up,p));
        Vector3D[] axes=[new(1,0,0),new(0,1,0),new(0,0,1)];
        Brush[] colors=[Brushes.LightCoral,Brushes.Aquamarine,Brushes.DeepSkyBlue];
        FlightCube.Children.Clear();
        for(int i=0;i<3;i++)
        {
            var axis = axes[i]*(Vector3D.DotProduct(axes[i],forward)<0 ? 1 : -1);
            var u=axes[(i+1)%3]; var v=axes[(i+2)%3];
            FlightCube.Children.Add(new Polygon { Points=new(){Project(axis-u-v),Project(axis+u-v),Project(axis+u+v),Project(axis-u+v)},
                Stroke=Brushes.LightGray, Fill=new SolidColorBrush(Color.FromArgb(234,12,23,36)) });
            if (Math.Abs(Vector3D.DotProduct(axis,forward))<.2) continue;
            var text=new TextBlock {Text="XYZ"[i].ToString(), Foreground=colors[i], FontWeight=FontWeights.Bold, FontSize=15};
            FlightCube.Children.Add(text);
            var p=Project(axis);
            Canvas.SetLeft(text,p.X-5); Canvas.SetTop(text,p.Y-10);
        }
    }
}
