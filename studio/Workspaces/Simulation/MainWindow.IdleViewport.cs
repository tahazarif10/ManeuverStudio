using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ManeuverStudio;

public partial class MainWindow
{
    private Process? idleViewport;
    private int idleViewportVersion;
    private readonly Line[] axisLines = [new(), new(), new()];
    private readonly TextBlock[] axisLabels = [new(), new(), new()];

    private async void RefreshIdleViewport()
    {
        StopIdleViewport();
        if (ShowingWorld) return;
        var version = idleViewportVersion;
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (ShowingWorld || version != idleViewportVersion || activeWorkspace == Workspace.Programming || LaboratoryActive || project is null || worker is not null || coursePreview is not null)
            return;
        try
        {
            var start = CreateWorkerStart(project);
            start.ArgumentList.Add("--edit-course");
            bool observer = activeWorkspace == Workspace.Simulation;
            if (observer) start.ArgumentList.Add("--observer-preview");
            if (observer && worldPreset==StudioProject.LaboratoryWorld)
            {
                if(LabEditor.RobotPose is null)
                {
                    Overview.Source=null;
                    Status.Text="Place My Robot in World before running.";
                    return;
                }
                AddTelloConfigurationArguments(start);
            }
            robotConfiguration?.Battery?.AddWorkerArguments(start, project);
            start.ArgumentList.Add("--course-json");
            start.ArgumentList.Add(JsonSerializer.Serialize(course, StudioProject.JsonOptions));
            AddWorldArguments(start);
            start.ArgumentList.Add("--scenario-json");
            start.ArgumentList.Add(JsonSerializer.Serialize(ReadScenario(), StudioProject.JsonOptions));
            AddOverviewSize(start, observer);
            using var transfer = observer ? new SceneFrameTransfer() : null;
            if (transfer is not null)
            {
                start.ArgumentList.Add("--overview-map");
                start.ArgumentList.Add(transfer.Name);
            }
            using var process = new Process { StartInfo = start };
            process.Start();
            idleViewport = process;
            var errors = process.StandardError.ReadToEndAsync();
            var commands = EnableOverview(process.StandardInput, editing: observer, observer: observer);
            FollowDrone.Visibility = Visibility.Collapsed;
            try
            {
                while (await process.StandardOutput.ReadLineAsync() is { } line && idleViewport == process)
                {
                    using var packet = JsonDocument.Parse(line);
                    var frame = packet.RootElement;
                    var bitmap = transfer is null
                        ? await Task.Run(() => Decode(frame.GetProperty("overview").GetString()!))
                        : transfer.Read();
                    if (idleViewport != process) break;
                    SetOverviewBitmap(bitmap);
                    UpdateViewportProjection(frame);
                    if (observer) OverviewCommandPresented();
                }
                var diagnostic = await errors;
                await process.WaitForExitAsync();
                if (idleViewport == process && process.ExitCode != 0)
                {
                    if (!string.IsNullOrWhiteSpace(diagnostic))
                        Output.AppendText(diagnostic);
                    Status.Text = WorkerFailureStatus(process.ExitCode, "Preview unavailable");
                }
            }
            finally
            {
                if (idleViewport == process)
                {
                    idleViewport = null;
                    DisableOverview();
                    if (!process.HasExited) process.Kill();
                }
                await commands;
            }
        }
        catch (Exception ex) when (ex is Win32Exception || IsProjectError(ex) || ex is InvalidOperationException)
        {
            if (version == idleViewportVersion) Status.Text = $"Preview unavailable · {ex.Message}";
        }
    }

    private int[] overviewSize = [640, 480];
    private int overviewResizeVersion;

    private int[] GetOverviewPixelSize(bool observer, bool telloLive)
    {
        // Measure the slot, not the Image's current letterboxed bitmap.
        var dpi = VisualTreeHelper.GetDpi(OverviewSurface);
        double width = OverviewSurface.ActualWidth;
        double height = OverviewSurface.ActualHeight;
        width = Math.Max(64, Math.Round(width * dpi.DpiScaleX));
        height = Math.Max(64, Math.Round(height * dpi.DpiScaleY));
        int axisLimit = observer ? MaximumObserverDimension : 2560;
        int pixelLimit = telloLive ? 16_777_216 : observer ? MaximumObserverPixels : MaximumPreviewPixels;
        double scale = Math.Min(1, Math.Min(axisLimit / Math.Max(width, height), Math.Sqrt(pixelLimit / (width * height))));
        return [Math.Max(64, (int)(width * scale)), Math.Max(64, (int)(height * scale))];
    }

