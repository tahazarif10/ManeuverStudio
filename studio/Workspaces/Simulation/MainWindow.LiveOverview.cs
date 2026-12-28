using System.Diagnostics;
using Quaternion = System.Windows.Media.Media3D.Quaternion;
using System.IO;
using System.Runtime.InteropServices;
using System.IO.MemoryMappedFiles;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ManeuverStudio;

public partial class MainWindow
{
    // Shared with LiveOverview.HEADER and the World preview worker.
    private const int HeaderSize = 160;
    private const int MaximumPreviewPixels = 2_500_000;
    private const int MaximumObserverDimension = 8192;
    private const int MaximumObserverPixels = 1_500_000;

    // Scene commands are acknowledged after consumption, so a single stable RGB slot suffices.
    private sealed class SceneFrameTransfer : IDisposable
    {
        private readonly MemoryMappedFile mapping;
        private readonly MemoryMappedViewAccessor view;
        private readonly byte[] pixels = new byte[MaximumPreviewPixels * 3];
        public string Name { get; } = "ManeuverStudio-Scene-" + Guid.NewGuid().ToString("N");

        public SceneFrameTransfer()
        {
            mapping = MemoryMappedFile.CreateNew(Name, HeaderSize + MaximumPreviewPixels * 3);
            view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        }

        public BitmapSource Read()
        {
            int width = view.ReadInt32(4), height = view.ReadInt32(8);
            if (width is < 64 or > MaximumObserverDimension || height is < 64 or > MaximumObserverDimension ||
                width * height > MaximumPreviewPixels)
                throw new InvalidDataException("Invalid scene frame dimensions.");
            view.ReadArray(HeaderSize, pixels, 0, width * height * 3);
            var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Rgb24, null, pixels, width * 3);
            bitmap.Freeze();
            return bitmap;
        }

