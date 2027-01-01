using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace ManeuverStudio;

public partial class MainWindow
{
    private enum OnboardingStep { Welcome, Family, Selection, Details }
    private const string OnboardingRobot = "ryze_tello";
    private const string Artwork = "pack://application:,,,/Assets/Onboarding/";
    private readonly List<FamilyTile> familyTiles = [];
    private OnboardingStep onboardingStep;
    private StudioRobotModel? onboardingModel;
    private ProjectTemplate? onboardingExample;
    private bool creatingOnboardingProject;
    private long heroMoveTime;
    private bool welcomeSettingsOpen;

    private sealed record FamilyTile(Button Button, ScaleTransform ImageScale, Grid Artwork, StackPanel Label, System.Windows.Shapes.Path Outline);

    private void InitializeOnboarding()
    {
        onboardingModel = robotRegistry!.Models.FirstOrDefault(model => model.ModelId == OnboardingRobot);
        RobotMaker.ItemsSource = new[] { "All manufacturers", "Ryze Tech" };
        RobotMaker.SelectedIndex = 0;
        var title = onboardingModel?.DisplayName ?? "Ryze Tello";
        TelloCardTitle.Text = DetailsTitle.Text = title;
        var dimensions = onboardingModel?.DimensionsMm is { Length: 3 } measured
            ? string.Join(" × ", measured.Select(value => FormattableString.Invariant($"{value:g}"))) + " mm" : "";
        TelloCardSpecs.Text = "Ryze Tech · 80 g stock" + (dimensions.Length == 0 ? "" : $" · {dimensions}");
        var sensors = onboardingModel?.CameraRoles.Contains("forward") == true ? "Forward RGB" : "";
        if (onboardingModel?.BuiltInSensors?.Contains("downward_range") == true) sensors += " · Downward ToF";
        var sdk = onboardingModel?.SupportsController(ControllerIds.TelloSdk) == true ? "SDK 1.3 · Local loopback" : "Python controller";
        DetailsAirframe.Text = $"80 g stock · {dimensions}";
        DetailsSensors.Text = sensors;
        DetailsController.Text = sdk;
        WelcomeExample.Visibility = File.Exists(TemplatePath(AprilTagExample)) ? Visibility.Visible : Visibility.Collapsed;
        WelcomeReduceMotion.IsChecked = StudioMotion.Reduced;
        BuildFamilyStrip();
        RefreshRecentProjects();
        SetOnboardingControls();
        Loaded += (_, _) =>
        {
            if (activeWorkspace != Workspace.Projects) return;
            NewProjectAction.Focus();
            StudioMotion.Reveal(HeroAircraft, StudioMotion.MajorMs);
            StudioMotion.Reveal(HeroWire, StudioMotion.MajorMs, .20);
            StaggerRecents();
        };
    }

    private static readonly ProjectTemplate AprilTagExample = new("Tello SDK · AprilTag flight", "tello-sdk-apriltag",
        "Decode the simulated forward camera and detect AprilTag 42 with OpenCV.");

    private void BeginOnboarding(object sender, RoutedEventArgs e)
    {
        if (flightBusy)
        {
            SetLauncherFeedback("Stop the flight or build before creating another project.");
            return;
        }
        onboardingExample = sender is Button { Tag: "example" } ? AprilTagExample : null;
        OnboardingExampleLabel.Text = onboardingExample?.Name ?? "";
        OnboardingExampleLabel.Visibility = onboardingExample is null ? Visibility.Collapsed : Visibility.Visible;
        LauncherStarter.IsEnabled = onboardingExample is null;
        if (string.IsNullOrWhiteSpace(LauncherName.Text)) LauncherName.Text = "Tello lab";
        ShowOnboardingStep(OnboardingStep.Family);
    }

    private void BackOnboarding(object sender, RoutedEventArgs e)
    {
        if (creatingOnboardingProject || onboardingStep == OnboardingStep.Welcome) return;
        ShowOnboardingStep(onboardingStep - 1);
    }

    private void CancelOnboarding(object sender, RoutedEventArgs e)
    {
        if (creatingOnboardingProject) return;
        LauncherName.Clear();
        LauncherFolder.Text = workspace?.Root ?? "";
        LauncherStarter.SelectedIndex = 0;
        RobotSearch.Clear();
        RobotMaker.SelectedIndex = 0;
        onboardingExample = null;
        ShowOnboardingStep(OnboardingStep.Welcome);
    }

