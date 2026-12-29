using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace ManeuverStudio;

internal static class TelloTaxonomy
{
    internal sealed record Category(string Id, string Name, params Category[] Children);

    internal static readonly Category[] Categories =
    [
        new("vision", "Vision & Cameras", new("rgb", "RGB"), new("depth", "Depth"),
            new("thermal", "Thermal"), new("stereo", "Stereo")),
        new("distance", "Distance & Proximity", new("tof", "ToF"), new("ultrasonic", "Ultrasonic"),
            new("infrared", "Infrared"), new("lidar", "LiDAR"), new("radar", "Radar")),
        new("motion", "Motion & Orientation", new("imu", "IMU"), new("gyro", "Gyro"),
            new("accelerometer", "Accelerometer"), new("magnetometer", "Magnetometer")),
        new("navigation", "Navigation", new("gnss", "GNSS"), new("flow", "Optical flow"),
            new("indoor", "Indoor positioning")),
        new("environment", "Environmental sensors"),
        new("computing", "Computing modules"),
        new("communication", "Communication modules"),
        new("power", "Power systems", new Category("battery", "Batteries")),
        new("propulsion", "Propulsion", new Category("propeller", "Propellers")),
        new("accessories", "Accessories", new Category("propeller_guard", "Propeller guards")),
    ];

    private static string Leaf(string type) => type switch
    {
        "camera" => "rgb",
        "range_sensor" => "tof",
        "vision_positioning_system" => "indoor",
        _ => type,
    };

    private static Category? Parent(string type) => Categories.FirstOrDefault(category =>
        category.Id == Leaf(type) || category.Children.Any(child => child.Id == Leaf(type)));

    internal static int Order(string type) => Array.IndexOf(Categories, Parent(type));
    internal static string ParentLabel(string type) => Parent(type)?.Name ?? "Components";
    internal static string PathLabel(string type)
    {
        var parent = Parent(type);
        var child = parent?.Children.FirstOrDefault(item => item.Id == Leaf(type));
        return child is null ? ParentLabel(type) : $"{parent!.Name} / {child.Name}";
    }

    internal static bool Matches(string? category, string type) =>
        category is null || category == Leaf(type) || category == Parent(type)?.Id;
}

public partial class MainWindow
{
    private bool libraryBrowser;
    private bool populatingBrowser;
    private Button? telloBrowserOrigin;
    private HashSet<string> libraryIds = new(StringComparer.Ordinal);
    private string? libraryReadError;
    private LocalModule[]? onboardingModules;
    private LocalModule[] BrowserModules => TelloCatalogActive && componentPreview is { } preview
        ? preview.Modules : onboardingModules ??= LoadOnboardingModuleCards();

    private static LocalModule[] LoadOnboardingModuleCards()
    {
        var resource = Application.GetResourceStream(new Uri("Assets/Onboarding/module-catalog.json", UriKind.Relative));
        if (resource is null) return [];
        using var cards = resource.Stream;
        return JsonSerializer.Deserialize<LocalModule[]>(cards, StudioProject.JsonOptions) ?? [];
    }
    private readonly Dictionary<string, BitmapImage> telloProductPhotos = new();
    private static string ComponentLibraryPath => Path.Combine(StudioWorkspace.StateDirectory, "components", "library.json");

