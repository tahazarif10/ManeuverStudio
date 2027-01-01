using System.Text.Json.Serialization;

namespace ManeuverStudio;

public sealed record WorldRobotPose(double X, double Y, double Z, double Heading);

// Schema 9 writes both derived lengths before the coordinates. Ignore them on input.
public readonly record struct ProjectVector(double X, double Y, double Z)
{
    public static ProjectVector operator +(ProjectVector a, ProjectVector b) => new(a.X+b.X, a.Y+b.Y, a.Z+b.Z);
    public static ProjectVector operator -(ProjectVector a, ProjectVector b) => new(a.X-b.X, a.Y-b.Y, a.Z-b.Z);
    public static ProjectVector operator *(ProjectVector v, double factor) => new(v.X*factor, v.Y*factor, v.Z*factor);

    [JsonPropertyOrder(-2)] public double Length => Math.Sqrt(LengthSquared);
    [JsonPropertyOrder(-1)] public double LengthSquared => X * X + Y * Y + Z * Z;
}

// Camera frame in mm: X forward, Y left, Z up. Pitch about +Y tips +Z toward +X.
public sealed record PlanarMirror(string Camera = "tello_forward", double Width = 20, double Height = 20,
    double X = 6, double Y = 0, double Z = 0, double Roll = 0, double Pitch = 45, double Yaw = 0)
{
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Camera) || Width <= 0 || Height <= 0 ||
            !new[] { Width, Height, X, Y, Z, Roll, Pitch, Yaw }.All(double.IsFinite))
            throw new InvalidDataException("Use positive mirror dimensions and finite coordinates.");
    }
}

// Affine rows in the editor's world coordinates. Rotations are XYZ degrees.
// Use the tighter singularity threshold during group moves, as in the original editor.
public readonly record struct WorldTransform(ProjectVector X, ProjectVector Y, ProjectVector Z, ProjectVector Offset)
{
    public ProjectVector TransformPoint(ProjectVector point) =>
        X * point.X + Y * point.Y + Z * point.Z + Offset;

    public ProjectVector Euler(bool precise = false)
    {
        double cosY = Math.Sqrt(X.X*X.X + X.Y*X.Y);
        bool singular = precise ? cosY < 1e-12 : Math.Abs(X.Z) > .9999999;
        double y = precise ? Math.Atan2(-X.Z, cosY) : Math.Asin(Math.Clamp(-X.Z, -1, 1));
        double x = singular ? 0 : Math.Atan2(Y.Z, Z.Z);
        double z = singular ? Math.Atan2(-Y.X, Y.Y) : Math.Atan2(X.Y, X.X);
        return new ProjectVector(x,y,z) * (180/Math.PI);
    }
}
