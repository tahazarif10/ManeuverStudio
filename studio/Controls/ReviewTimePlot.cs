using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ManeuverStudio;

internal sealed record ReviewPlotPoint(double TimeS, double? Value, string? MissingReason = null);
internal sealed record ReviewPlotSeries(string Label, ReviewPlotPoint[] Points);

public sealed class ReviewTimePlot : FrameworkElement
{
    private const double MarginX = 8;
    private const double Ruler = 22;
    private const double ChartTop = 42;
    private static readonly Brush Original = Brushes.Turquoise;
    private static readonly Brush Comparison = Brushes.Goldenrod;
    private static readonly Brush Alert = Brushes.Salmon;
    private static readonly Typeface Type = new("Cascadia Mono, Consolas");
    private ReplayMoment[] frames = [];
    private TimelineEvent[] events = [];
    private double fullStart, fullEnd, start, end, lower, upper;
    private int cursor = -1;
    private double? exactCursor;
    private ReviewPlotSeries[]? telemetry;
    private string? telemetryUnit;
    private static readonly Brush[] TelemetryColors = [Original, Comparison, Alert, Brushes.LightSteelBlue];
    private bool compare;
    private DrawingGroup? background;
    private Point anchor;
    private double panStart;
    private MouseButton dragButton;
    internal Action<int, double?>? Scrub { get; set; }
    private double PlotWidth => Math.Max(1, ActualWidth - MarginX * 2);
    private double PlotHeight => Math.Max(1, ActualHeight - ChartTop - 15);
    private double X(double time) => MarginX + (time - start) / (end - start) * PlotWidth;
    private double Time(double x) => start + Math.Clamp((x - MarginX) / PlotWidth, 0, 1) * (end - start);
    private double Y(double altitude) => ChartTop + (upper - altitude) / (upper - lower) * PlotHeight;

    internal void SetRecording(ReplayMoment[] timeline, TimelineEvent[] items, bool comparing)
    {
        telemetry = null;
        frames = timeline;
        events = items;
        compare = comparing;
        cursor = -1;
        exactCursor = null;
        if (frames.Length != 0)
        {
            fullStart = Math.Min(0, frames[0].Time);
            fullEnd = Math.Max(fullStart + .001, frames[^1].Time);
            lower = 0;
            upper = .25;
            foreach (var frame in frames)
            {
                if (frame.Before is { } before) Include(before.AltitudeM);
                if (frame.After is { } after) Include(after.AltitudeM);
            }
        }
        Fit();

        void Include(double value)
        {
            lower = Math.Min(lower, value);
            upper = Math.Max(upper, value);
        }
    }

    internal void SetTelemetry(ReplayMoment[] timeline, ReviewPlotSeries[] series, string unit)
    {
        frames = timeline;
        events = [];
        compare = false;
        telemetry = series;
        telemetryUnit = unit;
        fullStart = 0;
        fullEnd = frames.Length == 0 ? .001 : Math.Max(.001, frames[^1].Time);
        lower = double.PositiveInfinity;
        upper = double.NegativeInfinity;
        foreach (var trace in series)
            foreach (var point in trace.Points)
                if (point.Value is double value)
                {
                    lower = Math.Min(lower, value);
                    upper = Math.Max(upper, value);
                }
        if (!double.IsFinite(lower)) (lower, upper) = (0, 1);
        else if (lower == upper)
        {
            var padding = Math.Max(.05, Math.Abs(lower) * .05);
            lower -= padding;
            upper += padding;
        }
        Fit();
    }

    internal void Fit()
    {
        start = fullStart;
        end = fullEnd;
        Refresh();
    }

    internal void EnsureVisible(int index)
    {
        if (index < 0 || index >= frames.Length) return;
        EnsureTimeVisible(frames[index].Time);
    }

    internal void EnsureTimeVisible(double time)
    {
        if (time < start || time > end) SetRange(time - (end - start) / 2, end - start);
    }

    internal void SetCursor(int index, bool follow, double? exactTime = null)
    {
        cursor = index;
        exactCursor = exactTime;
        if (exactTime is double time) EnsureTimeVisible(time);
        else if (follow) EnsureVisible(index);
        InvalidateVisual();
    }