    private void ShowOnboardingStep(OnboardingStep next)
    {
        var previous = onboardingStep;
        onboardingStep = next;
        SetLauncherFeedback(null);
        SetOnboardingControls();
        if (next == OnboardingStep.Welcome) RefreshRecentProjects();
        if (next == OnboardingStep.Selection) FilterOnboardingRobots(this, new RoutedEventArgs());
        if (next == OnboardingStep.Details) ShowDetailsModel();
        if (!IsLoaded || LauncherPanel.Visibility != Visibility.Visible) return;
        if (next == OnboardingStep.Family)
        {
            OnboardingContent.BeginAnimation(OpacityProperty, null);
            OnboardingContent.Opacity = 1;
            if (OnboardingContent.RenderTransform is TranslateTransform slide && !slide.IsFrozen)
                StudioMotion.Move(slide, TranslateTransform.XProperty, 0, 0);
            StudioMotion.Reveal(FamilyHeading, StudioMotion.PanelMs);
        }
        else StudioMotion.EnterWorkspace(OnboardingContent, (int)previous, (int)next);
        Keyboard.Focus(next switch
        {
            OnboardingStep.Family => familyTiles.FirstOrDefault()?.Button ?? NewProjectAction,
            OnboardingStep.Selection => RobotSearch,
            OnboardingStep.Details => LauncherName,
            _ => NewProjectAction,
        });
        if (next == OnboardingStep.Welcome) StaggerRecents();
    }

    private void SetOnboardingControls()
    {
        WelcomePage.Visibility = VisibleAt(OnboardingStep.Welcome);
        FamilyPage.Visibility = VisibleAt(OnboardingStep.Family);
        RobotSelectionPage.Visibility = VisibleAt(OnboardingStep.Selection);
        RobotDetailsPage.Visibility = VisibleAt(OnboardingStep.Details);
        bool inFlow = onboardingStep != OnboardingStep.Welcome;
        OnboardingBack.Visibility = OnboardingCancel.Visibility = inFlow ? Visibility.Visible : Visibility.Collapsed;
        LauncherBack.Visibility = !inFlow && missionFile is not null ? Visibility.Visible : Visibility.Collapsed;
        OnboardingCrumb.Text = onboardingStep switch
        {
            OnboardingStep.Family => "New project  /  Robot family",
            OnboardingStep.Selection => "New project  /  Drones",
            OnboardingStep.Details => "New project  /  Robot details",
            _ => "Projects",
        };
    }

    private Visibility VisibleAt(OnboardingStep step) => onboardingStep == step ? Visibility.Visible : Visibility.Collapsed;

    private void SetLauncherFeedback(string? message)
    {
        LauncherFeedback.Text = message ?? "";
        LauncherFeedback.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SelectDrones(object sender, RoutedEventArgs e) => ShowOnboardingStep(OnboardingStep.Selection);

    private void FilterOnboardingRobots(object sender, RoutedEventArgs e)
    {
        if (TelloChoiceCard is null || RobotSearch is null) return;
        var terms = RobotSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? manufacturer = RobotMaker?.SelectedItem as string;
        bool makerMatches = manufacturer is null or "All manufacturers" or "Ryze Tech";
        bool listed = makerMatches && onboardingModel is { } model && terms.All(term =>
            $"{model.DisplayName} Ryze Tech drone RGB Tello SDK ToF".Contains(term, StringComparison.OrdinalIgnoreCase));
        TelloChoiceCard.Visibility = listed ? Visibility.Visible : Visibility.Collapsed;
        RobotSearchEmpty.Visibility = listed ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowTelloDetails(object sender, RoutedEventArgs e)
    {
        if (onboardingModel is null) return;
        var old = TelloSelectionImage.TransformToAncestor(OnboardingContent).TransformBounds(new Rect(TelloSelectionImage.RenderSize));
        var selectionReference = OnboardingContent.TranslatePoint(new Point(), LauncherPanel);
        old.Offset(selectionReference.X, selectionReference.Y);
        ShowOnboardingStep(OnboardingStep.Details);
        if (!StudioMotion.Enabled) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (onboardingStep != OnboardingStep.Details) return;
            if (DetailsPreviewHost.ActualWidth <= 0 || DetailsPreviewHost.ActualHeight <= 0) return;
            var parentOrigin = RobotDetailsPage.TranslatePoint(new Point(), LauncherPanel);
            old.Offset(-parentOrigin.X, -parentOrigin.Y);
            var position = DetailsPreviewHost.TranslatePoint(new Point(), RobotDetailsPage);
            StudioMotion.MatchBounds(DetailsPreviewHost, old, new Rect(position, DetailsPreviewHost.RenderSize));
        }, DispatcherPriority.Loaded);
    }