    private void ReadComponentLibrary()
    {
        libraryReadError = null;
        try
        {
            var path = ComponentLibraryPath;
            libraryIds = File.Exists(path)
                ? (JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) ?? throw new JsonException("Missing library entries."))
                    .ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            libraryReadError = $"Could not read the local library. {ex.Message}";
        }
    }

    private void OpenTelloBrowser(object sender, RoutedEventArgs e)
    {
        bool fromProjects = activeWorkspace == Workspace.Projects;
        if ((!fromProjects && (!TelloCatalogActive || componentPreview is null || componentRequest is not null))
            || sender is not Button button) return;
        bool wasOpen = TelloBrowser.Visibility == Visibility.Visible;
        if (!wasOpen)
        {
            telloBrowserOrigin = button;
            if (fromProjects)
            {
                Grid.SetRow(TelloBrowser, 0);
                Grid.SetRowSpan(TelloBrowser, 5);
                BackToAssembly.Content = onboardingStep == OnboardingStep.Selection ? "Back to robot selection" : "Back to projects";
            }
            // Library navigation leaves the current draft in place.
        }

        string? tag = button.Tag as string;
        string? category = tag switch
        {
            "rgb" or "tof" => tag,
            "library-distance" => "distance",
            "keep-category" => (TelloBrowserCategories.SelectedItem as TreeViewItem)?.Tag as string,
            _ => null,
        };
        libraryBrowser = tag is "library" or "rgb" or "tof" or "library-distance";
        ReadComponentLibrary();
        TelloBrowserTitle.Text = libraryBrowser ? "My Library" : "Maneuver Hub";
        TelloBrowserSummary.Text = libraryBrowser
            ? "Components acquired on this computer"
            : "Components available for Tello in Maneuver Studio";
        BrowserHubNav.IsEnabled = libraryBrowser;
        BrowserLibraryNav.IsEnabled = !libraryBrowser;

        var modules = BrowserModules;
        populatingBrowser = true;
        TelloBrowserSearch.Clear();
        TelloManufacturer.ItemsSource = new[] { "All manufacturers" }.Concat(modules
            .Select(module => module.Manufacturer).Distinct().Order()).ToArray();
        TelloManufacturer.SelectedIndex = 0;
        TelloBrowserCategories.Items.Clear();
        var all = new TreeViewItem { Header = CategoryHeader("All components") };
        TelloBrowserCategories.Items.Add(all);
        TreeViewItem selected = all;
        if (!fromProjects)
        {
            var optics = new TreeViewItem { Header = CategoryHeader("Optical Accessories"), IsExpanded = true };
            var leaf = new TreeViewItem { Header = CategoryHeader("Planar Mirror") };
            leaf.Selected += (_, args) =>
            {
                args.Handled = true;
                CloseTelloBrowser(leaf, args);
                MirrorInspector.IsExpanded = true;
                MirrorInspector.BringIntoView();
            };
            optics.Items.Add(leaf);
            TelloBrowserCategories.Items.Add(optics);
        }
        foreach (var group in TelloTaxonomy.Categories)
        {
            if (!modules.Any(module => TelloTaxonomy.Matches(group.Id, module.Type))) continue;
            var node = new TreeViewItem { Header = CategoryHeader(group.Name), Tag = group.Id, IsExpanded = true };
            TelloBrowserCategories.Items.Add(node);
            if (category == group.Id) selected = node;
            foreach (var child in group.Children.Where(child => modules.Any(module => child.Id == module.Type)))
            {
                var leaf = new TreeViewItem { Header = CategoryHeader(child.Name), Tag = child.Id };
                node.Items.Add(leaf);
                if (category == child.Id) selected = leaf;
            }
        }
        selected.IsSelected = true;
        populatingBrowser = false;
        TelloBrowser.Visibility = Visibility.Visible;
        FilterComponentBrowser(button, e);
        StudioMotion.Reveal(TelloBrowser, StudioMotion.PanelMs, .76);
        TelloBrowserSearch.Focus();
    }

    private static TextBlock CategoryHeader(string name) =>
        new() { Text = name, TextWrapping = TextWrapping.Wrap };

    private void CloseTelloBrowser(object sender, RoutedEventArgs e)
    {
        TelloBrowser.Visibility = Visibility.Collapsed;
        telloBrowserOrigin?.Focus();
        telloBrowserOrigin = null;
        Grid.SetRow(TelloBrowser, 2);
        Grid.SetRowSpan(TelloBrowser, 2);
        BackToAssembly.Content = "Robot Assembly";
    }

    private void ResetComponentBrowser(object sender, RoutedEventArgs e)
    {
        populatingBrowser = true;
        TelloBrowserSearch.Clear();
        TelloManufacturer.SelectedIndex = 0;
        ((TreeViewItem)TelloBrowserCategories.Items[0]).IsSelected = true;
        populatingBrowser = false;
        FilterComponentBrowser(sender, e);
        TelloBrowserSearch.Focus();
    }

    private void FilterComponentBrowser(object sender, RoutedEventArgs e)
    {
        if (populatingBrowser || TelloBrowser?.Visibility != Visibility.Visible) return;
        var category = (TelloBrowserCategories.SelectedItem as TreeViewItem)?.Tag as string;
        var maker = TelloManufacturer.SelectedIndex > 0 ? TelloManufacturer.SelectedItem as string : null;
        var terms = TelloBrowserSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var previousId = (TelloBrowserRows.SelectedItem as CatalogSelection)?.Id;
        var results = BrowserModules.Select(module => new CatalogSelection(module.Id, module.Name, Module: module))
            .Where(item => (!libraryBrowser || libraryIds.Contains(item.Id))
                && TelloTaxonomy.Matches(category, item.Type) && (maker is null || maker == item.Manufacturer)
                && terms.All(term => $"{item.Id} {item.DisplayName} {item.Manufacturer} {item.CategoryPath}"
                    .Contains(term, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        TelloBrowserRows.ItemsSource = results;
        TelloBrowserRows.SelectedItem = results.FirstOrDefault(item => item.Id == previousId) ?? results.FirstOrDefault();
        TelloBrowserResults.Text = libraryReadError ?? (results.Length == 0
            ? (libraryBrowser ? "No library components match this view." : "No matching components.")
            : $"{results.Length} {(results.Length == 1 ? "component" : "components")}");
        BrowseHubFromEmpty.Visibility = results.Length == 0 && libraryBrowser ? Visibility.Visible : Visibility.Collapsed;
        ClearBrowserFilters.Visibility = results.Length == 0 && (terms.Length > 0 || maker is not null || category is not null)
            ? Visibility.Visible : Visibility.Collapsed;
        TelloBrowserDetail.Visibility = results.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private string? MountRestriction(CatalogSelection item)
    {
        if (!TelloCatalogActive) return "Mount modules from Robot Assembly after opening a project.";
        if (telloConfiguration?.Mode != "creative")
            return "Realistic mode rejects experimental mounts. Switch Robot Assembly to Creative first.";
        if (item.ModuleId == SensorMount.CameraId && telloEntries.Any(entry => entry.ModuleId == item.ModuleId))
            return "This assembly supports one external camera. Remove it before adding another.";
        if (componentRequest is not null || closingEditor || coursePreview is null)
            return "Wait for Robot Assembly to finish updating.";
        return null;
    }

    private static string FormatComponentDetails(IEnumerable<string[]> details) =>
        string.Join(Environment.NewLine, details.Select(row => $"{SpecificationLabel(row[0])} · {row[1]}"));

    private void SelectBrowserComponent(object sender, SelectionChangedEventArgs e) => ShowBrowserSelection();

    private void ShowBrowserSelection()
    {
        if (TelloBrowserRows.SelectedItem is not CatalogSelection { Module: not null } item) return;
        TelloProductName.Text = item.DisplayName;
        TelloProductPhoto.Source = GetTelloProductPhoto(item);
        TelloProductPhotoSurface.Visibility = item.PhotoVisibility;
        TelloProductPhoto.ToolTip = item.PhotoCredit;
        TelloProductSource.Visibility = item.PhotoSource is not null ? Visibility.Visible : Visibility.Collapsed;
        bool acquired = libraryIds.Contains(item.Id);
        int mounted = telloEntries.Count(entry => entry.ModuleId == item.Id && entry.Mount is not null);
        string? restriction = libraryBrowser ? MountRestriction(item) : libraryReadError;
        TelloProductStatus.Text = string.Join(Environment.NewLine,
            item.CategoryPath,
            "Origin · Experimental add-on",
            $"Hardware fit · {item.HardwareCompatibility}",
            $"Simulation · {item.SimulationSupport}",
            $"Library · {(acquired ? "Acquired" : "Available locally")}",
            $"Current assembly · {(mounted == 0 ? "Unmounted" : $"{mounted} mounted")}",
            restriction ?? "");
        TelloProductAction.Content = libraryBrowser ? "Preview mount" : acquired ? "In My Library" : "Add to Library";
        TelloProductAction.IsEnabled = restriction is null && (libraryBrowser || !acquired);
        TelloBrowserRows.ToolTip = libraryBrowser && restriction is null
            ? "Drag a module to the robot to snap it to the modeled shell, or choose Preview mount." : null;
        TelloProductSpecs.Text = FormatComponentDetails(item.Module.Details);
        StudioMotion.Reveal(TelloBrowserDetail, StudioMotion.SelectionMs, .76);
    }

    private BitmapImage? GetTelloProductPhoto(CatalogSelection item)
    {
        if (item.Photo is not { } photo) return null;
        if (!telloProductPhotos.TryGetValue(photo, out var bitmap))
            telloProductPhotos[photo] = bitmap = new BitmapImage(new Uri(photo));
        return bitmap;
    }

    private void ActOnBrowserComponent(object sender, RoutedEventArgs e)
    {
        if (TelloBrowserRows.SelectedItem is not CatalogSelection { Module: { } module } item) return;
        if (libraryBrowser)
        {
            if (!libraryIds.Contains(item.Id) || MountRestriction(item) is not null) return;
            CloseTelloBrowser(sender, e);
            OpenTelloDraft(module.Id, null);
            return;
        }
        ReadComponentLibrary();
        if (libraryReadError is not null) { ShowBrowserSelection(); return; }
        var path = ComponentLibraryPath;
        var staging = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var next = libraryIds.Append(item.Id).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            File.WriteAllText(staging, JsonSerializer.Serialize(next));
            File.Move(staging, path, overwrite: true);
            libraryIds = next.ToHashSet(StringComparer.Ordinal);
            Status.Text = $"{item.DisplayName} added to My Library.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TelloBrowserResults.Text = $"Could not save the local library. {ex.Message}";
            try { File.Delete(staging); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
        ShowBrowserSelection();
    }
}
