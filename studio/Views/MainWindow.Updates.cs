using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Xml.Linq;

namespace ManeuverStudio;

public partial class MainWindow
{
    private static readonly string UpdatePreference = Path.Combine(StudioWorkspace.StateDirectory, "disable-update-check");
    private static readonly string UpdateHelper = Path.Combine(AppContext.BaseDirectory, "StudioMaintenance.exe");
    private CancellationTokenSource? updateRequest;
    private string? offeredUpdate;
    private bool restartForUpdate;

    private async void InitializeUpdates(object sender, RoutedEventArgs e)
    {
        Loaded -= InitializeUpdates;
        UpdateAutomatic.IsChecked = !File.Exists(UpdatePreference);
        var receipt = Path.Combine(AppContext.BaseDirectory, ".maneuver-install.xml");
        try
        {
            UpdateCurrent.Text = "Current version: " + (File.Exists(receipt)
                ? (string?)XElement.Load(receipt).Attribute("version") ?? "0.2.0-beta" : "development build");
            UpdateCheck.IsEnabled = File.Exists(UpdateHelper) && File.Exists(receipt);
            UpdateAutomatic.IsEnabled = UpdateCheck.IsEnabled;
            if (!UpdateCheck.IsEnabled) UpdateStatus.Text = "Updates require the updater-enabled Windows installer.";
            else if (UpdateAutomatic.IsChecked == true) await CheckUpdates();
        }
        catch (Exception ex) { UpdateStatus.Text = ex.Message; }
    }

    private async void CheckUpdatesClick(object sender, RoutedEventArgs e) => await CheckUpdates();

    private async Task CheckUpdates()
    {
        offeredUpdate = null;
        UpdateBadge.Visibility = ProjectUpdateBadge.Visibility = Visibility.Collapsed;
        UpdateDetails.Visibility = Visibility.Collapsed;
        await UpdateOperation("--check-update", null, line =>
        {
            var fields = line.Split('|');
            if (line == "current") UpdateStatus.Text = "You're up to date.";
            if (fields.Length != 4 || fields[0] != "available") return;
            offeredUpdate = fields[1];
            UpdateVersion.Text = $"Version {offeredUpdate} · {long.Parse(fields[2]) / 1_000_000.0:0.##} MB to download";
            UpdateNotes.Text = Encoding.UTF8.GetString(Convert.FromBase64String(fields[3]));
            UpdateStatus.Text = "";
            UpdateDetails.Visibility = Visibility.Visible;
            UpdateBadge.Visibility = ProjectUpdateBadge.Visibility = Visibility.Visible;
        });
    }

    private void SetAutomaticUpdates(object sender, RoutedEventArgs e)
    {
        try
        {
            if (UpdateAutomatic.IsChecked == true) File.Delete(UpdatePreference);
            else
            {
                Directory.CreateDirectory(StudioWorkspace.StateDirectory);
                File.WriteAllText(UpdatePreference, "");
            }
        }
        catch (Exception ex) { UpdateStatus.Text = ex.Message; }
    }

    private async void OpenUpdates(object sender, RoutedEventArgs e)
    {
        if (UpdateWorkActive()) return;
        await SwitchWorkspace(Workspace.Projects);
        if (activeWorkspace != Workspace.Projects) return;
        ShowOnboardingStep(OnboardingStep.Welcome);
        if (!welcomeSettingsOpen) ToggleWelcomeSettings(sender,e);
        UpdatesSection.IsExpanded = true;
        UpdateCheck.Focus();
    }

    private async void DownloadUpdate(object sender, RoutedEventArgs e)
    {
        if (offeredUpdate is not { } version) return;
        bool staged = false;
        await UpdateOperation("--stage-update", version, line =>
        {
            if (line == "staged") staged = true;
            var fields = line.Split('|');
            if (fields.Length == 3 && fields[0] == "progress")
                UpdateStatus.Text = $"Downloading {fields[1]} · {fields[2]}%";
        });
        if (!staged) return;
        UpdateStatus.Text = "Update verified and ready to install.";
        if (UpdateWorkActive())
        {
            UpdateStatus.Text = "Update ready. Stop the active run before installing.";
            return;
        }
        if (MessageBox.Show(this, $"Install {version} and restart Maneuver Studio?", "Maneuver Studio Updates",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (UpdateWorkActive()) return;
        restartForUpdate = true;
        Close();
        restartForUpdate = false;
    }

    private bool UpdateWorkActive() => worker is { HasExited: false } ||
        pythonScript is { HasExited: false } || !ExecutionControls.IsEnabled;

    private static Process StartMaintenance(string command, string? argument, bool capture)
    {
        var info = new ProcessStartInfo(UpdateHelper)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = capture, RedirectStandardError = capture,
            WorkingDirectory = AppContext.BaseDirectory
        };
        info.ArgumentList.Add(command);
        if (argument is not null) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new IOException("Unable to start update maintenance.");
    }

    private async Task UpdateOperation(string command, string? argument, Action<string> handle)
    {
        if (updateRequest is not null) return;
        using var request = new CancellationTokenSource();
        updateRequest = request;
        UpdateCheck.IsEnabled = UpdateInstall.IsEnabled = false;
        UpdateCancel.Visibility = Visibility.Visible;
        UpdateStatus.Text = command == "--check-update" ? "Checking for updates…" : "Preparing the update…";
        try
        {
            using var helper = StartMaintenance(command,argument,true);
            var errors = helper.StandardError.ReadToEndAsync();
            using var cancel = request.Token.Register(() =>
            {
                try { if (!helper.HasExited) helper.Kill(); }
                catch (InvalidOperationException) { }
            });
            while (await helper.StandardOutput.ReadLineAsync() is { } line)
                if (!request.IsCancellationRequested) handle(line);
            await helper.WaitForExitAsync();
            if (request.IsCancellationRequested) UpdateStatus.Text = "Update canceled. You can retry.";
            else if (helper.ExitCode != 0) UpdateStatus.Text = (await errors).Trim();
        }
        catch (Exception ex) { UpdateStatus.Text = ex.Message; }
        finally
        {
            updateRequest = null;
            UpdateCheck.IsEnabled = UpdateInstall.IsEnabled = true;
            UpdateCancel.Visibility = Visibility.Collapsed;
        }
    }

    private void CancelUpdate(object sender, RoutedEventArgs e) => updateRequest?.Cancel();

    private void CompleteUpdateClose(object? sender, EventArgs e)
    {
        updateRequest?.Cancel();
        if (!restartForUpdate) return;
        try { using (StartMaintenance("--apply-update", Environment.ProcessId.ToString(), false)) { } }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Maneuver Studio update"); }
    }
}