    internal int IndexAt(double time, bool nearest)
    {
        if (frames.Length == 0) return -1;
        int low = 0, high = frames.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (frames[middle].Time <= time) low = middle + 1;
            else high = middle;
        }
        int index = Math.Max(0, low - 1);
        if (nearest && index + 1 < frames.Length &&
            Math.Abs(frames[index + 1].Time - time) < Math.Abs(frames[index].Time - time))
            index++;
        return index;
    }

    private void SetRange(double from, double span)
    {
        if (fullEnd <= fullStart) return;
        span = Math.Min(fullEnd - fullStart, Math.Max(.15, span));
        start = Math.Clamp(from, fullStart, Math.Max(fullStart, fullEnd - span));
        end = start + span;
        Refresh();
    }

    private void Refresh()
    {
        background = null;
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Refresh();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        dc.DrawRectangle((Brush)FindResource("Well"), null, new Rect(RenderSize));
        if (frames.Length == 0 || end <= start) return;
        background ??= DrawBackground();
        dc.DrawDrawing(background);
        if (cursor < 0 || cursor >= frames.Length) return;
        var i = frames[cursor];
        var time = exactCursor ?? i.Time;
        if (time < start || time > end) return;
        double x = X(time);
        var ink = (Brush)FindResource("Text");
        dc.DrawLine(new Pen(ink, 1), new Point(x, 2), new Point(x, ActualHeight - 14));
        if (telemetry is null && i.Time >= start && i.Time <= end)
        {
            if (i.Before is { } a) dc.DrawEllipse(Original, null, new Point(X(i.Time), Y(a.AltitudeM)), 3, 3);
            if (i.After is { } b) dc.DrawEllipse(Comparison, null, new Point(X(i.Time), Y(b.AltitudeM)), 3, 3);
        }
        foreach (var item in events)
            if (item.FrameIndex == cursor)
                dc.DrawEllipse(null, new Pen(ink, 1), new Point(X(item.TimeS), EventY(item) + 4), 5, 5);
    }

    private DrawingGroup DrawBackground()
    {
        var group = new DrawingGroup();
        using var dc = group.Open();
        var muted = (Brush)FindResource("Muted");
        var line = new Pen((Brush)FindResource("Line"), 1);
        var span = end - start;
        var estimate = span / Math.Max(2, PlotWidth / 96);
        double power = Math.Pow(10, Math.Floor(Math.Log10(estimate)));
        double unit = new[] { power, 2 * power, 5 * power, 10 * power }.First(step => step >= estimate);
        double first = Math.Ceiling(start / unit) * unit;
        for (double t = first; t <= end; t += unit)
        {
            double x = X(t);
            dc.DrawLine(line, new Point(x, Ruler - 5), new Point(x, ActualHeight - 14));
            Label(dc, $"{t:0.###} s", x + 3, 2, muted);
        }
        dc.DrawLine(line, new Point(MarginX, Ruler), new Point(ActualWidth - MarginX, Ruler));
        foreach (var item in events)
        {
            if (item.TimeS < start || item.TimeS > end) continue;
            var brush = item.Kind is "Collision" or "Camera dropout" ? Alert :
                item.Source == "Comparison" ? Comparison : Original;
            double x = X(item.TimeS), y = EventY(item);
            dc.DrawRectangle(brush, null, new Rect(x - 2, y, 4, 8));
        }
        dc.PushClip(new RectangleGeometry(new Rect(MarginX, ChartTop - 1, PlotWidth, PlotHeight + 2)));
        if (telemetry is null)
        {
            Trace(false, Original);
            if (compare) Trace(true, Comparison);
        }
        else
            for (int i = 0; i < telemetry.Length; i++)
                DrawTrace(dc, telemetry[i].Points, TelemetryColors[i % TelemetryColors.Length]);
        dc.Pop();
        if (telemetry is null)
            Label(dc, $"Altitude (m)  {lower:0.###}–{upper:0.###}", MarginX, ActualHeight - 14, muted);
        else if (telemetry.All(series => series.Points.All(point => point.Value is null)))
            Label(dc, "No recorded measurements", MarginX, ChartTop, muted);
        else
            Label(dc, $"{lower:0.###}–{upper:0.###} {telemetryUnit}", MarginX, ActualHeight - 14, muted);
        if (compare)
        {
            Label(dc, "Original", ActualWidth - 142, ActualHeight - 14, Original);
            Label(dc, "Comparison", ActualWidth - 76, ActualHeight - 14, Comparison);
        }
        return group;

        void Trace(bool after, Brush color)
        {
            int begin = Math.Max(0, IndexAt(start, false));
            int last = Math.Min(frames.Length - 1, IndexAt(end, false) + 1);
            DrawTrace(dc, Enumerable.Range(begin, last - begin + 1).Select(index =>
            {
                var moment = frames[index];
                return new ReviewPlotPoint(moment.Time, (after ? moment.After : moment.Before)?.AltitudeM);
            }), color);
        }
    }

    private void DrawTrace(DrawingContext dc, IEnumerable<ReviewPlotPoint> points, Brush color)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            bool newLine = true;
            foreach (var point in points)
            {
                if (point.Value is not double value || !double.IsFinite(value))
                {
                    newLine = true;
                    continue;
                }
                var position = new Point(X(point.TimeS), Y(value));
                if (newLine) context.BeginFigure(position, false, false);
                else context.LineTo(position, true, false);
                newLine = false;
            }
        }
        dc.DrawGeometry(null, new Pen(color, 1.25), geometry);
    }

    private static double EventY(TimelineEvent item) => item.Source == "Comparison" ? 32 : 23;

    private void Label(DrawingContext dc, string label, double x, double y, Brush brush)
    {
        var text = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            Type, 11, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        if (x + text.Width <= ActualWidth) dc.DrawText(text, new Point(x, y));
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (frames.Length == 0) return;
        double span = end - start;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            SetRange(start - e.Delta / 120d * span / 8, span);
        else
        {
            var x = e.GetPosition(this).X;
            var fraction = Math.Clamp((x - MarginX) / PlotWidth, 0, 1);
            var next = Math.Min(fullEnd - fullStart, Math.Max(.15, span * Math.Pow(.8, e.Delta / 120d)));
            SetRange(Time(x) - next * fraction, next);
        }
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        if (frames.Length == 0 || !CaptureMouse()) return;
        anchor = e.GetPosition(this);
        panStart = start;
        dragButton = e.ChangedButton;
        if (dragButton == MouseButton.Left)
        {
            var nearby = events.FirstOrDefault(item => Math.Abs(EventY(item) + 4 - anchor.Y) <= 5 &&
                                                       Math.Abs(X(item.TimeS) - anchor.X) <= 5);
            Scrub?.Invoke(nearby?.FrameIndex ?? IndexAt(Time(anchor.X), true), nearby?.TimeS);
        }
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var point = e.GetPosition(this);
        if (!IsMouseCaptured) return;
        if (dragButton == MouseButton.Left) Scrub?.Invoke(IndexAt(Time(point.X), true), null);
        else SetRange(panStart - (point.X - anchor.X) / PlotWidth * (end - start), end - start);
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured || e.ChangedButton != dragButton) return;
        ReleaseMouseCapture();
        e.Handled = true;
    }
}
