using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace ManeuverStudio;

public partial class MainWindow
{
    private CatalogSelection[] telloEntries = [];
    private SensorMount? telloDraft;
    private SensorMount? telloDraftOriginal;
    private string? draftModule;
    private bool loadingDraft, draftBlocked;
    private int draftRevision;
    private Point? robotPickStart;

    private void RebuildTelloCatalog(string? wanted)
    {
        var view = new ListCollectionView(telloEntries);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(CatalogSelection.Group)));
        renderingTelloCatalog = true;
        TelloCatalogChoice.ItemsSource = view;
        TelloCatalogChoice.SelectedItem = telloEntries.FirstOrDefault(entry => entry.Id == wanted)
            ?? telloEntries.FirstOrDefault();
        renderingTelloCatalog = false;
    }

    private void InitializeTelloEquipmentGroup(object sender, RoutedEventArgs e)
    {
        if (sender is Expander expander && expander.DataContext is CollectionViewGroup group)
            expander.IsExpanded = group.Items.Contains(TelloCatalogChoice.SelectedItem);
    }

    private void OpenTelloPhotoSource(object sender, RoutedEventArgs e)
    {
        var list = TelloBrowser.Visibility == Visibility.Visible ? TelloBrowserRows : TelloCatalogChoice;
        if (list.SelectedItem is CatalogSelection { PhotoSource: { } source })
            Process.Start(new ProcessStartInfo(source) { UseShellExecute = true });
    }

    private void AnimateTelloInspector()
    {
        StudioMotion.Reveal(TelloInspectorDetail, StudioMotion.PanelMs, .65);
        if (TelloInspectorDetail.RenderTransform is TranslateTransform slide)
        {
            slide.X = StudioMotion.Enabled ? 4 : 0;
            StudioMotion.Move(slide, TranslateTransform.XProperty, 0, StudioMotion.PanelMs);
        }
        StudioMotion.Reveal(TelloComponentOverlay, StudioMotion.SelectionMs, .55);
    }

    private void OpenTelloDraft(string moduleId, SensorMount? original)
    {
        if (componentPreview?.Modules.FirstOrDefault(module => module.Id == moduleId) is not { } module) return;
        draftModule = moduleId;
        telloDraftOriginal = original;
        loadingDraft = true;
        bool camera = moduleId == SensorMount.CameraId;
        TelloDraftPanel.Visibility = Visibility.Visible;
        TelloInspectorDetail.Visibility = TofModuleCommands.Visibility = Visibility.Collapsed;
        TelloDraftId.Text = original?.SensorId ?? $"{(camera ? "cam" : "tof")}-{Guid.NewGuid():N}"[..12];
        TelloDraftId.IsReadOnly = original is not null;
        TelloDraftProduct.Text = module.Name;
        TelloDraftRate.ItemsSource = module.RatesHz;
        TelloDraftRate.SelectedItem = original?.SampleRateHz ?? module.RatesHz[^1];
        TelloDraftRate.IsEnabled = module.RatesHz.Length > 1;
        AdvancedTelloMount.IsExpanded = false;
        var front = (double[])componentPreview.ShellCenterM.Clone();
        front[0] += componentPreview.ShellHalfM[0];
        TelloDraftAnchor.ItemsSource = componentPreview.ExperimentalAnchors
            .Select(anchor => anchor with { Name = anchor.Name + " · Up" })
            .Append(new ExperimentalAnchor("Nose · Forward", front, 0)).ToArray();
        TelloDraftAnchor.SelectedIndex = original is null ? DefaultTelloAnchor(camera) : -1;
        if (original is not null)
            SetTelloDraftPose(original.PositionM, SensorMount.Euler(original.OrientationWxyz));
        else
            LoadTelloAnchor();
        loadingDraft = false;
        StudioMotion.Reveal(TelloDraftPanel, StudioMotion.PanelMs, .65);
        TelloDraftChanged(TelloDraftId, new RoutedEventArgs());
        if (original is null) RevealTelloPreset();
        TelloDraftAnchor.Focus();
    }

    private void SetTelloDraftPose(double[] position, double[] angles)
    {
        TextBox[] fields = [TelloDraftX, TelloDraftY, TelloDraftZ, TelloDraftRoll, TelloDraftPitch, TelloDraftYaw];
        var values = position.Select(value => value * 1000).Concat(angles).ToArray();
        for (int i = 0; i < fields.Length; i++)
            fields[i].Text = values[i].ToString("0.###", CultureInfo.CurrentCulture);
    }

    private void LoadTelloAnchor()
    {
        if (TelloDraftAnchor.SelectedItem is not ExperimentalAnchor anchor
            || componentPreview?.Modules.FirstOrDefault(module => module.Id == draftModule) is not { } module) return;
        SetTelloSurfacePose(new SurfaceChoice(anchor.SurfaceM, anchor.Axis, 1, anchor), module);
    }

    private void ChangeTelloAnchor(object sender, SelectionChangedEventArgs e)
    {
        if (loadingDraft || draftModule is null || TelloDraftAnchor.SelectedItem is null) return;
        loadingDraft = true;
        LoadTelloAnchor();
        loadingDraft = false;
        TelloDraftChanged(sender, e);
        RevealTelloPreset();
    }

    private void RevealTelloPreset()
    {
        if (placementProjection is not { } camera || TelloDraftAnchor.SelectedItem is not ExperimentalAnchor preset) return;
        bool underside = camera.Forward[2] > -.12;
        if (underside || (preset.Axis == 0 && !TelloFacesEye(camera, AnchorWorld(preset), new Vector3D(1, 0, 0))))
            _ = AnimateRobotCamera(TelloViewFromSide(camera, new Vector3D(preset.Axis == 0 ? 1 : 0, 0, preset.Axis == 2 ? 1 : 0), default));
    }

    private void RotateTelloDraft(object sender, RoutedEventArgs e)
    {
        if (telloDraft is not { } mount) return;
        var q = mount.OrientationWxyz;
        double half = Math.Sqrt(.5);
        // Postmultiply by a quarter turn about local +Z, the shared sensor boresight.
        double[] turned = [(q[0] - q[3]) * half, (q[1] + q[2]) * half,
                           (q[2] - q[1]) * half, (q[0] + q[3]) * half];
        loadingDraft = true;
        SetTelloDraftPose(mount.PositionM, SensorMount.Euler(turned));
        loadingDraft = false;
        TelloDraftChanged(sender, e);
    }

    private static Vector3D TelloAim(SensorMount mount)
    {
        var q = mount.OrientationWxyz;
        return new Vector3D(2 * (q[1] * q[3] + q[0] * q[2]), 2 * (q[2] * q[3] - q[0] * q[1]),
            1 - 2 * (q[1] * q[1] + q[2] * q[2]));
    }

    private static string TelloDirectionText(Vector3D direction)
    {
        if (direction.X > .999) return "Forward (+X)";
        if (direction.X < -.999) return "Rearward (−X)";
        if (direction.Y > .999) return "Left (+Y)";
        if (direction.Y < -.999) return "Right (−Y)";
        if (direction.Z > .999) return "Up (+Z)";
        if (direction.Z < -.999) return "Down (−Z)";
        return $"Body XYZ ({direction.X:0.00}, {direction.Y:0.00}, {direction.Z:0.00})";
    }

    private async void TelloDraftChanged(object sender, RoutedEventArgs e)
    {
        if (loadingDraft || draftModule is null || TelloDraftPanel.Visibility != Visibility.Visible) return;
        int revision = ++draftRevision;
        ApplyTelloDraft.IsEnabled = false;
        TelloDraftMass.Text = "";
        var previous = telloDraft;
        telloDraft = null;
        draftBlocked = false;
        TelloDraftDirection.Text = "Sensor direction · —";
        RotateTelloDraftButton.IsEnabled = false;
        string id = TelloDraftId.Text.Trim();
        if (!SensorMount.IsValidId(id)
            || componentPreview?.Slots.Any(slot => slot.Id == id) == true
            || telloEntries.Any(entry => entry.Mount?.SensorId == id && id != telloDraftOriginal?.SensorId))
        {
            TelloDraftValidation.Text = "Use a unique ID with lowercase letters, digits or hyphens.";
            RefreshTelloMountOverlay();
            return;
        }
        TextBox[] fields = [TelloDraftX, TelloDraftY, TelloDraftZ, TelloDraftRoll, TelloDraftPitch, TelloDraftYaw];
        if (e is TextChangedEventArgs && sender is TextBox edited && fields.Contains(edited))
            TelloDraftAnchor.SelectedItem = null;
        var values = new double[6];
        for (int i = 0; i < fields.Length; i++)
        {
            string input = fields[i].Text.Trim();
            if ((!double.TryParse(input, NumberStyles.Float, CultureInfo.CurrentCulture, out values[i])
                 && !double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]))
                || !double.IsFinite(values[i]))
            {
                TelloDraftValidation.Text = "Enter finite position and orientation values.";
                RefreshTelloMountOverlay();
                return;
            }
        }
        telloDraft = new SensorMount(draftModule, values[..3].Select(value => value / 1000).ToArray(),
            SensorMount.Quaternion(values[3..]), id, (int)TelloDraftRate.SelectedItem);
        TelloDraftDirection.Text = "Sensor direction · " + TelloDirectionText(TelloAim(telloDraft));
        RotateTelloDraftButton.IsEnabled = true;
        TelloDraftValidation.Text = "Checking attachment and interference…";
        TelloDraftMass.Text = "";
        RefreshTelloMountOverlay();
        StudioMotion.Reveal(TelloMountOverlay, StudioMotion.SelectionMs, .58);
        if (StudioMotion.Enabled && componentPreview is not null && previous is not null
            && ProjectTello(TelloWorldPoint(previous, new Vector3D())) is Point start
            && ProjectTello(TelloWorldPoint(telloDraft, new Vector3D())) is Point end)
        {
            var motion = new TranslateTransform(start.X - end.X, start.Y - end.Y);
            TelloMountOverlay.RenderTransform = motion;
            StudioMotion.Move(motion, TranslateTransform.XProperty, 0, StudioMotion.PanelMs);
            StudioMotion.Move(motion, TranslateTransform.YProperty, 0, StudioMotion.PanelMs);
        }
        await Task.Delay(140);
        if (revision != draftRevision || !TelloCatalogActive || telloDraft is not { } draft) return;
        SendViewportCommand(new
        {
            command = "component_placement", revision,
            mount = JsonSerializer.SerializeToElement(draft, StudioProject.JsonOptions),
        });
    }

    private void ReadTelloDraftValidation(JsonElement frame)
    {
        if (!TelloCatalogActive || telloDraft is null || !frame.TryGetProperty("revision", out var revision)
            || revision.GetInt32() != draftRevision) return;
        string? message = frame.TryGetProperty("notice", out var notice) ? notice.GetString() : null;
        draftBlocked = message is not null;
        TelloDraftValidation.Text = message ?? "Attached to the modeled airframe. No interference detected.";
        ApplyTelloDraft.IsEnabled = !draftBlocked && componentRequest is null;
        TelloDraftMass.Text = !draftBlocked && frame.TryGetProperty("draft_mass_kg", out var mass)
            ? $"With draft · {mass.GetDouble() * 1000:0.##} g\nCoM · " +
              string.Join(", ", frame.GetProperty("draft_center_m").EnumerateArray().Select(value => $"{value.GetDouble() * 1000:0.00}")) + " mm"
            : "";
        RefreshTelloMountOverlay();
    }

    private void CommitTelloDraft(object sender, RoutedEventArgs e)
    {
        if (!ApplyTelloDraft.IsEnabled || telloDraft is not { } mount
            || telloConfiguration is not { Mode: "creative" } config || componentRequest is not null) return;
        var mounts = config.ExperimentalAttachments ?? [];
        var replacement = JsonSerializer.SerializeToElement(mount, StudioProject.JsonOptions);
        requestedSensorSelection = SensorSelectionKey(mount.SensorId);
        ApplyTelloDraft.IsEnabled = false;
        SendComponentConfiguration(config with
        {
            ExperimentalAttachments = mounts.Any(item => SensorId(item) == mount.SensorId)
                ? mounts.Select(item => SensorId(item) == mount.SensorId ? replacement : item).ToArray()
                : [.. mounts, replacement],
        }, "module", placement: mount);
    }

    private void CancelTelloDraft(object sender, RoutedEventArgs e)
    {
        ClearTelloDraft();
        ShowTelloSelection();
        if (MountTofButton.IsVisible) MountTofButton.Focus();
        else AddTelloModule.Focus();
    }

    private void ClearTelloDraft()
    {
        ++draftRevision;
        draftModule = null;
        telloDraft = telloDraftOriginal = null;
        draftBlocked = false;
        TelloDraftPanel.Visibility = Visibility.Collapsed;
        if (TelloCatalogChoice.SelectedItem is CatalogSelection) TelloInspectorDetail.Visibility = Visibility.Visible;
        TelloMountOverlay.RenderTransform = Transform.Identity;
        TelloMountOverlay.Children.Clear();
        TelloComponentOverlay.Visibility = Visibility.Collapsed;
    }

    private Point? ProjectTello(double[] point)
    {
        if (placementProjection is not { } camera || Overview.Source is not ImageSource image) return null;
        var bounds = GetImageBounds(image);
        if (bounds.Width < 80 || bounds.Height < 60) return null;
        var origin = Overview.TranslatePoint(bounds.TopLeft, TelloMountOverlay);
        double Dot(double[] basis) => (point[0] - camera.Eye[0]) * basis[0]
            + (point[1] - camera.Eye[1]) * basis[1] + (point[2] - camera.Eye[2]) * basis[2];
        double d = Dot(camera.Forward) * camera.Scale;
        if (d <= 0) return null;
        return new Point(origin.X + bounds.Width * (.5 + Dot(camera.Right) / (d * camera.Aspect)),
            origin.Y + bounds.Height * (.5 - Dot(camera.Up) / d));
    }

    private double[] TelloWorldPoint(SensorMount mount, Vector3D local)
    {
        var q = mount.OrientationWxyz;
        var axis = new Vector3D(q[1], q[2], q[3]);
        var cross = Vector3D.CrossProduct(axis, local);
        var posed = local + 2 * (q[0] * cross + Vector3D.CrossProduct(axis, cross));
        var p = mount.PositionM;
        return TelloBodyPoint(p[0] + posed.X, p[1] + posed.Y, p[2] + posed.Z);
    }

    private double[] TelloBodyPoint(double x, double y, double z)
    {
        var body = componentPreview!;
        return body.BodyAxes.Select((row, i) => body.BodyOrigin[i]
            + row[0] * x + row[1] * y + row[2] * z).ToArray();
    }

    private void UpdateTelloCallout()
    {
        TelloComponentOverlay.Visibility = Visibility.Collapsed;
        if (!TelloCatalogActive || componentPreview is not { } preview || placementProjection is not { } camera
            || Overview.Source is not ImageSource image) return;

        double[] anchor;
        string label;
        if (draftModule is not null)
        {
            if (telloDraft is not { } draft || preview.Modules.FirstOrDefault(module => module.Id == draft.ModuleId) is not { } module)
                return;
            anchor = TelloWorldPoint(draft, new Vector3D(0, 0, module.DepthM / 2));
            label = draft.SensorId + " · Preview";
        }
        else
        {
            if (TelloCatalogChoice.SelectedItem is not CatalogSelection item
                || !preview.Anchors.TryGetValue(item.Mount?.SensorId ?? item.Id, out var selected)) return;
            if (TelloVisibleSide(item) is { } normal && !TelloFacesEye(camera, selected, normal)) return;
            anchor = selected;
            label = item.Mount?.SensorId ?? item.DisplayName + " · Modeled";
        }
        if (ProjectTello(anchor) is not Point point) return;
        var imageBounds = GetImageBounds(image);
        var viewport = new Rect(Overview.TranslatePoint(imageBounds.TopLeft, TelloMountOverlay), imageBounds.Size);
        viewport.Inflate(-8, -8);
        if (!viewport.Contains(point)) return;

        // Reserve the projected shell and equipment before placing the single label.
        Rect occupied = new Rect(point, point);
        var center = preview.ShellCenterM;
        var half = preview.ShellHalfM;
        for (int corner = 0; corner < 8; corner++)
            if (ProjectTello(TelloBodyPoint(center[0] + ((corner & 1) == 0 ? -half[0] : half[0]),
                                          center[1] + ((corner & 2) == 0 ? -half[1] : half[1]),
                                          center[2] + ((corner & 4) == 0 ? -half[2] : half[2]))) is Point shell)
                occupied.Union(shell);
        foreach (var mount in telloEntries.Select(item => item.Mount).Append(telloDraft).OfType<SensorMount>())
        {
            var module = preview.Modules.First(item => item.Id == mount.ModuleId);
            var board = module.Visual[0];
            for (int corner = 0; corner < 8; corner++)
                if (ProjectTello(TelloWorldPoint(mount, new Vector3D(
                        ((corner & 1) == 0 ? -1 : 1) * board.HalfSizeM[0],
                        ((corner & 2) == 0 ? -1 : 1) * board.HalfSizeM[1],
                        ((corner & 4) == 0 ? -1 : 1) * module.DepthM / 2))) is Point gear)
                    occupied.Union(gear);
        }

        TelloComponentCalloutText.Text = label;
        TelloComponentCallout.Measure(new Size(Math.Min(208, viewport.Width), double.PositiveInfinity));
        var size = TelloComponentCallout.DesiredSize;
        if (size.Width > viewport.Width || size.Height > viewport.Height) return;
        double x = Math.Clamp(point.X - size.Width / 2, viewport.Left, viewport.Right - size.Width);
        double y = Math.Clamp(point.Y - size.Height / 2, viewport.Top, viewport.Bottom - size.Height);
        const double gap = 18;
        Point[] candidates = [new(x, occupied.Bottom + gap), new(occupied.Right + gap, y),
            new(occupied.Left - size.Width - gap, y), new(x, occupied.Top - size.Height - gap)];
        foreach (var candidate in candidates.OrderBy(pos => (pos + new Vector(size.Width / 2, size.Height / 2) - point).LengthSquared))
        {
            var badge = new Rect(candidate, size);
            if (!viewport.Contains(badge)) continue;
            Canvas.SetLeft(TelloComponentMarker, point.X - 3.5);
            Canvas.SetTop(TelloComponentMarker, point.Y - 3.5);
            Canvas.SetLeft(TelloComponentCallout, badge.Left);
            Canvas.SetTop(TelloComponentCallout, badge.Top);
            TelloComponentLeader.X1 = point.X;
            TelloComponentLeader.Y1 = point.Y;
            TelloComponentLeader.X2 = Math.Clamp(point.X, badge.Left, badge.Right);
            TelloComponentLeader.Y2 = Math.Clamp(point.Y, badge.Top, badge.Bottom);
            TelloComponentOverlay.Visibility = Visibility.Visible;
            return;
        }
    }

    private static readonly int[][] BoxFaces =
    [
        [0, 1, 3, 2], [4, 5, 7, 6], [0, 1, 5, 4], [2, 3, 7, 6], [0, 2, 6, 4], [1, 3, 7, 5],
    ];

    private void RefreshTelloMountOverlay()
    {
        TelloMountOverlay.Children.Clear();
        UpdateTelloCallout();
        var mount = telloDraft ?? (TelloCatalogChoice.SelectedItem as CatalogSelection)?.Mount;
        bool staging = telloDraft is not null;
        if (!TelloCatalogActive || componentPreview is not { } preview || mount is null
            || preview.Modules.FirstOrDefault(module => module.Id == mount.ModuleId) is not { } module
            || placementProjection is not { } camera) return;

        var tint = !staging ? Color.FromRgb(164, 118, 255)
            : draftBlocked ? Color.FromRgb(255, 145, 154) : ApplyTelloDraft.IsEnabled
            ? Color.FromRgb(100, 227, 205) : Color.FromRgb(242, 188, 112);
        var outline = new SolidColorBrush(tint);
        foreach (var anchor in staging ? preview.ExperimentalAnchors : [])
        {
            if (ProjectTello(AnchorWorld(anchor)) is not Point point) continue;
            var dot = new Ellipse { Width = 12, Height = 12, StrokeThickness = 2,
                Stroke = outline, Fill = new SolidColorBrush(Color.FromArgb(78, tint.R, tint.G, tint.B)) };
            Canvas.SetLeft(dot, point.X - 6);
            Canvas.SetTop(dot, point.Y - 6);
            TelloMountOverlay.Children.Add(dot);

        }

        var faces = new List<(double Depth, PointCollection Points, Brush Fill)>();
        foreach (var piece in staging ? module.Visual : [])
        {
            var rgba = piece.Color.Split(' ').Select(value => double.Parse(value, CultureInfo.InvariantCulture)).ToArray();
            var fill = new SolidColorBrush(Color.FromArgb(155, (byte)(rgba[0]*255), (byte)(rgba[1]*255), (byte)(rgba[2]*255)));
            double[] size = piece.HalfSizeM;
            bool cylinder = piece.Shape == "cylinder";
            const int sides = 12;
            var vertices = cylinder
                ? Enumerable.Range(0, 2 * sides).Select(i =>
                {
                    double angle = (i % sides) * Math.Tau / sides;
                    return new Vector3D(size[0] * Math.Cos(angle), size[0] * Math.Sin(angle), i < sides ? -size[1] : size[1]);
                }).ToArray()
                : Enumerable.Range(0, 8).Select(i => new Vector3D(
                    ((i & 1) == 0 ? -1 : 1) * size[0], ((i & 2) == 0 ? -1 : 1) * size[1],
                    ((i & 4) == 0 ? -1 : 1) * size[2])).ToArray();
            var center = new Vector3D(piece.CenterM[0], piece.CenterM[1], piece.CenterM[2]);
            var world = vertices.Select(point => TelloWorldPoint(mount, point + center)).ToArray();
            var projected = world.Select(ProjectTello).ToArray();
            if (projected.Any(point => point is null)) continue;
            var meshFaces = cylinder
                ? Enumerable.Range(0, sides).Select(i => new[] { i, (i+1)%sides, (i+1)%sides+sides, i+sides })
                    .Concat([Enumerable.Range(0, sides).ToArray(), Enumerable.Range(sides, sides).ToArray()])
                : BoxFaces;
            foreach (var face in meshFaces)
                faces.Add((face.Average(i => world[i].Zip(camera.Eye, (a, b) => (a-b)*(a-b)).Sum()),
                    new PointCollection(face.Select(index => projected[index]!.Value)), fill));
        }
        foreach (var face in faces.OrderByDescending(face => face.Depth))
            TelloMountOverlay.Children.Add(new Polygon { Points = face.Points, Fill = face.Fill,
                Stroke = outline, StrokeThickness = .85 });

        var front = ProjectTello(TelloWorldPoint(mount, new Vector3D(0, 0, module.DepthM / 2)));
        var target = ProjectTello(TelloWorldPoint(mount, new Vector3D(0, 0, module.DepthM / 2 + .029)));
        if (module.ViewSlope is { Length: 2 } slope)
        {
            const double length = .032;
            Point?[] corners = [
                FrustumCorner(-1, -1), FrustumCorner(1, -1), FrustumCorner(1, 1), FrustumCorner(-1, 1),
            ];
            Point? FrustumCorner(int x, int y) => ProjectTello(TelloWorldPoint(mount,
                new Vector3D(x * slope[0] * length, y * slope[1] * length, module.DepthM / 2 + length)));
            if (front is Point lens && corners.All(point => point.HasValue))
            {
                var outlinePoints = new PointCollection(corners.Select(point => point!.Value));
                TelloMountOverlay.Children.Add(new Polygon { Points = outlinePoints, Stroke = outline, StrokeThickness = 1,
                    Fill = new SolidColorBrush(Color.FromArgb(34, tint.R, tint.G, tint.B)) });
                foreach (var corner in outlinePoints)
                    TelloMountOverlay.Children.Add(new Line { X1 = lens.X, Y1 = lens.Y, X2 = corner.X, Y2 = corner.Y,
                        Stroke = outline, StrokeThickness = 1 });
            }
        }
        else if (front is Point start && target is Point end)
            TelloMountOverlay.Children.Add(new Line
            {
                X1 = start.X, Y1 = start.Y, X2 = end.X, Y2 = end.Y,
                Stroke = outline, StrokeThickness = 2, StrokeDashArray = new DoubleCollection([4, 2]),
            });
    }

    private double[] AnchorWorld(ExperimentalAnchor anchor)
    {
        var body = componentPreview!;
        return body.BodyAxes.Select((row, i) => body.BodyOrigin[i]
            + row.Zip(anchor.SurfaceM, (coefficient, position) => coefficient * position).Sum()).ToArray();
    }

    private void PlayTelloMountFeedback(SensorMount? mount, bool removing = false)
    {
        if (!StudioMotion.Enabled || mount is null || componentPreview is null
            || ProjectTello(TelloWorldPoint(mount, new Vector3D())) is not Point point) return;
        var ring = new Ellipse
        {
            Width = 42, Height = 42, StrokeThickness = 2.5, RenderTransformOrigin = new Point(.5, .5),
            Stroke = (Brush)FindResource(removing ? "Editing" : "Accent"),
            RenderTransform = new ScaleTransform(),
        };
        Canvas.SetLeft(ring, point.X - 21);
        Canvas.SetTop(ring, point.Y - 21);
        TelloFeedbackOverlay.Children.Add(ring);
        var zoom = new DoubleAnimation(removing ? 1.2 : .58, removing ? .45 : 1.4,
            TimeSpan.FromMilliseconds(StudioMotion.PlacementMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        ring.RenderTransform.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
        ring.RenderTransform.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(StudioMotion.PlacementMs));
        fade.Completed += (_, _) => TelloFeedbackOverlay.Children.Remove(ring);
        ring.BeginAnimation(OpacityProperty, fade);
    }

    private void PickTelloComponent(Point point)
    {
        if (componentPreview is not { } preview) return;
        if (draftModule is not null && PickMountSurface(point) is { } surface)
        {
            PlaceDraftOnSurface(surface);
            return;
        }
        var hit = telloEntries.Where(entry => preview.Anchors.ContainsKey(entry.Mount?.SensorId ?? entry.Id))
            .Select(entry => (Entry: entry, Point: ProjectTello(preview.Anchors[entry.Mount?.SensorId ?? entry.Id])))
            .Where(candidate => candidate.Point is Point p && (p - point).Length <= 19)
            .OrderBy(candidate => (candidate.Point!.Value - point).Length)
            .Select(candidate => candidate.Entry).FirstOrDefault();
        if (hit is null) return;
        TelloCatalogChoice.SelectedItem = hit;
        ExpandEquipmentGroup(TelloCatalogChoice, hit.Group);
        TelloCatalogChoice.ScrollIntoView(hit);
    }

    private static void ExpandEquipmentGroup(DependencyObject parent, string name)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Expander { DataContext: CollectionViewGroup group } section && Equals(group.Name, name))
                section.IsExpanded = true;
            else ExpandEquipmentGroup(child, name);
        }
    }

    private async Task AnimateRobotCamera(CameraView target)
    {
        int transition = ++cameraTransition;
        if (StudioMotion.Enabled && overviewUpdates is not null)
        {
            var start = overviewView;
            var clock = Stopwatch.StartNew();
            const int duration = StudioMotion.RobotFocusMs;
            while (clock.ElapsedMilliseconds < duration)
            {
                double t = 1 - Math.Pow(1 - clock.Elapsed.TotalMilliseconds / duration, 3);
                double Lerp(double a, double b) => a + (b - a) * t;
                overviewView = new CameraView(
                    start.Azimuth + Math.IEEERemainder(target.Azimuth - start.Azimuth, 360) * t,
                    Lerp(start.Elevation, target.Elevation), Lerp(start.Zoom, target.Zoom), false,
                    Lerp(start.PanX, target.PanX), Lerp(start.PanY, target.PanY), Lerp(start.PanZ, target.PanZ));
                SendOverview();
                await Task.Delay(28);
                if (transition != cameraTransition || !TelloCatalogActive) return;
            }
        }
        overviewView = target;
        SendOverview();
    }

    private async void FocusTelloSelection(object sender, RoutedEventArgs e)
    {
        if (TelloCatalogChoice.SelectedItem is not CatalogSelection selection) return;
        await FocusTelloComponent(selection, onlyIfHidden: false);
        if (TelloCatalogActive) OverviewViewport.Focus();
    }

    private Vector3D? TelloVisibleSide(CatalogSelection selection)
    {
        Vector3D? direction = selection.Mount is { } mount ? TelloAim(mount) : selection.Id switch
        {
            "ryze-tello-forward-camera" => new Vector3D(1, 0, 0),
            "ryze-tello-downward-tof" or "ryze-tello-flight-battery" => new Vector3D(0, 0, -1),
            _ when selection.Type == "propeller" => new Vector3D(0, 0, 1),
            _ => null,
        };
        if (direction is not { } d) return null;
        var origin = TelloBodyPoint(0, 0, 0);
        var tip = TelloBodyPoint(d.X, d.Y, d.Z);
        return new Vector3D(tip[0] - origin[0], tip[1] - origin[1], tip[2] - origin[2]);
    }

    private static bool TelloFacesEye(PlacementProjection camera, double[] anchor, Vector3D normal) =>
        (camera.Eye[0] - anchor[0]) * normal.X + (camera.Eye[1] - anchor[1]) * normal.Y
        + (camera.Eye[2] - anchor[2]) * normal.Z > 0;

    private async Task FocusTelloComponent(CatalogSelection selection, bool onlyIfHidden)
    {
        if (placementProjection is not { } camera || componentPreview is not { } preview
            || !preview.Anchors.TryGetValue(selection.Mount?.SensorId ?? selection.Id, out var anchor)) return;
        var offset = anchor.Zip(preview.BodyOrigin, (a, b) => a - b).ToArray();
        var target = overviewView with { Zoom = onlyIfHidden ? 0 : 2,
            PanX = offset[0] / 2, PanY = offset[1] / 2, PanZ = offset[2] / 2 };
        if (TelloVisibleSide(selection) is { } normal && !TelloFacesEye(camera, anchor, normal))
            target = TelloViewFromSide(camera, normal, target);
        else if (onlyIfHidden) return;
        await AnimateRobotCamera(target);
    }

    private CameraView TelloViewFromSide(PlacementProjection camera, Vector3D normal, CameraView target)
    {
        var f = camera.Forward;
        double currentYaw = Math.Atan2(f[1], f[0]);
        double currentPitch = Math.Asin(Math.Clamp(f[2], -1, 1));
        bool vertical = Math.Abs(normal.Z) > .85;
        double nextYaw = vertical ? currentYaw : Math.Atan2(-normal.Y, -normal.X) + 22 * Math.PI / 180;
        double nextPitch = (vertical ? -Math.CopySign(38, normal.Z) : -23) * Math.PI / 180;
        return target with
        {
            Azimuth = overviewView.Azimuth + Math.IEEERemainder(nextYaw - currentYaw, Math.Tau) * 180 / Math.PI,
            Elevation = overviewView.Elevation + (nextPitch - currentPitch) * 180 / Math.PI,
        };
    }
}
