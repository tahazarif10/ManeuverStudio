using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;

namespace ManeuverStudio;

public partial class MainWindow
{
    // Optional real interop check. Run only when a local renderer is explicitly supplied.
    private void CheckGpuFeed(string python)
    {
        const string producer = """
            from collections import deque
            from contextlib import closing
            import sys
            from simulation.engine import Simulation
            from simulation.studio_worker import LiveOverview
            with closing(Simulation(robot_model_id="ryze_tello", preview_only=True)) as sim:
                with closing(LiveOverview(sim, sys.argv[1], (640,360), pending=deque(maxlen=1))):
                    sys.stdin.readline()
            """;
        using var frames = new FrameSlots("Overview", 24, 168 + 4096*1080*4);
        var view = frames.View;
        using var child = Process.Start(new ProcessStartInfo(python)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            ArgumentList = { "-B", "-u", "-c", producer, frames.Name }
        })!;
        try
        {
            var timer = Stopwatch.StartNew();
            bool gpu = false;
            using var image = new ObserverGpuImage(new System.Windows.Interop.WindowInteropHelper(this).EnsureHandle());
            while (!child.HasExited && timer.Elapsed < TimeSpan.FromSeconds(15))
            {
                Thread.Sleep(5);
                int slot = frames.Published;
                if (!frames.TryPin(slot, null, out int offset)) continue;
                try
                {
                    var handle = (nint)view.ReadInt64(offset + 160);
                    if (handle == 0)
                    {
                        Require(view.ReadInt32(offset + 4) == 640 && view.ReadInt32(offset + 8) == 360, "fallback shape");
                        Console.WriteLine(gpu ? "PASS GPU import, copy fence and CPU fallback" : "UNVERIFIED GPU import, CPU only");
                        return;
                    }
                    if (gpu) continue;
                    if (!image.TryPresent(slot, handle, view.ReadInt32(offset + 4), view.ReadInt32(offset + 8)))
                        continue;
                    while (!image.CopyComplete())
                    {
                        Require(timer.Elapsed < TimeSpan.FromSeconds(15), "GPU fence timeout");
                        Thread.Sleep(1);
                    }
                    Require(view.ReadInt32(4) == slot, "GPU slot released before fence");
                    gpu = true;
                    view.Write(16, 1);
                }
                finally { frames.Release(); }
            }
            throw new InvalidDataException("No completed observer transfer");
        }
        finally
        {
            if (!child.HasExited) child.StandardInput.Close();
            if (!child.WaitForExit(10000)) { child.Kill(); child.WaitForExit(); }
            Require(child.ExitCode == 0 && !IsVisible, "observer cleanup");
        }
    }

    private void CheckFrameFeeds()
    {
        static void Released(string name)
        {
            try { using var unexpected = MemoryMappedFile.OpenExisting(name); }
            catch (FileNotFoundException) { return; }
            throw new InvalidDataException("Frame mapping still open");
        }
        var scene = new SceneFrameTransfer();
        using (var writer = MemoryMappedFile.OpenExisting(scene.Name))
        using (var view = writer.CreateViewAccessor())
        {
            view.Write(4, 64);
            view.Write(8, 64);
            view.Write(160, (byte)91);
            var bytes = new byte[64*64*3];
            scene.Read().CopyPixels(bytes, 64*3, 0);
            Require(bytes[0] == 91, "scene RGB");
        }
        scene.Dispose();
        Released(scene.Name);

        using var map = new FrameSlots("Overview", 24, 168);
        map.View.Write(0, 2);
        map.View.Write(192, 7);
        Require(!map.TryPin(1, null, out _) && map.View.ReadInt32(4) == 0, "publication race");
        Require(!map.TryPin(2, 7, out _), "unchanged frame");
        Require(map.TryPin(2, null, out int start) && start == 192 && map.View.ReadInt32(4) == 2, "pose pin");
        map.Release();
        map.Dispose();
        Require(!map.TryPin(2, null, out _), "disposed mapping");
        Released(map.Name);

        worker = new SimulationSessionHost(true, () => { }, _ => { });
        var args = new ProcessStartInfo();
        using var feed = new ForwardFeed(this, args);
        Require(args.ArgumentList[0] == "--forward-map", "forward CLI");
        string tag = args.ArgumentList[1];
        using (var writer = MemoryMappedFile.OpenExisting(tag))
        using (var view = writer.CreateViewAccessor())
        {
            const int offset = 8 + 128 + 1280*720*4;
            view.Write(0, 2);
            view.Write(offset, 1);
            view.Write(offset + 4, .020);
            view.Write(offset + 128, (byte)37);
            feed.ReadPublished();
            var pixel = new byte[4];
            ((System.Windows.Media.Imaging.BitmapSource)Onboard.Source).CopyPixels(
                new System.Windows.Int32Rect(0,0,1,1), pixel, 4, 0);
            Require(pixel[0] == 37 && feed.Sequence == 1 && feed.Timestamp == .020, "forward pixels");
            view.Write(offset, 2);
            feed.ReadPublished();
            Require(feed.Sequence == 1 && view.ReadInt32(4) == 0, "duplicate timestamp");
            view.Write(offset + 4, .050);
            feed.ReadPublished();
            Require(feed.Sequence == 2 && feed.Timestamp == .050, "fresh frame");
            worker = new SimulationSessionHost(false, () => { }, _ => { });
            view.Write(offset, 3);
            view.Write(offset + 4, .080);
            feed.ReadPublished();
            Require(feed.Sequence == 2, "stale session");
        }
        using var replacement = new ForwardFeed(this, new ProcessStartInfo());
        feed.Dispose();
        feed.Dispose();
        Released(tag);
        Require(forwardFeed == replacement, "stale disposal");
        replacement.Dispose();
        using var overview = new LiveOverviewFeed(this);
        overview.Dispose();
        overview.Dispose();
        Released(overview.Name);
        var displayArgs = new ProcessStartInfo();
        using var display = new ControllerDisplayFeed(this, displayArgs);
        display.Dispose();
        display.Dispose();
        Released(displayArgs.Environment["MANEUVER_STUDIO_CONTROLLER_DISPLAY"]!);
        worker = null;
        if (Environment.GetEnvironmentVariable("MANEUVER_PROBE_GPU_PYTHON") is { Length: > 0 } python)
            CheckGpuFeed(python);
        Console.WriteLine("PASS frame layout, pixels, pinning, freshness, stale sessions and cleanup");
    }
}
