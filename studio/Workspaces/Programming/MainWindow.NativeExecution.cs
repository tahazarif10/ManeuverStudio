using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace ManeuverStudio;

public partial class MainWindow
{
    private Process? compilerProcess;
    private bool compilationStopped;
    private string? selectedCompiler;
    private StudioExecution? savedExecution;

    private StudioExecution? ReadExecution() => ExecutionModeChoice.SelectedItem switch
    {
        ComboBoxItem item when item == NativeExecutionOption =>
            new(StudioExecution.NativeCpp17, NativeCameraCheck.IsChecked == true),
        ComboBoxItem item when item == TelloSdkExecutionOption =>
            new(StudioExecution.TelloSdk, TelloVideoCheck.IsChecked == true),
        ComboBoxItem item when item == PythonScriptOption => new(StudioExecution.PythonScript),
        _ => null
    };

    private void DisplayExecution(StudioExecution? execution)
    {
        NativeCameraCheck.IsChecked = execution?.Mode == StudioExecution.NativeCpp17 && execution.ForwardCamera;
        TelloVideoCheck.IsChecked = execution?.Mode == StudioExecution.TelloSdk && execution.ForwardCamera;
        ExecutionModeChoice.SelectedIndex = execution?.Mode switch
        {
            StudioExecution.NativeCpp17 => 1,
            StudioExecution.TelloSdk => 2,
            StudioExecution.PythonScript => 3,
            _ => 0
        };
        UpdateExecutionControls();
    }

