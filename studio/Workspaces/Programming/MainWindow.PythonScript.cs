using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace ManeuverStudio;

public partial class MainWindow
{
    private Process? pythonScript;
    private static string ManagedPythonPath(string root) => Path.Combine(root, ".runtime", "Python313", "python.exe");
    private string ManagedPython => ManagedPythonPath(project ?? AppContext.BaseDirectory);
    private static bool UseManagedScriptPython => true;
    private static string ScriptPythonSettings => Path.Combine(StudioWorkspace.StateDirectory, "script-python.txt");
    private static string? ScriptPythonSelection => File.Exists(ScriptPythonSettings)
        ? File.ReadAllText(ScriptPythonSettings).Trim() : null;

    private string ScriptInterpreter()
    {
        var path = UseManagedScriptPython ? ManagedPython :
            ScriptPythonSelection ?? CreateWorkerStart(project!).FileName;
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new IOException(UseManagedScriptPython
                ? $"Managed Python is missing at {path}. Run setup.ps1 from the repository root."
                : "Choose an existing Python interpreter in Execution settings.");
        return path;
    }

    private void UpdateScriptControls(bool sdk, bool standalone)
    {
        if (ScriptControls is null || CodeRun is null) return;
        ScriptControls.Visibility = sdk || standalone ? Visibility.Visible : Visibility.Collapsed;
        ScriptInterpreterChoices.Visibility = UseManagedScriptPython ? Visibility.Collapsed : Visibility.Visible;
        NativeOpenCvWindows.Visibility = sdk ? Visibility.Visible : Visibility.Collapsed;
        if (sdk || standalone)
            ScriptInterpreterLabel.Text = UseManagedScriptPython ? "Managed Python 3.13 · " + ManagedPython :
                ScriptPythonSelection ?? "Using simulator Python";
        CodeRun.Content = pythonScript is not null ? "■   Stop script" :
            standalone ? "▷   Run Python script" : "▷   Run in Simulation";
    }

    private void ChooseScriptInterpreter(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose a CPython interpreter",
            Filter = "Python interpreter (python.exe)|python.exe",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            Directory.CreateDirectory(StudioWorkspace.StateDirectory);
            File.WriteAllText(ScriptPythonSettings, dialog.FileName);
            UpdateExecutionControls();
        }
        catch (Exception ex) when (IsProjectError(ex)) { ReportProjectError(ex); }
    }

    private void ResetScriptInterpreter(object sender, RoutedEventArgs e)
    {
        try
        {
            File.Delete(ScriptPythonSettings);
            UpdateExecutionControls();
        }
        catch (Exception ex) when (IsProjectError(ex)) { ReportProjectError(ex); }
    }

    private async Task RunPythonScript()
    {
        var execution = ReadExecution();
        if (flightBusy || missionFile is null || !await FinishEditing() || flightBusy ||
            !ValidateSourceMode(execution) || !ConfirmControllerAction(execution, buildOnly: false) || !SaveSource()) return;
        try
        {
            var start = new ProcessStartInfo(ScriptInterpreter())
            {
                WorkingDirectory = Path.GetDirectoryName(missionFile)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            start.Environment["PYTHONIOENCODING"] = "utf-8";
            if (UseManagedScriptPython) start.ArgumentList.Add("-I");
            foreach (var arg in new[] { "-B", "-u", "-X", "utf8" }) start.ArgumentList.Add(arg);
            if (UseManagedScriptPython)
            {
                start.ArgumentList.Add(Path.Combine(project!, "simulation", "control", "managed_python.py"));
                start.ArgumentList.Add("script");
            }
            start.ArgumentList.Add(missionFile);

            missionOutputExpanded = true;
            DisplayMissionOutput(true, animate: false);
            Output.Text = $"Python · {start.FileName}{Environment.NewLine}";
            stopRequested = false;
            using var process = Process.Start(start) ?? throw new IOException("Python could not start.");
            pythonScript = process;
            CodeRun.Content = "■   Stop script";
            SetRunning(true);
            Status.Text = "Python script running";
            async Task CopyOutput(StreamReader stream)
            {
                var buffer = new char[2048];
                int count;
                while ((count = await stream.ReadAsync(buffer.AsMemory())) > 0)
                    Output.AppendText(new string(buffer, 0, count));
            }
            await Task.WhenAll(CopyOutput(process.StandardOutput), CopyOutput(process.StandardError), process.WaitForExitAsync());
            Status.Text = stopRequested ? "Python script stopped" :
                process.ExitCode == 0 ? "Python script finished" : $"Python exited with code {process.ExitCode} · see Output";
        }
        catch (Exception ex) when (ex is Win32Exception || IsProjectError(ex) || ex is InvalidOperationException)
        {
            ReportProjectError(ex);
        }
        finally
        {
            pythonScript = null;
            CodeRun.Content = "▷   Run Python script";
            SetRunning(false);
        }
    }

    private void StopPythonScript()
    {
        try
        {
            if (pythonScript is { HasExited: false } process) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception error) { ReportProjectError(error); }
    }
}
