using System.IO;
using System.IO.MemoryMappedFiles;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ManeuverStudio;

// Scene commands are acknowledged after consumption, so a single stable RGB slot suffices.
internal sealed class SceneFrameTransfer : IDisposable
{
    internal const int HeaderSize = 160, MaximumPreviewPixels = 2_500_000, MaximumObserverDimension = 8192;
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor view;
    private readonly byte[] pixels = new byte[MaximumPreviewPixels * 3];
    public string Name { get; } = "ManeuverStudio-Scene-" + Guid.NewGuid().ToString("N");

    public SceneFrameTransfer()
    {
        mapping = MemoryMappedFile.CreateNew(Name, HeaderSize + MaximumPreviewPixels * 3);
        try { view = mapping.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read); }
        catch { mapping.Dispose(); throw; }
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
