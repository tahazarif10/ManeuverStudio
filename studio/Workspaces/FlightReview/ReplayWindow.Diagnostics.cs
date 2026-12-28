using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace ManeuverStudio;

internal sealed record DiagnosticReport(int SchemaVersion, DiagnosticFinding[] Findings);

internal sealed record DiagnosticFinding(string RuleId, string Severity, string Classification,
    double? StartS, double? EndS, JsonElement Evidence, string Explanation, string[] PossibleCauses)
{
    public string Heading => $"{Severity.ToUpperInvariant()} · {Classification.Replace('_', ' ')} · {RuleId}";
    public string Title => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(
        RuleId.Split('.').Last().Replace('_', ' '));
    public string Category => $"{Severity.ToUpperInvariant()}  ·  {Classification.Replace('_', ' ')}";
    public string Timing => StartS is double start && EndS is double end && start != end
        ? $"{start:F3}–{end:F3} s"
        : (StartS ?? EndS) is double time ? $"{time:F3} s" : "No recorded event time";
    public string RawTiming => StartS is double start && EndS is double end && start != end
        ? $"{ReplayWindow.ExactTime(start)}–{ReplayWindow.ExactTime(end)} s"
        : (StartS ?? EndS) is double time ? $"{ReplayWindow.ExactTime(time)} s" : "No recorded event time";
    public string RawEvidence => Evidence.ToString();
    private static string Display(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? number.ToString("G6", CultureInfo.InvariantCulture) : value.ToString();
    public string EvidenceText => Evidence.ValueKind == JsonValueKind.Object
        ? string.Join(" · ", Evidence.EnumerateObject().Select(property =>
            $"{property.Name.Replace('_', ' ')} {Display(property.Value)}"))
        : "";
    public string Possibilities => PossibleCauses is { Length: > 0 }
        ? $"Possible causes: {string.Join("; ", PossibleCauses)}"
        : "";
}

public partial class ReplayWindow
{
    private readonly string? simulatorRoot;
    private CancellationTokenSource? diagnosticCancellation;
    private double? diagnosticTime;
    private bool seekingDiagnostic;
    private ReviewPlotSeries[] diagnosticSeries = [];
    private string diagnosticUnit = "";

    internal static string ExactTime(double time) => time.ToString("R", CultureInfo.InvariantCulture);

    private GridLength diagnosticsPaneWidth = new(336);

    private void ToggleDiagnostics(object sender, RoutedEventArgs e)
    {
        bool show = DiagnosticsPanel.Visibility != Visibility.Visible;
        DiagnosticsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) diagnosticsPaneWidth = DiagnosticsWidth.Width;
        DiagnosticsWidth.MinWidth = show ? 270 : 0;
        DiagnosticsWidth.Width = show ? diagnosticsPaneWidth : new GridLength(0);
        DiagnosticsGap.Width = new GridLength(show ? 6 : 0);
        DiagnosticsSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticsToggle.Content = show ? "Hide diagnostics" : "Show diagnostics";
    }

    private async void StartDiagnostics(FlightRecording recording)
    {
        diagnosticCancellation?.Cancel();
        DiagnosticFindings.ItemsSource = null;
        if (simulatorRoot is null)
        {
            DiagnosticsStatus.Text = "The offline analyzer is unavailable.";
            return;
        }
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        diagnosticCancellation = cancellation;
        DiagnosticsStatus.Text = "Analyzing recording…";
        Process? process = null;
        try
        {
            var start = MainWindow.CreateWorkerStart(simulatorRoot, "flight_diagnostics.py");
            start.ArgumentList.Add(recording.DirectoryPath);
            process = Process.Start(start) ?? throw new IOException("The offline analyzer could not start.");
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancellation.Token);
            var errors = process.StandardError.ReadToEndAsync(cancellation.Token);
            await process.WaitForExitAsync(cancellation.Token);
            var result = await Task.WhenAll(output, errors);
            if (process.ExitCode != 0)
                throw new InvalidDataException(result[1]);
            var report = JsonSerializer.Deserialize<DiagnosticReport>(result[0], StudioProject.JsonOptions);
            if (report is not { SchemaVersion: 1, Findings: not null })
                throw new InvalidDataException("The diagnostics report has an unsupported format.");
            if (reviewClosed || diagnosticCancellation != cancellation) return;
            DiagnosticFindings.ItemsSource = report.Findings;
            DiagnosticsStatus.Text = report.Findings.Length == 0
                ? "No findings in the available telemetry."
                : $"{report.Findings.Length} findings";
        }
        catch (OperationCanceledException)
        {
            if (!reviewClosed && diagnosticCancellation == cancellation)
                DiagnosticsStatus.Text = "Analysis timed out.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                      or InvalidDataException or Win32Exception)
        {
            if (!reviewClosed && diagnosticCancellation == cancellation)
                DiagnosticsStatus.Text = $"Analysis unavailable. {ex.Message}";
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) { }
                process.Dispose();
            }
            if (diagnosticCancellation == cancellation) diagnosticCancellation = null;
        }
    }

    private void SelectDiagnosticFinding(object sender, SelectionChangedEventArgs e)
    {
        if (DiagnosticFindings.SelectedItem is not DiagnosticFinding item) return;
        if (item.RuleId.StartsWith("actuator.", StringComparison.Ordinal)
            || item.RuleId.StartsWith("controller.native.", StringComparison.Ordinal))
            DiagnosticChannel.SelectedIndex = 3;
        else if (item.Evidence.ValueKind == JsonValueKind.Object && item.Evidence.TryGetProperty("sensor", out var sensor))
            DiagnosticChannel.SelectedIndex = sensor.GetString() == "imu" ? 1 : 0;
        if ((item.StartS ?? item.EndS) is double time)
            Seek(TimePlot.IndexAt(time, nearest: true), time);
    }

    private sealed record RecordedSensorChannel(string Id, string Unit, ReviewPlotPoint[] Points);

    private void RebuildSensorChannels()
    {
        string? selected = ((DiagnosticChannel.SelectedItem as ComboBoxItem)?.Tag as RecordedSensorChannel)?.Id;
        foreach (var item in DiagnosticChannel.Items.OfType<ComboBoxItem>()
                     .Where(item => item.Tag is RecordedSensorChannel).ToArray())
            DiagnosticChannel.Items.Remove(item);
        if (original?.RobotModelId != StudioTelloConfiguration.Tello) return;

        var samples = original.Frames.SelectMany(frame => frame.PhysicsSteps).SelectMany(step =>
            step.SensorInputs switch
            {
                { ModuleSensors: { } sensors } => sensors,
                { ModuleTof: { } range } => [new RecordedSensorSample(SensorMount.Id, "distance", "m", 5,
                    range.TimeS, range.DistanceM, range.Valid ? "valid" : "no_return")],
                _ => [],
            });
        foreach (var group in samples.GroupBy(sample => sample.SensorId))
        {
            var first = group.First();
            var points = group.OrderBy(sample => sample.TimeS).Select(sample => new ReviewPlotPoint(
                sample.TimeS, sample.Status == "valid" ? sample.Value : null, sample.Status switch
                {
                    "out_of_range" => "Out of range",
                    "no_return" => "No return",
                    _ => null,
                })).ToArray();
            var item = new ComboBoxItem
            {
                Content = $"{group.Key} · {first.Kind} ({first.Unit})",
                Tag = new RecordedSensorChannel(group.Key, first.Unit, points),
            };
            DiagnosticChannel.Items.Add(item);
            if (group.Key == selected) DiagnosticChannel.SelectedItem = item;
        }
        if (DiagnosticChannel.SelectedIndex < 0) DiagnosticChannel.SelectedIndex = 0;
    }

    private void ChangeDiagnosticChannel(object sender, SelectionChangedEventArgs e) => RefreshDiagnosticPlot();

    private void RefreshDiagnosticPlot()
    {
        if (DiagnosticPlot is null || DiagnosticChannel is null || original is null) return;
        if (DiagnosticChannel.SelectedItem is ComboBoxItem { Tag: RecordedSensorChannel sensor })
        {
            diagnosticUnit = sensor.Unit;
            diagnosticSeries = [new(sensor.Id, sensor.Points)];
            DiagnosticPlot.Visibility = sensor.Points.Any(point => point.Value.HasValue)
                ? Visibility.Visible : Visibility.Collapsed;
            DiagnosticPlot.SetTelemetry(timeline, diagnosticSeries, diagnosticUnit);
            UpdateDiagnosticCursor((int)Timeline.Value);
            return;
        }
        var channel = DiagnosticChannel.SelectedIndex;
        var labels = channel switch
        {
            1 or 2 => new[] { "X", "Y", "Z" },
            3 when original.RobotModelId == StudioRobotRegistry.LegacyModelId && original.RotorCount == 4
                => new[] { "FL", "FR", "RR", "RL" },
            3 => Enumerable.Range(1, original.RotorCount).Select(index => $"Rotor {index}").ToArray(),
            _ => new[] { "Range" },
        };
        diagnosticUnit = channel switch { 1 => "m/s²", 2 => "rad/s", 3 => "control units", _ => "m" };
        var points = labels.Select(_ => new List<ReviewPlotPoint>()).ToArray();
        foreach (var step in original.Frames.SelectMany(frame => frame.PhysicsSteps))
        {
            var imu = step.SensorInputs?.Imu;
            var range = step.SensorInputs?.DownwardRange;
            double?[]? values;
            double time;
            switch (channel)
            {
                case 1:
                case 2:
                    values = imu is { Valid: true } && (channel == 1 ? imu.Acceleration : imu.AngularVelocity) is { } axes
                        ? axes.Select(value => (double?)value).ToArray() : null;
                    time = imu?.TimeS ?? step.TimeS;
                    break;
                case 3:
                    values = step.RotorCtrl.Select(value => (double?)value).ToArray();
                    time = step.TimeS;
                    break;
                default:
                    values = range is { Valid: true } ? [range.DistanceM] : null;
                    time = range?.TimeS ?? step.TimeS;
                    break;
            }
            for (int axis = 0; axis < labels.Length; axis++)
            {
                double? value = values is not null && axis < values.Length
                    && values[axis] is double candidate && double.IsFinite(candidate) ? candidate : null;
                var series = points[axis];
                if (series.Count == 0 || series[^1].TimeS < time)
                    series.Add(new(time, value));
            }
        }
        diagnosticSeries = labels.Select((label, i) => new ReviewPlotSeries(label, points[i].ToArray())).ToArray();
        DiagnosticPlot.Visibility = points.Any(series => series.Any(point => point.Value.HasValue))
            ? Visibility.Visible : Visibility.Collapsed;
        DiagnosticPlot.SetTelemetry(timeline, diagnosticSeries, diagnosticUnit);
        UpdateDiagnosticCursor((int)Timeline.Value);
    }

    private void UpdateDiagnosticCursor(int index)
    {
        if (index < 0 || index >= timeline.Length) return;
        double time = diagnosticTime ?? timeline[index].Time;
        DiagnosticPlot.SetCursor(index, timer.IsEnabled, diagnosticTime);
        if (diagnosticSeries.Length == 0) return;
        bool noSamples = DiagnosticChannel.SelectedItem is ComboBoxItem { Tag: RecordedSensorChannel }
            ? diagnosticSeries.All(series => series.Points.Length == 0)
            : DiagnosticPlot.Visibility == Visibility.Collapsed;
        DiagnosticPlotValues.Text = noSamples ? "No recorded samples for this channel"
            : string.Join(" · ", diagnosticSeries.Select(series => Describe(series, ExactReadouts.IsChecked == true)));
        DiagnosticPlotValues.ToolTip = string.Join(Environment.NewLine, diagnosticSeries.Select(series => Describe(series, true)));

        string Describe(ReviewPlotSeries series, bool raw)
        {
            var points = series.Points;
            int low = 0, high = points.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (points[middle].TimeS <= time + 1e-9) low = middle + 1;
                else high = middle;
            }
            if (low == 0 || time > original!.Frames[^1].TimeS + 1e-9)
                return $"{series.Label}: No recorded value";
            var point = points[low - 1];
            var timestamp = point.TimeS.ToString(raw ? "R" : "F3", CultureInfo.InvariantCulture);
            return point.Value is double value
                ? $"{series.Label}: {value.ToString(raw ? "R" : "G5", CultureInfo.InvariantCulture)} {diagnosticUnit} @ {timestamp} s"
                : point.MissingReason is { } reason
                    ? $"{series.Label}: {reason} @ {timestamp} s"
                    : $"{series.Label}: No recorded value";
        }
    }
}
