using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ManeuverStudio;

public partial class MainWindow
{
    private sealed record RecentVisit(string Path, string ModelId, DateTime SeenUtc);
    private sealed record RecentCard(string Path, string Name, string Caption, BitmapSource? Image);

    private string? pendingRecentPreview;

    private void CaptureInitialRecentPreview()
    {
        if (pendingRecentPreview is not { } path || path != projectFile
            || activeWorkspace != Workspace.World || Overview.Source is not BitmapSource) return;
        pendingRecentPreview = null;
        if (!File.Exists(RecentImagePath(path))) RememberRecentProject(path, OnboardingRobot, capture: true);
    }

    private static string RecentFolder => Path.Combine(StudioWorkspace.StateDirectory, "recent-projects");
    private static string RecentIndex => Path.Combine(RecentFolder, "index.json");

    private static RecentVisit[] ReadRecentVisits() => File.Exists(RecentIndex)
        ? JsonSerializer.Deserialize<RecentVisit[]>(File.ReadAllText(RecentIndex)) ?? []
        : [];

    private static string RecentImagePath(string path)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
        return Path.Combine(RecentFolder, Convert.ToHexString(key) + ".jpg");
    }

    private void RememberRecentProject(string path, string modelId, bool capture = false)
    {
        if (modelId != OnboardingRobot) return;
        try
        {
            path = Path.GetFullPath(path);
            Directory.CreateDirectory(RecentFolder);
            var visits = ReadRecentVisits().Where(item => !string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase));
            var recent = new[] { new RecentVisit(path, modelId, DateTime.UtcNow) }.Concat(visits).Take(12);
            WriteRecentFile(RecentIndex, stream => JsonSerializer.Serialize(stream, recent));
            if (capture && activeWorkspace is Workspace.World or Workspace.Robot or Workspace.Simulation
                && Overview.Source is BitmapSource { PixelWidth: > 32 } bitmap)
            {
                double scale = Math.Min(1, 488.0 / bitmap.PixelWidth);
                var preview = new TransformedBitmap(bitmap, new System.Windows.Media.ScaleTransform(scale, scale));
                var encoder = new JpegBitmapEncoder { QualityLevel = 84 };
                encoder.Frames.Add(BitmapFrame.Create(preview));
                WriteRecentFile(RecentImagePath(path), encoder.Save);
            }
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            System.Diagnostics.Trace.TraceWarning("Recent project update failed: {0}", ex.Message);
        }
    }

    private static void WriteRecentFile(string file, Action<Stream> write)
    {
        var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = File.Create(temporary)) write(stream);
            File.Move(temporary, file, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private void RefreshRecentProjects()
    {
        try
        {
            var cards = ReadRecentVisits().Where(item => item.ModelId == OnboardingRobot)
                .Select(item =>
                {
                    bool exists = File.Exists(item.Path);
                    var preview = exists ? ReadRecentImage(RecentImagePath(item.Path)) : null;
                    string caption = !exists ? "File missing" : $"Tello · {item.SeenUtc.ToLocalTime():MMM d, yyyy}";
                    if (exists && preview is null) caption += " · No saved preview";
                    return new RecentCard(item.Path, Path.GetFileNameWithoutExtension(Path.GetFileNameWithoutExtension(item.Path)),
                        caption, preview);
                }).ToArray();
            WelcomeRecents.ItemsSource = cards;
            RecentEmpty.Text = "Opened and saved projects appear here.";
            RecentEmpty.Visibility = cards.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) when (IsProjectError(ex) || ex is JsonException)
        {
            WelcomeRecents.ItemsSource = null;
            RecentEmpty.Text = "Recent projects could not be read. You can still open a project.";
            RecentEmpty.Visibility = Visibility.Visible;
        }
    }

    private static BitmapSource? ReadRecentImage(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var stream = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            return FrameRecentThumbnail(bitmap);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            return null;
        }
    }

    private static BitmapSource FrameRecentThumbnail(BitmapSource bitmap)
    {
        // Reframe the saved observer image around its aim point.
        int width = Math.Max(1, (int)(bitmap.PixelWidth * .58));
        int height = Math.Max(1, Math.Min(bitmap.PixelHeight, width * 9 / 16));
        int top = (bitmap.PixelHeight - height) * 5 / 8;
        var crop = new CroppedBitmap(bitmap, new Int32Rect((bitmap.PixelWidth - width) / 2, top, width, height));
        var rgb = new FormatConvertedBitmap(crop, System.Windows.Media.PixelFormats.Bgr24, null, 0);
        int stride = width * 3;
        var pixels = new byte[stride * height];
        rgb.CopyPixels(pixels, stride, 0);
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = ThumbnailCurve[pixels[i]];
        var image = BitmapSource.Create(width, height, 96, 96, rgb.Format, null, pixels, stride);
        image.Freeze();
        return image;
    }

    private static readonly byte[] ThumbnailCurve = Enumerable.Range(0, 256)
        .Select(level => (byte)Math.Round(255 * Math.Pow(level / 255.0, .62))).ToArray();

    private void RecentCardHover(object sender, MouseEventArgs e)
    {
        var card = (Button)sender;
        if (card.Template.FindName("CardSurface", card) is not Grid surface ||
            card.Template.FindName("CardHover", card) is not Border hover) return;
        if (surface.RenderTransform is not TranslateTransform slide)
            surface.RenderTransform = slide = new TranslateTransform();
        int duration = card.IsMouseOver ? 150 : 120;
        StudioMotion.Move(slide, TranslateTransform.YProperty, card.IsMouseOver && StudioMotion.Enabled ? -3 : 0, duration);
        StudioMotion.Move(hover, OpacityProperty, card.IsMouseOver ? 1 : 0, duration);
    }

    private async void OpenRecentProject(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RecentCard card } || workspaceTransition || creatingOnboardingProject) return;
        if (flightBusy)
        {
            SetLauncherFeedback("Stop the flight or build before opening a project.");
            return;
        }
        if (!File.Exists(card.Path))
        {
            RefreshRecentProjects();
            SetLauncherFeedback("This project file is missing. Use Open project to locate it.");
            return;
        }
        if (await FinishEditing() && ConfirmChanges() && ConfirmProjectSettings()) LoadStudioProject(card.Path);
    }

    private void StaggerRecents()
    {
        if (!StudioMotion.Enabled || WelcomeRecents.Items.Count == 0) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (onboardingStep != OnboardingStep.Welcome || !WelcomeRecents.IsVisible) return;
            StudioMotion.StaggerCatalog(Enumerable.Range(0, WelcomeRecents.Items.Count)
                .Select(WelcomeRecents.ItemContainerGenerator.ContainerFromIndex).OfType<FrameworkElement>());
        }, DispatcherPriority.Loaded);
    }
}
