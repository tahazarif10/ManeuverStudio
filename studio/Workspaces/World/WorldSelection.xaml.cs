using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ManeuverStudio;

public partial class WorldSelection : Window
{
    internal WorldSelection(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        Width = Math.Min(1080, owner.ActualWidth);
        Height = Math.Min(820, owner.ActualHeight);
        Loaded += (_, _) =>
        {
            LaboratoryCard.Focus();
            StudioMotion.StaggerCatalog(Gallery.Children.Cast<FrameworkElement>());
        };
        LaboratoryCard.Checked += (_, _) =>
        {
            if (LaboratoryCard.Template.FindName("State", LaboratoryCard) is TextBlock state)
                StudioMotion.Reveal(state, StudioMotion.SelectionMs, .2);
            StudioMotion.Reveal(OpenWorld, StudioMotion.SelectionMs);
        };
    }

    private RadioButton? hovered;

    private void HoverGallery(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var next = Gallery.Children.OfType<RadioButton>().FirstOrDefault(card =>
            new Rect(card.RenderSize).Contains(e.GetPosition(card)));
        SetHovered(next);
    }

    private void LeaveGallery(object sender, System.Windows.Input.MouseEventArgs e) => SetHovered(null);

    private void SetHovered(RadioButton? next)
    {
        if (next == hovered) return;
        ZoomArtwork(hovered, .975);
        hovered = next;
        ZoomArtwork(next, 1);
    }

    private static void ZoomArtwork(RadioButton? card, double scale)
    {
        if (card?.Template.FindName("Art", card) is not Image art) return;
        if (art.RenderTransform is not ScaleTransform zoom || zoom.IsFrozen)
            art.RenderTransform = zoom = new ScaleTransform(.975, .975);
        StudioMotion.Move(zoom, ScaleTransform.ScaleXProperty, scale, StudioMotion.ControlMs);
        StudioMotion.Move(zoom, ScaleTransform.ScaleYProperty, scale, StudioMotion.ControlMs);
    }

    private void OpenSelected(object sender, RoutedEventArgs e)
    {
        if (LaboratoryCard.IsChecked == true) DialogResult = true;
    }
}