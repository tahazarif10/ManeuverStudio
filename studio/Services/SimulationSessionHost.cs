using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ManeuverStudio;

// One run per instance. Calls and callbacks are serialized on the desktop dispatcher.
internal sealed class SimulationSessionHost(bool sdk, Action sendStop, Action<string> diagnostic)
{
    private Process? worker;
    private Task? shutdown;
    private bool used;

    internal bool HasExited => worker is null || worker.HasExited;
    internal bool Ready { get; private set; }
    internal bool UsesSdk { get; private set; } = sdk;
    internal bool StopRequested { get; private set; }

    internal void Stop()
    {
        if (StopRequested || (used && HasExited)) return;
        StopRequested = true;
        if (HasExited) return;
        if (UsesSdk) shutdown = StopSdkAsync(worker!);
        else Terminate();
    }

    private async Task StopSdkAsync(Process process)
    {
        sendStop();
        // Preserve the landing, video shutdown and controller cleanup window.
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(16));
        }
        catch (TimeoutException)
        {
            if (HasExited) return;
            diagnostic("The SDK worker exceeded its shutdown time limit.");
            Terminate();
        }
    }

    private void Terminate()
    {
        try
        {
            // The standalone worker's process-lifetime job owns its descendants.
            if (!HasExited) worker!.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception && HasExited)
        {
            // Exit raced the stop request.
        }
    }

    private async Task ReadDiagnosticsAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync() is { } line) diagnostic(line);
    }

    internal async Task<int> RunAsync(ProcessStartInfo start, Func<StreamWriter, Task> connect,
        Action disconnect, Func<JsonElement, Task> render)
    {
        if (used) throw new InvalidOperationException("Session already used.");
        used = true;
        if (StopRequested) return 0;

        using var job = WorkerJob.Create();
        using var process = Process.Start(start) ?? throw new IOException("Could not start simulation worker.");
        worker = process;
        Task diagnostics = Task.CompletedTask;
        Task commands = Task.CompletedTask;
        Exception? failure = null;
        try
        {
            WorkerJob.Attach(job, process);
            diagnostics = ReadDiagnosticsAsync(process.StandardError);
            commands = connect(process.StandardInput);
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                // An immediate stop can interrupt a partially written camera frame.
                if (StopRequested && !UsesSdk) break;
                using var packet = JsonDocument.Parse(line);
                var frame = packet.RootElement;
                if (frame.TryGetProperty("controller_mode", out var mode) && mode.GetString() == "mission")
                {
                    UsesSdk = false;
                    if (StopRequested) Terminate();
                    continue;
                }
                if (!frame.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String)
                    throw new InvalidDataException("Missing simulation worker state.");
                Ready = true;
                await render(frame);
            }
        }
        catch (Exception ex)
        {
            failure = ex;
            try { Terminate(); }
            catch (Win32Exception cleanup)
            {
                job.Dispose();
                diagnostic(cleanup.Message);
            }
            throw;
        }
        finally
        {
            try
            {
                // EOF closes the command side too. Drain stderr and retain the real exit code.
                disconnect();
                await Task.WhenAll(process.WaitForExitAsync(), commands, diagnostics, shutdown ?? Task.CompletedTask);
            }
            catch (Exception ex) when (failure != null)
            {
                diagnostic(ex.Message);
            }
            finally
            {
                worker = null;
            }
        }
        if (!Ready && !StopRequested && process.ExitCode == 0)
            throw new EndOfStreamException("Simulation worker exited before sending a state frame.");
        return process.ExitCode;
    }
}
