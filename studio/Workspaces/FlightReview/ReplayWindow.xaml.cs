using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Diagnostics;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ManeuverStudio;

public partial class ReplayWindow : UserControl
{
    private readonly DispatcherTimer timer = new();
    private FlightRecording? original;
    private FlightRecording? comparison;
    private ReplayMoment[] timeline = [];
    private TimelineEvent[] flightEvents = [];
    private int dropout = -1;
    private int? firstDifference;

    public ReplayWindow(string? lastRecording = null, string? recordingsDirectory = null,
                        string? simulatorRoot = null)
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Pause(); };
        timer.Interval = TimeSpan.FromMilliseconds(15);
        timer.Tick += (_, _) => AdvancePlayback();
        TimePlot.Scrub = (index, time) => Seek(index, time, keepViewport: true);
        Timeline.PreviewMouseDown += (_, _) => Pause();
        Timeline.PreviewKeyDown += (_, _) => Pause();
        if (lastRecording is not null)
        {
            Loaded += LoadInitialRecording;
            async void LoadInitialRecording(object sender, RoutedEventArgs e)
            {
                Loaded -= LoadInitialRecording;
                await LoadRecording(lastRecording, false);
            }
        }
        RecordingsDirectory = recordingsDirectory;
        this.simulatorRoot = simulatorRoot;
    }

    private string? RecordingsDirectory { get; set; }
    internal void EndReview()
    {
        reviewClosed = true;
        diagnosticCancellation?.Cancel();
        Pause();

    }

    private async void OpenOriginal(object sender, RoutedEventArgs e) => await PickRecording(false);
    private async void OpenComparison(object sender, RoutedEventArgs e) => await PickRecording(true);

    private async Task PickRecording(bool compare)
    {
        Pause();
        var picker = new OpenFileDialog
        {
            Title = compare ? "Open comparison recording" : "Open flight recording",
            Filter = "Flight telemetry (telemetry.jsonl)|telemetry.jsonl",
        };
        if (Directory.Exists(RecordingsDirectory))
            picker.InitialDirectory = RecordingsDirectory;
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            await LoadRecording(picker.FileName, compare);
    }

    private async Task LoadRecording(string path, bool compare)
    {
        Pause();
        IsEnabled = false;
        try
        {
            var recording = await Task.Run(() => FlightRecording.Load(path));
            RecordingsDirectory = Path.GetDirectoryName(path);
            if (compare)
                comparison = recording;
            else
            {
                original = recording;
                comparison = null;
            }
            RebuildTimeline();
            if (!compare) StartDiagnostics(recording);
        }
        catch (Exception ex) when (IsRecordingError(ex))
        {
            Status.Text = ex.Message;
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private void ClearComparison(object sender, RoutedEventArgs e)
    {
        Pause();
        comparison = null;
        RebuildTimeline();
    }

    private void RebuildTimeline()
    {
        diagnosticTime = null;
        var oldTime = timeline.Length == 0 ? 0 : timeline[(int)Timeline.Value].Tick;
        timeline = ReplayMoment.Align(original!, comparison);
        firstDifference = null;
        dropout = Array.FindIndex(timeline, moment => moment.Dropout);
        var index = Array.FindIndex(timeline, moment => moment.Tick >= oldTime);
        BeforeTitle.Text = $"{original!.Name} · {original.RobotLabel}";
        AfterTitle.Text = comparison is null ? "" : $"{comparison.Name} · {comparison.RobotLabel}";
        bool comparing = comparison is not null;
        BeforeWidth.Width = new GridLength(1, GridUnitType.Star);
        CompareWidth.MinWidth = comparing ? 150 : 0;
        CompareWidth.Width = comparing ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        CompareGap.Width = new GridLength(comparing ? 6 : 0);
        CompareSplitter.Visibility = comparing ? Visibility.Visible : Visibility.Collapsed;
        ComparePanel.Visibility = DeltaPanel.Visibility = comparison is null ? Visibility.Collapsed : Visibility.Visible;
        if (comparison is not null) RevealReviewPane(ComparePanel);
        CompareButton.IsEnabled = true;
        ClearButton.IsEnabled = DifferenceButton.IsEnabled = comparison is not null;
        DropoutButton.IsEnabled = dropout >= 0;
        DropoutButton.ToolTip = dropout < 0 ? "No recorded camera dropout" : $"{timeline[dropout].Time:F3} s";
        flightEvents = TimelineEvent.Collect(timeline, comparison is not null);
        EventsLabel.Text = flightEvents.Length == 0 ? "No flight events recorded" : "Flight events";
        EventButtons.ItemsSource = flightEvents;
        EventStrip.Visibility = !reviewEventsShown || flightEvents.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var hasForward = timeline.Any(moment => moment.Before?.ForwardCamera is not null
                                              || moment.After?.ForwardCamera is not null);
        var hasDownward = timeline.Any(moment => moment.Before?.Image is not null || moment.After?.Image is not null);
        var hasOverview = timeline.Any(moment => moment.Before?.OverviewImage is not null
                                               || moment.After?.OverviewImage is not null);
        RecordedOverview.Visibility = hasOverview ? Visibility.Visible : Visibility.Collapsed;
        bool hasModuleCamera = original.HasModuleCamera || comparison?.HasModuleCamera == true;
        RecordedModuleCamera.Visibility = hasModuleCamera ? Visibility.Visible : Visibility.Collapsed;
        RecordedCamera.IsEnabled = (hasForward && hasDownward) || hasOverview || hasModuleCamera;
        if (!hasForward)
            RecordedCamera.SelectedIndex = 0;
        else if (!hasDownward || comparison is null && original.Frames.Any(frame => frame.ForwardCamera?.Gate is not null))
            RecordedCamera.SelectedIndex = 1;
        Timeline.Maximum = timeline.Length - 1;
        Timeline.Value = index < 0 ? 0 : index;
        TimePlot.SetRecording(timeline, flightEvents, comparison is not null);
        RebuildSensorChannels();
        RefreshDiagnosticPlot();
        ShowFrame();
    }

    private void SeekFlightEvent(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TimelineEvent item } button)
        {
            StudioMotion.Reveal(button, StudioMotion.SelectionMs);
            Seek(item.FrameIndex, item.TimeS);
        }
    }

    private void PreviousEvent(object sender, RoutedEventArgs e) => SeekAdjacentEvent(false);
    private void NextEvent(object sender, RoutedEventArgs e) => SeekAdjacentEvent(true);

    private TimelineEvent? AdjacentEvent(bool next, double time)
    {
        int low = 0, high = flightEvents.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            var at = flightEvents[middle].TimeS;
            if (at < time || next && at == time) low = middle + 1;
            else high = middle;
        }
        int index = next ? low : low - 1;
        return index >= 0 && index < flightEvents.Length ? flightEvents[index] : null;
    }

    private void SeekAdjacentEvent(bool next)
    {
        if (timeline.Length == 0) return;
        var item = AdjacentEvent(next, diagnosticTime ?? timeline[(int)Timeline.Value].Time);
        if (item is not null) Seek(item.FrameIndex, item.TimeS);
    }

    private void ChangePrecision(object sender, RoutedEventArgs e) => ShowFrame();

    private void ConstrainPlaybackPane(object sender, SizeChangedEventArgs e) =>
        PlaybackRow.MaxHeight = Math.Clamp(e.NewSize.Height - 266, PlaybackRow.MinHeight, 350);

    private string DisplayTime(double time) => ExactReadouts.IsChecked == true ? ExactTime(time) : $"{time:F3}";

    private void TimelineChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!seekingDiagnostic) diagnosticTime = null;
        ShowFrame();
    }
    private void RecordedCameraChanged(object sender, SelectionChangedEventArgs e) => ShowFrame();

    private int frameRequest;
    private bool presentingFrame;
    private bool reviewClosed;

    private async void ShowFrame()
    {
        if (timeline.Length == 0 || reviewClosed) return;
        ++frameRequest;
        if (presentingFrame) return;
        presentingFrame = true;
        try
        {
            int captured;
            do
            {
                captured = frameRequest;
                var index = Math.Min((int)Timeline.Value, timeline.Length - 1);
                var moment = timeline[index];
                var before = original!;
                var after = comparison;
                bool forward = RecordedCamera.SelectedIndex == 1;
                bool overview = RecordedCamera.SelectedItem == RecordedOverview;
                bool moduleCamera = RecordedCamera.SelectedItem == RecordedModuleCamera;
                double sampleTime = diagnosticTime ?? moment.Time;
                try
                {
                    var images = await Task.Run(() =>
                    {
                        var leftSample = moduleCamera ? before.ModuleCameraAt(sampleTime) : null;
                        var rightSample = moduleCamera ? after?.ModuleCameraAt(sampleTime) : null;
                        var left = moduleCamera ? ReadModuleCamera(before, leftSample)
                            : ReadSide(before, moment.Before, forward, overview);
                        var right = after is null ? null : moduleCamera ? ReadModuleCamera(after, rightSample)
                            : ReadSide(after, moment.After, forward, overview);
                        var delta = after is null ? null : ((string Caption, ReviewDeltaRow[] Rows)?)DescribeDelta(moment, left, right, forward, before.CanCompareInputs(after));
                        return (Left: left, Right: right, Delta: delta, LeftSample: leftSample, RightSample: rightSample);
                    });
                    if (reviewClosed || captured != frameRequest) continue;
                    if (moduleCamera)
                        ShowModuleCamera(images.LeftSample, BeforeImage, BeforeDetails, BeforeAvailability, images.Left);
                    else
                        ShowSide(moment.Before, BeforeImage, BeforeDetails, BeforeAvailability, forward, overview, images.Left);
                    if (images.Delta is { } delta)
                    {
                        if (moduleCamera)
                            ShowModuleCamera(images.RightSample, AfterImage, AfterDetails, AfterAvailability, images.Right);
                        else
                            ShowSide(moment.After, AfterImage, AfterDetails, AfterAvailability, forward, overview, images.Right);
                        DeltaDetails.Text = delta.Caption;
                        DeltaRows.ItemsSource = delta.Rows;
                        DeltaDetails.SetResourceReference(TextBlock.ForegroundProperty,
                            delta.Caption.StartsWith("Difference", StringComparison.Ordinal) ? "Editing" : "Muted");
                    }
                    TimePlot.SetCursor(index, timer.IsEnabled, diagnosticTime);
                    UpdateDiagnosticCursor(index);
                    PreviousButton.IsEnabled = index > 0;
                    NextButton.IsEnabled = index < timeline.Length - 1;
                    PlayButton.IsEnabled = timeline.Length > 1;
                    Status.ToolTip = $"Exact time · {ExactTime(diagnosticTime ?? moment.Time)} s";
                    PreviousEventButton.IsEnabled = AdjacentEvent(false, diagnosticTime ?? moment.Time) is not null;
                    NextEventButton.IsEnabled = AdjacentEvent(true, diagnosticTime ?? moment.Time) is not null;
                    string position = after is not null ? $"Aligned {DisplayTime(moment.Time)} s"
                        : $"{DisplayTime(moment.Before?.TimeS ?? moment.Time)} s";
                    Status.Text = diagnosticTime is double eventTime
                        ? $"Event {DisplayTime(eventTime)} s   ·   Nearest frame {DisplayTime((moment.Before ?? moment.After)?.TimeS ?? moment.Time)} s"
                        : $"{position}   ·   Frame {index + 1:N0} of {timeline.Length:N0}";
                }
                catch (Exception ex) when (IsRecordingError(ex))
                {
                    if (captured != frameRequest || reviewClosed) continue;
                    Pause();
                    Status.Text = ex.Message;
                }
            } while (!reviewClosed && captured != frameRequest);
        }
        finally
        {
            presentingFrame = false;
        }
    }

    private static BitmapSource? ReadModuleCamera(FlightRecording recording, RecordedModuleCamera? sample)
    {
        if (sample is not { Status: "valid", Image: { } path }) return null;
        try { return recording.Image(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private void ShowModuleCamera(RecordedModuleCamera? sample, Image image, TextBlock detail,
        TextBlock availability, BitmapSource? raw)
    {
        image.Source = raw;
        availability.Text = sample is null ? "No experimental camera frame at this time"
            : sample.Status == "render_error" ? "Experimental camera render failed"
            : raw is null ? "Recorded image unavailable" : "";
        availability.Visibility = availability.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        detail.Text = sample is not null ? $"{sample.SensorId} · Capture {DisplayTime(sample.TimeS)} s" : "";
    }

    private static BitmapSource? ReadSide(FlightRecording recording, FlightFrame? frame, bool forward, bool overview = false)
    {
        var imagePath = overview ? frame?.OverviewImage : forward ? frame?.ForwardCamera?.Image : frame?.Image;
        if (imagePath is null) return null;
        try { return recording.Image(imagePath); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private void ShowSide(FlightFrame? frame, Image image, TextBlock detail, TextBlock availability,
                          bool forward, bool overview, BitmapSource? raw)
    {
        image.Source = forward && raw is not null && frame?.ForwardCamera?.Gate is { } overlay
            ? DrawGate(raw, overlay) : raw;
        var notice = frame is null ? "No recorded frame at this time"
            : overview && frame.OverviewImage is null ? "No 3D flight view recorded"
            : forward && frame.ForwardCamera is null ? "No forward camera recorded"
            : !overview && !forward && frame.Image is null ? "No downward camera recorded"
            : !overview && !forward && !frame.CameraAvailable ? "Recorded camera dropout"
            : raw is null ? "Recorded image unavailable" : "";
        availability.Text = notice;
        availability.Visibility = notice.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (frame is null)
        {
            detail.Text = "";
            return;
        }
        var step = frame.PhysicsSteps[^1];
        var status = overview ? "3D flight view" : forward ? DescribeGate(frame.ForwardCamera)
            : $"{(!frame.CameraAvailable ? "CAMERA DROPOUT" : frame.DxPx is null ? "Marker not found" : "Downward camera")}"
              + $"   Δx {SignedPixel(frame.DxPx)} px   Δy {SignedPixel(frame.DyPx)} px";
        detail.Text = $"""
            Frame {DisplayTime(frame.TimeS)} s   ·   {status}
            Altitude {frame.AltitudeM:F3} m   /   {frame.LandingState}
            Applied at {DisplayTime(step.TimeS)} s   Rotors [{Values(step.RotorCtrl)}] N
            Force [{Values(step.BodyWrench[..3])}] N   Torque [{Values(step.BodyWrench[3..])}] N·m
            Targets [{Values(frame.TargetHorizontalVelocityMS)}] m/s   /   {frame.TargetAltitudeM:F3} m
            """;
        if (frame.Race is { } race)
        {
            var time = race.FinishS is { } finish ? $"Finish {finish:F3} s" : $"Elapsed {race.ElapsedS:F3} s";
            detail.Text += $"\nGates {race.GatesPassed}/{race.GateCount}   /   Collisions {race.Collisions}   /   {time}";
            foreach (var item in race.Events)
                detail.Text += $"\n{item.TimeS:F3} s   {item.Kind}   object {item.Object}";
        }
    }

    private static BitmapSource DrawGate(BitmapSource raw, GateDetection gate)
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawImage(raw, new Rect(0, 0, raw.PixelWidth, raw.PixelHeight));
            var box = new Rect(gate.Box[0], gate.Box[1], gate.Box[2], gate.Box[3]);
            context.DrawRectangle(null, new Pen(Brushes.Black, 5), box);
            context.DrawRectangle(null, new Pen(Brushes.Gold, 2), box);
            context.DrawEllipse(Brushes.Gold, null, new Point(box.X + box.Width / 2, box.Y + box.Height / 2), 3, 3);
        }
        var result = new RenderTargetBitmap(raw.PixelWidth, raw.PixelHeight, 96, 96, PixelFormats.Pbgra32);
        result.Render(visual);
        result.Freeze();
        return result;
    }

    private static string DescribeGate(ForwardCamera? camera)
    {
        if (camera is null)
            return "Forward camera was not recorded.";
        if (camera.Gate is not { } gate)
            return "Forward camera   /   No detection recorded at this frame";
        return $"Gate   Δx {gate.DxPx:+0.0;-0.0;0.0} px   Δy {gate.DyPx:+0.0;-0.0;0.0} px"
            + $"\nAlignment   Y {gate.LateralM:+0.000;-0.000;0.000} m   Z {gate.VerticalM:+0.000;-0.000;0.000} m";
    }

    private sealed record ReviewDeltaRow(string Label, string Value);

    private static (string Caption, ReviewDeltaRow[] Rows) DescribeDelta(ReplayMoment moment, BitmapSource? left,
        BitmapSource? right, bool forward, bool compareInputs)
    {
        if (moment.Before is null || moment.After is null)
            return ("Difference · Missing frame", [new("Availability", "Signed deltas unavailable at this timestamp.")]);
        var delta = FrameDelta.Between(moment.Before, moment.After, compareInputs);
        var sameImage = left is null || right is null ? left == right : FlightRecording.SamePixels(left, right);
        var before = moment.Before.ForwardCamera;
        var after = moment.After.ForwardCamera;
        var detectionChanged = forward && before is not null && after is not null && !before.MatchesDetection(after);
        var caption = delta.Changed || !sameImage || detectionChanged ? "Difference" : "Match";
        var cameraLabel = left is null || right is null ? "Selected camera unavailable"
            : $"Camera pixels {(sameImage ? "match" : "differ")}";
        var gateDelta = forward && before?.Gate is { } a && after?.Gate is { } b
            ? $"\nGate Δx {Signed(b.DxPx - a.DxPx)} px   Δy {Signed(b.DyPx - a.DyPx)} px"
              + $"   Y {Signed(b.LateralM - a.LateralM)} m   Z {Signed(b.VerticalM - a.VerticalM)} m"
            : detectionChanged ? "\nGate detection differs" : "";
        int rotorCount = moment.Before.PhysicsSteps[^1].RotorCtrl.Length;
        var peak = delta.PeakInputs is { } peaks
            ? $"{peaks[..rotorCount].DefaultIfEmpty().Max():F6} N rotor  /  {peaks[rotorCount..(rotorCount + 3)].Max():F6} N force  /  {peaks[(rotorCount + 3)..].Max():F6} N·m torque"
            : "step counts differ";
        var motorInputs = delta.LastInputs is { } inputs
            ? $"Rotors [{Values(inputs[..rotorCount], true)}] N   Peak {peak}"
            : "Unavailable for different robot models or actuator counts";
        var bodyWrench = delta.LastInputs is { } wrench
            ? $"Force [{Values(wrench[rotorCount..(rotorCount + 3)], true)}] N   Torque [{Values(wrench[(rotorCount + 3)..], true)}] N·m"
            : "Unavailable for different robot models or actuator counts";
        return ($"{caption}  ·  {cameraLabel}  ·  Comparison − Original",

            [
                new("Position", $"Δx {SignedPixel(delta.Dx)} px   Δy {SignedPixel(delta.Dy)} px   Altitude {Signed(delta.Altitude)} m"),
                new("Motor inputs", motorInputs),
                new("Body wrench", bodyWrench),
                new("Targets", $"Velocity [{Values(delta.Velocity, true)}] m/s   Altitude {Signed(delta.TargetAltitude)} m"),
                .. (gateDelta.Length == 0 ? Array.Empty<ReviewDeltaRow>() : [new("Gate detection", gateDelta.Trim())]),
            ]);
    }

    private bool reviewEventsShown = true;
    private bool reviewDetailsShown = true;

    private void ToggleReviewEvents(object sender, RoutedEventArgs e)
    {
        reviewEventsShown = !reviewEventsShown;
        ReviewEventToggle.Content = reviewEventsShown ? "Hide events" : "Show events";
        EventStrip.Visibility = reviewEventsShown && flightEvents.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (reviewEventsShown) RevealReviewPane(EventStrip);
    }

    private void ToggleReviewInfo(object sender, RoutedEventArgs e)
    {
        reviewDetailsShown = !reviewDetailsShown;
        ReviewInfoToggle.Content = reviewDetailsShown ? "Hide details" : "Show details";
        BeforeInfo.Visibility = AfterInfo.Visibility = reviewDetailsShown ? Visibility.Visible : Visibility.Collapsed;
        DeltaRows.Visibility = reviewDetailsShown ? Visibility.Visible : Visibility.Collapsed;
        if (reviewDetailsShown)
        {
            RevealReviewPane(BeforeInfo);
            RevealReviewPane(AfterInfo);
        }
    }

    private void RevealReviewPane(FrameworkElement pane)
    {
        if (!StudioMotion.Enabled || !pane.IsVisible) return;
        StudioMotion.Reveal(pane, StudioMotion.PanelMs);
    }

    private static string SignedPixel(int? value) => value?.ToString("+0;-0;0") ?? "—";
    private static string Signed(double value) => value.ToString("+0.000000;-0.000000;0.000000");
    private static string Values(IEnumerable<double> values, bool signed = false) =>
        string.Join(", ", values.Select(value => signed ? Signed(value) : value.ToString("F3")));

    private readonly Stopwatch playbackClock = new();
    private double playbackTime;
    private double playbackRate = 1;

    private void FitTimeline(object sender, RoutedEventArgs e) => TimePlot.Fit();

    private void ChangePlaybackSpeed(object sender, SelectionChangedEventArgs e)
    {
        if (PlaybackSpeed?.SelectedItem is not ComboBoxItem { Tag: string rate }) return;
        if (timer.IsEnabled)
        {
            playbackTime += playbackClock.Elapsed.TotalSeconds * playbackRate;
            playbackClock.Restart();
        }
        playbackRate = double.Parse(rate, System.Globalization.CultureInfo.InvariantCulture);
    }

    private void PlayPause(object sender, RoutedEventArgs e)
    {
        if (timer.IsEnabled) { Pause(); return; }
        if (timeline.Length < 2) return;
        if (Timeline.Value >= Timeline.Maximum) Timeline.Value = 0;
        diagnosticTime = null;
        playbackTime = timeline[(int)Timeline.Value].Time;
        playbackClock.Restart();
        PlayButton.Content = "Pause";
        PlayButton.Glyph = Geometry.Parse("M5,3 V13 M11,3 V13");
        StudioMotion.Reveal(PlayButton, StudioMotion.ControlMs);
        timer.Start();
    }

    private void AdvancePlayback()
    {
        var time = playbackTime + playbackClock.Elapsed.TotalSeconds * playbackRate;
        var index = TimePlot.IndexAt(time, nearest: false);
        if (index >= 0) Timeline.Value = index;
        if (index >= timeline.Length - 1) Pause();
    }

    private void Pause()
    {
        if (!timer.IsEnabled) return;
        timer.Stop();
        playbackClock.Stop();
        PlayButton.Content = "Play";
        PlayButton.Glyph = Geometry.Parse("M5,2 L13,8 L5,14 Z");
        StudioMotion.Reveal(PlayButton, StudioMotion.ControlMs);
    }

    private void Previous(object sender, RoutedEventArgs e) => Seek((int)Timeline.Value - 1);
    private void Next(object sender, RoutedEventArgs e) => Seek((int)Timeline.Value + 1);
    private void JumpDropout(object sender, RoutedEventArgs e)
    {
        var item = flightEvents.FirstOrDefault(eventItem => eventItem.FrameIndex == dropout &&
                                                           eventItem.Kind == "Camera dropout");
        Seek(dropout, item?.TimeS);
    }

    private void Seek(int index, double? exactTime = null, bool keepViewport = false)
    {
        Pause();
        if (index >= 0 && index < timeline.Length)
        {
            diagnosticTime = exactTime;
            if (exactTime is double time) TimePlot.EnsureTimeVisible(time);
            else if (!keepViewport) TimePlot.EnsureVisible(index);
            seekingDiagnostic = exactTime is not null;
            try
            {
                if (Timeline.Value == index) ShowFrame();
                else Timeline.Value = index;
            }
            finally { seekingDiagnostic = false; }
        }
    }

    private async void JumpDifference(object sender, RoutedEventArgs e)
    {
        Pause();
        if (original is null || comparison is null)
            return;
        IsEnabled = false;
        try
        {
            if (firstDifference is null)
            {
                Status.Text = "Looking for the first difference…";
                var (left, right, moments) = (original, comparison, timeline);
                firstDifference = await Task.Run(() => Array.FindIndex(moments, moment =>
                    moment.Before is null || moment.After is null
                    || FrameDelta.Between(moment.Before, moment.After, left.CanCompareInputs(right)).Changed
                    || !left.SameImage(moment.Before.Image, right, moment.After.Image)
                    || ForwardDiffers(left, right, moment.Before.ForwardCamera, moment.After.ForwardCamera)));
            }
            if (firstDifference < 0)
                Status.Text = "No differences found.";
            else
            {
                Seek(firstDifference.Value);
                ShowFrame();
            }
        }
        catch (Exception ex) when (IsRecordingError(ex))
        {
            Status.Text = ex.Message;
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private static bool ForwardDiffers(FlightRecording left, FlightRecording right,
        ForwardCamera? before, ForwardCamera? after) => before is null || after is null
        ? before != after
        : !before.MatchesDetection(after) || !left.SameImage(before.Image, right, after.Image);

    private static bool IsRecordingError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or NotSupportedException or FormatException;
}
