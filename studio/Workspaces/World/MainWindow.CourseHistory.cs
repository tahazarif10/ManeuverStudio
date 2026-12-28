using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ManeuverStudio;

public partial class MainWindow
{
    private sealed record CourseSnapshot(CourseObject[] Objects, int? Selected);
    private sealed record CourseEdit(CourseSnapshot Before, CourseSnapshot After, string Label);
    private sealed record CourseReplay(CourseEdit Edit, bool Redo);

    private readonly Stack<CourseEdit> courseUndo = new();
    private readonly Stack<CourseEdit> courseRedo = new();
    private CourseReplay? pendingReplay;
    private string? pendingCourseLabel;

    private void ClearCourseHistory()
    {
        courseUndo.Clear();
        courseRedo.Clear();
    }

    private void UndoCourse(object sender, RoutedEventArgs e) => ReplayCourse(redo: false);
    private void RedoCourse(object sender, RoutedEventArgs e) => ReplayCourse(redo: true);

    private void ReplayCourse(bool redo)
    {
        var stack = redo ? courseRedo : courseUndo;
        if (!CourseTools.IsEnabled || partDragActive || !stack.TryPeek(out var edit))
            return;
        var destination = redo ? edit.After : edit.Before;
        pendingReplay = new CourseReplay(edit, redo);
        ReplaceViewportCourse(destination.Objects, destination.Selected);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (clickPlacementKind is not null && e.Key == Key.Escape)
        {
            CancelClickPlacement();
            e.Handled = true;
        }
        else if (clickPlacementKind is not null && e.Key == Key.Enter && OverviewViewport.IsKeyboardFocused)
        {
            PlaceArmedPart([.5, .5], new Point(PlacementOverlay.ActualWidth / 2, PlacementOverlay.ActualHeight / 2));
            e.Handled = true;
        }
        else if (coursePreview is not null && Keyboard.FocusedElement is not System.Windows.Controls.TextBox && Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.Z or Key.Y)
        {
            if (!e.IsRepeat)
                ReplayCourse(e.Key == Key.Y);
            e.Handled = true;
        }
        else if (coursePreview is not null && objectDrag && e.Key == Key.Escape)
        {
            CancelObjectDrag();
            OverviewViewport.ReleaseMouseCapture();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void CommitCourseEdit(CourseObject[] updated, int? previousSelection, string label)
    {
        // Keep the arrays immutable so each history entry retains its own ordering and angles.
        if (course.SequenceEqual(updated))
            return;
        string feedback;
        if (pendingReplay is { } replay)
        {
            (replay.Redo ? courseRedo : courseUndo).Pop();
            (replay.Redo ? courseUndo : courseRedo).Push(replay.Edit);
            feedback = $"{(replay.Redo ? "Redo" : "Undo")}  ·  {replay.Edit.Label}";
        }
        else
        {
            courseUndo.Push(new CourseEdit(new CourseSnapshot(course, previousSelection),
                new CourseSnapshot(updated, selectedCourseObject), label));
            courseRedo.Clear();
            feedback = label;
        }
        course = updated;
        UpdateCourseSummary();
        Status.Text = savedScenario == ScenarioSettingsKey() && savedMissionPath == missionFile
            ? "Course matches the saved project" : "Course modified · save project to keep changes";
        UpdateWorkspaceState();
        ShowCourseFeedback(feedback);
    }

    private void UpdateHistoryTools(bool enabled)
    {
        UndoCourseButton.IsEnabled = enabled && courseUndo.Count > 0;
        RedoCourseButton.IsEnabled = enabled && courseRedo.Count > 0;
        UndoCourseButton.ToolTip = courseUndo.TryPeek(out var undo) ? $"Undo {undo.Label} (Ctrl+Z)" : "Undo (Ctrl+Z)";
        RedoCourseButton.ToolTip = courseRedo.TryPeek(out var redo) ? $"Redo {redo.Label} (Ctrl+Y)" : "Redo (Ctrl+Y)";
    }

    private void ShowCourseFeedback(string text)
    {
        if (!StudioMotion.Enabled)
            return;
        HistoryFeedbackLabel.Text = text;
        HistoryFeedback.Visibility = Visibility.Visible;
        ((TranslateTransform)HistoryFeedback.RenderTransform)
            .BeginAnimation(TranslateTransform.XProperty, Animate(-12, 0, 170));
        var opacity = new DoubleAnimationUsingKeyFrames();
        opacity.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.Zero));
        opacity.KeyFrames.Add(new LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(150)));
        opacity.KeyFrames.Add(new LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(1180)));
        opacity.KeyFrames.Add(new LinearDoubleKeyFrame(0, TimeSpan.FromMilliseconds(1460)));
        HistoryFeedback.BeginAnimation(OpacityProperty, opacity);
    }
}
