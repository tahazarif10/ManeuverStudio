using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class MainWindow
{
    private readonly record struct CameraView(double Azimuth, double Elevation, double Zoom, bool Follow, double PanX = 0, double PanY = 0, double PanZ = 0);

    private int cameraTransition;
    private CameraView overviewView;
    private Point? orbitAnchor;
    private readonly ViewportNavigation observerDrag = new();
    private sealed class ViewportCommand(string line, bool isView)
    {
        public string Line = line;
        public bool IsView { get; } = isView;
    }
    private Channel<ViewportCommand>? overviewUpdates;
    private ViewportCommand? queuedOverview;
    private readonly object overviewQueueLock = new();
    private CancellationTokenSource? overviewCancellation;
    private SemaphoreSlim? overviewAcknowledgment;
    private double? orbitBaseDistance;
    private bool observerViewport;
    private string observerFraming = "home";
    private int observerFramingRevision;
    private Point zoomAnchor;
    private long lastHover;
    private MouseButton orbitButton;
    private bool panDrag;
    private const int ResetViewMs = 350;

    private void BeginMiddleOrbit(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        if (!ShowingWorld) BeginOrbit(sender, e);
    }

    private void EndMiddleOrbit(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        if (!ShowingWorld) EndOrbit(sender, e);
    }

    private void BeginOrbit(object sender, MouseButtonEventArgs e)
    {
        if (ShowingWorld)
        {
            if (e.OriginalSource is not DependencyObject observerSource || !IsViewportControl(observerSource))
                observerDrag.Begin(OverviewViewport, e);
            return;
        }
        cameraTransition++;
        if (coursePreview is not null && activeWorkspace == Workspace.World && e.ChangedButton == MouseButton.Left)
        {
            if (e.OriginalSource is DependencyObject child && IsViewportControl(child)) return;
            if (clickPlacementKind is not null)
            {
                PlaceArmedPart(ImagePoint(e), e.GetPosition(PlacementOverlay));
                e.Handled = true;
            }
            else BeginObjectDrag(e);
            return;
        }
        if (objectDrag || (e.OriginalSource is DependencyObject source && IsViewportControl(source)))
            return;
        if ((!ShowingWorld && (overviewUpdates is null || Overview.Source is null)) || !OverviewViewport.CaptureMouse())
            return;
        orbitButton = e.ChangedButton;
        panDrag = orbitButton == MouseButton.Middle || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (observerViewport)
        {
            OverviewViewport.Focus();
            if (panDrag && FollowDrone.IsChecked == true) FollowDrone.IsChecked = false;
        }
        orbitAnchor = e.GetPosition(OverviewViewport);
        robotPickStart = TelloCatalogActive && orbitButton == MouseButton.Left ? orbitAnchor : null;
        OverviewViewport.Cursor = Cursors.SizeAll;
        e.Handled = true;
    }

    private void Orbit(object sender, MouseEventArgs e)
    {
        if (ShowingWorld)
        {
            if (!observerDrag.Move(OverviewViewport, e, out var movement, out bool pan)) return;
            BeginManualObserver();
            if (pan) PanOverview(movement);
            else
            {
                double elevation = baseOrbitElevation + overviewView.Elevation;
                var angles = ViewportNavigation.OrbitAngles(movement, LabObserver.ActualHeight, elevation);
                overviewView = overviewView with
                {
                    Azimuth = overviewView.Azimuth + angles.X,
                    Elevation = LimitObserverElevation(elevation + angles.Y) - baseOrbitElevation
                };
            }
            SendOverview();
            return;
        }
        if (objectDrag)
        {
            MoveObjectDrag(e);
            return;
        }
        if (activeWorkspace == Workspace.World && (coursePreview is not null || idleViewport is not null) &&
            orbitAnchor is null && Environment.TickCount64 - lastHover >= 32)
        {
            lastHover = Environment.TickCount64;
            if (clickPlacementKind is not null) UpdateClickPlacement(e);
            else UpdateHoverOutline(e.GetPosition(PlacementOverlay));
        }
        var pressed = orbitButton switch
        {
            MouseButton.Middle => e.MiddleButton,
            MouseButton.Right => e.RightButton,
            _ => e.LeftButton
        };
        if (orbitAnchor is not Point previous || pressed != MouseButtonState.Pressed)
            return;
        var current = e.GetPosition(OverviewViewport);
        if (robotPickStart is Point start && (current - start).Length > 4) robotPickStart = null;
        var delta = current - previous;
        orbitAnchor = current;
        if (panDrag) PanOverview(delta);
        else
        {
            double sensitivity = 180 / Math.Max(240, OverviewViewport.ActualHeight);
            TrackOrbit(delta.X * sensitivity, delta.Y * sensitivity);
        }
        SendOverview();
        e.Handled = true;
    }

    private void EndOrbit(object sender, MouseButtonEventArgs e)
    {
        if (ShowingWorld)
        {
            if (!observerDrag.Owns(e.ChangedButton)) return;
            if (observerDrag.IsClick(OverviewViewport, e)) PickObserverObject(e.GetPosition(LabObserver));
            EndObserverDrag();
            e.Handled = true;
            return;
        }
        if (objectDrag && e.ChangedButton == MouseButton.Left)
        {
            FinishObjectDrag(e);
            return;
        }
        if (orbitAnchor is null || orbitButton != e.ChangedButton)
            return;
        if (TelloCatalogActive && robotPickStart is Point start && (e.GetPosition(OverviewViewport) - start).Length <= 4)
            PickTelloComponent(e.GetPosition(TelloMountOverlay));
        robotPickStart = null;
        SendOverview();
        OverviewViewport.ReleaseMouseCapture();
        e.Handled = true;
    }

    private void EndObserverDrag()
    {
        observerDrag.End(OverviewViewport);
        observerDrag.CancelZoom();
    }

    private void ObserverContextMenu(object sender, ContextMenuEventArgs e)
    {
        if (ShowingWorld && e.CursorLeft >= 0 && observerDrag.SuppressContextMenu) e.Handled = true;
    }

    private void ObserverPointerLeft(object sender, MouseEventArgs e)
    {
        if (!observerDrag.IsDragging) EndObserverDrag();
        ClearHoverOutline(sender, e);
    }

    private void ObserverFocusLost(object sender, KeyboardFocusChangedEventArgs e) => EndObserverDrag();

    private void OrbitCaptureLost(object sender, MouseEventArgs e)
    {
        if (ShowingWorld)
        {
            if (ReferenceEquals(e.OriginalSource, OverviewViewport)) EndObserverDrag();
            return;
        }
        CancelObjectDrag();
        orbitAnchor = null;
        robotPickStart = null;
        OverviewViewport.Cursor = null;
    }

    private void PanOverview(Vector delta)
    {
        if (placementProjection is not { } projection) return;
        if (ShowingWorld && projection.Distance is double depth && LabObserver.ActualWidth >= 1)
        {
            var shift = ViewportNavigation.Pan(delta, ToVector(projection.Right), ToVector(projection.Up),
                projection.Scale * projection.Aspect, LabObserver.ActualWidth, depth);
            OffsetObserver(shift);
            return;
        }
        double height = ShowingWorld ? LabObserver.ActualHeight :
            Overview.Source is {} bitmap ? GetImageBounds(bitmap).Height : 0;
        if (height <= 0) return;
        double distance = observerViewport && projection.Distance is > 0
            ? projection.Distance.Value : (orbitBaseDistance ?? 7) * Math.Pow(.88, overviewView.Zoom);
        double units = distance * projection.Scale / Math.Max(1, height);
        double limit = observerViewport ? 100 : 12;
        double Axis(int i) => units * (-delta.X * projection.Right[i] + delta.Y * projection.Up[i]);
        overviewView = overviewView with
        {
            PanX = Math.Clamp(overviewView.PanX + Axis(0), -limit, limit),
            PanY = Math.Clamp(overviewView.PanY + Axis(1), -limit, limit),
            PanZ = Math.Clamp(overviewView.PanZ + Axis(2), -limit, limit),
        };
    }

    private void TrackOrbit(double dx, double dy) =>
        overviewView = overviewView with
        {
            Azimuth = Math.IEEERemainder(overviewView.Azimuth - dx, 360),
            Elevation = Math.Clamp(overviewView.Elevation + dy,
                (ShowingWorld ? -89.9 : -85) - baseOrbitElevation,
                (ShowingWorld ? 89.9 : observerViewport ? -8 : 85) - baseOrbitElevation),
        };

    private double LimitObserverElevation(double elevation) =>
        displayedObserverPose is { } pose
            ? ViewportNavigation.LimitElevation(elevation, pose.Center.Z, pose.Distance)
            : elevation;

    private static Vector3D ToVector(double[] axes) => new(axes[0], axes[1], axes[2]);

    private void OffsetObserver(Vector3D offset) => overviewView = overviewView with
    {
        PanX = overviewView.PanX + offset.X,
        PanY = overviewView.PanY + offset.Y,
        PanZ = overviewView.PanZ + offset.Z
    };

    private void ZoomObserver(double amount, Point anchor)
    {
        ++cameraTransition;
        zoomAnchor = anchor;
        double zoom = Math.Clamp(overviewView.Zoom + amount, -12, ShowingWorld ? 34 : 16);

        overviewView = overviewView with { Zoom = zoom };
        SendOverview();
    }

    private double baseOrbitElevation = -25;

    private void ZoomOverview(object sender, MouseWheelEventArgs e)
    {
        if ((!ShowingWorld && (overviewUpdates is null || Overview.Source is null)) || objectDrag ||
            (e.OriginalSource is DependencyObject source && IsViewportControl(source))) return;
        Point anchor = default;
        if (ShowingWorld)
        {
            ZoomLaboratoryObserver(e.Delta, e.GetPosition(LabObserver));
            e.Handled = true;
            return;
        }
        if (observerViewport && Overview.Source is System.Windows.Media.ImageSource bitmap)
        {
            var bounds = GetImageBounds(bitmap);
            var position = e.GetPosition(Overview);
            if (bounds.Contains(position))
                anchor = new Point(2 * (position.X - bounds.X) / bounds.Width - 1,
                                   1 - 2 * (position.Y - bounds.Y) / bounds.Height);
        }
        ZoomObserver(.7 * e.Delta / 120d, anchor);
        e.Handled = true;
    }

    private void ZoomLaboratoryObserver(int wheelDelta, Point cursor)
    {
        if (LabObserver.ActualWidth < 1 || LabObserver.ActualHeight < 1) return;
        if (observerDrag.IsPending || displayedObserverPose is not { } pose) return;
        BeginManualObserver();
        observerDrag.Wheel(LabObserver, cursor, wheelDelta, pose.Distance, (pivot, depth) =>
        {
            manualObserverPose = pose with { Center = pivot, Distance = depth };
            overviewView = default;
            DrawObserver();
        });
    }

    private void FollowViewChanged(object sender, RoutedEventArgs e)
    {
        if (observerFramingUpdate) return;
        observerDrag.CancelZoom();
        InterruptObserverFraming();
        cameraTransition++;
        bool follow = FollowDrone?.IsChecked == true;
        if (ShowingWorld && !follow && overviewView.Follow)
        {
            observerFraming = "robot";
            focusPoint = roomObserver!.Position;
        }
        if (observerViewport && follow)
            overviewView = overviewView with { Zoom = 0, PanX = 0, PanY = 0, PanZ = 0 };
        overviewView = overviewView with { Follow = follow };
        SendOverview();
    }

    private async void ResetOverview(object sender, RoutedEventArgs e)
    {
        if (TelloCatalogActive)
        {
            await AnimateRobotCamera(default);
            return;
        }
        if (observerViewport)
        {
            SetObserverFraming("home");
            return;
        }
        FollowDrone.IsChecked = false;
        int transition = ++cameraTransition;
        if (StudioMotion.Enabled && overviewUpdates is not null)
        {
            var start = overviewView;
            var angle = Math.IEEERemainder(start.Azimuth, 360);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < ResetViewMs)
            {
                double remaining = Math.Pow(1 - timer.Elapsed.TotalMilliseconds / ResetViewMs, 3);
                overviewView = new CameraView(angle * remaining, start.Elevation * remaining, start.Zoom * remaining, false, start.PanX * remaining, start.PanY * remaining, start.PanZ * remaining);
                SendOverview();
                await Task.Delay(16);
                if (transition != cameraTransition) return;
            }
        }
        overviewView = default;
        SendOverview();
    }

    private void FrameObserver(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mode })
            SetObserverFraming(mode);
    }

    private void SetObserverFraming(string mode)
    {
        if (!observerViewport || (!ShowingWorld && overviewUpdates is null)) return;
        if (ShowingWorld)
        {
            if (mode == "robot" && !roomObserver!.HasRobot) return;
            observerDrag.CancelZoom();
            focusPoint = roomObserver!.Position;
            BeginObserverFraming();
        }
        ++cameraTransition;
        observerFraming = mode;
        ++observerFramingRevision;
        overviewView = default;
        zoomAnchor = default;
        observerFramingUpdate = ShowingWorld;
        FollowDrone.IsChecked = false;
        observerFramingUpdate = false;
        SendOverview();
    }

    private async void ObserverKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && observerDrag.IsPending)
        {
            EndObserverDrag();
            e.Handled = true;
            return;
        }
        if (TelloCatalogActive && ReferenceEquals(e.OriginalSource, OverviewViewport))
        {
            var target = e.Key switch
            {
                Key.Left => overviewView with { Azimuth = overviewView.Azimuth + 15 },
                Key.Right => overviewView with { Azimuth = overviewView.Azimuth - 15 },
                Key.Up => overviewView with { Elevation = Math.Min(50, overviewView.Elevation + 12) },
                Key.Down => overviewView with { Elevation = Math.Max(-48, overviewView.Elevation - 12) },
                Key.Home => default(CameraView),
                _ => (CameraView?)null,
            };
            if (target is { } view)
            {
                e.Handled = true;
                await AnimateRobotCamera(view);
            }
            return;
        }
        if (!observerViewport || !ReferenceEquals(e.OriginalSource, OverviewViewport) ||
            (!ShowingWorld && overviewUpdates is null) || objectDrag) return;
        switch (e.Key)
        {
            case Key.F: if (ShowingWorld) FocusObserverSelection(); else SetObserverFraming("robot"); break;
            case Key.W: SetObserverFraming("world"); break;
            case Key.Home: SetObserverFraming("world"); break;
            case Key.Add:
            case Key.OemPlus:
                if (ShowingWorld) ZoomLaboratoryObserver(120, new(LabObserver.ActualWidth / 2, LabObserver.ActualHeight / 2));
                else ZoomObserver(.7, default);
                break;
            case Key.Subtract:
            case Key.OemMinus:
                if (ShowingWorld) ZoomLaboratoryObserver(-120, new(LabObserver.ActualWidth / 2, LabObserver.ActualHeight / 2));
                else ZoomObserver(-.7, default);
                break;
            case Key.Left:
            case Key.Right:
            case Key.Up:
            case Key.Down:
                observerDrag.CancelZoom();
                BeginManualObserver();
                double x = e.Key == Key.Left ? -1 : e.Key == Key.Right ? 1 : 0;
                double y = e.Key == Key.Up ? -1 : e.Key == Key.Down ? 1 : 0;
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                {
                    if (!ShowingWorld && FollowDrone.IsChecked == true) FollowDrone.IsChecked = false;
                    PanOverview(new Vector(x, y) * (OverviewViewport.ActualHeight * .05));
                }
                else
                {
                    TrackOrbit(x * 8, (ShowingWorld ? -y : y) * 8);
                    if (ShowingWorld)
                        overviewView = overviewView with { Elevation = LimitObserverElevation(baseOrbitElevation + overviewView.Elevation) - baseOrbitElevation };
                }
                SendOverview();
                break;
            default: return;
        }
        e.Handled = true;
    }

    private void SendOverview()
    {
        if (ShowingWorld) { DrawObserver(); return; }
        SendWorkerView();
    }

    private void SendWorkerView() => QueueViewportCommand(new
    {
        command = "view", azimuth = overviewView.Azimuth, elevation = overviewView.Elevation,
        zoom = overviewView.Zoom, follow = overviewView.Follow, panX = overviewView.PanX, panY = overviewView.PanY,
        panZ = overviewView.PanZ, size = overviewSize, robotPreview = activeWorkspace == Workspace.Robot,
        observer = observerViewport, framing = observerFraming, framingRevision = observerFramingRevision,
        cursorX = zoomAnchor.X, cursorY = zoomAnchor.Y, animate = StudioMotion.Enabled,
        grid = ObserverGridToggle.IsChecked == true, labels = ObserverLabelsToggle.IsChecked == true,
    }, isView: true);

    private void SendViewportCommand(object command) => QueueViewportCommand(command, isView: false);

    private void QueueViewportCommand(object command, bool isView)
    {
        if (overviewUpdates is not { } queue) return;
        var line = JsonSerializer.Serialize(command);
        lock (overviewQueueLock)
        {
            if (isView && queuedOverview is { IsView: true } pending)
            {
                pending.Line = line;
                return;
            }
            queuedOverview = new ViewportCommand(line, isView);
            queue.Writer.TryWrite(queuedOverview);
        }
    }

    private void OverviewCommandPresented() => overviewAcknowledgment?.Release();

    private async Task WriteOverviewCommands(StreamWriter input, ChannelReader<ViewportCommand> updates,
        SemaphoreSlim? acknowledgment, CancellationToken stop)
    {
        try
        {
            await foreach (var item in updates.ReadAllAsync(stop).ConfigureAwait(false))
            {
                if (acknowledgment is not null)
                    await acknowledgment.WaitAsync(stop).ConfigureAwait(false);
                string line;
                lock (overviewQueueLock)
                {
                    line = item.Line;
                    if (ReferenceEquals(queuedOverview, item)) queuedOverview = null;
                }
                await input.WriteLineAsync(line.AsMemory(), stop).ConfigureAwait(false);
                await input.FlushAsync(stop).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            // The pipe can close while a view update is in flight.
        }
        finally { input.Close(); }
    }

    private Task EnableOverview(StreamWriter input, bool editing = false, bool observer = false)
    {
        FollowDrone.IsChecked = false;
        observerViewport = observer;
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(Overview, observer
            ? System.Windows.Media.BitmapScalingMode.Linear : System.Windows.Media.BitmapScalingMode.Fant);
        overviewView = default;
        observerFraming = "home";
        observerFramingRevision = 0;
        zoomAnchor = default;
        orbitBaseDistance = null;
        FocusRobotButton.Visibility = FitWorldButton.Visibility = observer ? Visibility.Visible : Visibility.Collapsed;
        ObserverGridToggle.Visibility = ObserverLabelsToggle.Visibility = FocusRobotButton.Visibility;
        ObserverGuideLayer.Visibility = Visibility.Collapsed;
        overviewCancellation = new CancellationTokenSource();
        overviewAcknowledgment = editing ? new SemaphoreSlim(0) : null;
        overviewUpdates = Channel.CreateUnbounded<ViewportCommand>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        ViewControls.IsEnabled = true;
        FollowDrone.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
        var commands = WriteOverviewCommands(input, overviewUpdates.Reader, overviewAcknowledgment, overviewCancellation.Token);
        if (observer && ShowingWorld && worker != null) FollowDrone.IsChecked = true;
        if (observer) SendOverview();
        return commands;
    }

    private void DisableOverview()
    {
        cameraTransition++;
        overviewCancellation?.Cancel();
        overviewCancellation = null;
        overviewAcknowledgment = null;
        overviewUpdates?.Writer.TryComplete();
        overviewUpdates = null;
        lock (overviewQueueLock) queuedOverview = null;
        OverviewViewport.ReleaseMouseCapture();
        ViewControls.IsEnabled = ShowingWorld;
        if (ShowingWorld)
        {
            FollowDrone.Visibility = Visibility.Collapsed;
            DrawObserver();
            return;
        }
        ObserverGuideLayer.Visibility = Visibility.Collapsed;
        FollowDrone.Visibility = Visibility.Visible;
    }
}
