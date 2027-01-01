using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace ManeuverStudio;

internal static class LifecycleProbe
{
    internal static async Task RunOwner(string python)
    {
        var host = new SimulationSessionHost(false, () => { }, Console.Error.WriteLine);
        await host.RunAsync(new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-B", "-u", "-c",
                "import os,time,json; print(json.dumps(dict(state='Running',pid=os.getpid()))); time.sleep(30)" }
        }, _ => Task.CompletedTask, () => { }, frame =>
        {
            Console.WriteLine(frame.GetProperty("pid").GetInt32());
            return Task.Delay(Timeout.Infinite);
        });
    }

    private static async Task VerifyOwnerExit(string python)
    {
        using var owner = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            ArgumentList = { typeof(LifecycleProbe).Assembly.Location, "--test-owner", python }
        })!;
        try
        {
            var line = await owner.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
            using var child = Process.GetProcessById(int.Parse(line!));
            if (child.HasExited) throw new Exception("Worker exited before owner");
            owner.Kill();
            await owner.WaitForExitAsync();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (!owner.HasExited) owner.Kill();
        }
    }

    internal static async Task Check(string python, string root)
    {
        const string frame = "print('{\"state\":\"Running\"}')";
        var lines = new List<string>();
        StreamWriter? input = null;
        int stops = 0, disconnected = 0;
        SimulationSessionHost New(bool sdk = false) => new(sdk, () =>
        {
            stops++;
            input!.WriteLine("{\"stop\":true}");
            input.Flush();
        }, lines.Add);

        Task<int> Run(SimulationSessionHost host, string code, bool cancel = false, bool stopOnFrame = false)
        {
            var start = new ProcessStartInfo(python)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardError = true, RedirectStandardOutput = true,
                ArgumentList = { "-B", "-u", "-c", "import sys,os,time\n" + code }
            };
            return host.RunAsync(start, writer =>
            {
                input = writer;
                if (cancel) { host.Stop(); host.Stop(); }
                return Task.CompletedTask;
            }, () => { disconnected++; input!.Close(); }, _ =>
            {
                if (stopOnFrame) { host.Stop(); host.Stop(); }
                return Task.CompletedTask;
            }).WaitAsync(TimeSpan.FromSeconds(10));
        }

        var normal = New();
        if (await Run(normal, frame) != 0 || !normal.Ready || !normal.HasExited || disconnected != 1)
            throw new Exception("Normal completion");
        normal.Stop();
        var cancelled = New();
        cancelled.Stop();
        if (await Run(cancelled, "sys.exit(1)") != 0 || disconnected != 1) throw new Exception("Pre-start stop");
        var starting = New();
        await Run(starting, "time.sleep(20)", cancel: true);
        if (!starting.StopRequested || starting.Ready || !starting.HasExited || disconnected != 2)
            throw new Exception("Startup cancellation");
        var sdk = New(true);
        if (await Run(sdk, frame + "\nassert input() == '{\"stop\":true}'", stopOnFrame: true) != 0 || stops != 1)
            throw new Exception("SDK graceful stop");
        var auto = New(true);
        await Run(auto, "input()\nprint('{\"controller_mode\":\"mission\"}')\ntime.sleep(20)", cancel: true);
        if (auto.UsesSdk || auto.Ready || stops != 2) throw new Exception("Mission selection during stop");
        if (await Run(New(), "print('setup failure',file=sys.stderr)\nsys.exit(12)") != 12 ||
            !lines.Contains("setup failure")) throw new Exception("Startup diagnostics");
        if (await Run(New(), frame + "\nos._exit(23)") != 23) throw new Exception("Worker crash");
        try { await Run(New(), "pass"); throw new Exception("Early EOF"); }
        catch (EndOfStreamException) { }
        var malformed = New();
        try { await Run(malformed, "print('[')\ntime.sleep(20)"); throw new Exception("Malformed output"); }
        catch (JsonException) { }
        if (!malformed.HasExited || disconnected != 8) throw new Exception("Fault cleanup");
        if (await Run(New(), frame + "\nos.close(1)\nassert sys.stdin.read() == ''") != 0)
            throw new Exception("EOF did not close command input");
        var replacement = New();
        if (await Run(replacement, frame) != 0 || !replacement.Ready || replacement.StopRequested)
            throw new Exception("Replacement session");
        sdk.Stop();
        if (stops != 2 || disconnected != 10) throw new Exception("Stale stop");
        await VerifyOwnerExit(python);
        var real = New();
        var result = await real.RunAsync(new ProcessStartInfo(python)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-B", "-u", "studio_worker.py", "--mission", "missions/landing.py", "--steps", "8" }
        }, writer => { input = writer; return Task.CompletedTask; }, () => input!.Close(), _ => Task.CompletedTask)
            .WaitAsync(TimeSpan.FromSeconds(30));
        if (result != 0 || !real.Ready) throw new Exception(string.Join(Environment.NewLine, lines));
        Console.WriteLine("Session lifecycle, owner termination and real worker checks passed.");
    }
}
