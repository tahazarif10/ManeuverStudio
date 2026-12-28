using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace ManeuverStudio;

public sealed class TelemetryTrace : FrameworkElement
{
    private readonly Queue<Point> samples = new(208);
    private Pen? pen;
    private static readonly Brush GridLine = new SolidColorBrush(Color.FromRgb(62, 69, 72));
    private double time;

    public void Add(double timestamp, double value)
    {
        if (!double.IsFinite(value)) return;
        time = timestamp;
        samples.Enqueue(new Point(timestamp, value));
        while (samples.Count > 1 && samples.Peek().X < time - 8)
            samples.Dequeue();
        if (IsVisible) InvalidateVisual();
    }

    public void Clear()
    {
        samples.Clear();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle((Brush)FindResource("Well"), null, new Rect(RenderSize));
        if (ActualWidth < 2 || ActualHeight < 2 || samples.Count == 0) return;
        pen ??= new Pen(Name=="SpeedTrace" ? Brushes.DeepSkyBlue : Brushes.Aquamarine, 2);
        var grid = new Pen(new SolidColorBrush(Color.FromRgb(34,49,66)), .7);
        for (int i=0;i<13;i++) dc.DrawLine(grid,new(ActualWidth*i/12,0),new(ActualWidth*i/12,ActualHeight));
        for (int i=0;i<5;i++) dc.DrawLine(grid,new(0,ActualHeight*i/4),new(ActualWidth,ActualHeight*i/4));
        double width = ActualWidth - 2, height = ActualHeight - 4;
        double minimum = Math.Min(0, samples.Min(p => p.Y));
        double maximum = Math.Max(minimum + .25, samples.Max(p => p.Y));
        var trace = new StreamGeometry();
        Point Coordinate(Point p) => new(32 + (width-31) * (p.X - time + 8) / 8,
            2 + height * (maximum - p.Y) / (maximum - minimum));
        using (var ctx = trace.Open())
        {
            ctx.BeginFigure(Coordinate(samples.Peek()), false, false);
            foreach (var point in samples.Skip(1))
                ctx.LineTo(Coordinate(point), true, false);
        }
        dc.DrawRectangle(GridLine, null, new Rect(0, ActualHeight - 1, ActualWidth, 1));
        foreach (double f in new[]{0d,.5,1d})
        {
            var label = new FormattedText((minimum+f*(maximum-minimum)).ToString("F2"),
                System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"),10,Brushes.LightSteelBlue,VisualTreeHelper.GetDpi(this).PixelsPerDip);
            dc.DrawText(label,new Point(2,(1-f)*(ActualHeight-label.Height)));
        }
        dc.DrawGeometry(null, pen, trace);
        dc.DrawEllipse(pen.Brush,null,Coordinate(samples.Last()),3,3);
        dc.DrawEllipse(pen.Brush, null, Coordinate(samples.Last()), 1.4, 1.4);
    }
}

public partial class MainWindow
{
    private void ResetFlightTelemetry()
    {
        AltitudeTrace.Clear();
        SpeedTrace.Clear();
        AltitudeReadout.Text = SpeedReadout.Text = VerticalSpeedReadout.Text = TimeReadout.Text =
            GateReadout.Text = CollisionReadout.Text = "—";
        GateProgress.Value = 0;
        FinishReadout.Text = "";
        TelemetryWarning.Visibility = Visibility.Collapsed;
        RangeTelemetry.Visibility = ActiveRobot.BuiltInSensors?.Contains("downward_range") == true
            ? Visibility.Visible : Visibility.Collapsed;
        RangeReadout.Text = "—";
        SetTelemetryState("Starting");
    }

    private void SetTelemetryState(string state)
    {
        if (TelemetryState.Text == state) return;
        TelemetryState.Text = state;
        TelemetryState.ToolTip = state;
        StudioMotion.Reveal(TelemetryState, StudioMotion.ControlMs);
    }

    private void UpdateFlightTelemetry(JsonElement frame)
    {
        double time = frame.GetProperty("time").GetDouble(), altitude = frame.GetProperty("altitude").GetDouble();
        AltitudeTrace.Add(time, altitude);
        TimeReadout.Text = $"{time:F2} s";
        AltitudeReadout.Text = $"{altitude:F3} m";
        if (frame.TryGetProperty("speed", out var speed))
        {
            SpeedTrace.Add(time, speed.GetDouble());
            SpeedReadout.Text = $"{speed.GetDouble():F3} m/s";
        }
        if (frame.TryGetProperty("verticalSpeed", out var vertical))
            VerticalSpeedReadout.Text = $"{vertical.GetDouble():+0.000;-0.000;0.000} m/s";
        if (frame.TryGetProperty("rangeM", out var range))
            RangeReadout.Text = range.ValueKind == JsonValueKind.Number ? $"{range.GetDouble():F3} m" : "—";
        SetTelemetryState(frame.GetProperty("state").GetString() ?? "");

        int collisions = 0;
        if (frame.GetProperty("race") is { ValueKind: JsonValueKind.Object } race)
        {
            var passed = race.GetProperty("gates_passed").GetInt32();
            var total = race.GetProperty("gate_count").GetInt32();
            collisions = race.GetProperty("collisions").GetInt32();
            GateReadout.Text = $"{passed}/{total}";
            CollisionReadout.Text = collisions.ToString();
            GateProgress.Maximum = Math.Max(1, total);
            GateProgress.Value = passed;
            var finish = race.GetProperty("finish_s");
            FinishReadout.Text = finish.ValueKind == JsonValueKind.Null ? "" : $"Finish {finish.GetDouble():F3} s";
        }
        bool dropout = !frame.GetProperty("cameraAvailable").GetBoolean();
        string warning = (dropout, collisions > 0) switch
        {
            (true, true) => $"Camera lost · {collisions} collisions",
            (true, false) => "Camera lost",
            (false, true) => $"Collision detected · {collisions}",
            _ => ""
        };
        if (warning != TelemetryWarning.Text) TelemetryWarning.Text = warning;
        TelemetryWarning.Visibility = warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
