using System.Windows.Media;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace ManeuverStudio;

public sealed class PropertyGroup : Expander
{
    private int transition;
    public PropertyGroup() => SetResourceReference(StyleProperty, "PropertyPanelGroup");

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PropertyGroupBody") is FrameworkElement body)
            body.Visibility = IsExpanded ? Visibility.Visible : Visibility.Collapsed;
    }

    protected override void OnExpanded()
    {
        base.OnExpanded();
        UpdateBody();
    }

    protected override void OnCollapsed()
    {
        base.OnCollapsed();
        UpdateBody();
    }

    private async void UpdateBody()
    {
        if (GetTemplateChild("PropertyGroupBody") is not FrameworkElement body) return;
        int version = ++transition;
        body.IsHitTestVisible = IsExpanded;
        if (IsExpanded && body.Visibility != Visibility.Visible)
        {
            body.Opacity = 0;
            body.Visibility = Visibility.Visible;
        }
        StudioMotion.Move(body, OpacityProperty, IsExpanded ? 1 : 0, StudioMotion.PanelMs);
        if (!IsExpanded)
        {
            if (StudioMotion.Enabled) await Task.Delay(StudioMotion.PanelMs);
            if (transition == version) body.Visibility = Visibility.Collapsed;
        }
    }
}

public sealed class PropertyScrub : Label
{
    private Point anchor;
    private double value;
    private double movedBy;
    private bool dragging;
    public PropertyScrub()
    {
        SetResourceReference(StyleProperty, "PropertyScrubHandle");
        Focusable = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Window.GetWindow(this) is not MainWindow window || Tag is not string key ||
            !window.TryStartPropertyScrub(key, out value) || !CaptureMouse()) return;
        anchor = e.GetPosition(window);
        movedBy = 0;
        dragging = true;
        Focus();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!dragging || Window.GetWindow(this) is not MainWindow window || Tag is not string key) return;
        var current = e.GetPosition(window);
        double speed = key == "Yaw" ? .25 : .01;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) speed *= .1;
        movedBy += (current.X - anchor.X) * speed;
        anchor = current;
        window.PreviewPropertyScrub(key, value + movedBy);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!dragging || Window.GetWindow(this) is not MainWindow window || Tag is not string key) return;
        dragging = false;
        ReleaseMouseCapture();
        if (movedBy != 0) window.CommitPropertyScrub();
        else window.CancelPropertyScrub(key, value);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        Cancel();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (dragging && e.Key == Key.Escape)
        {
            Cancel();
            ReleaseMouseCapture();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void Cancel()
    {
        if (!dragging) return;
        dragging = false;
        if (Window.GetWindow(this) is MainWindow window && Tag is string key)
            window.CancelPropertyScrub(key, value);
    }
}

public partial class MainWindow
{
    private int? scrubSelection;
    private string? scrubText;
    private double? defaultTotalMassKg;
    private double? previewMassKg;

    private TaskCompletionSource<bool>? departureApply;

    private async Task<bool> CanLeaveEditorAsync()
    {
        if (activeWorkspace != Workspace.World) return CanLeaveInspector();
        if (!CanLeaveInspector(confirmDraft: false)) return false;
        if (!GateDraftChanged() && PropertyValidation.Visibility != Visibility.Visible) return true;

        var choice = PromptWorldDraft();
        if (choice == MessageBoxResult.Cancel) return false;
        if (choice == MessageBoxResult.No)
        {
            InspectPart(selectedViewportItem, changed: true, dimensions: null);
            return true;
        }

        if (!TryApplyTransform()) return false;
        if (!awaitingCourseEdit) return true;
        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        departureApply = applied;
        try { return await applied.Task; }
        finally { departureApply = null; }
    }

