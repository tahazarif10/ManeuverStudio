using System.Windows.Media.Media3D;

namespace ManeuverStudio;

// WPF conversions are confined to the desktop. Schema 9 reads ProjectVector directly.
internal static class ProjectVectorConverter
{
    internal static WorldTransform ToWorldTransform(this Matrix3D m) => new(
        new(m.M11,m.M12,m.M13), new(m.M21,m.M22,m.M23), new(m.M31,m.M32,m.M33),
        new(m.OffsetX,m.OffsetY,m.OffsetZ));

    internal static ProjectVector ToProject(this Vector3D v) => new(v.X,v.Y,v.Z);
    internal static ProjectVector ToProject(this Point3D p) => new(p.X,p.Y,p.Z);
    internal static Vector3D ToVector(this ProjectVector v) => new(v.X,v.Y,v.Z);
    internal static Point3D ToPoint(this ProjectVector p) => new(p.X,p.Y,p.Z);
}
