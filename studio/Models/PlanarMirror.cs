using System.IO;
using System.Windows;
using System.Windows.Media.Media3D;
using static System.Windows.Media.Media3D.Vector3D;

namespace ManeuverStudio;

// Camera frame in mm: X forward, Y left, Z up. Pitch about +Y tips +Z toward +X.
internal sealed record PlanarMirror(string Camera = "tello_forward", double Width = 20, double Height = 20,
    double X = 6, double Y = 0, double Z = 0, double Roll = 0, double Pitch = 45, double Yaw = 0)
{
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Camera) || Width <= 0 || Height <= 0 ||
            !new[] { Width, Height, X, Y, Z, Roll, Pitch, Yaw }.All(double.IsFinite))
            throw new InvalidDataException("Use positive mirror dimensions and finite coordinates.");
    }
}

internal readonly record struct OpticalPose(Vector3D Origin, Vector3D Forward, Vector3D Left, Vector3D Up)
{
    internal Vector3D Rotate(Vector3D v) => Forward*v.X + Left*v.Y + Up*v.Z;
    internal Vector3D Transform(Vector3D v) => Origin + Rotate(v);
    internal double Parity => DotProduct(CrossProduct(Forward, Left), Up);
}

internal sealed class MirrorGeometry
{
    internal readonly OpticalPose Plane;
    internal readonly OpticalPose Virtual;
    internal readonly Point[] Polygon; // normalized pinhole slopes, right and up
    internal readonly double Percent, Horizontal, Vertical;
    internal readonly string Coverage;
    private readonly double distance, halfWidth, halfHeight;

    internal static OpticalPose Mount(PlanarMirror m)
    {
        m.Validate();
        var q = SensorMount.Quaternion([m.Roll, m.Pitch, m.Yaw]);
        var rotation = Matrix3D.Identity;
        rotation.Rotate(new Quaternion(q[1], q[2], q[3], q[0]));
        Vector3D Axis(double x, double y, double z) => rotation.Transform(new Vector3D(x,y,z));
        return new(new(m.X,m.Y,m.Z), Axis(1,0,0), Axis(0,1,0), Axis(0,0,1));
    }

    internal MirrorGeometry(PlanarMirror m, double xLimit, double yLimit)
    {
        Plane = Mount(m);
        distance = DotProduct(Plane.Origin, Plane.Up);
        halfWidth = m.Width/2;
        halfHeight = m.Height/2;
        Virtual = new(2*distance*Plane.Up, Reflect(new(1,0,0)), Reflect(new(0,1,0)), Reflect(new(0,0,1)));

        // Clip the image against the four edge planes through the pupil.
        // This also handles rectangles crossing the camera plane without projecting invalid corners.
        var polygon = new List<Point> { new(-xLimit,-yLimit), new(xLimit,-yLimit),
            new(xLimit,yLimit), new(-xLimit,yLimit) };
        if (Math.Abs(distance) < 1e-10) polygon.Clear();
        foreach (var (axis, extent) in new[] { (Plane.Left, halfWidth), (Plane.Forward, halfHeight) })
        foreach (int sign in new[] { -1, 1 })
        {
            if (polygon.Count == 0) break;
            var edge = Math.Sign(distance)*((extent + sign*DotProduct(Plane.Origin,axis))*Plane.Up - sign*distance*axis);
            double Side(Point p) => DotProduct(edge, new(1,-p.X,p.Y));
            var clipped = new List<Point>();
            var previous = polygon[^1];
            foreach (var point in polygon)
            {
                double a = Side(previous), b = Side(point);
                if ((a < 0) != (b < 0)) clipped.Add(previous + (point-previous)*(a/(a-b)));
                if (b >= 0) clipped.Add(point);
                previous = point;
            }
            polygon = clipped;
        }
        double twiceArea = 0;
        for (int i=0; i<polygon.Count; i++)
            twiceArea += Vector.CrossProduct((Vector)polygon[i], (Vector)polygon[(i+1)%polygon.Count]);
        Percent = Math.Clamp(100*Math.Abs(twiceArea)/(8*xLimit*yLimit), 0, 100);
        Coverage = Percent < 1e-10 ? "Zero" : Percent >= 100-1e-10 ? "Full" : "Partial";
        Polygon = Coverage == "Zero" ? [] : polygon.ToArray();
        Horizontal = Section(true);
        Vertical = Section(false);
    }

    // Angular span along the principal row or column, zero if missed.
    private double Section(bool horizontal)
    {
        double low = double.PositiveInfinity, high = double.NegativeInfinity;
        foreach (var (a,b) in Polygon.Zip(Polygon.Skip(1).Append(Polygon.FirstOrDefault())))
        {
            double u = horizontal ? a.Y : a.X, v = horizontal ? b.Y : b.X;
            if (u*v > 0) continue;
            Point p = u == v ? a : a + (b-a)*(u/(u-v));
            double value = horizontal ? p.X : p.Y;
            low = Math.Min(low,value);
            high = Math.Max(high,value);
        }
        return Math.Max(0, Math.Atan(high)-Math.Atan(low))*180/Math.PI;
    }

    internal Vector3D Reflect(Vector3D ray) => ray - 2*DotProduct(ray,Plane.Up)*Plane.Up;

    internal bool Hit(Vector3D ray, out Vector3D point)
    {
        double t = distance/DotProduct(ray,Plane.Up);
        point = ray*t;
        var local = point-Plane.Origin;
        return t > 0 && double.IsFinite(t) && Math.Abs(DotProduct(local,Plane.Left)) <= halfWidth+1e-9 &&
            Math.Abs(DotProduct(local,Plane.Forward)) <= halfHeight+1e-9;
    }

    internal OpticalPose World(OpticalPose camera, OpticalPose local) =>
        new(camera.Transform(local.Origin),camera.Rotate(local.Forward),camera.Rotate(local.Left),camera.Rotate(local.Up));

    // Null means the complete aperture has no bounded forward footprint (e.g. crosses horizon).
    internal Vector3D[]? Ground(OpticalPose camera, double groundZ = 0)
    {
        var result = new Vector3D[Polygon.Length];
        for (int i=0; i<Polygon.Length; i++)
        {
            Vector3D ray = new(1,-Polygon[i].X,Polygon[i].Y);
            if (!Hit(ray,out var point)) return null;
            var start = camera.Transform(point);
            var direction = camera.Rotate(Reflect(ray));
            double t = (groundZ-start.Z)/direction.Z;
            if (!double.IsFinite(t) || t < 0) return null;
            result[i] = start + t*direction;
        }
        return result;
    }
}
