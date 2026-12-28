using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace ManeuverStudio;

// D3D9Ex can import the worker's WDDM texture on the same adapter.
// A private back buffer lets WPF composite independently of the worker.
internal sealed class ObserverGpuImage : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PresentParameters
    {
        public uint Width, Height, Format, Count, Multisample, Quality, Swap;
        public nint Window;
        public int Windowed, AutoDepth;
        public uint DepthFormat, Flags, Refresh, Interval;
    }

    [DllImport("d3d9.dll", ExactSpelling = true)]
    private static extern int Direct3DCreate9Ex(uint sdk, out nint api);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateDevice(nint api, uint adapter, uint type, nint window,
        uint flags, ref PresentParameters parameters, nint displayMode, out nint device);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTexture(nint device, uint w, uint h, uint levels, uint usage,
        uint format, uint pool, out nint texture, ref nint shared);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetSurface(nint texture, uint level, out nint surface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateRenderTarget(nint device, uint w, uint h, uint format,
        uint multisample, uint quality, int lockable, out nint surface, nint shared);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StretchRect(nint device, nint source, nint sourceRect, nint target, nint targetRect, uint filter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateQuery(nint device, uint type, out nint query);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Issue(nint query, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetData(nint query, nint data, uint size, uint flags);

    private static T Method<T>(nint obj, int index) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), index * IntPtr.Size));

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    private readonly nint device;
    private readonly nint fence;
    private readonly CreateTexture createTexture;
    private readonly StretchRect copySurface;
    private readonly Issue issue;
    private readonly GetData complete;
    private readonly (nint Handle, nint Surface)[] imported = new (nint, nint)[3];
    private sealed class BackBuffer
    {
        public readonly D3DImage Image = new();
        public nint Surface;
        public int Width, Height;
        public bool Bind = true;

        public BackBuffer() => Image.IsFrontBufferAvailableChanged += (_, _) => Bind = true;
    }

    private BackBuffer current = new();
    private BackBuffer? reserve;
    private int width, height;
    private bool inFlight;
    public D3DImage Image => current.Image;

    public ObserverGpuImage(nint hwnd)
    {
        Check(Direct3DCreate9Ex(32, out nint api));
        try
        {
            var present = new PresentParameters
            {
                Width = 1, Height = 1, Format = 22, Count = 1, Swap = 1,
                Window = hwnd, Windowed = 1
            };
            // FPU preserve, multithreaded, software vertex processing.
            Check(Method<CreateDevice>(api, 20)(api, 0, 1, hwnd, 0x26, ref present, 0, out device));
            try
            {
                createTexture = Method<CreateTexture>(device, 23);
                copySurface = Method<StretchRect>(device, 34);
                Check(Method<CreateQuery>(device, 118)(device, 8, out fence)); // D3DQUERYTYPE_EVENT
                issue = Method<Issue>(fence, 6);
                complete = Method<GetData>(fence, 7);
            }
            catch
            {
                if (fence != 0) Marshal.Release(fence);
                Marshal.Release(device);
                throw;
            }
        }
        finally
        {
            Marshal.Release(api);
        }
    }

    private nint OpenSurface(int w, int h, nint handle)
    {
        Check(createTexture(device, (uint)w, (uint)h, 1, 1, 22, 0, out nint texture, ref handle));
        try
        {
            Check(Method<GetSurface>(texture, 18)(texture, 0, out nint surface));
            return surface;
        }
        finally { Marshal.Release(texture); }
    }

    public bool CopyComplete()
    {
        if (!inFlight) return true;
        int status = complete(fence, 0, 0, 1); // Flush queued commands and poll without blocking.
        Check(status);
        inFlight = status != 0;
        return !inFlight;
    }

    public bool TryPresent(int slot, nint handle, int frameWidth, int frameHeight)
    {
        if (width != frameWidth || height != frameHeight)
        {
            ClearImports();
            width = frameWidth;
            height = frameHeight;
        }
        if (Draw(current, slot, handle)) return true;
        reserve ??= new BackBuffer();
        if (!Draw(reserve, slot, handle)) return false;
        (current, reserve) = (reserve, current);
        return true;
    }

    private bool Draw(BackBuffer buffer, int slot, nint handle)
    {
        var image = buffer.Image;
        if (!image.IsFrontBufferAvailable) return false;
        bool locked = image.TryLock(new Duration(TimeSpan.Zero));
        try
        {
            // D3DImage increments its lock count even on a timeout.
            if (!locked) return false;
            if (buffer.Width != width || buffer.Height != height || buffer.Surface == 0)
            {
                Check(Method<CreateRenderTarget>(device, 28)(device, (uint)width, (uint)height,
                    22, 0, 0, 0, out nint replacement, 0));
                try { image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, replacement); }
                catch { Marshal.Release(replacement); throw; }
                if (buffer.Surface != 0) Marshal.Release(buffer.Surface);
                buffer.Surface = replacement;
                buffer.Width = width;
                buffer.Height = height;
                buffer.Bind = false;
            }
            if (buffer.Bind)
            {
                image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, buffer.Surface);
                buffer.Bind = false;
            }
            ref var entry = ref imported[slot - 1];
            if (entry.Handle != handle)
            {
                nint surface = OpenSurface(width, height, handle);
                if (entry.Surface != 0) Marshal.Release(entry.Surface);
                entry = (handle, surface);
            }

            Check(copySurface(device, entry.Surface, 0, buffer.Surface, 0, 0));
            Check(issue(fence, 1)); // D3DISSUE_END. The worker must keep this source slot until it signals.
            inFlight = true;
            image.AddDirtyRect(new Int32Rect(0, 0, width, height));
            return true;
        }
        finally { image.Unlock(); }
    }

    private void ClearImports()
    {
        for (int i = 0; i < imported.Length; i++)
        {
            if (imported[i].Surface != 0) Marshal.Release(imported[i].Surface);
            imported[i] = default;
        }
    }

    private static void Release(BackBuffer buffer)
    {
        bool locked = buffer.Image.TryLock(new Duration(TimeSpan.FromMilliseconds(10)));
        try
        {
            if (locked) buffer.Image.SetBackBuffer(D3DResourceType.IDirect3DSurface9, 0);
        }
        finally { buffer.Image.Unlock(); }
        if (buffer.Surface != 0) Marshal.Release(buffer.Surface);
    }

    public void Dispose()
    {
        Release(current);
        if (reserve is not null) Release(reserve);
        ClearImports();
        Marshal.Release(fence);
        Marshal.Release(device);
    }
}
