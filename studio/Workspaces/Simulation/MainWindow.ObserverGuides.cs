using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ManeuverStudio;

public partial class MainWindow
{
    private void ObserverGuideToggleChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || !observerViewport) return;
        UpdateObserverGuides();
        SendOverview();
    }

    private void UpdateObserverGuides()
    {
        if (!observerViewport || activeWorkspace != Workspace.Simulation ||
            placementProjection is not { Distance: > 0 } view || (!ShowingWorld && Overview.Source is null))
        {
            ObserverGuideLayer.Visibility = Visibility.Collapsed;
            return;
        }

        var bounds = ShowingWorld ? new Rect(LabObserver.RenderSize) : GetImageBounds(Overview.Source!);
        if (bounds.Width < 220 || bounds.Height < 110)
        {
            ObserverGuideLayer.Visibility = Visibility.Collapsed;
            return;
        }
        var imageRect = new Rect((ShowingWorld ? (FrameworkElement)LabObserver : Overview).TranslatePoint(bounds.TopLeft, ObserverGuideLayer), bounds.Size);
        double metresPerDip = view.Distance.Value * view.Scale / imageRect.Height;
        if (!double.IsFinite(metresPerDip) || metresPerDip <= 0)
        {
            ObserverGuideLayer.Visibility = Visibility.Collapsed;
            return;
        }

        ObserverGuideLayer.Visibility = Visibility.Visible;
        ObserverRuler.Visibility = ShowingWorld ? Visibility.Collapsed : Visibility.Visible;
        double target = 132 * metresPerDip;
        double decade = Math.Pow(10, Math.Floor(Math.Log10(target)));
        double ruler = target >= 5 * decade ? 5 * decade : target >= 2 * decade ? 2 * decade : decade;
        ObserverRulerScale.ScaleX = ruler / (100 * metresPerDip);
        SetGuideText(ObserverRulerCaption, $"{ruler:0.###} m at focus depth");
        ObserverFloorCaption.Visibility = view.FloorWidth > 0 && view.FloorDepth > 0 ? Visibility.Visible : Visibility.Collapsed;
        SetGuideText(ObserverFloorCaption, $"Floor {view.FloorWidth:0.##} × {view.FloorDepth:0.##} m");
        bool grid = ObserverGridToggle.IsChecked == true && view.GridSpacing > 0;
        ObserverGridCaption.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        if (grid)
            SetGuideText(ObserverGridCaption, $"Grid {view.GridSpacing:0.###} m / {view.GridSpacing * 2:0.###} m");
        if (!ObserverRuler.IsMeasureValid)
            ObserverRuler.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var rulerRect = new Rect(imageRect.Left + 12, imageRect.Bottom - 12 - ObserverRuler.DesiredSize.Height,
                                 ObserverRuler.DesiredSize.Width, ObserverRuler.DesiredSize.Height);
        Canvas.SetLeft(ObserverRuler, rulerRect.Left);
        Canvas.SetTop(ObserverRuler, rulerRect.Top);

        bool labels = ObserverLabelsToggle.IsChecked == true;
        var robotRect = ShowObserverLabel(ObserverRobotLabel, ObserverRobotName,
            labels ? view.ObserverRobot : null, robotModel?.DisplayName ?? "", imageRect, rulerRect);
        int gateIndex = view.ObserverGateIndex;
        var gate = gateIndex >= 0 && gateIndex < course.Length ? course[gateIndex] : null;
        string gateText = gate is null ? "" : $"Gate {gateIndex + 1:00}  {gate.EffectiveOpeningWidthM:0.##} × {gate.EffectiveOpeningHeightM:0.##} m";
        if (ShowingWorld && gateIndex >= 0 && gateIndex < roomObserver!.Gates.Length)
            gateText = roomObserver.Gates[gateIndex].Name;
        ShowObserverLabel(ObserverGateLabel, ObserverGateName, labels ? view.ObserverGate : null,
                          gateText, imageRect, rulerRect, robotRect);
    }

    private static void SetGuideText(TextBlock block, string text)
    {
        if (block.Text != text) block.Text = text;
    }

    private static Rect ShowObserverLabel(Border badge, TextBlock caption, double[]? anchor, string text,
                                          Rect image, Rect ruler, Rect other = default)
    {
        if (anchor is not [double x, double y] || text.Length == 0)
        {
            badge.Visibility = Visibility.Collapsed;
            return Rect.Empty;
        }
        badge.Visibility = Visibility.Visible;
        SetGuideText(caption, text);
        if (!badge.IsMeasureValid)
            badge.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = badge.DesiredSize;
        double left = Math.Clamp(image.Left + x * image.Width - size.Width / 2,
                                 image.Left + 8, Math.Max(image.Left + 8, image.Right - size.Width - 8));
        var area = new Rect(left, image.Top + y * image.Height - size.Height - 12, size.Width, size.Height);
        if (area.Top < image.Top + 48 || area.IntersectsWith(ruler) || area.IntersectsWith(other))
        {
            badge.Visibility = Visibility.Collapsed;
            return Rect.Empty;
        }
        Canvas.SetLeft(badge, area.Left);
        Canvas.SetTop(badge, area.Top);
        return area;
    }
}