    private void ExecutionModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NativeExecutionControls is not null && PrimarySourceLanguage is not null && Editor is not null)
            UpdateExecutionControls();
    }

    private void UpdateExecutionControls()
    {
        bool native = ExecutionModeChoice.SelectedItem == NativeExecutionOption;
        bool sdk = ExecutionModeChoice.SelectedItem == TelloSdkExecutionOption ||
            (ExecutionModeChoice.SelectedIndex == 0 && robotModel?.ControllerInterfaces.Contains("tello_sdk") == true);
        UpdateTelloControls(sdk);
        UpdateScriptControls(sdk, ExecutionModeChoice.SelectedItem == PythonScriptOption);
        var nativeAvailable = robotModel?.ControllerInterfaces.Contains("native_sil1") == true;
        NativeExecutionOption.IsEnabled = nativeAvailable;
        NativeExecutionOption.Visibility = nativeAvailable ? Visibility.Visible : Visibility.Collapsed;
        OpenHoverExampleButton.Visibility = NativeExecutionOption.Visibility;
        NativeExecutionControls.Visibility = native ? Visibility.Visible : Visibility.Collapsed;
        if (CompilerStatusBadge is not null) CompilerStatusBadge.Visibility = NativeExecutionControls.Visibility;
        PrimarySourceLanguage.Text = native ? "C++17" : sdk ? "Python · Tello SDK" : "Python";
        AutomationProperties.SetName(Editor, native ? "Native C++ controller source" : "Python controller source");
        var compiler = FindNativeCompiler();
        NativeCompilerLabel.Text = compiler is null ? "GCC not found. Choose an installed g++.exe." : $"GCC · {compiler}";
        NativeCompilerLabel.ToolTip = NativeCompilerLabel.Text;
        if (CompilerStatus is not null && compiler is null) SetCompilerStatus("GCC required", "Editing");
    }

    private void SetCompilerStatus(string text, string ink = "Muted")
    {
        CompilerStatus.Text = text;
        CompilerStatus.SetResourceReference(ForegroundProperty, ink);
    }

    private string? FindNativeCompiler()
    {
        if (selectedCompiler is not null) return selectedCompiler;
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            var candidate = Path.Combine(directory.Trim().Trim('"'), "g++.exe");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }

        var drive = project is null ? null : Path.GetPathRoot(project);
        if (drive is null) return null;
        var local = Path.Combine(drive, "gcc", "bin", "g++.exe");
        return File.Exists(local) ? local : null;
    }

    private void ChooseNativeCompiler(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Choose installed GCC C++ compiler",
            Filter = "GCC C++ compiler (g++.exe)|g++.exe",
        };
        if (picker.ShowDialog(this) != true) return;
        if (!Path.GetFileName(picker.FileName).Equals("g++.exe", StringComparison.OrdinalIgnoreCase))
        {
            Status.Text = "Choose an installed g++.exe.";
            return;
        }
        selectedCompiler = picker.FileName;
        SetCompilerStatus("Ready to build");
        UpdateExecutionControls();
    }

    private void OpenNativeHoverExample(object sender, RoutedEventArgs e)
    {
        if (project is null || workspace is null || !ConfirmChanges()) return;
        try
        {
            var folder = Path.Combine(workspace.Root, "missions");
            Directory.CreateDirectory(folder);
            var copy = Path.Combine(folder, "native_sil_hover.cpp");
            if (!File.Exists(copy))
                File.Copy(Path.Combine(project, "examples", "native_sil_hover.cpp"), copy);
            if (ReadMission(copy))
                Status.Text = "Native hover example opened";
        }
        catch (Exception ex) when (IsProjectError(ex))
        {
            ReportProjectError(ex);
        }
    }

    private bool ValidateSourceMode(StudioExecution? execution)
    {
        try { ActiveRobot.RequireExecution(execution); }
        catch (InvalidDataException ex)
        {
            ReportProjectError(ex);
            return false;
        }
        if (missionFile is not null && (execution?.Mode == StudioExecution.NativeCpp17
                ? StudioExecution.IsCppSource(missionFile)
                : Path.GetExtension(missionFile).Equals(".py", StringComparison.OrdinalIgnoreCase)))
            return true;
        Status.Text = execution?.Mode == StudioExecution.NativeCpp17
            ? "Open a C++ controller source." : "Open a Python controller source.";
        return false;
    }

    private async void BuildNative(object sender, RoutedEventArgs e)
    {
        if (flightBusy || workspaceTransition) return;
        var execution = ReadExecution();
        if (execution?.Mode != StudioExecution.NativeCpp17 || !ValidateSourceMode(execution) ||
            !ConfirmControllerAction(execution, buildOnly: true) || !SaveSource()) return;
        await CompileNativeAsync();
    }

    private bool ConfirmControllerAction(StudioExecution? execution, bool buildOnly)
    {
        bool native = execution?.Mode == StudioExecution.NativeCpp17;
        var language = native ? "Native C++ (C++17)" : execution?.Mode == StudioExecution.TelloSdk
            ? "Python · Tello SDK (loopback simulator)" : execution?.Mode == StudioExecution.PythonScript
                ? "Standalone Python · no simulator connection" : "Python";
        var action = buildOnly ? "Build controller" : native ? "Build and run controller" : "Run controller";
        var projectLabel = projectFile ?? "Unsaved project";
        var saveNotice = Editor.Text == savedSource ? "" : "\n\nContinuing saves the current source edits.";
        return ConfirmRun(action, language, projectLabel, saveNotice, execution, buildOnly || native || execution?.Mode == StudioExecution.PythonScript);
    }

    private async Task<string?> CompileNativeAsync(bool forSimulation = false)
    {
        if (compilerProcess is not null || workspace is null || missionFile is null) return null;
        var compiler = FindNativeCompiler();
        if (compiler is null)
        {
            SetCompilerStatus("GCC required", "Editing");
            Status.Text = "Choose an installed g++.exe before building.";
            return null;
        }

        missionOutputExpanded = true;
        DisplayMissionOutput(show: true, animate: false);
        Output.Text = $"Building {Path.GetFileName(missionFile)} with {compiler}{Environment.NewLine}";
        SetCompilerStatus("Building…", "Editing");
        Status.Text = "Building native controller…";
        compilationStopped = false;
        SetRunning(true);
        string? executable = null;
        bool compilerFinished = false;
        try
        {
            // A unique attempt means even an interrupted compiler cannot leave
            // an older executable at the path this Run action will select.
            var projectKey = Path.GetFullPath(projectFile ?? missionFile).ToUpperInvariant();
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(projectKey)))[..20];
            var folder = Path.Combine(workspace.Root, ".cache", "native-builds", key, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            executable = Path.Combine(folder, "controller.exe");
            compilerFinished = true;
            var start = new ProcessStartInfo(compiler)
            {
                WorkingDirectory = folder,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var keyName in new[] { "TEMP", "TMP", "TMPDIR" })
                start.Environment[keyName] = folder;
            foreach (var argument in new[] { "-std=c++17", "-O2", "-Wall", "-Wextra", "-static", missionFile, "-o", executable })
                start.ArgumentList.Add(argument);

            using var process = Process.Start(start) ?? throw new IOException("Could not start GCC.");
            compilerFinished = false;
            compilerProcess = process;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                StopCompiler();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                SetCompilerStatus("Build timed out", "Error");
                Status.Text = "GCC build timed out";
                return null;
            }
            finally
            {
                foreach (var text in await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(5)))
                    Output.AppendText(text);
                compilerFinished = process.HasExited;
            }
            if (compilationStopped || process.ExitCode != 0 || !File.Exists(executable))
            {
                SetCompilerStatus(compilationStopped ? "Build stopped" : "Build failed", compilationStopped ? "Muted" : "Error");
                Status.Text = compilationStopped ? "Build stopped" : "Build failed · see compiler output";
                return null;
            }

            Output.AppendText($"Built {executable}{Environment.NewLine}");
            SetCompilerStatus("Build succeeded", "Accent");
            Status.Text = "Native controller built";
            if (forSimulation) compilerFinished = false;
            return executable;
        }
        catch (Exception ex) when (ex is Win32Exception or TimeoutException || IsProjectError(ex))
        {
            SetCompilerStatus("Build failed", "Error");
            ReportProjectError(ex);
            return null;
        }
        finally
        {
            compilerProcess = null;
            if (compilerFinished && executable is not null)
                await Task.Run(() => CompleteNativeBuild(executable));
            SetRunning(false);
        }
    }

    private static void CompleteNativeBuild(string executable)
    {
        const int retainedBuilds = 12;
        const string completionMarker = ".completed";
        var attempt = new FileInfo(executable).Directory!;
        var cache = attempt.Parent!.Parent!;
        static bool Linked(FileSystemInfo entry) => entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
        static bool ContainsLink(DirectoryInfo folder) => folder.EnumerateFileSystemInfos()
            .Any(entry => Linked(entry) || (entry is DirectoryInfo child && ContainsLink(child)));
        try
        {
            for (DirectoryInfo? directory = attempt; directory != null; directory = directory.Parent)
                if (Linked(directory)) return;
            // Only the owner marks an attempt after GCC and any simulation using it have exited.
            using (new FileStream(Path.Combine(attempt.FullName, completionMarker), FileMode.CreateNew)) { }
            var completed = cache.EnumerateDirectories()
                .Where(project => project.Name.Length == 20 && project.Name.All(Uri.IsHexDigit) && !Linked(project))
                .SelectMany(project => project.EnumerateDirectories())
                .Where(folder => Guid.TryParseExact(folder.Name, "N", out _) && !Linked(folder))
                .Select(folder => new FileInfo(Path.Combine(folder.FullName, completionMarker)))
                .Where(marker => marker.Exists && !Linked(marker))
                .OrderByDescending(marker => marker.LastWriteTimeUtc)
                .ThenBy(marker => marker.FullName, StringComparer.Ordinal);
            foreach (var marker in completed.Skip(retainedBuilds))
            {
                var folder = marker.Directory!;
                if (!Linked(folder.Parent!) && !Linked(folder) && !ContainsLink(folder))
                    folder.Delete(recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"Native build cache cleanup deferred: {ex.Message}");
        }
    }

    private void StopCompiler()
    {
        if (compilerProcess is not { } process) return;
        compilationStopped = true;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The compiler exited before the stop request was delivered.
        }
    }
}
