using System.Globalization;

namespace ManeuverStudio;

internal sealed record TimelineEvent(int FrameIndex, double TimeS, string Kind, string Source, int? Object)
{
    public string ExactLabel => $"{TimeS.ToString("R", CultureInfo.InvariantCulture)} s · {Kind}"
        + (Source.Length == 0 ? "" : $" · {Source}");

    public string Label => $"{TimeS:F3} s   {Kind}{(Object is int item ? $" · object {item}" : "")}"
        + (Source.Length == 0 ? "" : $"  /  {Source}");

    public static TimelineEvent[] Collect(ReplayMoment[] timeline, bool comparing)
    {
        var events = new List<TimelineEvent>();
        var originalAvailable = true;
        var comparisonAvailable = true;
        for (var index = 0; index < timeline.Length; index++)
        {
            var moment = timeline[index];
            Add(moment.Before, comparing ? "Original" : "", index, ref originalAvailable, events);
            Add(moment.After, "Comparison", index, ref comparisonAvailable, events);
        }
        return events.OrderBy(item => item.TimeS).ThenBy(item => item.Source).ToArray();
    }

    private static void Add(FlightFrame? frame, string source, int index, ref bool available,
        List<TimelineEvent> events)
    {
        if (frame is null)
            return;
        if (available && !frame.CameraAvailable)
            events.Add(new TimelineEvent(index, frame.TimeS, "Camera dropout", source, null));
        available = frame.CameraAvailable;
        if (frame.Race is not { } race)
            return;
        foreach (var item in race.Events)
        {
            var kind = item.Kind switch
            {
                "gate" => "Gate crossed",
                "collision" => "Collision",
                "finish" => "Finish",
                _ => item.Kind,
            };
            events.Add(new TimelineEvent(index, item.TimeS, kind, source, item.Object));
        }
    }
}
