using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace ManeuverStudio;

public partial class MainWindow
{
    private bool worldComposition;
    private bool compactWorld;
    private bool compactHierarchyOpen;
    private bool compactLibrary;
    private bool libraryWasExpanded;
    private double worldSidebarWidth = 246;
    private GridLength previousSidebarWidth;
    private DispatcherOperation? selectionReprojection;
    private bool selectionUnobscured;

    private void DisplayWorldComposition(bool show)
    {
        if (worldComposition == show) return;
        if (show) previousSidebarWidth = InspectorColumn.Width;
        else RememberWorldSidebarWidth();
        worldComposition = show;
        WorldToolbar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        LegacyViewportHeader.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        ViewportCard.Padding = show ? new Thickness(0) : new Thickness(11);
        InspectorPanel.Padding = show ? new Thickness(0) : new Thickness(12);
        if (show)
        {
            SceneTab.Content = null;
            WorldSidebarHost.Content = SceneSidebarBody;
            InspectorTabs.Visibility = Visibility.Collapsed;
            WorldSidebarHost.Visibility = Visibility.Visible;
            WorkspaceTabIndicator.Visibility = Visibility.Collapsed;
            InspectorPanel.Visibility = Visibility.Visible;
            UpdateWorkspaceWidths();
            ArrangeWorldSidebar();
            return;
        }

        WorldSidebarHost.Content = null;
        SceneTab.Content = SceneSidebarBody;
        WorldSidebarHost.Visibility = Visibility.Collapsed;
        InspectorTabs.Visibility = Visibility.Visible;
        ResetSidebarPlacement();
        InspectorPanel.Visibility = inspectorShown ? Visibility.Visible : Visibility.Collapsed;
        InspectorColumn.MinWidth = inspectorShown ? 224 : 0;
        InspectorColumn.Width = previousSidebarWidth;
        InspectorGap.Width = new GridLength(12);
        ViewportColumn.MinWidth = 400;
        CompactHierarchyButton.Visibility = Visibility.Collapsed;
        InspectorSplitter.IsEnabled = inspectorShown;
        InspectorMenu.IsChecked = inspectorShown;
        compactHierarchyOpen = false;
        compactWorld = false;
        if (compactLibrary) LibraryShelf.IsExpanded = libraryWasExpanded;
        compactLibrary = false;
        UpdateWorkspaceWidths();
    }

    private void UpdateWorkspaceWidths()
    {
        ScenePropertiesColumn.MaxWidth = worldComposition
            ? Math.Max(248, ActualWidth - (compactWorld ? 536 : 782))
            : robotComposition ? Math.Max(300, ActualWidth - 650) : Math.Max(280, ActualWidth - 705);
        if (!worldComposition) return;

        bool collapseLibrary = ActualWidth < 1200;
        if (compactLibrary != collapseLibrary)
        {
            if (collapseLibrary) libraryWasExpanded = LibraryShelf.IsExpanded;
            LibraryShelf.IsExpanded = !collapseLibrary && libraryWasExpanded;
            compactLibrary = collapseLibrary;
        }

        bool useDrawer = ActualWidth < 1100;
        if (compactWorld == useDrawer) return;
        RememberWorldSidebarWidth();
        compactWorld = useDrawer;
        compactHierarchyOpen = false;
        ArrangeWorldSidebar();
        ScenePropertiesColumn.MaxWidth = Math.Max(248, ActualWidth - (compactWorld ? 536 : 782));
    }

    private void RememberWorldSidebarWidth()
    {
        if (worldComposition && !compactWorld && InspectorColumn.ActualWidth >= 208)
            worldSidebarWidth = InspectorColumn.ActualWidth;
    }

