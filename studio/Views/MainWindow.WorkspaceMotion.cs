using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace ManeuverStudio;

public partial class MainWindow
{
    private GridLength inspectorWidth = new(3, GridUnitType.Star);
    private GridLength cameraDockHeight = new(3, GridUnitType.Star);
    private bool inspectorShown = true;
    private bool cameraShown = true;
    private bool workspaceSplitterDragging;
    private bool workspaceFrameHandoff;
    private int tabIndicatorVersion;
    private readonly Dictionary<FrameworkElement, int> panelTransitions = new();

    private void ToggleInspector(object sender, RoutedEventArgs e)
    {
        if (robotComposition)
            ShowRobotSummary(((MenuItem)sender).IsChecked);
        else if (!worldComposition)
            SetInspectorVisible(((MenuItem)sender).IsChecked);
        else if (compactWorld)
            ToggleCompactHierarchy(sender, e);
        else
        {
            bool show = ((MenuItem)sender).IsChecked;
            if (!show) RememberWorldSidebarWidth();
            InspectorPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            InspectorColumn.MinWidth = show ? 208 : 0;
            InspectorColumn.Width = new GridLength(show ? worldSidebarWidth : 0);
            InspectorGap.Width = new GridLength(show ? 4 : 0);
        }
    }

    private void SetInspectorVisible(bool show)
    {
        if (worldComposition || robotComposition || show == inspectorShown) return;
        InspectorMenu.IsChecked = show;
        inspectorShown = show;
        if (show)
        {
            InspectorColumn.MinWidth = 224;
            InspectorColumn.Width = inspectorWidth;
        }
        else inspectorWidth = InspectorColumn.Width;
        InspectorSplitter.IsEnabled = show;
        TransitionPanel(InspectorPanel, show, -10, 0, () =>
        {
            InspectorColumn.MinWidth = 0;
            InspectorColumn.Width = new GridLength(0);
        });
    }

    private void ToggleCameraDock(object sender, RoutedEventArgs e)
    {
        if (!simulationLayoutShown)
            DisplayCameraDock(CameraDockMenu.IsChecked);
        else if (!CameraDockMenu.IsChecked && cameraPip)
            PlaceSimulationCamera(false, animate: false);
        else
            UpdateSimulationRail();
    }

    private void DisplayCameraDock(bool show)
    {
        if (show == cameraShown) return;
        cameraShown = show;
        if (show)
        {
            CameraDockRow.MinHeight = 142;
            CameraDockRow.Height = cameraDockHeight;
            CameraDividerRow.Height = new GridLength(10);
        }
        else cameraDockHeight = CameraDockRow.Height;
        CameraDockSplitter.IsEnabled = show;
        TransitionPanel(CameraDock, show, 0, 10, () =>
        {
            CameraDockRow.MinHeight = 0;
            CameraDockRow.Height = new GridLength(0);
            CameraDividerRow.Height = new GridLength(0);
        });
    }

    private GridLength scenePropertiesWidth = new(310);
    private bool sceneLayoutShown;

    private void DisplaySceneLayout(bool show)
    {
        if (show == sceneLayoutShown) return;
        sceneLayoutShown = show;
        LegacyMissionTab.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        DisplayCameraDock(!show && CameraDockMenu.IsChecked);
        ScenePropertiesSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            ScenePropertiesGap.Width = new GridLength(4);
            ScenePropertiesColumn.MinWidth = 248;
            UpdateWorkspaceWidths();
            ScenePropertiesColumn.Width = scenePropertiesWidth;
        }
        else scenePropertiesWidth = ScenePropertiesColumn.Width;
        TransitionPanel(PropertiesDock, show, 10, 0, () =>
        {
            ScenePropertiesColumn.MinWidth = 0;
            ScenePropertiesColumn.Width = new GridLength(0);
            ScenePropertiesGap.Width = new GridLength(0);
        });
    }

    private async void TransitionPanel(FrameworkElement panel, bool show, double x, double y, Action? collapse = null)
    {
        int version = panelTransitions.GetValueOrDefault(panel) + 1;
        panelTransitions[panel] = version;
        bool opening = show && panel.Visibility != Visibility.Visible;
        x = Math.Clamp(x, -4, 4);
        y = Math.Clamp(y, -4, 4);
        if (panel.RenderTransform is not TranslateTransform slide || slide.IsFrozen)
        {
            slide = new TranslateTransform();
            panel.RenderTransform = slide;
        }
        if (opening)
        {
            panel.Opacity = 0;
            slide.X = x;
            slide.Y = y;
            panel.Visibility = Visibility.Visible;
        }
        panel.IsHitTestVisible = show;
        StudioMotion.Move(panel, OpacityProperty, show ? 1 : 0, StudioMotion.PanelMs);
        StudioMotion.Move(slide, TranslateTransform.XProperty, show ? 0 : x, StudioMotion.PanelMs);
        StudioMotion.Move(slide, TranslateTransform.YProperty, show ? 0 : y, StudioMotion.PanelMs);
        if (show) return;

        if (StudioMotion.Enabled) await Task.Delay(StudioMotion.PanelMs);
        if (panelTransitions[panel] != version) return;
        panel.Visibility = Visibility.Collapsed;
        collapse?.Invoke();
    }

    private void WorkspaceSplitterStarted(object sender, DragStartedEventArgs e) => workspaceSplitterDragging = true;

    private void WorkspaceSplitterCompleted(object sender, DragCompletedEventArgs e)
    {
        workspaceSplitterDragging = false;
        ScheduleOverviewResize(sender, e);
    }

    private void BeginWorkspaceFrameHandoff() => workspaceFrameHandoff = true;

    private void CompleteWorkspaceFrameHandoff()
    {
        if (!workspaceFrameHandoff) return;
        workspaceFrameHandoff = false;
        StudioMotion.Reveal(Overview, StudioMotion.WorkspaceMs);
    }

    private void WorkspaceTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.Source != sender) return;
        int version = ++tabIndicatorVersion;
        Dispatcher.InvokeAsync(() =>
        {
            if (version != tabIndicatorVersion) return;
            PlaceWorkspaceTabIndicator(true);
            if (InspectorTabs.SelectedContent is FrameworkElement content)
                StudioMotion.Reveal(content, StudioMotion.PanelMs);
        }, DispatcherPriority.Loaded);
    }

    private void PlaceWorkspaceTabIndicator(bool animate)
    {
        if (!InspectorTabs.IsLoaded || InspectorTabs.SelectedItem is not TabItem tab ||
            tab.ActualWidth <= 0 || !tab.IsVisible) return;
        var point = tab.TranslatePoint(new Point(0, tab.ActualHeight - 2), WorkspaceTabsHost);
        if (WorkspaceTabIndicator.RenderTransform is not TransformGroup group || group.IsFrozen)
        {
            group = new TransformGroup { Children = { new ScaleTransform(), new TranslateTransform() } };
            WorkspaceTabIndicator.RenderTransform = group;
        }
        bool previouslyVisible = WorkspaceTabIndicator.Visibility == Visibility.Visible;
        WorkspaceTabIndicator.Visibility = Visibility.Visible;
        int duration = animate && previouslyVisible ? StudioMotion.PanelMs : 0;
        var scale = (ScaleTransform)group.Children[0];
        var slide = (TranslateTransform)group.Children[1];
        StudioMotion.Move(scale, ScaleTransform.ScaleXProperty, tab.ActualWidth, duration);
        StudioMotion.Move(slide, TranslateTransform.XProperty, point.X, duration);
        StudioMotion.Move(slide, TranslateTransform.YProperty, point.Y, duration);
    }
}
