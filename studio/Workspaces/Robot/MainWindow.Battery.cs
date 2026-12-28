using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ManeuverStudio;

internal sealed record BatteryCatalogItem(string ComponentId, string DefinitionRef, string DefinitionSha256,
    string Manufacturer, string Sku, string? DisplayName, JsonElement Specification)
{
    public override string ToString() => DisplayName ?? $"{Manufacturer} {Sku}";
}

public partial class MainWindow
{
    private StudioBatteryAttachment? pendingBattery;
    private BatteryCatalogItem? variantBase;

    private void SelectBattery(object sender, SelectionChangedEventArgs e)
    {
        CreateBatteryVariantButton.IsEnabled = BatteryChoice.SelectedItem is BatteryCatalogItem { DisplayName: null };
        DisplayBatteryAction();
        if (BatteryChoice.SelectedItem is not BatteryCatalogItem item)
        {
            BatterySpecification.Text = "";
            BatterySpecCard.Visibility = Visibility.Collapsed;
            return;
        }

        BatterySpecCard.Visibility = Visibility.Visible;
        var spec = item.Specification;
        var dimensions = spec.GetProperty("approximate_dimensions_lwh_m").EnumerateArray()
            .Select(value => value.GetDouble().ToString("G", CultureInfo.InvariantCulture));
        BatterySpecification.Text =
            (item.DisplayName is null ? "" : $"{item.DisplayName} (custom)\n") +
            $"{spec.GetProperty("chemistry").GetString()} · {spec.GetProperty("configuration").GetString()} · {spec.GetProperty("connector").GetString()}\n" +
            FormattableString.Invariant($"{spec.GetProperty("nominal_voltage_v").GetDouble():G} V · {spec.GetProperty("capacity_ah").GetDouble():G} Ah · {spec.GetProperty("advertised_discharge_c").GetDouble():G}C advertised\n") +
            FormattableString.Invariant($"Approx. {spec.GetProperty("approximate_mass_kg").GetDouble():G} kg · ") +
            $"{string.Join(" × ", dimensions)} m (L × W × H)";
    }

    private void CreateBatteryVariant(object sender, RoutedEventArgs e)
    {
        if (!CanEditHierarchy || BatteryChoice.SelectedItem is not BatteryCatalogItem { DisplayName: null } item)
            return;
        variantBase = item;
        VariantName.Text = $"{item.Sku} custom";
        var spec = item.Specification;
        var dimensions = spec.GetProperty("approximate_dimensions_lwh_m");
        VariantMass.Text = Format(spec.GetProperty("approximate_mass_kg"));
        VariantLength.Text = Format(dimensions[0]);
        VariantWidth.Text = Format(dimensions[1]);
        VariantHeight.Text = Format(dimensions[2]);
        VariantVoltage.Text = Format(spec.GetProperty("nominal_voltage_v"));
        VariantCapacity.Text = Format(spec.GetProperty("capacity_ah"));
        VariantDischarge.Text = Format(spec.GetProperty("advertised_discharge_c"));
        PropertyValidation.Visibility = Visibility.Collapsed;
        VariantValidation.Visibility = Visibility.Collapsed;
        VariantEditor.Visibility = Visibility.Visible;
        VariantName.Focus();
        VariantName.SelectAll();

        static string Format(JsonElement value) => value.GetDouble().ToString("R", CultureInfo.InvariantCulture);
    }

    private void CancelBatteryVariant(object sender, RoutedEventArgs e)
    {
        VariantEditor.Visibility = Visibility.Collapsed;
        PropertyValidation.Visibility = Visibility.Collapsed;
        variantBase = null;
    }

