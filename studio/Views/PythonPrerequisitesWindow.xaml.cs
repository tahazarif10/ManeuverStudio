using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace ManeuverStudio;

public partial class PythonPrerequisitesWindow : Window
{
    private CancellationTokenSource? operation;
    private readonly bool hasOverride = ExternalPython.Override is not null;

    public PythonPrerequisitesWindow(bool showSettings)
    {
        InitializeComponent();
        try { Interpreter.Text = ExternalPython.Override ?? ExternalPython.ReadSelection(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Status.Text = $"Could not read the saved interpreter. Select it again. {error.Message}";
        }
        if (hasOverride)
            SelectionHelp.Text = "MANEUVER_STUDIO_PYTHON is active. Edit or clear it and relaunch to change this selection.";
        SetBusy(false);
        Loaded += async (_, _) =>
        {
            if (!showSettings && !string.IsNullOrWhiteSpace(Interpreter.Text))
                await RunAsync(install: false);
        };
    }

    private void BrowsePython(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Python interpreter (python.exe)|python.exe", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true)
            Interpreter.Text = dialog.FileName;
    }

    private void OpenDownload(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo((string)((Button)sender).Tag) { UseShellExecute = true }); }
        catch (Win32Exception error) { Status.Text = $"Could not open your browser. {error.Message}"; }
    }

    private async void ValidateClick(object sender, RoutedEventArgs e) => await RunAsync(install: false);
    private async void SetupClick(object sender, RoutedEventArgs e) => await RunAsync(install: true);
    private void CancelClick(object sender, RoutedEventArgs e) => operation?.Cancel();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (operation is not null)
        {
            e.Cancel = true;
            operation.Cancel();
        }
        base.OnClosing(e);
    }

    private void SetBusy(bool busy)
    {
        Interpreter.IsReadOnly = busy || hasOverride;
        Browse.IsEnabled = SetupButton.IsEnabled = !busy && !hasOverride;
        ValidateButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        Activity.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RunAsync(bool install)
    {
        if (operation is not null || install && hasOverride)
            return;
        using var cancellation = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(install ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(30));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token, timeout.Token);
        operation = cancellation;
        SetBusy(true);
        Output.Clear();
        Status.Text = install ? "Setting up the virtual environment…" : "Checking the interpreter and packages…";
        var progress = new Progress<string>(line =>
        {
            Output.AppendText(line + Environment.NewLine);
            Output.ScrollToEnd();
        });
        string interpreter = Interpreter.Text.Trim();
        string? environment = null;
        bool succeeded = false;
        try
        {
            if (install)
            {
                var parent = Path.Combine(StudioWorkspace.StateDirectory, "python-environments");
                Directory.CreateDirectory(parent);
                environment = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            }
            int result = await ExternalPython.RunAsync(interpreter,
                environment is null ? ["--check"] : ["--setup", environment], progress, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (result == 0)
            {
                ExternalPython.Select(environment is null ? interpreter : Path.Combine(environment, "Scripts", "python.exe"));
                succeeded = true;
            }
            else if (result == 11)
                Status.Text = "Install or repair the Microsoft Visual C++ x64 Redistributable using the link above, then retry.";
            else
                Status.Text = "Python is unavailable or incompatible. Review the output, then select another interpreter or retry.";
        }
        catch (OperationCanceledException)
        {
            Status.Text = cancellation.IsCancellationRequested
                ? "Canceled. You can retry."
                : "The operation timed out. Review the output and retry.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            Status.Text = $"Could not use this interpreter. {error.Message}";
        }
        finally
        {
            if (!succeeded && environment is not null)
            {
                try { if (Directory.Exists(environment)) Directory.Delete(environment, recursive: true); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                { Output.AppendText($"Could not remove the incomplete environment at {environment}.{Environment.NewLine}"); }
            }
            operation = null;
            SetBusy(false);
        }
        if (succeeded)
            DialogResult = true;
    }
}
