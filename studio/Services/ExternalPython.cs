using System.Diagnostics;
using System.IO;
using System.Text;

namespace ManeuverStudio;

internal static class ExternalPython
{
    internal static string WorkerDirectory => Path.Combine(AppContext.BaseDirectory, "worker");
    private static string Settings => Path.Combine(StudioWorkspace.StateDirectory, "python-interpreter.txt");
    internal static string? Override => Environment.GetEnvironmentVariable("MANEUVER_STUDIO_PYTHON");
    internal static string? ActiveInterpreter { get; private set; }

    internal static string ReadSelection() => File.Exists(Settings) ? File.ReadAllText(Settings).Trim() : "";

    internal static void Select(string interpreter)
    {
        if (Override is null)
        {
            Directory.CreateDirectory(StudioWorkspace.StateDirectory);
            string temporary = Settings + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, interpreter);
                File.Move(temporary, Settings, overwrite: true);
            }
            finally { File.Delete(temporary); }
        }
        ActiveInterpreter = interpreter;
    }

    internal static async Task<int> RunAsync(string interpreter, IEnumerable<string> arguments,
        IProgress<string> progress, CancellationToken cancellation)
    {
        if (!Path.IsPathFullyQualified(interpreter) || !File.Exists(interpreter) ||
            !string.Equals(Path.GetFileName(interpreter), "python.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Select an existing python.exe using its full path.");
        var start = new ProcessStartInfo(interpreter)
        {
            WorkingDirectory = WorkerDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (string arg in new[] { "-B", "-u", "-E", "-X", "utf8",
                     Path.Combine(WorkerDirectory, "external_python.py") }.Concat(arguments))
            start.ArgumentList.Add(arg);
        cancellation.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("Python could not start.");
        async Task ReadAsync(StreamReader stream)
        {
            while (await stream.ReadLineAsync().ConfigureAwait(false) is { } line)
                progress.Report(line);
        }
        var stdout = ReadAsync(process.StandardOutput);
        var stderr = ReadAsync(process.StandardError);
        try { await process.WaitForExitAsync(cancellation); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
        finally { await Task.WhenAll(stdout, stderr); }
        return process.ExitCode;
    }
}