    private void SaveBatteryVariant(object sender, RoutedEventArgs e)
    {
        if (!CanEditHierarchy || variantBase is not { } source) return;
        if (!Number(VariantMass, out var mass) || !Number(VariantLength, out var length)
            || !Number(VariantWidth, out var width) || !Number(VariantHeight, out var height)
            || !Number(VariantVoltage, out var voltage) || !Number(VariantCapacity, out var capacity)
            || !Number(VariantDischarge, out var discharge))
        {
            ShowVariantError("Enter finite numeric values. Use a decimal point.");
            return;
        }
        BeginCourseChange();
        SendViewportCommand(new
        {
            command = "create_battery",
            variant = new
            {
                base_id = source.ComponentId,
                base_sha256 = source.DefinitionSha256,
                display_name = VariantName.Text.Trim(),
                specification = new
                {
                    approximate_mass_kg = mass,
                    approximate_dimensions_lwh_m = new[] { length, width, height },
                    nominal_voltage_v = voltage,
                    capacity_ah = capacity,
                    advertised_discharge_c = discharge,
                },
            },
        });

        static bool Number(TextBox field, out double value) =>
            double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private void ShowVariantError(string message)
    {
        VariantValidation.Text = message;
        VariantValidation.Visibility = Visibility.Visible;
        VariantValidation.BringIntoView();
    }

    private void DisplayBattery()
    {
        var battery = robotConfiguration?.Battery;
        RemoveBatteryButton.IsEnabled = battery is not null;
        var attached = BatteryChoice.Items.OfType<BatteryCatalogItem>()
            .FirstOrDefault(item => item.ComponentId == battery?.ComponentId);
        BatteryState.Text = battery is null ? "No battery attached" : $"Attached: {attached?.ToString() ?? battery.ComponentId}";
        if (battery is null)
        {
            DisplayBatteryAction();
            BatteryX.Clear();
            BatteryY.Clear();
            BatteryZ.Clear();
            return;
        }
        BatteryChoice.SelectedItem = attached;
        DisplayBatteryAction();
        BatteryX.Text = battery.X.ToString("R", CultureInfo.InvariantCulture);
        BatteryY.Text = battery.Y.ToString("R", CultureInfo.InvariantCulture);
        BatteryZ.Text = battery.Z.ToString("R", CultureInfo.InvariantCulture);
    }

    private void DisplayBatteryAction()
    {
        AttachBatteryButton.Content = robotConfiguration?.Battery is not { } battery ? "Attach battery"
            : (BatteryChoice.SelectedItem as BatteryCatalogItem)?.ComponentId == battery.ComponentId
                ? "Update mount" : "Replace battery";
    }

    private void AttachBattery(object sender, RoutedEventArgs e)
    {
        if (!quadrotorSelected || !CanEditHierarchy) return;
        if (robotConfiguration?.TotalMassKg is not null)
        {
            ShowPropertyError("Reset the total-mass override before attaching a battery.");
            return;
        }
        if (BatteryChoice.SelectedItem is not BatteryCatalogItem item)
        {
            ShowPropertyError("Select a battery from the catalog.");
            return;
        }
        if (!Position(BatteryX, out var x) || !Position(BatteryY, out var y) || !Position(BatteryZ, out var z))
        {
            ShowPropertyError("Enter finite X, Y and Z coordinates in metres. Use a decimal point.");
            return;
        }
        UpdateBattery(new(item.ComponentId, item.DefinitionRef, item.DefinitionSha256, x, y, z));

        static bool Position(TextBox field, out double value) =>
            double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
    }

    private void RemoveBattery(object sender, RoutedEventArgs e)
    {
        if (quadrotorSelected && CanEditHierarchy && robotConfiguration?.Battery is not null)
            UpdateBattery(null);
    }

    private void UpdateBattery(StudioBatteryAttachment? battery)
    {
        if (project is null) return;
        try
        {
            var definition = battery?.ResolveDefinition(project);
            pendingBattery = battery;
            BeginCourseChange();
            SendViewportCommand(new { command = "battery", definition, position_m = battery?.PositionM });
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ShowPropertyError(ex.Message);
        }
    }
}