        public void Dispose()
        {
            view.Dispose();
            mapping.Dispose();
        }
    }

    private sealed class LiveOverviewFeed : IDisposable
    {
        // Shared with LiveOverview. One slot is displayed, one published and
        // one writable. A stalled dispatcher never queues obsolete frames.
        private const int ControlSize = 24;
        private const int LiveHeaderSize = 168;
        private const int MaximumCpuFramePixels = 4096 * 1080;
        private const int SlotSize = LiveHeaderSize + MaximumCpuFramePixels * 4;
        private ObserverGpuImage? gpu;
        private readonly MainWindow window;
        private readonly MemoryMappedFile mapping;
        private readonly MemoryMappedViewAccessor view;
        private readonly string? profile = Environment.GetEnvironmentVariable("MANEUVER_VIEWPORT_WPF_PROFILE");
        private readonly List<(long Timestamp, double Assign, int Sequence, double Tick)> samples = [];
        // xyz, wxyz, four blade angles, four motor states, simulation seconds, QPC seconds.
        private readonly double[][] poses = [new double[17], new double[17], new double[17], new double[17]];
        private readonly double[] worldPose = new double[15];
        private readonly double[] presentedPose = new double[15];
        private LaboratoryView.Observer? presentedObserver;
        private int poseCount;
        private double displayedTime = -1;

        private bool SamplePose(int start, int sequence)
        {
            if (sequence != last)
            {
                var next = poses[^1];
                view.ReadArray(start + 4, next, 0, next.Length);
                if (poseCount > 0 && (next[15] <= poses[0][15] || next[16] - poses[0][16] > .2))
                {
                    poseCount = 0;
                    displayedTime = -1;
                }
                Array.Copy(poses, 0, poses, 1, poses.Length - 1);
                poses[0] = next;
                poseCount = Math.Min(poses.Length, poseCount + 1);
                last = sequence;
            }
            if (poseCount == 0) return false;

            // One batch plus jitter margin. Hold the newest sample on stalls.
            double now = (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;
            var latest = poses[0];
            double target = Math.Clamp(latest[15] + now - latest[16] - .030,
                                       poses[poseCount - 1][15], latest[15]);
            if (target <= displayedTime) return false;
            displayedTime = target;
            int i = 0;
            while (i + 1 < poseCount && poses[i + 1][15] > target) i++;
            var b = poses[i];
            var a = poses[Math.Min(i + 1, poseCount - 1)];
            double t = a == b ? 1 : (target - a[15]) / (b[15] - a[15]);
            Array.Copy(t < .5 ? a : b, worldPose, worldPose.Length);
            for (int k = 0; k < 3; k++)
                worldPose[k] = a[k] + t * (b[k] - a[k]);
            static Quaternion Rotation(double[] p) => new(p[4], p[5], p[6], p[3]);
            var q = Quaternion.Slerp(Rotation(a), Rotation(b), t, true);
            worldPose[3] = q.W;
            worldPose[4] = q.X;
            worldPose[5] = q.Y;
            worldPose[6] = q.Z;
            return true;
        }
        private readonly int stride;
        private readonly double[] pose = new double[14];
        private WriteableBitmap? bitmap;
        private WriteableBitmap? spare;
        private TimeSpan previousTick = TimeSpan.MinValue;
        private int last;
        private int gpuBusy, gpuLocked, frontUnavailable, ticks;
        private int previewMask = -1;

        public LiveOverviewFeed(MainWindow window)
        {
            this.window = window;
            Name = "ManeuverStudio-Overview-" + Guid.NewGuid().ToString("N");
            stride = window.UsesWorldScene ? LiveHeaderSize : SlotSize;
            mapping = MemoryMappedFile.CreateNew(Name, ControlSize + 3 * stride);
            view = mapping.CreateViewAccessor();
            window.StateChanged += UpdateWindowDemand;
            window.Onboard.IsVisibleChanged += UpdateOnboardDemand;
            UpdatePreviewDemand();
            CompositionTarget.Rendering += Present;
        }

        public string Name { get; }

        private void UpdateWindowDemand(object? sender, EventArgs e) => UpdatePreviewDemand();
        private void UpdateOnboardDemand(object sender, DependencyPropertyChangedEventArgs e) => UpdatePreviewDemand();

        private void UpdatePreviewDemand()
        {
            int mask = window.WantsCameraPreview ? window.SelectedCameraRole switch
            {
                "forward" => 2,
                "downward" => 1,
                _ => 3
            } : 3;
            if (mask == previewMask) return;
            view.Write(20, (byte)mask);
            previewMask = mask;
        }

        private void Present(object? sender, EventArgs e)
        {
            UpdatePreviewDemand();
            var tick = ((RenderingEventArgs)e).RenderingTime;
            if (tick == previousTick || window.suspendVisualFeed || window.WindowState == WindowState.Minimized ||
                !window.OverviewViewport.IsVisible) return;
            previousTick = tick;
            ticks++;
            // Windows Stopwatch and Python monotonic() share QPC. Supply a
            // phase reference even when this tick has no new frame yet.
            if (stride != LiveHeaderSize)
                view.Write(8, (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
            try
            {
                if (gpu is not null && !gpu.CopyComplete()) { gpuBusy++; return; }
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                DisableGpu(ex);
            }
            if (stride != LiveHeaderSize) view.Write(4, 0);
            int slot = view.ReadInt32(0);
            if (slot is < 1 or > 3) return;
            view.Write(4, slot);
            Thread.MemoryBarrier();
            bool retainSlot = false;
            try
            {
                if (slot != view.ReadInt32(0)) return;
                int start = ControlSize + (slot - 1) * stride;
                int sequence = view.ReadInt32(start);
                if (stride == LiveHeaderSize)
                {
                    if (window.roomObserver is not {} observer || !SamplePose(start, sequence)) return;
                    view.Write(4, 0);
                    bool changed = observer != presentedObserver || !worldPose.AsSpan().SequenceEqual(presentedPose);
                    if (changed)
                    {
                        worldPose.CopyTo(presentedPose, 0);
                        presentedObserver = observer;
                        observer.Present(worldPose);
                    }
                    bool following = window.overviewView.Follow;
                    if (changed || (following && window.followPoint != observer.Position) || window.observerTransitionStart.HasValue)
                        window.DrawObserver();
                    else if (following)
                        window.followTick = Environment.TickCount64;
                    return;
                }
                if (sequence == last) return;
                long started = Stopwatch.GetTimestamp();
                int width = view.ReadInt32(start + 4), height = view.ReadInt32(start + 8);
                nint handle = (nint)view.ReadInt64(start + HeaderSize);
                if (width is < 64 or > MaximumObserverDimension || height is < 64 or > MaximumObserverDimension ||
                    (handle == 0 && width * height > MaximumCpuFramePixels)) return;
                view.ReadArray(start + 12, pose, 0, pose.Length);
                float robotX = view.ReadSingle(start + 132), robotY = view.ReadSingle(start + 136);
                float gateX = view.ReadSingle(start + 140), gateY = view.ReadSingle(start + 144);
                var projection = new PlacementProjection(pose[..3], pose[3..6], pose[6..9], pose[9..12], pose[12], pose[13],
                    view.ReadSingle(start + 124), view.ReadSingle(start + 128),
                    robotX >= 0 ? [robotX, robotY] : null, gateX >= 0 ? [gateX, gateY] : null,
                    view.ReadInt32(start + 148), view.ReadSingle(start + 152), view.ReadSingle(start + 156));
                if (handle != 0)
                {
                    if (view.ReadInt32(16) != 0) return;
                    gpu ??= new ObserverGpuImage(new System.Windows.Interop.WindowInteropHelper(window).Handle);
                    if (!gpu.TryPresent(slot, handle, width, height))
                    {
                        if (gpu.Image.IsFrontBufferAvailable) gpuLocked++;
                        else frontUnavailable++;
                        return;
                    }
                    retainSlot = true;
                    if (!ReferenceEquals(window.Overview.Source, gpu.Image))
                    {
                        window.Overview.MaxWidth = window.Overview.MaxHeight = double.PositiveInfinity;
                        window.Overview.Source = gpu.Image;
                    }
                    window.CompleteWorkspaceFrameHandoff();
                }
                else if (!TryPresentBitmap(start, width, height)) return;

                last = sequence;
                window.UpdateViewportProjection(projection);
                if (profile is not null && samples.Count < 12000)
                    samples.Add((started, Stopwatch.GetElapsedTime(started).TotalMilliseconds, sequence, tick.TotalSeconds));
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
            {
                DisableGpu(ex);
            }
            finally
            {
                if (!retainSlot) view.Write(4, 0);
            }
        }

        private bool TryPresentBitmap(int start, int width, int height)
        {
            if (bitmap is null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
            {
                bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                spare = null;
            }
            // The entire view is mapped from offset zero and owned by this
            // dispatcher until Dispose. Copy once directly to WPF's back buffer.
            var pixels = view.SafeMemoryMappedViewHandle.DangerousGetHandle() + start + LiveHeaderSize;
            if (!bitmap.TryLock(new Duration(TimeSpan.Zero)))
            {
                spare ??= new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                if (!spare.TryLock(new Duration(TimeSpan.Zero))) return false;
                (bitmap, spare) = (spare, bitmap);
            }
            try
            {
                bitmap.WritePixels(new Int32Rect(0, 0, width, height), pixels, width * height * 4, width * 4);
            }
            finally
            {
                bitmap.Unlock();
            }
            if (!ReferenceEquals(window.Overview.Source, bitmap)) window.SetOverviewBitmap(bitmap);
            else window.CompleteWorkspaceFrameHandoff();
            return true;
        }

        private void DisableGpu(Exception error)
        {
            view.Write(16, 1);
            gpu?.Dispose();
            gpu = null;
            window.Output.AppendText($"Observer GPU viewport: {error.Message}{Environment.NewLine}");
        }

        public void Dispose()
        {
            window.StateChanged -= UpdateWindowDemand;
            window.Onboard.IsVisibleChanged -= UpdateOnboardDemand;
            CompositionTarget.Rendering -= Present;
            gpu?.Dispose();
            view.Dispose();
            mapping.Dispose();
            if (profile is null) return;
            try
            {
                File.WriteAllText(profile + ".ticks.txt",
                    $"ticks={ticks} fence={gpuBusy} image={gpuLocked} front={frontUnavailable}");
                File.WriteAllLines(profile + ".display.csv", samples.Select(x =>
                    FormattableString.Invariant($"{(double)x.Timestamp / Stopwatch.Frequency:F6},{x.Assign:F4},{x.Sequence},{x.Tick:F6}")));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                window.Output.AppendText($"Overview frame transfer: {ex.Message}{Environment.NewLine}");
            }
        }
    }
}
