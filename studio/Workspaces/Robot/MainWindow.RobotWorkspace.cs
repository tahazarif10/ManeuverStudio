using System.IO;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows;
using System.Windows.Automation;

namespace ManeuverStudio;

public partial class MainWindow
{
    private bool robotComposition;
    private GridLength previousRobotSidebarWidth;
    private GridLength previousRobotPropertiesWidth;

    private void DisplayRobotComposition(bool show)
    {
        if (robotComposition == show) return;
        if (show)
        {
            previousRobotSidebarWidth = InspectorColumn.Width;
            previousRobotPropertiesWidth = ScenePropertiesColumn.Width;
        }

        robotComposition = show;
        BindRobotNavigation(show);
        if (!show) navigation.Editor?.Close();
        ContinueTello.Visibility = show && TelloCatalogActive ? Visibility.Visible : Visibility.Collapsed;
        InspectorTabs.Visibility = LegacyViewportHeader.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        RobotViewportHeader.Visibility = RobotViewportFooter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ViewportCard.Padding = show ? new Thickness(0) : new Thickness(11);
        InspectorPanel.Padding = show ? new Thickness(0) : new Thickness(12);
        InspectorMenu.Header = show ? "Robot overview" : "Inspector and mission editor";
        AutomationProperties.SetName(Overview, show ? "Robot preview" : "Simulation view");
        ScenePropertiesColumn.MinWidth = show ? 290 : 248;
        UpdateWorkspaceNavigationLayout();
        UpdateWorkspaceWidths();

        if (show)
        {
            WorkspaceTabIndicator.Visibility = Visibility.Collapsed;
            ScenePropertiesColumn.Width = new GridLength(TelloCatalogActive ? 324 : 356);
            ShowRobotSummary(true);
        }
        else
        {
            RobotSummary.Visibility = Visibility.Collapsed;
            InspectorMenu.IsChecked = inspectorShown;
            InspectorPanel.Visibility = inspectorShown ? Visibility.Visible : Visibility.Collapsed;
            InspectorSplitter.IsEnabled = inspectorShown;
            InspectorColumn.MinWidth = inspectorShown ? 224 : 0;
            InspectorColumn.Width = previousRobotSidebarWidth;
            InspectorGap.Width = new GridLength(12);
            ScenePropertiesColumn.Width = previousRobotPropertiesWidth;
        }
    }

    private void ShowRobotSummary(bool show)
    {
        bool catalog = show && TelloCatalogActive;
        TelloRobotCatalog.Visibility = catalog ? Visibility.Visible : Visibility.Collapsed;
        RobotSummary.Visibility = show && !catalog ? Visibility.Visible : Visibility.Collapsed;
        InspectorPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        InspectorMenu.IsChecked = show;
        InspectorSplitter.IsEnabled = show;
        InspectorColumn.MinWidth = show ? 216 : 0;
        InspectorColumn.Width = new GridLength(show ? (catalog ? 236 : 246) : 0);
        if (catalog) TelloProjectHeading.Text = projectFile is null ? "Tello assembly" :
            Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(projectFile));
        InspectorGap.Width = new GridLength(show ? 4 : 0);
    }

    private static string CameraRoleLabel(string role) => role switch
    {
        "downward" => "Downward camera",
        "forward" => "Forward camera",
        _ => role,
    };

    private string? SelectedCameraRole => (CameraChoice.SelectedItem as ComboBoxItem)?.Tag as string;

    private void DisplayRobotModel(StudioRobotModel model)
    {
        if (robotModel?.ModelId != model.ModelId)
        {
            navigation.SelectRobot(model.ModelId);
            SetProjectTelloConfiguration(null);
        }
        robotModel = model;
        UpdateExecutionControls();
        DropoutEnabled.IsEnabled = model.CameraRoles.Contains("downward");
        RobotModelName.Text = model.DisplayName;
        RobotProfileLabel.Text = model.Experimental ? "Experimental · estimated flight dynamics" : "Built-in robot";
        RobotDimensions.Visibility = model.DimensionsMm is { Length: 3 } ? Visibility.Visible : Visibility.Collapsed;
        RobotDimensions.Text = model.DimensionsMm is { Length: 3 } size
            ? $"Published size · {size[0]:0.#} × {size[1]:0.#} × {size[2]:0.#} mm" : "";
        RobotMotorDimensionsTitle.Text = model.Experimental ? "Estimated motor dimensions" : "Motor dimensions";
        MassOverrideControls.Visibility = model.BuiltInBatteryMassKg is null ? Visibility.Visible : Visibility.Collapsed;
        defaultTotalMassKg = previewMassKg = null;
        downwardPreview = forwardPreview = null;
        CameraChoice.ItemsSource = model.CameraRoles.Where(role => role is "downward" or "forward")
            .Select(role => new ComboBoxItem { Tag = role, Content = CameraRoleLabel(role) }).ToArray();
        CameraChoice.SelectedIndex = CameraChoice.Items.Count == 0 ? -1 : 0;
        CameraChoice.IsEnabled = CameraChoice.Items.Count > 1;
        ShowSelectedCamera();
    }

    private void DisplayRobotDetails(JsonElement details)
    {
        int motors = details.GetProperty("motor_count").GetInt32();
        RobotMotors.Text = $"{motors} motors";
        if (details.GetProperty("model_id").GetString() != ActiveRobot.ModelId)
            throw new InvalidDataException("The preview returned a different robot model.");
        var cameras = details.GetProperty("cameras").EnumerateArray()
            .Select(camera => camera.GetString()).OfType<string>().Select(CameraRoleLabel).ToArray();
        var capability = cameras.Length == 0 ? "No onboard cameras" : string.Join(" · ", cameras);
        RobotCameras.Text = ActiveRobot.BuiltInSensors?.Contains("downward_range") == true
            ? $"{capability} · Downward ToF" : capability;
        bool useMillimetres = ActiveRobot.DimensionsMm is { Length: 3 };
        string unit = useMillimetres ? "mm" : "m";
        string Length(double metres) => useMillimetres ? $"{metres * 1000:0.0}" : $"{metres:0.000}";
        var wheelbase = details.GetProperty("wheelbase_m");
        RobotWheelbase.Text = wheelbase.ValueKind == JsonValueKind.Null
            ? "Unavailable" : $"{Length(wheelbase.GetDouble())} {unit}";
        var spacing = details.GetProperty("motor_spacing_xy_m");
        RobotMotorSpacing.Text = spacing.ValueKind == JsonValueKind.Null
            ? "Unavailable" : $"{Length(spacing[0].GetDouble())} × {Length(spacing[1].GetDouble())} {unit}";
    }
}