    private void AddOverviewSize(ProcessStartInfo start, bool observer = false, bool telloLive = false)
    {
        overviewSize = GetOverviewPixelSize(observer, telloLive);
        start.ArgumentList.Add("--preview-size");
        foreach (var dimension in overviewSize)
            start.ArgumentList.Add(dimension.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private async void ScheduleOverviewResize(object? sender, RoutedEventArgs e)
    {
        int version = ++overviewResizeVersion;
        await Task.Delay(180);
        if (version != overviewResizeVersion || overviewUpdates is null || workspaceSplitterDragging) return;
        var size = GetOverviewPixelSize(observerViewport, worker is not null && robotModel?.ModelId == "ryze_tello");
        if (size.SequenceEqual(overviewSize)) return;
        overviewSize = size;
        SendOverview();
    }

    private void SetOverviewBitmap(System.Windows.Media.Imaging.BitmapSource bitmap)
    {
        var dpi = VisualTreeHelper.GetDpi(OverviewViewport);
        // Permit the adaptive observer surface to fill a high-DPI slot.
        bool fillViewport = simulationLayoutShown || TelloCatalogActive;
        Overview.MaxWidth = fillViewport ? double.PositiveInfinity : bitmap.PixelWidth / dpi.DpiScaleX;
        Overview.MaxHeight = fillViewport ? double.PositiveInfinity : bitmap.PixelHeight / dpi.DpiScaleY;
        Overview.Source = bitmap;
        CompleteWorkspaceFrameHandoff();
    }

    private void StopIdleViewport()
    {
        idleViewportVersion++;
        if (idleViewport is not { } process) return;
        idleViewport = null;
        DisableOverview();
        if (!process.HasExited) process.Kill();
        placementProjection = null;
        HoverOutline.Points.Clear();
    }

    private void UpdateViewportProjection(JsonElement frame)
    {
        if (frame.GetProperty("projection").Deserialize<PlacementProjection>(StudioProject.JsonOptions) is { } view)
            UpdateViewportProjection(view);
    }

    private void UpdateViewportProjection(PlacementProjection view)
    {
        placementProjection = view;
        UpdateObserverGuides();
        UpdateTelloComponentMarker();
        if (orbitBaseDistance is null)
        {
            baseOrbitElevation = Math.Asin(Math.Clamp(view.Forward[2], -1, 1)) * 180 / Math.PI;
            orbitBaseDistance = view.Forward[2] < -.07 ? Math.Max(1, (view.Eye[2] - 1.1) / -view.Forward[2]) : 7;
        }
        if (ViewportAxes.Children.Count == 0)
        {
            Brush[] colors = [Brushes.LightCoral, Brushes.LightGreen, Brushes.LightSkyBlue];
            for (int i = 0; i < 3; i++)
            {
                axisLines[i].Stroke = colors[i];
                axisLines[i].StrokeThickness = 1.5;
                axisLabels[i].Text = "XYZ"[i].ToString();
                axisLabels[i].Foreground = colors[i];
                axisLabels[i].FontSize = 10;
                ViewportAxes.Children.Add(axisLines[i]);
                ViewportAxes.Children.Add(axisLabels[i]);
            }
        }
        for (int i = 0; i < 3; i++)
        {
            var line = axisLines[i];
            line.X1 = 30;
            line.Y1 = 27;
            line.X2 = 30 + view.Right[i] * 19;
            line.Y2 = 27 - view.Up[i] * 19;
            Canvas.SetLeft(axisLabels[i], 26 + view.Right[i] * 26);
            Canvas.SetTop(axisLabels[i], 20 - view.Up[i] * 24);
        }
        var azimuth = Math.Atan2(view.Forward[1], view.Forward[0]) * 180 / Math.PI;
        var elevation = Math.Asin(Math.Clamp(view.Forward[2], -1, 1)) * 180 / Math.PI;
        SetGuideText(ViewAngle, $"{azimuth:0}° / {elevation:0}°");
    }

    private static bool IsViewportControl(DependencyObject source)
    {
        for (DependencyObject? node = source; node is Visual; node = VisualTreeHelper.GetParent(node))
            if (node is ButtonBase) return true;
        return false;
    }
}
