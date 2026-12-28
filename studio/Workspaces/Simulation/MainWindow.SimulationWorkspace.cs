using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace ManeuverStudio;

public partial class MainWindow
{
    private bool simulationLayoutShown;
    private bool simulationOutputExpanded;
    private bool simulationTelemetryExpanded = true;
    private bool cameraPip;
    private int cameraZoomStep;
    private readonly ScaleTransform cameraZoom = new();

    private void ApplySimulationWorkspace(bool show)
    {
        if (simulationLayoutShown == show) return;
        if (!show && cameraPip) PlaceSimulationCamera(false, animate: false);
        simulationLayoutShown = show;
        PlaceFlightShell(show);
        var visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumn(SimulationCanvas, show ? 0 : 2);
        Grid.SetColumnSpan(SimulationCanvas, show ? 3 : 1);
        if (show)
        {
            InspectorPanel.Visibility = InspectorSplitter.Visibility = Visibility.Collapsed;
            DockedCameraHost.Content = null;
            LegacyTelemetryHost.Content = null;
            SimulationSideCameraHost.Content = SimulationCameraCard;
            SimulationTelemetryHost.Content = TelemetryPanel;
            LegacyOutputHost.Content = null;
            SimulationOutputHost.Content = Output;
            DisplayCameraDock(false);
        }
        else
        {
            // Scene workspaces may already have arranged their own sidebar.
            if (!EditWorkspace)
            {
                InspectorPanel.Visibility = inspectorShown ? Visibility.Visible : Visibility.Collapsed;
                InspectorSplitter.Visibility = Visibility.Visible;
            }
            SimulationSideCameraHost.Content = null;
            SimulationTelemetryHost.Content = null;
            DockedCameraHost.Content = SimulationCameraCard;
            LegacyTelemetryHost.Content = TelemetryPanel;
            SimulationOutputHost.Content = null;
            LegacyOutputHost.Content = Output;
            DisplayCameraDock(!EditWorkspace && CameraDockMenu.IsChecked);
        }
        LegacyTelemetryGap.Width = new GridLength(show ? 0 : 10);
        LegacyTelemetryWidth.Width = new GridLength(show ? 0 : 196);
        SimulationHeader.Visibility = Visibility.Collapsed;
        CameraZoomControls.Visibility = SimulationOutputPanel.Visibility = visibility;
        LegacyViewportHeader.Visibility = show || EditWorkspace ? Visibility.Collapsed : Visibility.Visible;
        if (show || !EditWorkspace) ViewportCard.Padding = show ? new Thickness(0) : new Thickness(11);
        CameraDockMenu.Header = show ? "Onboard camera" : "Camera and telemetry";
        SimulationOutputHost.Visibility = simulationOutputExpanded ? Visibility.Visible : Visibility.Collapsed;
        Onboard.RenderTransform = show ? cameraZoom : Transform.Identity;
        UpdateSimulationRail();
        if (show) StudioMotion.Reveal(SimulationSideRail, StudioMotion.PanelMs);
    }

    private void ShowSimulationRunState(string text, string ink)
    {
        int detail = text.IndexOf(" · ", StringComparison.Ordinal);
        SimulationStatus.Text = detail >= 0 ? text[..detail] : text;
        SimulationStatus.ToolTip = text;
        SimulationStatus.SetResourceReference(ForegroundProperty, ink);
    }

    private void ResizeTelemetry(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e) =>
        ResizeSimulationRailBy(-e.HorizontalChange);