    private async void CompleteOnboarding(object sender, RoutedEventArgs e)
    {
        if (creatingOnboardingProject || onboardingModel is not { } model || flightBusy) return;
        creatingOnboardingProject = true;
        UseDefaultTello.IsEnabled = CustomizeTello.IsEnabled = OnboardingCancel.IsEnabled = OnboardingBack.IsEnabled = false;
        try
        {
            if (!await FinishEditing() || !ConfirmChanges() || !ConfirmProjectSettings()) return;
            if (ReferenceEquals(sender, UseDefaultTello) && onboardingExample is null && model.ModelId == "ryze_tello"
                && new WorldSelection(this).ShowDialog() != true) return;
            var path = CreateProjectCopy(model, onboardingExample);
            if (path is null) return;
            LoadStudioProject(path);
            if (!string.Equals(path, projectFile, StringComparison.OrdinalIgnoreCase)) return;
            LauncherName.Clear();
            LauncherStarter.SelectedIndex = 0;
            onboardingExample = null;
            await SwitchWorkspace(ReferenceEquals(sender, CustomizeTello) ? Workspace.Robot : Workspace.World);
        }
        finally
        {
            creatingOnboardingProject = false;
            UseDefaultTello.IsEnabled = CustomizeTello.IsEnabled = OnboardingCancel.IsEnabled = OnboardingBack.IsEnabled = true;
        }
    }

    private void ToggleWelcomeSettings(object sender, RoutedEventArgs e)
    {
        WelcomeReduceMotion.IsChecked = StudioMotion.Reduced;
        welcomeSettingsOpen = !welcomeSettingsOpen;
        StudioMotion.SetPanel(WelcomeSettingsPanel, welcomeSettingsOpen, new Vector(0, -6));
    }

    private void SetWelcomeReducedMotion(object sender, RoutedEventArgs e)
    {
        MotionSetting.IsChecked = WelcomeReduceMotion.IsChecked == true;
        WelcomeReduceMotion.IsChecked = StudioMotion.Reduced;
        ResetWelcomeHero(sender, e);
        if (!StudioMotion.Enabled)
            foreach (var tile in familyTiles) AnimateFamilyTile(tile, false);
    }

    private void MoveWelcomeHero(object sender, MouseEventArgs e)
    {
        if (!StudioMotion.Enabled || WelcomeHero.ActualWidth == 0 || WelcomeHero.ActualHeight == 0
            || Environment.TickCount64 - heroMoveTime < 40) return;
        heroMoveTime = Environment.TickCount64;
        var position = e.GetPosition(WelcomeHero);
        double x = position.X / WelcomeHero.ActualWidth - .5;
        double y = position.Y / WelcomeHero.ActualHeight - .5;
        StudioMotion.Move(HeroDepth, TranslateTransform.XProperty, x * 14, StudioMotion.PanelMs);
        StudioMotion.Move(HeroDepth, TranslateTransform.YProperty, y * 10, StudioMotion.PanelMs);
        StudioMotion.Move(WireDepth, TranslateTransform.XProperty, x * -6, StudioMotion.PanelMs);
    }

    private void ResetWelcomeHero(object sender, RoutedEventArgs e)
    {
        StudioMotion.Move(HeroDepth, TranslateTransform.XProperty, 0, StudioMotion.PanelMs);
        StudioMotion.Move(HeroDepth, TranslateTransform.YProperty, 0, StudioMotion.PanelMs);
        StudioMotion.Move(WireDepth, TranslateTransform.XProperty, 0, StudioMotion.PanelMs);
    }

