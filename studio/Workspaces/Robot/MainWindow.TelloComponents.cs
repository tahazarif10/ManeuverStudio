using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace ManeuverStudio;

public partial class MainWindow
{
    private sealed record CatalogPart(string Id, string Name, string Category, string Status, string Reason, string Type,
        string[][] Details);
    private sealed record CatalogSlot(string Id, string? Installed, string? StockProfile);
    private sealed record ModuleVisual(string Shape, double[] CenterM, double[] HalfSizeM, string Color);
    private sealed record ExperimentalAnchor(string Name, double[] SurfaceM, int Axis = 2)
    {
        public override string ToString() => Name;
    }
    private sealed record LocalModule(string Id, string Name, string Manufacturer, string Type,
        double DepthM, int[] RatesHz, string[][] Details, ModuleVisual[] Visual, double[]? ViewSlope);

    private sealed record CatalogSelection(string Id, string Label, CatalogPart? Part = null, CatalogSlot? Slot = null,
        LocalModule? Module = null, SensorMount? Mount = null)
    {
        public string? ModuleId => Module?.Id;
        public string DisplayName => Module is { } module ? module.Name : Label;
        public string Type => Module?.Type ?? Part?.Type ?? "";
        public string Group => TelloTaxonomy.ParentLabel(Type) switch
        {
            "Vision & Cameras" => "Cameras",
            "Distance & Proximity" => "Distance",
            "Motion & Orientation" => "Motion",
            "Power systems" => "Power",
            var category => category,
        };
        public string CategoryPath => TelloTaxonomy.PathLabel(Type);
        public string Manufacturer => Module?.Manufacturer ?? Part?.Details.FirstOrDefault(row => row[0] == "Manufacturer")?[1] ?? "";
        public bool IsStock => Module is null && Slot?.Installed is null;
        public bool IsExperimental => Module is not null;
        public string HardwareCompatibility => Module is not null ? "Unknown for physical Tello" : MainWindow.Label(Part!.Status);
        public string SimulationSupport => Module is not null ? "Simulated · Creative only" : "Stock assembly";
        public string Caption => Mount is { } mount ? $"Experimental · {mount.SensorId}"
            : IsStock ? $"{Manufacturer} · stock" : $"{Manufacturer} · installed";
        public string? Photo => ModuleId == SensorMount.CameraId
            ? "pack://application:,,,/Assets/RobotCatalog/camera-module-3-standard.jpg" : null;
        public Visibility PhotoVisibility => Photo is null ? Visibility.Collapsed : Visibility.Visible;
        public string? PhotoSource => ModuleId switch
        {
            SensorMount.CameraId => "https://www.raspberrypi.com/documentation/accessories/camera-module-3.html#variants",
            SensorMount.Id => "https://www.pololu.com/product/3415/pictures",
            _ => null,
        };
        public string PhotoCredit => ModuleId == SensorMount.CameraId
            ? "Raspberry Pi Ltd · CC BY-SA 4.0 · cropped photo"
            : "Manufacturer photo page";
        public override string ToString() => Label;
    }

    private sealed record ComponentPreview(CatalogPart[] Catalog, CatalogSlot[] Slots, Dictionary<string, double[]> Anchors,
        StudioTelloConfiguration Configuration, double MassKg, double[] CenterM, double[] Inertia,
        double[] BodyOrigin, double[][] BodyAxes, LocalModule[] Modules, ExperimentalAnchor[] ExperimentalAnchors,
        double[] ShellCenterM, double[] ShellHalfM);

    private ComponentPreview? componentPreview;
    private StudioTelloConfiguration? telloConfiguration;
    private readonly Dictionary<string, StudioTelloConfiguration> telloModeDrafts = new();
    private string? savedTelloConfigurationKey;

    private string? TelloConfigurationKey()
    {
        if (robotModel?.ModelId != StudioTelloConfiguration.Tello) return null;
        var config = telloConfiguration ?? StudioTelloConfiguration.Stock();
        return JsonSerializer.Serialize(config with { ExperimentalAttachments = config.ExperimentalAttachments ?? [] },
                                        StudioProject.JsonOptions);
    }

