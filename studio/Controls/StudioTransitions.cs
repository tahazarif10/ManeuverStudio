using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ManeuverStudio;

public static partial class StudioMotion
{
    private sealed class PanelState
    {
        public int Revision;
    }

    private static readonly ConditionalWeakTable<FrameworkElement, PanelState> panels = new();
    private sealed record TransitionTrack(AnimationClock Clock, Action? Complete);

    private static readonly Dictionary<(IAnimatable Target, DependencyProperty Property), TransitionTrack> tracks = new();

    static StudioMotion()
    {
        SystemParameters.StaticPropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SystemParameters.ClientAreaAnimation) && !Enabled)
                Application.Current?.Dispatcher.InvokeAsync(FinishTransitions);
        };
    }

    private static void FinishTransitions()
    {
        foreach (var entry in tracks.ToArray())
        {
            if (!tracks.TryGetValue(entry.Key, out var current) || current != entry.Value) continue;
            tracks.Remove(entry.Key);
            entry.Key.Target.BeginAnimation(entry.Key.Property, null);
            current.Complete?.Invoke();
        }
    }

    private static void Tween(IAnimatable target, DependencyProperty property, double value,
        int duration, double? from = null, int delay = 0, Action? complete = null)
    {
        var obj = (DependencyObject)target;
        double current = from ?? (double)obj.GetValue(property);
        var key = (target, property);
        tracks.Remove(key);
        target.BeginAnimation(property, null);
        if (System.Windows.Data.BindingOperations.IsDataBound(obj, property))
            obj.SetCurrentValue(property, value);
        else
            obj.SetValue(property, value);
        if (!Enabled || duration == 0 || current == value)
        {
            complete?.Invoke();
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        AnimationTimeline timeline = delay == 0
            ? new DoubleAnimation(current, value, TimeSpan.FromMilliseconds(duration)) { EasingFunction = ease }
            : new DoubleAnimationUsingKeyFrames
            {
                KeyFrames =
                {
                    new DiscreteDoubleKeyFrame(current, KeyTime.FromTimeSpan(TimeSpan.Zero)),
                    new DiscreteDoubleKeyFrame(current, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay))),
                    new EasingDoubleKeyFrame(value, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(delay + duration)), ease),
                },
            };
        var clock = timeline.CreateClock();
        clock.Completed += (_, _) =>
        {
            if (!tracks.TryGetValue(key, out var latest) || latest.Clock != clock) return;
            tracks.Remove(key);
            target.BeginAnimation(property, null);
            latest.Complete?.Invoke();
        };
        tracks[key] = new TransitionTrack(clock, complete);
        switch (target)
        {
            case UIElement element:
                element.ApplyAnimationClock(property, clock, HandoffBehavior.SnapshotAndReplace);
                break;
            case Animatable animatable:
                animatable.ApplyAnimationClock(property, clock, HandoffBehavior.SnapshotAndReplace);
                break;
        }
    }

    private static TranslateTransform Slide(FrameworkElement element)
    {
        if (element.RenderTransform is TranslateTransform current && !current.IsFrozen) return current;
        var slide = new TranslateTransform();
        element.RenderTransform = slide;
        return slide;
    }

    /// <summary>Transitions a dedicated chrome wrapper after the content has been replaced.</summary>
    public static void EnterWorkspace(FrameworkElement element, int fromIndex, int toIndex)
    {
        if (fromIndex == toIndex) return;
        var slide = Slide(element);
        double start = slide.X != 0 ? slide.X : Math.Sign(toIndex - fromIndex) * 22;
        Tween(slide, TranslateTransform.XProperty, 0, WorkspaceMs, start);
        Tween(element, UIElement.OpacityProperty, 1, WorkspaceMs, Math.Min(element.Opacity, .7));
    }

    /// <summary>Moves a contextual panel without animating its layout dimensions.</summary>
    public static void SetPanel(FrameworkElement element, bool show, Vector offset, Action? collapsed = null)
    {
        var state = panels.GetOrCreateValue(element);
        int revision = ++state.Revision;
        if (!show && element.Visibility != Visibility.Visible)
        {
            collapsed?.Invoke();
            return;
        }
        var slide = Slide(element);
        bool entering = show && element.Visibility != Visibility.Visible;
        if (show) element.Visibility = Visibility.Visible;
        element.IsHitTestVisible = show;
        Tween(slide, TranslateTransform.XProperty, show ? 0 : offset.X, PanelMs, entering ? offset.X : null);
        Tween(slide, TranslateTransform.YProperty, show ? 0 : offset.Y, PanelMs, entering ? offset.Y : null);
        Tween(element, UIElement.OpacityProperty, show ? 1 : 0, PanelMs, entering ? 0 : null, complete: () =>
        {
            if (show || state.Revision != revision) return;
            element.Visibility = Visibility.Collapsed;
            collapsed?.Invoke();
        });
    }

    /// <summary>Call once for newly visible rows. Recycled containers stay at their resting values.</summary>
    public static void StaggerCatalog(IEnumerable<FrameworkElement> visibleRows)
    {
        int delay = 0;
        foreach (var element in visibleRows.Take(6))
        {
            var slide = Slide(element);
            Tween(slide, TranslateTransform.YProperty, 0, SelectionMs, 6, delay);
            Tween(element, UIElement.OpacityProperty, 1, SelectionMs, .58, delay);
            delay += 24;
        }
    }

    public static void MoveSelection(TranslateTransform indicator, Point position)
    {
        Tween(indicator, TranslateTransform.XProperty, position.X, SelectionMs);
        Tween(indicator, TranslateTransform.YProperty, position.Y, SelectionMs);
    }

    /// <summary>Pass the previous on-screen bounds and current untransformed layout bounds
    /// in the destination parent's DIP space. Use a top-left origin on a dedicated visual wrapper.</summary>
    public static void MatchBounds(FrameworkElement destination, Rect previous, Rect current)
    {
        if (previous.IsEmpty || current.IsEmpty || current.Width <= 0 || current.Height <= 0) return;
        if (destination.RenderTransform is not TransformGroup { Children.Count: 2 } motion
            || motion.IsFrozen || motion.Children[0] is not ScaleTransform || motion.Children[1] is not TranslateTransform)
        {
            motion = new TransformGroup { Children = { new ScaleTransform(1, 1), new TranslateTransform() } };
            destination.RenderTransform = motion;
        }
        var scale = (ScaleTransform)motion.Children[0];
        var slide = (TranslateTransform)motion.Children[1];
        Tween(scale, ScaleTransform.ScaleXProperty, 1, MajorMs, previous.Width / current.Width);
        Tween(scale, ScaleTransform.ScaleYProperty, 1, MajorMs, previous.Height / current.Height);
        Tween(slide, TranslateTransform.XProperty, 0, MajorMs, previous.X - current.X);
        Tween(slide, TranslateTransform.YProperty, 0, MajorMs, previous.Y - current.Y);
    }

    public static readonly DependencyProperty DisclosureOpenProperty = DependencyProperty.RegisterAttached(
        "DisclosureOpen", typeof(bool?), typeof(StudioMotion), new PropertyMetadata(null, DisclosureChanged));

    public static bool? GetDisclosureOpen(DependencyObject target) => (bool?)target.GetValue(DisclosureOpenProperty);
    public static void SetDisclosureOpen(DependencyObject target, bool? value) => target.SetValue(DisclosureOpenProperty, value);

    private static void DisclosureChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not FrameworkElement host) return;
        bool open = args.NewValue is true;
        if (!host.IsLoaded)
        {
            host.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        SetPanel(host, open, new Vector(0, -6));
    }

    public static readonly DependencyProperty ActionFeedbackProperty = DependencyProperty.RegisterAttached(
        "ActionFeedback", typeof(bool), typeof(StudioMotion), new PropertyMetadata(false, ActionFeedbackChanged));

    public static bool GetActionFeedback(DependencyObject target) => (bool)target.GetValue(ActionFeedbackProperty);
    public static void SetActionFeedback(DependencyObject target, bool value) => target.SetValue(ActionFeedbackProperty, value);

    private static void ActionFeedbackChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ButtonBase button) return;
        var properties = new[] { UIElement.IsMouseOverProperty, ButtonBase.IsPressedProperty, UIElement.IsEnabledProperty };
        foreach (var property in properties)
        {
            var descriptor = DependencyPropertyDescriptor.FromProperty(property, typeof(ButtonBase));
            if ((bool)args.NewValue) descriptor.AddValueChanged(button, UpdateActionFeedback);
            else descriptor.RemoveValueChanged(button, UpdateActionFeedback);
        }
        if ((bool)args.NewValue) button.Unloaded += DetachActionFeedback;
    }

    private static void DetachActionFeedback(object sender, RoutedEventArgs args)
    {
        var button = (ButtonBase)sender;
        button.Unloaded -= DetachActionFeedback;
        ActionFeedbackChanged(button, new DependencyPropertyChangedEventArgs(ActionFeedbackProperty, true, false));
        button.Loaded += RestoreActionFeedback;
    }

    private static void RestoreActionFeedback(object sender, RoutedEventArgs args)
    {
        var button = (ButtonBase)sender;
        button.Loaded -= RestoreActionFeedback;
        if (GetActionFeedback(button))
            ActionFeedbackChanged(button, new DependencyPropertyChangedEventArgs(ActionFeedbackProperty, false, true));
    }

    private static void UpdateActionFeedback(object? sender, EventArgs args)
    {
        if (sender is not ButtonBase { Template: not null } button
            || button.Template.FindName("ActionSurface", button) is not FrameworkElement surface) return;
        bool pressed = button.IsEnabled && button.IsPressed;
        bool raised = button.IsEnabled && !pressed && button.IsMouseOver;
        var slide = Slide(surface);
        Tween(slide, TranslateTransform.YProperty, raised ? -2 : pressed ? 1 : 0, pressed ? PressMs : HoverMs);
    }
}
