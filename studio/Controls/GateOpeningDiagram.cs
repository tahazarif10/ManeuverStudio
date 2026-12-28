using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace ManeuverStudio;

public sealed class GateOpeningDiagram : FrameworkElement
{
    private double widthM;
    private double heightM;

    internal void UpdateDimensions(double width, double height)
    {
        widthM = width;
        heightM = height;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        double width = ActualWidth;
        double height = ActualHeight;
        Brush well = (Brush)FindResource("Well");
        Brush accent = (Brush)FindResource("Accent");
        Brush muted = (Brush)FindResource("Muted");
        Brush text = (Brush)FindResource("Text");
        drawing.DrawRoundedRectangle(well, null, new Rect(RenderSize), 6, 6);

        if (!CourseObject.IsValidOpeningDimension(widthM) || !CourseObject.IsValidOpeningDimension(heightM))
        {
            DrawCentered(drawing, Label("Enter a positive width and height", muted), width / 2, height / 2);
            return;
        }

        var widthLabel = Label(FormatMetres(widthM), text);
        var heightLabel = Label(FormatMetres(heightM), text);
        double labelSpace = Math.Min(width / 3, Math.Max(42, heightLabel.Width + 14));
        if (width <= labelSpace + 20 || height < 42) return;

        // Normalize first so finite but very large drafts do not overflow the drawing.
        double largest = Math.Max(widthM, heightM);
        double relativeWidth = widthM / largest;
        double relativeHeight = heightM / largest;
        double scale = Math.Min((width - labelSpace - 16) / relativeWidth, (height - 30) / relativeHeight);
        double w = relativeWidth * scale;
        double h = relativeHeight * scale;
        double x = (width - labelSpace - w) / 2;
        double y = (height - 20 - h) / 2;

        drawing.PushClip(new RectangleGeometry(new Rect(RenderSize), 6, 6));
        drawing.PushOpacity(.35);
        for (double cy = 8; cy < height - 4; cy += 12)
            for (double cx = 8; cx < width - 4; cx += 12)
                drawing.DrawEllipse(muted, null, new Point(cx, cy), .5, .5);
        drawing.Pop();

        drawing.DrawRectangle(null, new Pen(accent, 2.5), new Rect(x, y, w, h));
        var rule = new Pen(muted, 1);
        double bottom = y + h + 8;
        double right = x + w + 9;
        drawing.DrawLine(rule, new Point(x, bottom), new Point(x + w, bottom));
        drawing.DrawLine(rule, new Point(x, bottom - 4), new Point(x, bottom + 4));
        drawing.DrawLine(rule, new Point(x + w, bottom - 4), new Point(x + w, bottom + 4));
        drawing.DrawLine(rule, new Point(right, y), new Point(right, y + h));
        drawing.DrawLine(rule, new Point(right - 4, y), new Point(right + 4, y));
        drawing.DrawLine(rule, new Point(right - 4, y + h), new Point(right + 4, y + h));
        drawing.DrawRectangle(well, null, new Rect(x + (w - widthLabel.Width) / 2 - 3,
            bottom - widthLabel.Height / 2, widthLabel.Width + 6, widthLabel.Height));
        DrawCentered(drawing, widthLabel, x + w / 2, bottom);
        drawing.DrawText(heightLabel, new Point(right + 6, y + (h - heightLabel.Height) / 2));
        drawing.Pop();
    }

    private static string FormatMetres(double value) =>
        value.ToString(value is < .001 or >= 1000 ? "G5" : "0.00###", CultureInfo.CurrentCulture) + " m";

    private FormattedText Label(string text, Brush brush) =>
        new(text, CultureInfo.CurrentCulture, System.Windows.FlowDirection.LeftToRight, new Typeface("Consolas"),
            12, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static void DrawCentered(DrawingContext drawing, FormattedText text, double x, double y) =>
        drawing.DrawText(text, new Point(x - text.Width / 2, y - text.Height / 2));
}