    private void SetProjectTelloConfiguration(StudioTelloConfiguration? configuration, PlanarMirror? accessory=null)
    {
        mirror = accessory;
        mirrorUndo.Clear();
        mirrorRedo.Clear();
        MirrorInspector.IsExpanded = false;
        telloConfiguration = configuration;
        telloConfigurationFile = null;
        telloModeDrafts.Clear();
    }
    private string? telloConfigurationFile;
    private string? requestedComponentFile;
    private string? componentRequest;
    private string? requestedSensorSelection;
    private bool renderingTelloCatalog;

    private bool TelloCatalogActive => activeWorkspace == Workspace.Robot && robotModel?.ModelId == "ryze_tello";

    private void AddTelloConfigurationArguments(System.Diagnostics.ProcessStartInfo start)
    {
        if (robotModel?.ModelId != "ryze_tello" || telloConfiguration is null) return;
        start.ArgumentList.Add("--component-configuration-json");
        start.ArgumentList.Add(JsonSerializer.Serialize(telloConfiguration, StudioProject.JsonOptions));
    }

    private void HideTelloCatalog()
    {
        TelloCatalogPanel.Visibility = TelloInertialSummary.Visibility = TelloComponentOverlay.Visibility = Visibility.Collapsed;
        TelloRobotCatalog.Visibility = TelloBrowser.Visibility = Visibility.Collapsed;
        ClearTelloDraft();
        componentPreview = null;
        componentRequest = null;
        requestedComponentFile = null;
        requestedSensorSelection = null;
    }

    private void ReadTelloComponents(JsonElement frame)
    {
        if (!TelloCatalogActive) return;
        bool reply = frame.TryGetProperty("command", out var command) && command.GetString() == "component_configuration";
        if (reply && frame.TryGetProperty("notice", out var notice))
        {
            componentRequest = null;
            requestedComponentFile = null;
            requestedSensorSelection = null;
            ComponentMessage(notice.GetString());
            if (telloDraft is not null)
            {
                TelloDraftValidation.Text = notice.GetString();
                ApplyTelloDraft.IsEnabled = false;
            }
            ShowTelloSelection();
            return;
        }
        if (!frame.TryGetProperty("tello_components", out var data)) return;
        componentPreview = data.Deserialize<ComponentPreview>(StudioProject.JsonOptions)
            ?? throw new InvalidDataException("No Tello component preview was returned.");
        telloConfiguration = componentPreview.Configuration;
        if (MirrorInspector.IsExpanded) EditMirror();
        telloModeDrafts[telloConfiguration.Mode] = telloConfiguration;
        if (reply)
        {
            telloConfigurationFile = componentRequest == "open" ? requestedComponentFile : null;
            if (componentRequest == "module")
            {
                PlayTelloMountFeedback(telloDraft);
                ClearTelloDraft();
            }
            var message = componentRequest switch
            {
                "open" => "Configuration opened.",
                "reset" => "Stock configuration restored.",
                "mode" => telloConfiguration.Mode == "creative" ? "Creative mode is experimental." : "Realistic mode restored.",
                "module" => "Sensor mount applied.",
                "remove_module" => "Sensor module removed.",
                _ => "Mounting updated."
            };
            ComponentMessage(message);
            Status.Text = message;
        }
        else ComponentMessage(null);
        componentRequest = null;
        requestedComponentFile = null;

        var old = TelloCatalogChoice.SelectedItem as CatalogSelection;
        var wanted = requestedSensorSelection ?? old?.Id ?? "ryze-tello-forward-camera";

        requestedSensorSelection = null;
        telloEntries = componentPreview.Catalog.Where(part => part.Category == "stock"
                && !componentPreview.Slots.Any(slot => slot.StockProfile == part.Id))
            .Select(part => new CatalogSelection(part.Id, part.Name, Part: part))
            .Concat(InstalledSlotSelections(componentPreview))
            .Concat(ModuleSelections(telloConfiguration, componentPreview.Modules))
            .OrderBy(entry => TelloTaxonomy.Order(entry.Type))
            .ToArray();
        RebuildTelloCatalog(wanted);
        TelloRobotCatalog.Visibility = Visibility.Visible;
        RobotSummary.Visibility = Visibility.Collapsed;
        TelloCatalogPanel.Visibility = TelloInertialSummary.Visibility = Visibility.Visible;
        TelloCenter.Text = string.Join(", ", componentPreview.CenterM.Select(m => $"{m * 1000:0.00}")) + " mm";
        TelloInertia.Text = string.Join(", ", componentPreview.Inertia.Select(i => $"{i:0.00000000}")) + " kg·m²";
        EffectiveMass.Text = $"{componentPreview.MassKg:0.000###} kg";
        TelloInspectorMass.Text = $"{componentPreview.MassKg * 1000:0.0##} g";
        MassSource.Text = TelloMassSource(telloConfiguration);
        ShowTelloSelection();
        UpdateWorkspaceState();
    }

