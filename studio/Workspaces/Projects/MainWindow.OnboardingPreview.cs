using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Xml.Linq;

namespace ManeuverStudio;

public partial class MainWindow
{
    private static readonly Point3D DetailsTarget = new(0, 0, -.002);
    private const double DefaultDetailsYaw = -.78;
    private const double DefaultDetailsPitch = .48;
    private const double DefaultDetailsDistance = .30;
    private double detailsYaw = DefaultDetailsYaw, detailsPitch = DefaultDetailsPitch, detailsDistance = DefaultDetailsDistance;
    private Point? detailsDrag;
    private bool detailsModelReady;
    private Task<Model3DGroup>? pendingDetailsModel;

    private async void ShowDetailsModel()
    {
        if (detailsModelReady || project is null || onboardingModel is null) return;
        try
        {
            pendingDetailsModel ??= Task.Run(BuildDetailsModel);
            var content = await pendingDetailsModel;
            if (detailsModelReady) return;
            DetailsViewport.Children.Add(new ModelVisual3D { Content = content });
            ApplyDetailsCamera(false);
            DetailsPlaceholder.Visibility = Visibility.Collapsed;
            detailsModelReady = true;
        }
        catch (Exception ex) when (IsProjectError(ex) || ex is System.Xml.XmlException or FormatException)
        {
            pendingDetailsModel = null;
            if (onboardingStep == OnboardingStep.Details)
                SetLauncherFeedback("Interactive preview unavailable. The standard Tello render is shown.");
        }
    }

    private static Model3DGroup BuildDetailsModel()
    {
        var content = new Model3DGroup();
        content.Children.Add(new AmbientLight(Color.FromRgb(61, 69, 92)));
        content.Children.Add(new DirectionalLight(Color.FromRgb(204, 207, 220), new Vector3D(-.32, .65, -1)));
        content.Children.Add(new DirectionalLight(Color.FromRgb(102, 132, 178), new Vector3D(-.5, -.8, -.2)));

        foreach(var model in TelloProductVisual.Parts.Value.Values) content.Children.Add(model);
        if (content.Children.Count <= 3) throw new InvalidDataException("Tello visual mesh data is missing.");
        content.Freeze();
        return content;
    }

    private void ResetDetailsView(object sender, RoutedEventArgs e)
    {
        detailsYaw = DefaultDetailsYaw;
        detailsPitch = DefaultDetailsPitch;
        detailsDistance = DefaultDetailsDistance;
        ApplyDetailsCamera(true);
    }

    private void AdoptCurrentDetailsView()
    {
        var offset = DetailsCamera.Position - DetailsTarget;
        if (offset.Length < .05) return;
        detailsDistance = offset.Length;
        detailsYaw = Math.Atan2(offset.Y, offset.X);
        detailsPitch = Math.Asin(offset.Z / detailsDistance);
    }

    private void StartDetailsOrbit(object sender, MouseButtonEventArgs e)
    {
        if (!detailsModelReady || !DetailsPreviewHit.CaptureMouse()) return;
        DetailsPreviewHit.Focus();
        AdoptCurrentDetailsView();
        detailsDrag = e.GetPosition(DetailsPreviewHit);
        e.Handled = true;
    }

    private void EndDetailsOrbit(object sender, MouseEventArgs e)
    {
        detailsDrag = null;
        if (DetailsPreviewHit.IsMouseCaptured) DetailsPreviewHit.ReleaseMouseCapture();
    }

    private void MoveDetailsOrbit(object sender, MouseEventArgs e)
    {
        if (detailsDrag is not Point previous || e.LeftButton != MouseButtonState.Pressed) return;
        Point current = e.GetPosition(DetailsPreviewHit);
        detailsDrag = current;
        detailsYaw -= (current.X - previous.X) * .010;
        detailsPitch = Math.Clamp(detailsPitch + (current.Y - previous.Y) * .008, -.65, 1.34);
        ApplyDetailsCamera(false);
    }

    private void ZoomDetails(object sender, MouseWheelEventArgs e)
    {
        if (!detailsModelReady) return;
        AdoptCurrentDetailsView();
        detailsDistance = Math.Clamp(detailsDistance * Math.Pow(.88, e.Delta / 120.0), .145, .68);
        ApplyDetailsCamera(true);
        e.Handled = true;
    }

    private void KeyDetailsOrbit(object sender, KeyEventArgs e)
    {
        if (!detailsModelReady) return;
        AdoptCurrentDetailsView();
        switch (e.Key)
        {
            case Key.Left: detailsYaw -= .22; break;
            case Key.Right: detailsYaw += .22; break;
            case Key.Up: detailsPitch = Math.Min(1.34, detailsPitch + .18); break;
            case Key.Down: detailsPitch = Math.Max(-.65, detailsPitch - .18); break;
            case Key.Add: case Key.OemPlus: detailsDistance = Math.Max(.145, detailsDistance * .88); break;
            case Key.Subtract: case Key.OemMinus: detailsDistance = Math.Min(.68, detailsDistance / .88); break;
            case Key.Home: ResetDetailsView(sender, e); e.Handled = true; return;
            default: return;
        }
        ApplyDetailsCamera(true);
        e.Handled = true;
    }

    private void ApplyDetailsCamera(bool ease)
    {
        var previous = DetailsCamera.Position;
        var previousLook = DetailsCamera.LookDirection;
        double horizontal = detailsDistance * Math.Cos(detailsPitch);
        var position = DetailsTarget + new Vector3D(horizontal * Math.Cos(detailsYaw), horizontal * Math.Sin(detailsYaw),
            detailsDistance * Math.Sin(detailsPitch));
        var look = DetailsTarget - position;
        DetailsCamera.BeginAnimation(ProjectionCamera.PositionProperty, null);
        DetailsCamera.BeginAnimation(ProjectionCamera.LookDirectionProperty, null);
        DetailsCamera.Position = position;
        DetailsCamera.LookDirection = look;
        if (!ease || !StudioMotion.Enabled) return;
        var duration = TimeSpan.FromMilliseconds(StudioMotion.PanelMs);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        DetailsCamera.BeginAnimation(ProjectionCamera.PositionProperty, new Point3DAnimation(previous, position, duration)
            { FillBehavior = FillBehavior.Stop, EasingFunction = easing });
        DetailsCamera.BeginAnimation(ProjectionCamera.LookDirectionProperty, new Vector3DAnimation(previousLook, look, duration)
            { FillBehavior = FillBehavior.Stop, EasingFunction = easing });
    }
}
