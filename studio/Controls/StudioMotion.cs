using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace ManeuverStudio;

public static partial class StudioMotion
{
    public const int HoverMs = 120, PressMs = 100, ReleaseMs = 150, FocusMs = 140, SelectionMs = 140, FadeMs = 180;
    public const int ControlMs = 150, PanelMs = 220, WorkspaceMs = 300, CameraMs = 320, MajorMs = 420;
    public const int RobotFocusMs = 180, PlacementMs = 240;

    public static void Reveal(FrameworkElement element, int milliseconds, double from = .68)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (!Enabled || !element.IsVisible) return;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(from, 1, TimeSpan.FromMilliseconds(milliseconds))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    public static void Move(IAnimatable target, DependencyProperty property, double value, int milliseconds, IEasingFunction? easing = null)
    {
        var obj = (DependencyObject)target;
        var previous = (double)obj.GetValue(property);
        bool animated = Enabled && milliseconds > 0 && previous != value;
        if (animated && DependencyPropertyHelper.GetValueSource(obj, property).IsAnimated &&
            Equals(target.GetAnimationBaseValue(property), value)) return;
        target.BeginAnimation(property, null);
        if (!System.Windows.Data.BindingOperations.IsDataBound(obj, property))
            obj.SetValue(property, value);
        else
            obj.SetCurrentValue(property, value);
        if (!animated) return;
        target.BeginAnimation(property, new DoubleAnimation(previous, value, TimeSpan.FromMilliseconds(milliseconds))
        {
            FillBehavior = FillBehavior.Stop,
            EasingFunction = easing ?? new CubicEase { EasingMode = EasingMode.EaseOut }
        }, HandoffBehavior.SnapshotAndReplace);
    }

    internal sealed class DampedSpring : EasingFunctionBase
    {
        protected override double EaseInCore(double time)
        {
            const double damping = 7;
            return (1 - (1 + damping * time) * Math.Exp(-damping * time)) /
                   (1 - (1 + damping) * Math.Exp(-damping));
        }

        protected override Freezable CreateInstanceCore() => new DampedSpring();
    }

    private static readonly string Preference = Path.Combine(StudioWorkspace.StateDirectory, "reduced-motion");
    public static bool Reduced { get; private set; } = File.Exists(Preference);
    public static bool Enabled => !Reduced && SystemParameters.ClientAreaAnimation;
    public static void SetReduced(bool reduced)
    {
        if (reduced)
        {
            Directory.CreateDirectory(StudioWorkspace.StateDirectory);
            File.WriteAllText(Preference, "");
        }
        else File.Delete(Preference);
        Reduced = reduced;
        if (!Enabled) FinishTransitions();
    }

    public static void Register()
    {
        foreach (var type in new[] { typeof(TabItem), typeof(ListBoxItem), typeof(ComboBoxItem) })
            EventManager.RegisterClassHandler(type, Selector.SelectedEvent,
                new RoutedEventHandler((sender, _) => Reveal((Control)sender, SelectionMs)));

        foreach (var type in new[] { typeof(ButtonBase), typeof(TabItem), typeof(Slider), typeof(ComboBox) })
        {
            EventManager.RegisterClassHandler(type, Mouse.MouseEnterEvent, new MouseEventHandler(Refresh));
            EventManager.RegisterClassHandler(type, Mouse.MouseLeaveEvent, new MouseEventHandler(Refresh));
            EventManager.RegisterClassHandler(type, Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(Refresh), true);
            EventManager.RegisterClassHandler(type, Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(Refresh), true);
        }
    }

    private static void Refresh(object sender, MouseEventArgs e)
    {
        var control = (Control)sender;
        if (control is StudioToolbarButton || GetActionFeedback(control) || !control.IsVisible || !control.IsEnabled) return;
        var target = control.IsMouseOver ? (e.LeftButton == MouseButtonState.Pressed ? .78 : .94) : 1;
        Move(control, UIElement.OpacityProperty, target, HoverMs);
    }
}

public partial class MainWindow
{
    private void LoadMotionSetting(object sender, RoutedEventArgs e) => MotionSetting.IsChecked = StudioMotion.Reduced;
    private void ChangeMotionSetting(object sender, RoutedEventArgs e)
    {
        if (MotionSetting.IsChecked == StudioMotion.Reduced) return;
        try { StudioMotion.SetReduced(MotionSetting.IsChecked); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MotionSetting.IsChecked = StudioMotion.Reduced;
            Status.Text = ex.Message;
        }
    }
}