    private static string TelloMassSource(StudioTelloConfiguration config) => config.Mode == "creative"
        ? "Creative · experimental" : config.HasAttachments ? "Configured preview" : "Includes stock battery";

    private void TelloModeSelection(object sender, SelectionChangedEventArgs e)
    {
        if (renderingTelloCatalog || telloConfiguration is not { } config || componentRequest is not null ||
            TelloModeChoice.SelectedItem is not ComboBoxItem { Tag: string mode } || mode == config.Mode) return;
        ClearTelloDraft();
        SendComponentConfiguration(telloModeDrafts.GetValueOrDefault(mode) ?? StudioTelloConfiguration.Stock(mode), "mode");
    }

    private static string Label(string id)
    {
        var words = id.Replace("_", " ").Replace("-", " ");
        return char.ToUpperInvariant(words[0]) + words[1..];
    }

    private static string SpecificationLabel(string field) => field switch
    {
        "field_of_view_deg" => "Field of view (°)",
        "nominal_voltage_v" => "Nominal voltage (V)",
        "capacity_ah" => "Capacity (Ah)",
        "energy_wh" => "Energy (Wh)",
        "max_charging_power_w" => "Max charging power (W)",
        "video_frame_rate_fps" => "Video frame rate (FPS)",
        _ => Label(field),
    };

    private void TelloCatalogSelection(object sender, SelectionChangedEventArgs e)
    {
        if (renderingTelloCatalog) return;
        ClearTelloDraft();
        ShowTelloSelection();
        AnimateTelloInspector();
        if (TelloCatalogChoice.SelectedItem is CatalogSelection selected)
            _ = FocusTelloComponent(selected, onlyIfHidden: true);
    }