    private void ArrangeWorldSidebar()
    {
        ViewportColumn.MinWidth = 520;
        InspectorColumn.MinWidth = compactWorld ? 0 : 208;
        InspectorColumn.Width = new GridLength(compactWorld ? 0 : worldSidebarWidth);
        InspectorGap.Width = new GridLength(compactWorld ? 0 : 4);
        InspectorSplitter.Visibility = compactWorld ? Visibility.Collapsed : Visibility.Visible;
        InspectorSplitter.IsEnabled = !compactWorld;
        CompactHierarchyButton.Visibility = compactWorld ? Visibility.Visible : Visibility.Collapsed;
        if (compactWorld)
        {
            Grid.SetColumnSpan(InspectorPanel, 3);
            Panel.SetZIndex(InspectorPanel, 1);
            InspectorPanel.HorizontalAlignment = HorizontalAlignment.Left;
            InspectorPanel.Width = 246;
            // Leave the toolbar available to close the drawer and keep the remaining scene a drop target.
            InspectorPanel.Margin = new Thickness(0, 49, 0, 0);
        }
        else ResetSidebarPlacement();
        SetCompactHierarchyVisibility();
    }

    private void ResetSidebarPlacement()
    {
        Grid.SetColumnSpan(InspectorPanel, 1);
        Panel.SetZIndex(InspectorPanel, 0);
        InspectorPanel.ClearValue(WidthProperty);
        InspectorPanel.ClearValue(MarginProperty);
        InspectorPanel.HorizontalAlignment = HorizontalAlignment.Stretch;
        InspectorSplitter.Visibility = Visibility.Visible;
    }

    private void ToggleCompactHierarchy(object sender, RoutedEventArgs e)
    {
        compactHierarchyOpen = !compactHierarchyOpen;
        SetCompactHierarchyVisibility();
        if (compactHierarchyOpen) SceneObjects.Focus();
        else CompactHierarchyButton.Focus();
    }

    private void SetCompactHierarchyVisibility()
    {
        bool visible = !compactWorld || compactHierarchyOpen;
        InspectorPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        InspectorMenu.IsChecked = visible;
        AutomationProperties.SetItemStatus(CompactHierarchyButton, visible ? "Expanded" : "Collapsed");
    }

    private void ScheduleSelectionReprojection(object sender, SizeChangedEventArgs e)
    {
        if (selectionReprojection is not null || (!TelloCatalogActive && (!worldComposition || selectedViewportItem is null))) return;
        // A frame can change the image constraints before WPF arranges the image at its final size.
        selectionReprojection = Dispatcher.InvokeAsync(() =>
        {
            selectionReprojection = null;
            if (TelloCatalogActive) UpdateTelloComponentMarker();
            else if (worldComposition) UpdateSelectionOverlay(selectedViewportItem, selectionUnobscured);
        }, DispatcherPriority.Loaded);
    }

    private void UpdateSelectionOverlay(CourseObject? item, bool unobscured = true)
    {
        selectionUnobscured = unobscured;
        var points = ProjectOutline(item);
        SelectedOutline.Points = points;
        ViewportSelectionLabel.Visibility = Visibility.Collapsed;
        if (activeWorkspace != Workspace.World || item is null || !unobscured || points.Count != 4) return;

        var anchor = new Point((points[2].X + points[3].X) / 2, Math.Min(points[2].Y, points[3].Y));
        if (!double.IsFinite(anchor.X) || !double.IsFinite(anchor.Y)) return;
        var bounds = new Rect(PlacementOverlay.RenderSize);
        if (!bounds.Contains(anchor)) return;

        ViewportSelectionLabel.Visibility = Visibility.Visible;
        ViewportSelectionLabel.Measure(new Size(bounds.Width, bounds.Height));
        var size = ViewportSelectionLabel.DesiredSize;
        Canvas.SetLeft(ViewportSelectionLabel, Math.Clamp(anchor.X - size.Width / 2, 0, Math.Max(0, bounds.Width - size.Width)));
        Canvas.SetTop(ViewportSelectionLabel, Math.Clamp(anchor.Y - size.Height - 8, 0, Math.Max(0, bounds.Height - size.Height)));
    }
}
