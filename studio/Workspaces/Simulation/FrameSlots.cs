using System.IO.MemoryMappedFiles;

namespace ManeuverStudio;

// Dispatcher-owned. The unique mapping name is the session identity on the wire.
// Only the publication and reader-pin words are common to all three feeds.
internal sealed class FrameSlots : IDisposable
{
    private readonly MemoryMappedFile mapping;
    private readonly int control, stride;
    internal string Name { get; }
    internal MemoryMappedViewAccessor View { get; }
    internal bool Closed { get; private set; }

    internal FrameSlots(string feed, int control, int stride)
    {
        this.control = control;
        this.stride = stride;
        Name = $"ManeuverStudio-{feed}-{Guid.NewGuid():N}";
        mapping = MemoryMappedFile.CreateNew(Name, control + 3L * stride);
        try { View = mapping.CreateViewAccessor(); }
        catch { mapping.Dispose(); throw; }
    }

    internal int Published => Closed ? 0 : View.ReadInt32(0);

    // Observer poses may interpolate the same sequence again. Pixel-only
    // consumers can skip an unchanged slot before taking the pin.
    internal bool TryPin(int slot, int? consumed, out int start)
    {
        start = 0;
        if (Closed || slot is < 1 or > 3) return false;
        start = control + (slot - 1) * stride;
        if (consumed.HasValue && View.ReadInt32(start) == consumed.Value) return false;
        View.Write(4, slot);
        Thread.MemoryBarrier();
        if (Published == slot) return true;
        Release();
        return false;
    }

    // CPU releases after WritePixels. GPU keeps the pin until its copy fence signals.
    internal void Release()
    {
        if (!Closed) View.Write(4, 0);
    }

    public void Dispose()
    {
        if (Closed) return;
        try { Release(); }
        finally
        {
            Closed = true;
            View.Dispose();
            mapping.Dispose();
        }
    }
}