    private void ShowTelloSelection()
    {
        if (componentPreview is null) return;
        bool ready = componentRequest is null && coursePreview is not null && !closingEditor;
        TelloConfigurationName.Text = telloConfigurationFile is not null ? Path.GetFileName(telloConfigurationFile)
            : telloConfiguration?.HasAttachments == true ? "Configured assembly" : "Stock assembly";
        renderingTelloCatalog = true;
        TelloModeChoice.SelectedIndex = telloConfiguration?.Mode == "creative" ? 1 : 0;
        renderingTelloCatalog = false;
        TelloModeChoice.IsEnabled = ready;
        OpenTelloConfiguration.IsEnabled = SaveTelloConfiguration.IsEnabled = ready;
        ResetTelloConfiguration.IsEnabled = ready &&
            (telloConfigurationFile is not null || telloConfiguration?.HasAttachments == true);
        bool selected = TelloCatalogChoice.SelectedItem is CatalogSelection;
        TelloNoSelection.Visibility = selected ? Visibility.Collapsed : Visibility.Visible;
        TelloInspectorDetail.Visibility = selected && draftModule is null ? Visibility.Visible : Visibility.Collapsed;
        if (TelloCatalogChoice.SelectedItem is not CatalogSelection selection)
        {
            TofModuleCommands.Visibility = Visibility.Collapsed;
            UpdateTelloComponentMarker();
            return;
        }
        TelloFocusSelection.IsEnabled = componentPreview.Anchors.ContainsKey(selection.Mount?.SensorId ?? selection.Id);
        TelloPhotoSource.Visibility = selection.PhotoSource is not null ? Visibility.Visible : Visibility.Collapsed;
        TelloPhotoSource.ToolTip = selection.PhotoCredit;
        TelloSpecificationGroup.Visibility = selection.Part is not null || selection.Module is not null
            ? Visibility.Visible : Visibility.Collapsed;
        bool creative = telloConfiguration?.Mode == "creative";
        bool moduleSelected = creative && selection.ModuleId is not null;
        TofModuleCommands.Visibility = moduleSelected && draftModule is null ? Visibility.Visible : Visibility.Collapsed;
        var mount = selection.Mount;
        MountTofButton.IsEnabled = ready && moduleSelected;
        RemoveTofButton.IsEnabled = ready && moduleSelected;
        RestoreTelloSlot.Visibility = selection.Slot?.Installed is not null ? Visibility.Visible : Visibility.Collapsed;
        RestoreTelloSlot.IsEnabled = ready;
        TelloCatalogTitle.Text = selection.DisplayName;
        TelloInspectorPhoto.Source = GetTelloProductPhoto(selection);
        TelloInspectorPhoto.Visibility = selection.PhotoVisibility;
        TelloInspectorPhoto.ToolTip = selection.PhotoCredit;
        if (mount is not null)
        {
            TelloCatalogProperties.ItemsSource = new Dictionary<string, string>
            {
                ["Mount"] = "Experimental",
                ["Sensor ID"] = mount.SensorId,
                ["Direction"] = TelloDirectionText(TelloAim(mount)),
                ["Sampling"] = $"{mount.SampleRateHz} Hz",
            };
            TelloSpecDetails.Text = "Physical compatibility: unknown\n"
                + "Position (body XYZ): " + string.Join(", ", mount.PositionM.Select(m => $"{m * 1000:0.###}")) + " mm\n"
                + FormatComponentDetails(selection.Module!.Details);
        }
        else if (selection.Part is { } part)
        {
            TelloCatalogProperties.ItemsSource = new Dictionary<string, string>
            {
                ["Assembly"] = selection.IsStock ? "Stock" : "Mounted accessory",
                ["Compatibility"] = Label(part.Status),
                ["Location"] = TelloFocusSelection.IsEnabled ? "Modeled estimate" : "Undocumented",
            };
            TelloSpecDetails.Text = part.Reason + "\n" + FormatComponentDetails(part.Details);
        }
        UpdateTelloComponentMarker();
    }