    private void ResizeTelemetryWithKeyboard(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right)) return;
        ResizeSimulationRailBy(e.Key == Key.Left ? 16 : -16);
        ScheduleOverviewResize(sender, e);
        e.Handled = true;
    }

    private void ResizeSimulationRailBy(double delta)
    {
        double width = Math.Min(SimulationSideRail.Width, SimulationSideRail.MaxWidth);
        SimulationSideRail.Width = Math.Clamp(width + delta,
            SimulationSideRail.MinWidth, SimulationSideRail.MaxWidth);
    }

    private void ConstrainSimulationRail() =>
        SimulationSideRail.MaxWidth = Math.Clamp(ActualWidth - 670, SimulationSideRail.MinWidth, 470);

    private void ToggleSimulationTelemetry(object sender, RoutedEventArgs e)
    {
        simulationTelemetryExpanded = !simulationTelemetryExpanded;
        UpdateSimulationRail();
        if (simulationTelemetryExpanded) StudioMotion.Reveal(SimulationTelemetryHost, StudioMotion.PanelMs);
    }

    private void UpdateSimulationRail()
    {
        bool camera = simulationLayoutShown && CameraDockMenu.IsChecked && !cameraPip;
        bool telemetry = simulationLayoutShown && simulationTelemetryExpanded;
        SimulationSideRail.Visibility = camera || telemetry ? Visibility.Visible : Visibility.Collapsed;
        SimulationSideCameraHost.Visibility = camera ? Visibility.Visible : Visibility.Collapsed;
        SimulationTelemetryHost.Visibility = telemetry ? Visibility.Visible : Visibility.Collapsed;
        SimulationSideSplitter.Visibility = camera && telemetry ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRowSpan(SimulationSideCameraHost, camera && !telemetry ? 3 : 1);
        Grid.SetRow(SimulationTelemetryHost, telemetry && !camera ? 0 : 2);
        Grid.SetRowSpan(SimulationTelemetryHost, telemetry && !camera ? 3 : 1);
        AutomationProperties.SetItemStatus(SimulationTelemetryButton, telemetry ? "Shown" : "Hidden");
    }

    private void ToggleSimulationPip(object sender, RoutedEventArgs e)
    {
        CameraDockMenu.IsChecked = true;
        PlaceSimulationCamera(!cameraPip, animate: true);
    }

    private void PlaceSimulationCamera(bool pip, bool animate)
    {
        var from = SimulationCameraCard.TranslatePoint(new Point(), SimulationCanvas);
        var size = SimulationCameraCard.RenderSize;
        cameraPip = pip;
        if (pip)
        {
            SimulationSideCameraHost.Content = null;
            PipCameraHost.Content = SimulationCameraCard;
            PipCameraHost.Visibility = Visibility.Visible;
        }
        else
        {
            PipCameraHost.Content = null;
            PipCameraHost.Visibility = Visibility.Collapsed;
            SimulationSideCameraHost.Content = SimulationCameraCard;
        }
        SimulationPipButton.Glyph = Geometry.Parse(pip
            ? "M1,3 H15 V13 H1 Z M4,9 H12 M4,11 H12"
            : "M1,3 H15 V13 H1 Z M8,7 H13 V11 H8 Z");
        SimulationPipButton.Content = pip ? "Dock camera" : "Picture-in-picture";
        AutomationProperties.SetItemStatus(SimulationPipButton, pip ? "Picture-in-picture" : "Docked");
        UpdateSimulationRail();
        SimulationCameraCard.RenderTransform = Transform.Identity;
        if (!animate || !StudioMotion.Enabled) return;
        SimulationCanvas.UpdateLayout();
        var to = SimulationCameraCard.TranslatePoint(new Point(), SimulationCanvas);
        var scale = new ScaleTransform(Math.Clamp(size.Width / Math.Max(1, SimulationCameraCard.ActualWidth), .25, 4),
                                       Math.Clamp(size.Height / Math.Max(1, SimulationCameraCard.ActualHeight), .25, 4));
        var slide = new TranslateTransform(from.X - to.X, from.Y - to.Y);
        SimulationCameraCard.RenderTransform = new TransformGroup { Children = { scale, slide } };
        var ease = new StudioMotion.DampedSpring();
        StudioMotion.Move(scale, ScaleTransform.ScaleXProperty, 1, StudioMotion.WorkspaceMs, ease);
        StudioMotion.Move(scale, ScaleTransform.ScaleYProperty, 1, StudioMotion.WorkspaceMs, ease);
        StudioMotion.Move(slide, TranslateTransform.XProperty, 0, StudioMotion.WorkspaceMs, ease);
        StudioMotion.Move(slide, TranslateTransform.YProperty, 0, StudioMotion.WorkspaceMs, ease);
    }

    private void ToggleSimulationOutput(object sender, RoutedEventArgs e)
    {
        simulationOutputExpanded = !simulationOutputExpanded;
        SimulationOutputToggle.Content = simulationOutputExpanded ? "▾ Run output" : "▸ Run output";
        AutomationProperties.SetItemStatus(SimulationOutputToggle, simulationOutputExpanded ? "Expanded" : "Collapsed");
        TransitionPanel(SimulationOutputHost, simulationOutputExpanded, 0, 8);
    }

    private void ChangeCameraZoom(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || !int.TryParse(tag, out int adjustment)) return;
        cameraZoomStep = adjustment == 0 ? 0 : Math.Clamp(cameraZoomStep + adjustment, 0, 8);
        double scale = 1 + .25 * cameraZoomStep;
        StudioMotion.Move(cameraZoom, ScaleTransform.ScaleXProperty, scale, StudioMotion.ControlMs);
        StudioMotion.Move(cameraZoom, ScaleTransform.ScaleYProperty, scale, StudioMotion.ControlMs);
        CameraZoomLevel.Content = $"{scale:P0}";
    }
}
