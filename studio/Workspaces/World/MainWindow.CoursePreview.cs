using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace ManeuverStudio;

public partial class MainWindow
{
    private Process? coursePreview;
    private bool objectDrag;
    private CourseObject? selectedViewportItem;
    private bool awaitingCourseEdit;
    private int? selectedCourseObject;
    private long lastMove;

    private bool closingEditor;
    private bool returningToWorld;
    private Task<bool>? cancelRobotStartup;

    private async void ToggleCoursePreview(object sender, RoutedEventArgs e)
    {
        if (LaboratoryActive) return;
        if (coursePreview is not null)
        {
            if (await CanLeaveEditorAsync()) CloseCourseEditor();
            return;
        }
        if (project is null || flightBusy || editorClosed is not null) return;
        if (missionFile is null)
        {
            ExplainTransition("Create or open a project before editing.");
            return;
        }
        if (!EditWorkspace) SetWorkspace(Workspace.World);

        StudioScenario scenario;
        try
        {
            scenario = ReadScenario();
        }
        catch (InvalidDataException ex)
        {
            ReportProjectError(ex);
            return;
        }

        ProcessStartInfo start;
        try
        {
            start = CreateWorkerStart(project);
            robotConfiguration?.Battery?.AddWorkerArguments(start, project);
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ReportProjectError(ex);
            return;
        }
        start.ArgumentList.Add("--edit-course");
        if (activeWorkspace == Workspace.Robot) start.ArgumentList.Add("--robot-preview");
        navigation.ActiveEditor?.ConfigurePreview(start);
        start.ArgumentList.Add("--user-batteries");
        start.ArgumentList.Add(StudioWorkspace.UserBatteries);
        start.ArgumentList.Add("--course-json");
        start.ArgumentList.Add(JsonSerializer.Serialize(course, StudioProject.JsonOptions));
        AddWorldArguments(start);
        start.ArgumentList.Add("--scenario-json");
        start.ArgumentList.Add(JsonSerializer.Serialize(scenario, StudioProject.JsonOptions));

        StopIdleViewport();
        SetRunning(true, editingScene: true);
        editorClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SelectWorkspaceInspector();
        OverviewViewport.UpdateLayout();
        AddOverviewSize(start);
        CameraDockMenu.IsEnabled = false;
        StopButton.IsEnabled = false;
        EditViewportButton.Content = "Finish editing";
        EditViewportButton.IsEnabled = true;
        SaveProjectButton.IsEnabled = true;
        if (activeWorkspace == Workspace.World) StudioMotion.Reveal(CourseTools, StudioMotion.PanelMs);
        MoveSceneTool.IsChecked = true;
        BeginWorkspaceFrameHandoff();
        SelectionInfo.Visibility = Visibility.Collapsed;
        ViewHint.ToolTip = "Right-drag to orbit · Middle-drag to pan";
        using var process = new Process { StartInfo = start };
        try
        {
            using var frames = new SceneFrameTransfer();
            start.ArgumentList.Add("--overview-map");
            start.ArgumentList.Add(frames.Name);
            process.Start();
            coursePreview = process;
            DisplayEditorTools();
            UpdateWorkspaceState();
            var diagnostics = ReadDiagnostics(process);
            var commands = EnableOverview(process.StandardInput, editing: true);
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line)
                {
                    if (cancelRobotStartup != null) continue;
                    await RenderCoursePreviewAsync(line, frames);
                    OverviewCommandPresented();
                }
                await process.WaitForExitAsync();
                if (process.ExitCode != 0 && (cancelRobotStartup is null || !await cancelRobotStartup))
                    Status.Text = WorkerFailureStatus(process.ExitCode, "3D editor failed");
            }
            finally
            {
                if (cancelRobotStartup != null) await cancelRobotStartup;
                DisableOverview();
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await commands;
                await diagnostics;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidDataException
                                      or InvalidOperationException or JsonException or FormatException)
        {
            ReportProjectError(ex);
        }
        finally
        {
            CameraDockMenu.IsEnabled = true;
            closingEditor = false;
            coursePreview = null;
            objectDrag = awaitingCourseEdit = false;
            departureApply?.TrySetResult(false);
            selectedCourseObject = null;
            quadrotorSelected = false;
            if (quadrotorItem is not null) quadrotorItem.IsSelected = false;
            InspectPart(null, changed: true, dimensions: null);
            selectedViewportItem = null;
            pendingReplay = null;
            pendingBattery = null;
            pendingCourseLabel = null;
            HistoryFeedback.Visibility = Visibility.Collapsed;
            RotationDial.Visibility = Visibility.Collapsed;
            HoverOutline.Points.Clear();
            UpdateSelectionOverlay(null);
            placementProjection = null;
            pendingDropPulse = null;
            DisplayEditorTools();
            UpdateCourseTools(false);
            EditViewportButton.Content = "Edit in 3D";
            ViewHint.Text = "Drag to orbit · Scroll to zoom";
            SelectionInfo.Visibility = Visibility.Collapsed;
            SetRunning(false);
            var completed = editorClosed;
            editorClosed = null;
            completed?.TrySetResult();
            cancelRobotStartup = null;
            // The next workspace owns its Inspector and viewport.
            if (!returningToWorld && activeWorkspace == Workspace.Robot)
            {
                quadrotorSelected = true;
                InspectPart(null, changed: true, dimensions: null);
            }
            if (!returningToWorld) RefreshIdleViewport();
            returningToWorld = false;
        }
    }

    private void CloseCourseEditor(bool enteringWorld = false)
    {
        closingEditor = true;
        returningToWorld = enteringWorld && TelloCatalogActive;
        // EOF is only read after the first frame. Cancel an unused, read-only preview
        // before it builds the scene. Initialized editors still close through stdin.
        if (returningToWorld && componentPreview is null && componentRequest is null &&
            coursePreview is { } starting && starting.StartInfo.ArgumentList.Contains("--robot-preview"))
            cancelRobotStartup = Task.Run(() => CancelRobotStartup(starting));
        navigation.ActiveEditor?.Close();
        EditViewportButton.IsEnabled = CourseTools.IsEnabled = false;
        DisableOverview(); // Closing the input stream ends the editor worker.
        UpdateWorkspaceState();
    }

    private static bool CancelRobotStartup(Process process)
    {
        try
        {
            if (process.HasExited) return false;
            process.Kill(entireProcessTree: true);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException)
        {
            // The input pipe is also closed, so normal shutdown remains available.
            Debug.WriteLine(ex);
            return false;
        }
    }

    private async Task RenderCoursePreviewAsync(string line, SceneFrameTransfer frames)
    {
        using var packet = JsonDocument.Parse(line);
        var frame = packet.RootElement;
        if (frame.TryGetProperty("command", out var placement) && placement.GetString() == "component_placement")
        {
            navigation.ActiveEditor?.ReadPlacement?.Invoke(frame);
            return;
        }
        if (frame.TryGetProperty("effective_mass_kg", out var effective))
            previewMassKg = effective.GetDouble();
        if (frame.TryGetProperty("robot_preview", out var robotDetails))
            DisplayRobotDetails(robotDetails);
        if (frame.TryGetProperty("default_total_mass_kg", out var mass))
        {
            defaultTotalMassKg = mass.GetDouble();
            DisplayRobotMass();
        }
        if (frame.TryGetProperty("battery_catalog", out var catalog))
        {
            BatteryChoice.ItemsSource = catalog.Deserialize<BatteryCatalogItem[]>(StudioProject.JsonOptions);
            if (robotConfiguration?.Battery is not null) DisplayBattery();
            else if (BatteryChoice.Items.Count > 0) BatteryChoice.SelectedIndex = 0;
        }
        if (frame.TryGetProperty("created_battery_id", out var created))
        {
            BatteryChoice.SelectedItem = BatteryChoice.Items.OfType<BatteryCatalogItem>()
                .FirstOrDefault(item => item.ComponentId == created.GetString());
            VariantEditor.Visibility = Visibility.Collapsed;
            variantBase = null;
            PropertyValidation.Visibility = Visibility.Collapsed;
        }
        navigation.ActiveEditor?.ReadPreview(frame);
        if (workspaceFrameHandoff)
        {
            RefreshHierarchy();
            OverviewViewport.Focus();
        }
        bool cameraOnly = frame.TryGetProperty("command", out var kind) && kind.GetString() == "view";
        if (cameraOnly && missionEditorVisible) return;
        SetOverviewBitmap(await Task.Run(frames.Read));
        CaptureInitialRecentPreview();
        UpdateViewportProjection(frame);
        bool selectionVisible = !frame.TryGetProperty("selection_visible", out var visible) || visible.GetBoolean();
        if (cameraOnly)
        {
            UpdateSelectionOverlay(selectedViewportItem, selectionVisible);
            return;
        }
        var previousSelection = selectedCourseObject;
        var item = frame.GetProperty("item").Deserialize<CourseObject>(StudioProject.JsonOptions);
        bool tagChanged = selectedViewportItem?.AprilTag != item?.AprilTag;
        selectedViewportItem = item;
        selectedCourseObject = item is null ? null : frame.GetProperty("selected").GetInt32();
        var hasNewCourse = frame.TryGetProperty("course", out var updatedCourse);
        if (hasNewCourse)
        {
            var updated = updatedCourse.Deserialize<CourseObject[]>(StudioProject.JsonOptions)
                ?? throw new InvalidDataException("The 3D editor returned no course.");
            CommitCourseEdit(updated, previousSelection, pendingCourseLabel ?? $"Add {item?.Kind ?? "part"}");
        }
        SelectionInfo.Visibility = item is null || activeWorkspace != Workspace.World ? Visibility.Collapsed : Visibility.Visible;
        InspectPart(activeWorkspace == Workspace.Robot ? null : item,
            previousSelection != selectedCourseObject,
            frame.TryGetProperty("dimensions", out var dimensions) && dimensions.ValueKind == JsonValueKind.Array
                ? dimensions.Deserialize<double[]>() : null, tagChanged);
        UpdateSelectionOverlay(item, selectionVisible);
        if (previousSelection != selectedCourseObject) StudioMotion.Reveal(SelectedOutline, StudioMotion.ControlMs);
        UpdateRotationDial(item, previousSelection != selectedCourseObject);
        if (item is not null && selectedCourseObject is int index)
        {
            SelectionInfo.Text = $"{PropertyObjectName.Text}   ·   X {item.X:F2}   Y {item.Y:F2}   Z {item.Z:F2} m   ·   {item.YawDeg:0.#}°";
            if (frame.TryGetProperty("commit", out var commit) && commit.GetBoolean() && course[index] != item)
            {
                item.Validate();
                var previous = course[index];
                var updated = (CourseObject[])course.Clone();
                updated[index] = item;
                var verb = previous.YawDeg != item.YawDeg ? "Rotate" : "Move";
                CommitCourseEdit(updated, previousSelection, $"{verb} {item.Kind}");
            }
        }
        if (frame.TryGetProperty("notice", out var notice))
            Status.Text = notice.GetString();
        if (frame.TryGetProperty("command", out var action) && action.GetString() == "create_battery"
            && frame.TryGetProperty("notice", out var variantError))
            ShowVariantError(variantError.GetString()!);
        if (action.ValueKind == JsonValueKind.String && action.GetString() == "battery")
        {
            if (frame.TryGetProperty("notice", out var error))
                ShowPropertyError(error.GetString()!);
            else
            {
                robotConfiguration = pendingBattery is null ? null : new(null, pendingBattery);
                PropertyValidation.Visibility = Visibility.Collapsed;
                DisplayRobotMass();
                DisplayBattery();
                UpdateWorkspaceState();
            }
            pendingBattery = null;
        }
        if (frame.TryGetProperty("command", out var command) && command.GetString() is "end" or "cancel" or "replace" or "drop" or "select_index" or "battery" or "create_battery")
        {
            if (command.GetString() == "drop")
            {
                if (hasNewCourse && pendingDropPulse is Point position)
                    PlayPlacementPulse(position);
                pendingDropPulse = null;
            }
            awaitingCourseEdit = false;
            pendingReplay = null;
            pendingCourseLabel = null;
            EditViewportButton.IsEnabled = SaveProjectButton.IsEnabled = true;
        }
        UpdateCourseTools(overviewUpdates is not null && !awaitingCourseEdit && !objectDrag);
        if (action.ValueKind == JsonValueKind.String && action.GetString() == "replace")
            departureApply?.TrySetResult(hasNewCourse);
    }

    private void UpdateCourseTools(bool enabled)
    {
        CourseTools.IsEnabled = enabled;
        LibraryShelf.IsEnabled = enabled;
        DuplicateViewportButton.IsEnabled = DeleteViewportButton.IsEnabled = selectedCourseObject is not null;
        RobotMassProperties.IsEnabled = enabled;
        BatteryProperties.IsEnabled = enabled;
        UpdateHistoryTools(enabled);
    }

    private void AddViewportGate(object sender, RoutedEventArgs e)
    {
        StartClickPlacement("gate");
    }

    private void AddViewportObstacle(object sender, RoutedEventArgs e)
    {
        StartClickPlacement("obstacle");
    }

    private void DuplicateViewportObject(object sender, RoutedEventArgs e)
    {
        if (selectedCourseObject is int index)
            AppendViewportObject(course[index], $"Duplicate {course[index].Kind}");
    }

    private void DeleteViewportObject(object sender, RoutedEventArgs e)
    {
        if (selectedCourseObject is not int index)
            return;
        CourseObject[] remaining = [.. course.Take(index), .. course.Skip(index + 1)];
        ReplaceViewportCourse(remaining, remaining.Length == 0 ? null : Math.Min(index, remaining.Length - 1),
            $"Delete {course[index].Kind}");
    }

    private void AppendViewportObject(CourseObject source, string label)
    {
        var gate = source.Kind == "gate";
        var x = course.Where(item => item.Kind == source.Kind).Select(item => item.X)
            .DefaultIfEmpty(gate ? -0.35 : 0.35).Max() + (gate ? 2 : 0.75);
        ReplaceViewportCourse([.. course, source with { X = Math.Round(x, 3), Name = source.Name is null ? null : $"{source.Name} copy" }], course.Length, label);
    }

    private void ReplaceViewportCourse(CourseObject[] replacement, int? selected, string? label = null)
    {
        if (activeWorkspace != Workspace.World || !CourseTools.IsEnabled || overviewUpdates is null)
            return;
        BeginCourseChange();
        pendingCourseLabel = label;
        SendViewportCommand(new
        {
            command = "replace",
            course = JsonSerializer.SerializeToElement(replacement, StudioProject.JsonOptions),
            selected
        });
    }

    private void BeginCourseChange()
    {
        awaitingCourseEdit = true;
        OverviewViewport.Focus();
        UpdateCourseTools(false);
        EditViewportButton.IsEnabled = SaveProjectButton.IsEnabled = false;
    }

    private double? dialYaw;

    private void UpdateRotationDial(CourseObject? item, bool selectionChanged)
    {
        RotationDial.Visibility = item is null ? Visibility.Collapsed : Visibility.Visible;
        if (item is null)
        {
            dialYaw = null;
            return;
        }
        if (!selectionChanged && dialYaw == item.YawDeg)
            return;
        var needle = (System.Windows.Media.RotateTransform)RotationNeedle.RenderTransform;
        var from = needle.Angle;
        var target = from + Math.IEEERemainder(item.YawDeg - from, 360);
        needle.Angle = target;
        needle.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty,
            selectionChanged || !StudioMotion.Enabled ? null : Animate(from, target, 115));
        RotationValue.Text = $"{item.YawDeg:0.#}°";
        dialYaw = item.YawDeg;
    }

    private void BeginObjectDrag(MouseButtonEventArgs e)
    {
        if (activeWorkspace != Workspace.World || !ConfirmPropertyDraft()) return;
        if (overviewUpdates is null || awaitingCourseEdit || orbitAnchor is not null ||
            ImagePoint(e) is not { } point || point[0] is < 0 or > 1 || point[1] is < 0 or > 1)
            return;
        if (SelectSceneTool.IsChecked == true)
        {
            OverviewViewport.Focus();
            SendViewportCommand(new { command = "select", point, mode = "inspect" });
            e.Handled = true;
            return;
        }
        if (!OverviewViewport.CaptureMouse()) return;
        objectDrag = true;
        OverviewViewport.Focus();
        UpdateCourseTools(false);
        lastMove = 0;
        SaveProjectButton.IsEnabled = EditViewportButton.IsEnabled = false;
        OverviewViewport.Cursor = Cursors.SizeAll;
        var modifiers = Keyboard.Modifiers;
        var mode = RotateSelected.IsChecked == true || modifiers.HasFlag(ModifierKeys.Alt) ? "yaw"
            : modifiers.HasFlag(ModifierKeys.Shift) ? "height" : "move";
        SendViewportCommand(new { command = "select", point, mode });
        e.Handled = true;
    }

    private void MoveObjectDrag(MouseEventArgs e)
    {
        var now = Environment.TickCount64;
        if (now - lastMove < 33 || ImagePoint(e) is not { } point)
            return;
        lastMove = now;
        SendViewportCommand(new { command = "move", point });
        e.Handled = true;
    }

    private void FinishObjectDrag(MouseButtonEventArgs e)
    {
        if (ImagePoint(e) is { } point)
        {
            objectDrag = false;
            awaitingCourseEdit = true;
            SendViewportCommand(new { command = "end", point });
        }
        else
            CancelObjectDrag();
        OverviewViewport.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void CancelObjectDrag()
    {
        if (!objectDrag)
            return;
        objectDrag = false;
        awaitingCourseEdit = true;
        SendViewportCommand(new { command = "cancel" });
    }

    private double[]? ImagePoint(MouseEventArgs e) => ImageCoordinates(e.GetPosition(Overview));

    private double[]? ImageCoordinates(Point position)
    {
        if (Overview.Source is not BitmapSource image)
            return null;
        var bounds = GetImageBounds(image);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return null;
        return [(position.X - bounds.Left) / bounds.Width, (position.Y - bounds.Top) / bounds.Height];
    }

    private Rect GetImageBounds(System.Windows.Media.ImageSource image)
    {
        var scale = Math.Min(Overview.ActualWidth / image.Width, Overview.ActualHeight / image.Height);
        var width = image.Width * scale;
        var height = image.Height * scale;
        return new Rect((Overview.ActualWidth - width) / 2, (Overview.ActualHeight - height) / 2, width, height);
    }
}