    private void ComponentMessage(string? text)
    {
        TelloConfigurationStatus.Text = text ?? "";
        TelloConfigurationStatus.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SendComponentConfiguration(object configuration, string request, string? file = null, SensorMount? placement = null)
    {
        if (!TelloCatalogActive || coursePreview is null || closingEditor || componentRequest is not null) return;
        componentRequest = request;
        requestedComponentFile = file;
        ComponentMessage("Checking configuration…");
        var data = JsonSerializer.SerializeToElement(configuration, StudioProject.JsonOptions);
        var mount = placement is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(placement, StudioProject.JsonOptions);
        SendViewportCommand(new { command = "component_configuration", configuration = data, placement = mount,
            validate_assembly = request == "open" });
        ShowTelloSelection();
    }

    private void OpenComponentFile(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { InitialDirectory = SavedTelloFolder(), Filter = "Tello component configuration (*.tello.json)|*.tello.json|JSON files (*.json)|*.json" };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            using var stream = File.OpenRead(picker.FileName);
            if (stream.Length > 64 * 1024) throw new InvalidDataException("The component configuration is too large.");
            using var file = JsonDocument.Parse(stream);
            SendComponentConfiguration(file.RootElement.Clone(), "open", picker.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ComponentMessage(ex.Message);
        }
    }

    private void SaveComponentFile(object sender, RoutedEventArgs e)
    {
        if (telloConfiguration is not { } config) return;
        var picker = new SaveFileDialog { InitialDirectory = SavedTelloFolder(), Filter = "Tello component configuration (*.tello.json)|*.tello.json",
            DefaultExt = ".tello.json", FileName = telloConfigurationFile is null ? "Tello configuration" : Path.GetFileName(telloConfigurationFile) };
        if (picker.ShowDialog(this) != true) return;
        string temporary = picker.FileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(config, StudioProject.JsonOptions));
            File.Move(temporary, picker.FileName, overwrite: true);
            telloConfigurationFile = picker.FileName;
            ComponentMessage("Configuration saved.");
            ShowTelloSelection();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temporary); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            ComponentMessage(ex.Message);
        }
    }

    private static string SavedTelloFolder()
    {
        var folder = Path.Combine(StudioWorkspace.StateDirectory, "components", "robot-configurations");
        try { Directory.CreateDirectory(folder); return folder; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    private void ResetComponentFile(object sender, RoutedEventArgs e) =>
        SendComponentConfiguration(StudioTelloConfiguration.Stock(telloConfiguration?.Mode ?? "realistic"), "reset");

    private void RestoreComponentSlot(object sender, RoutedEventArgs e)
    {
        if (telloConfiguration is { } config && TelloCatalogChoice.SelectedItem is CatalogSelection { Slot: { } slot })
            SendComponentConfiguration(config with
            {
                Installations = config.Installations.Where(item => item.SlotId != slot.Id).ToArray(),
            }, "restore");
    }

    private static string SensorSelectionKey(string id) => $"sensor:{id}";

    private static IEnumerable<CatalogSelection> InstalledSlotSelections(ComponentPreview preview)
    {
        foreach (var slot in preview.Slots)
        {
            var id = slot.Installed ?? slot.StockProfile;
            if (preview.Catalog.FirstOrDefault(part => part.Id == id) is { } part)
                yield return new CatalogSelection(slot.Id, $"{part.Name} · {Label(slot.Id)}", Part: part, Slot: slot);
        }
    }

    private static IEnumerable<CatalogSelection> ModuleSelections(StudioTelloConfiguration config, LocalModule[] modules)
    {
        foreach (var item in config.ExperimentalAttachments ?? [])
        {
            var mount = item.Deserialize<SensorMount>(StudioProject.JsonOptions)!;
            var module = modules.First(profile => profile.Id == mount.ModuleId);
            yield return new CatalogSelection(SensorSelectionKey(mount.SensorId), module.Name, Module: module, Mount: mount);
        }
    }

    private static string SensorId(JsonElement item) =>
        item.TryGetProperty("sensor_id", out var id) ? id.GetString()! : item.GetProperty("module_id").GetString()!;

    private void MountTofModule(object sender, RoutedEventArgs e)
    {
        if (telloConfiguration is not { Mode: "creative" } || componentRequest is not null
            || TelloCatalogChoice.SelectedItem is not CatalogSelection { ModuleId: { } moduleId } choice) return;
        OpenTelloDraft(moduleId, choice.Mount);
    }

    private void RemoveTofModule(object sender, RoutedEventArgs e)
    {
        if (telloConfiguration is not { Mode: "creative" } config || componentRequest is not null
            || TelloCatalogChoice.SelectedItem is not CatalogSelection { Mount: { } mount }) return;
        PlayTelloMountFeedback(mount, removing: true);
        requestedSensorSelection = mount.ModuleId == SensorMount.CameraId ? "new-camera-mount" : "new-tof-mount";
        SendComponentConfiguration(config with
        {
            ExperimentalAttachments = (config.ExperimentalAttachments ?? [])
                .Where(item => SensorId(item) != mount.SensorId).ToArray(),
        }, "remove_module");
    }

    private void UpdateTelloComponentMarker() => RefreshTelloMountOverlay();
}
