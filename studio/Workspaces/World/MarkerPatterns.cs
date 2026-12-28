namespace ManeuverStudio;

internal static class MarkerPatterns
{
    public const string AprilTag = "tag36h11";
    public const string Aruco4 = "DICT_4X4_50";
    public const string Aruco5 = "DICT_5X5_100";
    public const int Limit = 100;
    public static readonly string[] Families = [AprilTag, Aruco4, Aruco5];

    public static (int Count, int Cells) Definition(string family) => family switch
    {
        AprilTag => (587, 8),
        Aruco4 => (50, 6),
        Aruco5 => (100, 7),
        _ => (0, 0)
    };

    public static string? ForAsset(string assetId) => assetId switch
    {
        "marker-apriltag" => AprilTag,
        "marker-aruco4" => Aruco4,
        "marker-aruco5" => Aruco5,
        _ => null
    };

    public static byte[] Read(string family, int id)
    {
        var (count, cells) = Definition(family);
        if (id < 0 || id >= count) throw new ArgumentOutOfRangeException(nameof(id));
        using var stream = typeof(MarkerPatterns).Assembly.GetManifestResourceStream(family + ".bin")!;
        stream.Seek(id * cells, System.IO.SeekOrigin.Begin);
        var rows = new byte[cells];
        stream.ReadExactly(rows);
        return rows;
    }

    public static bool AllowsCount(int previous, int next) => next <= Math.Max(Limit, previous);
}
