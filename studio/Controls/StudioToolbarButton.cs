using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace ManeuverStudio;

public sealed class StudioToolbarButton : Button
{
    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(Geometry), typeof(StudioToolbarButton));
    public static readonly DependencyProperty RunningProperty =
        DependencyProperty.Register(nameof(Running), typeof(bool), typeof(StudioToolbarButton),
            new PropertyMetadata(false, (sender, _) => ((StudioToolbarButton)sender).Refresh()));

    public Geometry Glyph { get => (Geometry)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public bool Running { get => (bool)GetValue(RunningProperty); set => SetValue(RunningProperty, value); }

    private static readonly DependencyPropertyKey WorkspaceSelectedKey =
        DependencyProperty.RegisterReadOnly(nameof(WorkspaceSelected), typeof(bool), typeof(StudioToolbarButton),
            new PropertyMetadata(false));
    public static readonly DependencyProperty WorkspaceSelectedProperty = WorkspaceSelectedKey.DependencyProperty;
    public bool WorkspaceSelected => (bool)GetValue(WorkspaceSelectedProperty);

    internal void SetWorkspaceSelection(bool selected) => SetValue(WorkspaceSelectedKey, selected);

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == IsMouseOverProperty || e.Property == IsPressedProperty ||
            e.Property == IsKeyboardFocusedProperty || e.Property == IsEnabledProperty || e.Property == IsVisibleProperty)
            Refresh();
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (ToolTip is string label)
        {
            var tip = new ToolTip { Content = label, Background = (Brush)FindResource("Panel"),
                Foreground = (Brush)FindResource("Text"), BorderBrush = (Brush)FindResource("Line"),
                Padding = new Thickness(8, 4, 8, 4), RenderTransform = new TranslateTransform() };
            tip.Opened += (_, _) =>
            {
                if (!StudioMotion.Enabled) return;
                StudioMotion.Reveal(tip, StudioMotion.FadeMs);
                ((TranslateTransform)tip.RenderTransform).BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(2, 0, TimeSpan.FromMilliseconds(StudioMotion.FadeMs)));
            };
            ToolTip = tip;
        }
        Refresh();
    }

    private void Refresh()
    {
        if (GetTemplateChild("Surface") is not Border surface ||
            GetTemplateChild("Hover") is not Border hover || GetTemplateChild("Icon") is not Path icon ||
            GetTemplateChild("Activity") is not Ellipse) return;
        if (surface.RenderTransform.IsFrozen) surface.RenderTransform = new ScaleTransform();
        if (GetTemplateChild("FocusRing") is Border focus)
            StudioMotion.Move(focus, OpacityProperty, IsKeyboardFocused ? 1 : 0, StudioMotion.FocusMs);
        var scale = (ScaleTransform)surface.RenderTransform;
        bool active = IsMouseOver && IsEnabled;
        StudioMotion.Move(hover, OpacityProperty, active ? .22 : 0, StudioMotion.HoverMs);
        StudioMotion.Move(icon, OpacityProperty, active ? 1 : .79, StudioMotion.HoverMs);
        StudioMotion.Move(surface, OpacityProperty, IsEnabled || Running ? 1 : .44, StudioMotion.HoverMs);
        StudioMotion.Move(scale, ScaleTransform.ScaleXProperty, IsPressed ? .96 : 1, IsPressed ? StudioMotion.PressMs : StudioMotion.ReleaseMs);
        StudioMotion.Move(scale, ScaleTransform.ScaleYProperty, IsPressed ? .96 : 1, IsPressed ? StudioMotion.PressMs : StudioMotion.ReleaseMs);
    }
}
