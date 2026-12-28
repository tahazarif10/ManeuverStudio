using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ManeuverStudio;

public partial class MainWindow
{
    private ForwardFeed? forwardFeed;

    // Layout shared with simulation/studio_forward.py. Never lock the producer:
    // briefly pin one published slot and skip a tick if WPF is still composing.
    private sealed class ForwardFeed : IDisposable
    {
        private const int Width = 1280, Height = 720, Header = 128;
        private const int Bytes = Width * Height * 4, SlotSize = Header + Bytes;
        private readonly MainWindow window;
        private readonly MemoryMappedFile mapping;
        private readonly MemoryMappedViewAccessor view;
        private WriteableBitmap image = CreateImage();
        private WriteableBitmap? spare;
        private bool? lastDemand;
        internal double Timestamp { get; private set; } = -1;
        internal int Sequence { get; private set; }

        private static WriteableBitmap CreateImage() => new(Width, Height, 96, 96, PixelFormats.Bgr32, null);

        internal ForwardFeed(MainWindow owner, ProcessStartInfo start)
        {
            window = owner;
            var name = "ManeuverStudio-Forward-" + Guid.NewGuid().ToString("N");
            mapping = MemoryMappedFile.CreateNew(name, 8 + 3 * SlotSize);
            view = mapping.CreateViewAccessor();
            start.ArgumentList.Add("--forward-map");
            start.ArgumentList.Add(name);
            owner.forwardFeed = this;
            owner.StateChanged += VisibilityChanged;
            owner.Onboard.IsVisibleChanged += OnboardVisibilityChanged;
            UpdateDemand();
            CompositionTarget.Rendering += Present;
        }

        private void VisibilityChanged(object? sender, EventArgs e) => UpdateDemand();
        private void OnboardVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateDemand();
        private bool UpdateDemand()
        {
            bool visible = window.WindowState != WindowState.Minimized && !window.suspendVisualFeed &&
                window.Onboard.IsVisible && window.SelectedCameraRole == "forward" && window.controllerDisplay?.IsShowing != true;
            // Reserved first-slot header word, outside the sequence and timestamp.
            if (lastDemand != visible)
            {
                view.Write(24, visible ? 0 : 1);
                lastDemand = visible;
            }
            return visible;
        }

        internal void Show()
        {
            if (Sequence == 0 || window.controllerDisplay?.IsShowing == true) return;
            if (window.Onboard.Source != image) window.Onboard.Source = image;
            if (window.FeedState.Text != "●  LIVE") window.FeedState.Text = "●  LIVE";
        }

        private void Present(object? sender, EventArgs e)
        {
            if (!UpdateDemand()) return;
            int slot = view.ReadInt32(0);
            if (slot is < 1 or > 3) return;
            int start = 8 + (slot - 1) * SlotSize;
            if (view.ReadInt32(start) == Sequence) return;
            view.Write(4, slot);
            Thread.MemoryBarrier();
            try
            {
                if (view.ReadInt32(0) != slot) return;
                int sequence = view.ReadInt32(start);
                double timestamp = view.ReadDouble(start + 4);
                if (sequence <= Sequence || timestamp <= Timestamp) return;
                var wait = new Duration(TimeSpan.Zero);
                if (!image.TryLock(wait))
                {
                    spare ??= CreateImage();
                    if (!spare.TryLock(wait)) return;
                    (image, spare) = (spare, image);
                }
                try
                {
                    var pixels = view.SafeMemoryMappedViewHandle.DangerousGetHandle() + start + Header;
                    image.WritePixels(new Int32Rect(0, 0, Width, Height), pixels, Bytes, Width * 4);
                }
                finally { image.Unlock(); }
                Sequence = sequence;
                Timestamp = timestamp;
            }
            finally { view.Write(4, 0); }
            Show();
        }

        public void Dispose()
        {
            CompositionTarget.Rendering -= Present;
            window.StateChanged -= VisibilityChanged;
            window.Onboard.IsVisibleChanged -= OnboardVisibilityChanged;
            window.forwardFeed = null;
            view.Dispose();
            mapping.Dispose();
        }
    }
}