    private void BuildFamilyStrip()
    {
        var names = new[] { "Drones", "Ground", "Arms", "Legged", "Underwater" };
        var treatments = new[] { "#138ADF", "#7A431A", "#A74D42", "#6646A7", "#07697E" };
        var atlas = new BitmapImage(new Uri(Artwork + "families.jpg"));
        var width = atlas.PixelWidth / 4;
        for (int i = 0; i < names.Length; i++)
        {
            bool supported = i == 0;
            var tag = names[i];
            var surface = new Grid
            {
                Background = supported
                    ? new RadialGradientBrush(Color.FromRgb(51, 166, 246), Color.FromRgb(6, 55, 107))
                        { Center = new Point(.57, .41), GradientOrigin = new Point(.57, .41), RadiusX = .79, RadiusY = .70 }
                    : new SolidColorBrush((Color)ColorConverter.ConvertFromString(treatments[i])),
            };
            var imageScale = new ScaleTransform(1, 1);
            var source = supported ? (BitmapSource)new BitmapImage(new Uri(Artwork + "tello-family.png")) :
                new CroppedBitmap(atlas, new Int32Rect((i - 1) * width, 0, width, atlas.PixelHeight));
            var image = new Image
            {
                Source = source, Stretch = Stretch.UniformToFill,
                RenderTransform = imageScale, RenderTransformOrigin = new Point(.5, .47),
                Margin = new Thickness(0),
            };
            surface.Children.Add(image);
            var shade = new Border
            {
                Background = new LinearGradientBrush(Color.FromArgb(0, 5, 9, 17), Color.FromArgb(192, 5, 9, 17), 90),
                VerticalAlignment = VerticalAlignment.Bottom, Height = 142, IsHitTestVisible = false,
            };
            surface.Children.Add(shade);
            var label = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 26) };
            label.Children.Add(new TextBlock
            {
                Text = tag, FontWeight = FontWeights.SemiBold, FontSize = supported ? 34 : 24,
                Style = (Style)FindResource("StudioText"), TextWrapping = TextWrapping.NoWrap,
            });
            label.Children.Add(new TextBlock { Text = supported ? "Ryze Tello  →" : "Unavailable", Foreground =
                supported ? (Brush)FindResource("WorkspaceProjects") : (Brush)FindResource("Muted"), FontSize = 13 });
            surface.Children.Add(label);
            var outline = new System.Windows.Shapes.Path
            {
                Stroke = (Brush)FindResource("Focus"), StrokeThickness = 2,
                IsHitTestVisible = false, Visibility = Visibility.Collapsed,
            };
            surface.Children.Add(outline);
            var button = new Button
            {
                Content = surface, Padding = new Thickness(0), Margin = new Thickness(0), BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
                Background = Brushes.Transparent, FocusVisualStyle = null,
                Template = (ControlTemplate)LauncherPanel.FindResource("OnboardingFamilyTemplate"),
            };
            // Keep the entire opaque tile out of the global button opacity feedback.
            // This template animates its photo only.
            StudioMotion.SetActionFeedback(button, true);
            AutomationProperties.SetName(button, tag);
            AutomationProperties.SetItemStatus(button, supported ? "Available" : "Unavailable in this release");
            if (supported) button.Click += SelectDrones;
            else button.Click += (_, _) => SetLauncherFeedback($"{tag} is unavailable in this release.");
            var tile = new FamilyTile(button, imageScale, surface, label, outline);
            button.MouseEnter += (_, _) => AnimateFamilyTile(tile, true);
            button.MouseLeave += (_, _) => AnimateFamilyTile(tile, button.IsKeyboardFocused);
            button.GotKeyboardFocus += (_, _) => AnimateFamilyTile(tile, true);
            button.LostKeyboardFocus += (_, _) => AnimateFamilyTile(tile, button.IsMouseOver);
            familyTiles.Add(tile);
            FamilyStrip.Children.Add(button);
        }
    }

    private void AnimateFamilyTile(FamilyTile tile, bool active)
    {
        tile.Outline.Visibility = tile.Button.IsKeyboardFocused ? Visibility.Visible : Visibility.Collapsed;
        double zoom = active && StudioMotion.Enabled ? 1.065 : 1;
        StudioMotion.Move(tile.ImageScale, ScaleTransform.ScaleXProperty, zoom, StudioMotion.PanelMs);
        StudioMotion.Move(tile.ImageScale, ScaleTransform.ScaleYProperty, zoom, StudioMotion.PanelMs);
    }

    private void LayoutFamilyStrip(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width, height = e.NewSize.Height;
        if (width <= 0 || height <= 0) return;
        double diagonal = Math.Min(68, width * .063);
        // A single set of top and bottom seam points partitions the strip.
        double[] fractions = [0, .26, .445, .63, .815, 1];
        var seams = fractions.Select(fraction => fraction * width).ToArray();
        for (int i = 0; i < familyTiles.Count; i++)
        {
            double left = seams[i];
            double baseWidth = seams[i + 1] - left;
            double topLeft = i == 0 ? 0 : diagonal;
            double topRight = baseWidth + (i == familyTiles.Count - 1 ? 0 : diagonal);
            // Bleed below the next opaque tile to cover subpixel antialiasing.
            // Z order and clip geometry stay fixed while the photographs move.
            double bleed = i == familyTiles.Count - 1 ? 0 : 2;
            var tile = familyTiles[i];
            tile.Button.Width = topRight + bleed;
            tile.Button.Height = height;
            tile.Artwork.Width = topRight + bleed;
            tile.Artwork.Height = height;
            Canvas.SetLeft(tile.Button, left);
            tile.Label.Margin = new Thickness(i == 0 ? 22 : 12, 0, 0, 18);
            tile.Button.Clip = FamilyPolygon(topLeft, topRight + bleed, baseWidth + bleed, height, 0);
            tile.Outline.Data = FamilyPolygon(topLeft, topRight, baseWidth, height, 3);
        }
    }

    private static StreamGeometry FamilyPolygon(double topLeft, double topRight, double bottomRight, double height, double inset)
    {
        var clip = new StreamGeometry();
        using (var shape = clip.Open())
        {
            shape.BeginFigure(new Point(topLeft + inset, inset), true, true);
            shape.LineTo(new Point(topRight - inset, inset), true, false);
            shape.LineTo(new Point(bottomRight - inset, height - inset), true, false);
            shape.LineTo(new Point(inset, height - inset), true, false);
        }
        clip.Freeze();
        return clip;
    }
}
