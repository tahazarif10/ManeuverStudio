using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

public partial class MainWindow
{
    private PointCollection ProjectOutline(CourseObject? item)
    {
        var points = new PointCollection();
        if (item is null || placementProjection is not { } camera || Overview.Source is not BitmapSource image)
            return points;
        var bounds = GetImageBounds(image);
        var origin = Overview.TranslatePoint(bounds.TopLeft, PlacementOverlay);
        var a = item.YawDeg * Math.PI / 180;
        double w = item.FrameHalfWidthM, h = item.MinimumHeightM;
        foreach (var (y,z) in new[]{(-w,-h),(w,-h),(w,h),(-w,h)})
        {
            var v = new Vector3D(item.X - Math.Sin(a)*y - camera.Eye[0],
                item.Y + Math.Cos(a)*y - camera.Eye[1], item.Z + z - camera.Eye[2]);
            double Dot(double[] basis) => v.X*basis[0] + v.Y*basis[1] + v.Z*basis[2];
            var depth = Dot(camera.Forward);
            if (depth <= .05) { points.Clear(); break; }
            points.Add(new Point(origin.X + bounds.Width*(.5 + Dot(camera.Right)/(depth*camera.Scale*camera.Aspect)),
                origin.Y + bounds.Height*(.5 - Dot(camera.Up)/(depth*camera.Scale))));
        }
        return points;
    }

    private void UpdateHoverOutline(Point mouse)
    {
        if (placementProjection is null) return;
        // Frontmost projected part wins where silhouettes overlap.
        double nearest = double.PositiveInfinity;
        PointCollection? target = null;
        foreach (var item in course)
        {
            var corners = ProjectOutline(item);
            if (corners.Count != 4) continue;
            var polygon = new StreamGeometry();
            using (var ctx = polygon.Open())
            {
                ctx.BeginFigure(corners[0], true, true);
                ctx.PolyLineTo(corners, true, false);
            }
            if (!polygon.FillContains(mouse)) continue;
            var eye = placementProjection.Eye;
            var distance = Math.Pow(eye[0]-item.X,2)+Math.Pow(eye[1]-item.Y,2)+Math.Pow(eye[2]-item.Z,2);
            if (distance < nearest) { nearest = distance; target = corners; }
        }
        bool reveal = HoverOutline.Points.Count == 0 && target is not null;
        HoverOutline.Points = target ?? new PointCollection();
        if (reveal) StudioMotion.Reveal(HoverOutline, StudioMotion.HoverMs);
    }

    private void ClearHoverOutline(object sender, MouseEventArgs e)
    {
        HoverOutline.Points.Clear();
        if (clickPlacementKind is not null) HidePlacementGhost();
    }
}
