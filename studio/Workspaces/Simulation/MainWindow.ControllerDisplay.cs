using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ManeuverStudio;

public partial class MainWindow
{
    private ControllerDisplayFeed? controllerDisplay;

    private sealed class ControllerDisplayFeed : IDisposable
    {
        private const int Control = 144, Header = 16, KeyCapacity = 32;
        private const int MaxPixels = 3840 * 2160, SlotSize = Header + MaxPixels * 3;
        private readonly MainWindow window;
        private readonly MemoryMappedFile mapping;
        private readonly MemoryMappedViewAccessor view;
        private readonly EventWaitHandle keyReady, stopped;
        private WriteableBitmap? bitmap, spare;
        private int sequence;
        private bool showing;
        internal bool IsShowing => showing;

        internal ControllerDisplayFeed(MainWindow owner, ProcessStartInfo start)
        {
            window = owner;
            string name = "ManeuverStudio-ControllerDisplay-" + Guid.NewGuid().ToString("N");
            mapping = MemoryMappedFile.CreateNew(name, Control + 3L * SlotSize);
            view = mapping.CreateViewAccessor();
            keyReady = new(false, EventResetMode.AutoReset, name + "-key");
            stopped = new(false, EventResetMode.ManualReset, name + "-stop");
            start.Environment["MANEUVER_STUDIO_CONTROLLER_DISPLAY"] = name;
            window.controllerDisplay = this;
            window.Onboard.PreviewMouseLeftButtonDown += Focus;
            window.Onboard.PreviewKeyDown += KeyDown;
            window.Onboard.PreviewTextInput += TextInput;
            CompositionTarget.Rendering += Present;
        }

        internal bool Show()
        {
            if (!showing || bitmap is null) return false;
            if (window.Onboard.Source != bitmap) window.Onboard.Source = bitmap;
            if (window.CameraLabel.Text != "Controller display · click image for keyboard input")
                window.CameraLabel.Text = "Controller display · click image for keyboard input";
            if (window.FeedState.Text != "●  PROCESSED") window.FeedState.Text = "●  PROCESSED";
            return true;
        }

        private void Present(object? sender, EventArgs e)
        {
            if (window.suspendVisualFeed || window.WindowState == WindowState.Minimized || !window.Onboard.IsVisible) return;
            int slot = view.ReadInt32(0);
            if (slot is < 1 or > 3)
            {
                if (showing)
                {
                    showing = false;
                    window.FeedState.Text = "";
                    window.ShowSelectedCamera();
                }
                return;
            }
            int start = Control + (slot - 1) * SlotSize;
            if (view.ReadInt32(start) == sequence) return;
            view.Write(4, slot);
            Thread.MemoryBarrier();
            try
            {
                if (view.ReadInt32(0) != slot) return;
                int next = view.ReadInt32(start);
                int width = view.ReadInt32(start + 4);
                int height = view.ReadInt32(start + 8);
                int channels = view.ReadInt32(start + 12);
                if (next <= sequence || width < 1 || height < 1 || (long)width * height > MaxPixels ||
                    channels is not (1 or 3)) return;

                PixelFormat format = channels == 1 ? PixelFormats.Gray8 : PixelFormats.Bgr24;
                bool Matches(WriteableBitmap? image) =>
                    image is not null && image.PixelWidth == width && image.PixelHeight == height && image.Format == format;
                WriteableBitmap NewImage() => new(width, height, 96, 96, format, null);

                var target = Matches(bitmap) ? bitmap! : NewImage();
                var wait = new Duration(TimeSpan.Zero);
                if (!target.TryLock(wait))
                {
                    if (!Matches(spare)) spare = NewImage();
                    target = spare!;
                    if (!target.TryLock(wait)) return;
                }
                try
                {
                    int stride = width * channels;
                    IntPtr pixels = view.SafeMemoryMappedViewHandle.DangerousGetHandle() + start + Header;
                    target.WritePixels(new Int32Rect(0, 0, width, height), pixels, stride * height, stride);
                }
                finally { target.Unlock(); }
                if (target != bitmap)
                {
                    spare = Matches(bitmap) ? bitmap : null;
                    bitmap = target;
                }
                sequence = next;
                showing = true;
            }
            finally { view.Write(4, 0); }
            Show();
        }

        private void Focus(object sender, MouseButtonEventArgs e)
        {
            if (showing) window.Onboard.Focus();
        }

        private void KeyDown(object sender, KeyEventArgs e)
        {
            int value = e.Key switch
            {
                Key.Escape => 27, Key.Return => 13, Key.Back => 8,
                Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.Delete
                    or Key.Insert or Key.PageUp or Key.PageDown or >= Key.F1 and <= Key.F24
                    => KeyInterop.VirtualKeyFromKey(e.Key) << 16,
                _ => -1,
            };
            if (value >= 0 && SendKey(value)) e.Handled = true;
        }

        private void TextInput(object sender, TextCompositionEventArgs e)
        {
            if (!showing) return;
            foreach (char character in e.Text)
                if (character is >= ' ' and <= '\u00ff' && SendKey(character)) e.Handled = true;
        }

        private bool SendKey(int value)
        {
            if (!showing || view.ReadInt32(0) == 0) return false;
            int head = view.ReadInt32(8);
            if (head - view.ReadInt32(12) >= KeyCapacity) return false;
            view.Write(16 + head % KeyCapacity * 4, value);
            Thread.MemoryBarrier();
            view.Write(8, head + 1);
            keyReady.Set();
            return true;
        }

        public void Dispose()
        {
            stopped.Set();
            CompositionTarget.Rendering -= Present;
            window.Onboard.PreviewMouseLeftButtonDown -= Focus;
            window.Onboard.PreviewKeyDown -= KeyDown;
            window.Onboard.PreviewTextInput -= TextInput;
            window.controllerDisplay = null;
            if (showing) window.ShowSelectedCamera();
            view.Dispose();
            mapping.Dispose();
            keyReady.Dispose();
            stopped.Dispose();
        }
    }
}