    private MessageBoxResult PromptWorldDraft()
    {
        var dialog = new Window
        {
            Owner = this, Title = "Unapplied World changes", SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, FontFamily = FontFamily, FontSize = FontSize
        };
        dialog.SetResourceReference(BackgroundProperty, "Panel");
        dialog.SetResourceReference(ForegroundProperty, "Text");
        var panel = new StackPanel { Width = 380, Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock
        {
            Text = "Apply the property changes before leaving World?", TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 16)
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(actions);
        dialog.Content = panel;
        var choice = MessageBoxResult.Cancel;
        Add("Apply", MessageBoxResult.Yes).SetResourceReference(StyleProperty, "PrimaryButton");
        Add("Discard", MessageBoxResult.No);
        var cancel = Add("Cancel", MessageBoxResult.Cancel);
        cancel.IsCancel = cancel.IsDefault = true;
        dialog.Loaded += (_, _) => cancel.Focus();
        dialog.ShowDialog();
        return choice;

        Button Add(string label, MessageBoxResult result)
        {
            var button = new Button { Content = label, Margin = new Thickness(6, 0, 0, 0) };
            button.Click += (_, _) =>
            {
                choice = result;
                dialog.DialogResult = result != MessageBoxResult.Cancel;
            };
            actions.Children.Add(button);
            return button;
        }
    }

    private bool ConfirmPropertyDraft()
    {
        bool robot = activeWorkspace == Workspace.Robot;
        bool variant = robot && VariantEditor.Visibility == Visibility.Visible;
        string mass = robotConfiguration?.TotalMassKg?.ToString("R", CultureInfo.InvariantCulture) ?? DefaultMassText;
        var battery = robotConfiguration?.Battery;
        bool batteryMount = battery is null
            ? new[] { BatteryX, BatteryY, BatteryZ }.Any(field => field.Text.Trim().Length != 0)
            : new[] { (BatteryX, battery.X), (BatteryY, battery.Y), (BatteryZ, battery.Z) }
                .Any(pair => pair.Item1.Text != pair.Item2.ToString("R", CultureInfo.InvariantCulture));
        bool changed = robot ? RobotMass.Text != mass || batteryMount || variant : GateDraftChanged();
        if (!changed && PropertyValidation.Visibility != Visibility.Visible) return true;
        if (MessageBox.Show(this,
                "Discard the unapplied property edits? Choose No to keep editing. Applied changes are kept.",
                "Unapplied property edits", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                MessageBoxResult.No) != MessageBoxResult.Yes) return false;

        if (robot)
        {
            CancelBatteryVariant(this, new RoutedEventArgs());
            if (battery is null)
            {
                BatteryX.Clear();
                BatteryY.Clear();
                BatteryZ.Clear();
            }
        }
        InspectPart(robot ? null : selectedViewportItem, changed: true, dimensions: null);
        return true;
    }

    private bool GateDraftChanged()
    {
        if (selectedViewportItem is not { } item) return false;
        static bool Differs(TextBox box, double value) =>
            !TryNumber(box, out var input) || input != value;
        if (Differs(PartX, item.X) || Differs(PartY, item.Y) || Differs(PartZ, item.Z) || Differs(PartYaw, item.YawDeg))
            return true;
        if (item.Kind != "gate") return false;
        var tag = item.AprilTag;
        return Differs(GateOpeningWidth, item.EffectiveOpeningWidthM)
            || Differs(GateOpeningHeight, item.EffectiveOpeningHeightM)
            || !string.Equals(GateFrameColor.Text.Trim(), item.FrameColor ?? "", StringComparison.OrdinalIgnoreCase)
            || (GateTagEnabled.IsChecked == true) != (tag is not null)
            || (GateTagEnabled.IsChecked == true &&
                (Differs(GateTagId, tag?.MarkerId ?? 0) || Differs(GateTagSize, tag?.SizeM ?? 0.25)
                 || GateTagMount.SelectedItem as string != (tag?.Mount ?? "top-center")));
    }

    private string DefaultMassText => defaultTotalMassKg?.ToString("G12", CultureInfo.InvariantCulture) ?? "";

    private void DisplayRobotMass()
    {
        var battery = robotConfiguration?.Battery;
        var manual = robotConfiguration?.TotalMassKg;
        var effective = manual ?? (battery is null ? defaultTotalMassKg : previewMassKg);
        EffectiveMass.Text = effective is double kg ? $"{kg:0.000###} kg" : "Loading…";
        var builtInBattery = robotModel?.BuiltInBatteryMassKg;
        MassSource.Text = builtInBattery is not null ? "Includes stock battery"
            : battery is not null ? "Model and mounted battery"
            : manual.HasValue ? "Manual override" : "Model default";
        ComponentSummary.Text = builtInBattery is double pack ? $"Stock battery · {pack * 1000:0.#} g"
            : battery is not null ? "Battery mounted" : "No battery mounted";
        MassMode.Text = battery is not null ? "Remove the battery to override mass."
            : manual.HasValue ? "Override applied" : "Using model default";
        RobotMass.Text = manual?.ToString("R", CultureInfo.InvariantCulture) ?? DefaultMassText;
        RobotDefaultMass.Text = defaultTotalMassKg is double model ? $"{model - (builtInBattery ?? 0):0.000###} kg" : "—";
        RobotBatteryMass.Text = builtInBattery is double kgBattery ? $"+{kgBattery:0.000###} kg"
            : battery is null ? "0 kg"
            : previewMassKg is double total && defaultTotalMassKg is double baseMass ? $"+{total - baseMass:0.000###} kg" : "—";
        if (TelloCatalogActive && componentPreview is { } preview)
        {
            EffectiveMass.Text = $"{preview.MassKg:0.000###} kg";
            MassSource.Text = TelloMassSource(preview.Configuration);
        }
        RobotMass.IsReadOnly = battery is not null;
        ApplyRobotMassButton.IsEnabled = battery is null;
        ResetRobotMassButton.IsEnabled = manual.HasValue;
    }

    private void ApplyRobotMass(object sender, RoutedEventArgs e)
    {
        if (!quadrotorSelected || coursePreview is null || closingEditor) return;
        if (robotConfiguration?.Battery is not null || awaitingCourseEdit)
        {
            ShowPropertyError("Remove the battery before applying a total-mass override.");
            return;
        }
        if (!double.TryParse(RobotMass.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var mass)
            || !StudioRobotConfiguration.IsValidMass(mass))
        {
            ShowPropertyError("Enter a finite mass greater than zero. Use a decimal point.");
            return;
        }
        if (robotConfiguration is not null || RobotMass.Text != DefaultMassText)
            robotConfiguration = new(mass);
        PropertyValidation.Visibility = Visibility.Collapsed;
        DisplayRobotMass();
        UpdateWorkspaceState();
    }

    private void ResetRobotMass(object sender, RoutedEventArgs e)
    {
        if (robotConfiguration?.TotalMassKg is null || closingEditor) return;
        robotConfiguration = null;
        PropertyValidation.Visibility = Visibility.Collapsed;
        DisplayRobotMass();
        UpdateWorkspaceState();
    }

    private void WirePropertyInputs()
    {
        RobotMass.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            ApplyRobotMass(RobotMass, e);
            e.Handled = true;
        };
        GateTagMount.ItemsSource = AprilTagAttachment.Mounts;
        GateOpeningWidth.TextChanged += (_, _) => UpdateOpeningDiagram();
        GateOpeningHeight.TextChanged += (_, _) => UpdateOpeningDiagram();
        GateFrameColor.TextChanged += (_, _) => UpdateGateSummaries();
        GateTagEnabled.Checked += (_, _) => UpdateGateSummaries();
        GateTagEnabled.Unchecked += (_, _) => UpdateGateSummaries();
        GateTagId.TextChanged += (_, _) => UpdateGateSummaries();
        UpdateGateSummaries();
        foreach (var field in new[] { PartX, PartY, PartZ, PartYaw, GateOpeningWidth, GateOpeningHeight,
                                     GateFrameColor, GateTagId, GateTagSize })
        {
            field.GotKeyboardFocus += (_, _) => StudioMotion.Reveal(field, StudioMotion.FocusMs);
            field.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                ApplyTransform(field, e);
                e.Handled = true;
            };
        }
    }

    private void InspectPart(CourseObject? item, bool changed, double[]? dimensions, bool tagChanged = false)
    {
        if (item is not null) quadrotorSelected = false;
        SyncHierarchySelection();
        RobotMassProperties.Visibility = quadrotorSelected && !TelloCatalogActive ? Visibility.Visible : Visibility.Collapsed;
        BatteryProperties.Visibility = robotModel?.BuiltInBatteryMassKg is null
            ? RobotMassProperties.Visibility : Visibility.Collapsed;
        CourseObjectProperties.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        PropertiesForm.IsEnabled = quadrotorSelected || item is not null;
        GateOpeningProperties.Visibility = item?.Kind == "gate" ? Visibility.Visible : Visibility.Collapsed;
        GateColorProperties.Visibility = GateOpeningProperties.Visibility;
        GateTagProperties.Visibility = GateOpeningProperties.Visibility;
        if (changed || tagChanged)
            DisplayGateTag(item?.AprilTag);
        ResetGateColorButton.IsEnabled = item?.FrameColor is not null;
        if (changed || !GateFrameColor.IsKeyboardFocused)
            GateFrameColor.Text = item?.FrameColor ?? "";
        if (quadrotorSelected)
        {
            PropertyObjectName.Text = robotModel?.DisplayName ?? "Robot";
            if (changed)
            {
                DisplayRobotMass();
                DisplayBattery();
                PropertyValidation.Visibility = Visibility.Collapsed;
            }
            return;
        }
        PropertyObjectName.Text = item is null ? "No selection"
            : selectedCourseObject is int index && hierarchyItems.TryGetValue(index, out var node)
                ? System.Windows.Automation.AutomationProperties.GetName(node)
                : item.Name ?? (item.Kind == "gate" ? "Gate" : "Obstacle");
        PropertyDimensions.Text = dimensions is { Length: 3 }
            ? $"{dimensions[0]:0.###} × {dimensions[1]:0.###} × {dimensions[2]:0.###} m"
            : "—";
        if (changed)
        {
            PropertyValidation.Visibility = Visibility.Collapsed;
            StudioMotion.Reveal(PropertiesForm, StudioMotion.ControlMs);
        }

        void Display(TextBox field, double? value)
        {
            if (changed || (scrubSelection is null && !field.IsKeyboardFocused))
                field.Text = value?.ToString("G", CultureInfo.CurrentCulture) ?? "";
        }
        Display(PartX, item?.X);
        Display(PartY, item?.Y);
        Display(PartZ, item?.Z);
        Display(PartYaw, item?.YawDeg);
        Display(GateOpeningWidth, item?.EffectiveOpeningWidthM);
        Display(GateOpeningHeight, item?.EffectiveOpeningHeightM);
    }

    private void ResetPropertyDraft(object sender, RoutedEventArgs e)
    {
        if (!CanEditProperties || selectedViewportItem is not { } item) return;
        var dimensions = PropertyDimensions.Text;
        InspectPart(item, changed: true, dimensions: null);
        PropertyDimensions.Text = dimensions;
    }

    private void UpdateOpeningDiagram()
    {
        TryNumber(GateOpeningWidth, out double width);
        TryNumber(GateOpeningHeight, out double height);
        OpeningDiagram.UpdateDimensions(width, height);
    }

    private void UpdateGateSummaries()
    {
        var color = GateFrameColor.Text.Trim();
        GateColorSummary.Text = color.Length == 0 ? "Cyan"
            : CourseObject.IsValidFrameColor(color) ? color.ToUpperInvariant() : "Invalid";
        if (color.Length == 0) GateColorSwatch.SetResourceReference(Border.BackgroundProperty, "Accent");
        else GateColorSwatch.Background = CourseObject.IsValidFrameColor(color)
            ? (Brush)new BrushConverter().ConvertFromInvariantString(color)! : Brushes.Transparent;
        GateTagSummary.Text = GateTagEnabled.IsChecked != true ? "Off"
            : int.TryParse(GateTagId.Text, out int id) && id is >= 0 and <= 586 ? $"ID {id}" : "On";
    }

    private void DisplayGateTag(AprilTagAttachment? tag)
    {
        GateTagEnabled.IsChecked = tag is not null;
        GateTagId.Text = (tag?.MarkerId ?? 0).ToString(CultureInfo.CurrentCulture);
        GateTagSize.Text = (tag?.SizeM ?? 0.25).ToString("G", CultureInfo.CurrentCulture);
        GateTagMount.SelectedItem = tag?.Mount ?? "top-center";
    }

    private bool CanEditProperties => activeWorkspace == Workspace.World && CanEditHierarchy && selectedCourseObject is not null;

    private TextBox PropertyField(string field) => field switch
    {
        "X" => PartX, "Y" => PartY, "Z" => PartZ, _ => PartYaw
    };

    internal bool TryStartPropertyScrub(string key, out double value)
    {
        var box = PropertyField(key);
        value = 0;
        if (!CanEditProperties || !TryNumber(box, out value)) return false;
        scrubSelection = selectedCourseObject;
        scrubText = box.Text;
        return true;
    }

    internal void PreviewPropertyScrub(string key, double value)
    {
        if (scrubSelection is not int index || selectedCourseObject != index) return;
        if (key == "Z") value = Math.Max(value, course[index].MinimumHeightM);
        // Round scrub increments, not values typed into the field.
        PropertyField(key).Text = Math.Round(value, 9).ToString("G", CultureInfo.CurrentCulture);
    }

    internal void CancelPropertyScrub(string key, double value)
    {
        if (selectedCourseObject == scrubSelection)
            PropertyField(key).Text = scrubText ?? value.ToString("G", CultureInfo.CurrentCulture);
        scrubSelection = null;
        scrubText = null;
    }

    internal void CommitPropertyScrub()
    {
        bool sameSelection = scrubSelection == selectedCourseObject;
        scrubSelection = null;
        scrubText = null;
        if (sameSelection) ApplyTransform(PropertiesForm, new RoutedEventArgs());
    }

    private static bool TryNumber(TextBox field, out double result) =>
        double.TryParse(field.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out result) && double.IsFinite(result);

    private void ApplyTransform(object sender, RoutedEventArgs e) => TryApplyTransform();

    private bool TryApplyTransform()
    {
        if (!CanEditProperties || selectedCourseObject is not int index) return false;
        if (!ReadDraftNumber(PartX, out var x) || !ReadDraftNumber(PartY, out var y)
            || !ReadDraftNumber(PartZ, out var z) || !ReadDraftNumber(PartYaw, out var yaw)) return false;
        var previous = course[index];
        var part = previous with { X = x, Y = y, Z = z, YawDeg = yaw };
        if (part.Kind == "gate")
        {
            if (!ReadDraftNumber(GateOpeningWidth, out var width, opening: true)
                || !ReadDraftNumber(GateOpeningHeight, out var height, opening: true)) return false;
            var color = GateFrameColor.Text.Trim();
            if (color.Length > 0 && !CourseObject.IsValidFrameColor(color))
            {
                ShowPropertyError("Gate frame color must use #RRGGBB.", GateFrameColor);
                return false;
            }
            AprilTagAttachment? tag = null;
            if (GateTagEnabled.IsChecked == true)
            {
                if (!int.TryParse(GateTagId.Text, NumberStyles.Integer, CultureInfo.CurrentCulture, out var markerId)
                    || markerId is < 0 or > 586)
                {
                    ShowPropertyError("tag36h11 marker ID must be an integer from 0 to 586.", GateTagId);
                    return false;
                }
                if (!ReadDraftNumber(GateTagSize, out var size)) return false;
                if (GateTagMount.SelectedItem is not string mount)
                {
                    ShowPropertyError("Choose an AprilTag mount.", GateTagMount);
                    return false;
                }
                tag = new(markerId, size, mount);
                try { tag.Validate(); }
                catch (System.IO.InvalidDataException ex)
                {
                    ShowPropertyError(ex.Message, GateTagSize);
                    return false;
                }
            }
            part = part with
            {
                AprilTag = tag,
                FrameColor = color.Length == 0 ? null : color.ToUpperInvariant(),
                OpeningWidthM = width == CourseObject.DefaultOpeningWidthM ? null : width,
                OpeningHeightM = height == CourseObject.DefaultOpeningHeightM ? null : height,
            };
        }
        if (z < part.MinimumHeightM)
        {
            ShowPropertyError($"Z must be at least {part.MinimumHeightM:G} m.", PartZ);
            return false;
        }
        PropertyValidation.Visibility = Visibility.Collapsed;
        if (part == previous) return true;
        foreach (var (field, changed) in new[] { (PartX, x != previous.X), (PartY, y != previous.Y),
                     (PartZ, z != previous.Z), (PartYaw, yaw != previous.YawDeg) })
            if (changed) StudioMotion.Reveal(field, StudioMotion.ControlMs);
        var next = (CourseObject[])course.Clone();
        next[index] = part;
        ReplaceViewportCourse(next, index, $"Transform {part.Kind}");
        return true;
    }

    private void ResetGateColor(object sender, RoutedEventArgs e)
    {
        if (!CanEditProperties || selectedCourseObject is not int index
            || course[index] is not { Kind: "gate", FrameColor: not null } gate) return;
        var next = (CourseObject[])course.Clone();
        next[index] = gate with { FrameColor = null };
        GateFrameColor.Clear();
        PropertyValidation.Visibility = Visibility.Collapsed;
        ReplaceViewportCourse(next, index, "Reset gate frame color");
    }

    private bool ReadDraftNumber(TextBox field, out double value, bool opening = false)
    {
        if (TryNumber(field, out value) && (!opening || CourseObject.IsValidOpeningDimension(value))) return true;
        ShowPropertyError(opening ? "Gate opening dimensions must be finite and greater than zero."
            : "Enter a finite numeric value.", field);
        return false;
    }

    private void ShowPropertyError(string text, Control? field = null)
    {
        PropertyValidation.Text = text;
        PropertyValidation.Visibility = Visibility.Visible;
        StudioMotion.Reveal(PropertyValidation, StudioMotion.SelectionMs);
        if (field is null) return;
        for (DependencyObject? parent = LogicalTreeHelper.GetParent(field); parent is not null;
             parent = LogicalTreeHelper.GetParent(parent))
        {
            if (parent is not PropertyGroup group) continue;
            group.IsExpanded = true;
            break;
        }
        field.Dispatcher.InvokeAsync(() =>
        {
            if (field.IsVisible && PropertyValidation.Visibility == Visibility.Visible)
            {
                field.BringIntoView();
                field.Focus();
            }
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
