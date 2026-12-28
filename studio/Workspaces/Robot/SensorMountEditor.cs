using System.Text.RegularExpressions;

namespace ManeuverStudio;

internal sealed record SensorMount(string ModuleId, double[] PositionM, double[] OrientationWxyz,
    string SensorId = SensorMount.Id, int SampleRateHz = 5)
{
    internal const string Id = "pololu-3415";
    internal const string Name = "Pololu #3415 VL53L1X";
    internal const string CameraId = "raspberry-pi-camera-3";
    internal const string CameraName = "Raspberry Pi Camera Module 3 Standard";
    internal static string NameFor(string moduleId) => moduleId == CameraId ? CameraName : Name;
    internal static bool IsValidId(string? id) => id is not null && Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9-]{0,39}\z");
    internal static double[] Quaternion(double[] angles)
    {
        var (r, p, y) = (Half(angles[0]), Half(angles[1]), Half(angles[2]));
        return [r.Cos * p.Cos * y.Cos + r.Sin * p.Sin * y.Sin,
                r.Sin * p.Cos * y.Cos - r.Cos * p.Sin * y.Sin,
                r.Cos * p.Sin * y.Cos + r.Sin * p.Cos * y.Sin,
                r.Cos * p.Cos * y.Sin - r.Sin * p.Sin * y.Cos];

        static (double Sin, double Cos) Half(double angle) => Math.SinCos(Math.IEEERemainder(angle, 360) * Math.PI / 360);
    }

    internal static double[] Euler(double[] q)
    {
        var (w, x, y, z) = (q[0], q[1], q[2], q[3]);
        var sinePitch = Math.Clamp(2 * (w * y - z * x), -1, 1);
        var pitch = Math.Asin(sinePitch);
        if (Math.Abs(sinePitch) >= 1 - 1e-12)
            return [0, Math.CopySign(90.0, sinePitch), Degrees(2 * Math.Atan2(z, w))];
        return [Degrees(Math.Atan2(2 * (w * x + y * z), 1 - 2 * (x * x + y * y))),
                Degrees(pitch), Degrees(Math.Atan2(2 * (w * z + x * y), 1 - 2 * (y * y + z * z)))];

        static double Degrees(double radians) => radians * 180 / Math.PI;
    }
}
