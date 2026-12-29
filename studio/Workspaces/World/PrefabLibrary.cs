using System.IO;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace ManeuverStudio;

internal sealed record PrefabEntry(Guid Id,string Name,string Hash)
{
    internal bool Matches(string query) => Name.Contains(query.Trim(),StringComparison.OrdinalIgnoreCase);
}

internal static class PrefabLibrary
{
    internal const string Category = "My Prefabs";
    internal const string Filter = "Maneuver Studio prefab (*.maneuverprefab)|*.maneuverprefab";
    internal static string Folder => Path.Combine(StudioWorkspace.StateDirectory,"world-prefabs");

    private static string FileFor(Guid id) => Path.Combine(Folder,id.ToString("N")+".maneuverprefab");

    internal static bool FileError(Exception ex) => ex is IOException or InvalidDataException or
        UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException or
        InvalidOperationException or OverflowException or FormatException or System.Runtime.InteropServices.COMException;

    private static PrefabEntry Inspect(Guid id)
    {
        var path = FileFor(id);
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Linked library files are unsupported.");
        var prefab = AssemblyPrefab.ReadArchive(path,out var hash,true);
        return new(id,prefab.Name,hash);
    }

    internal static (PrefabEntry[] Entries,int Invalid) Index()
    {
        Directory.CreateDirectory(Folder);
        if (File.GetAttributes(Folder).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("The prefab folder must be a local directory.");
        var entries = new List<PrefabEntry>();
        int invalid = 0;
        foreach (var path in Directory.EnumerateFiles(Folder,"*.maneuverprefab"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path),"N",out var id)) continue;
            try { entries.Add(Inspect(id)); }
            catch (Exception ex) when (FileError(ex)) { invalid++; }
        }
        return (entries.OrderBy(e=>e.Name,StringComparer.OrdinalIgnoreCase).ToArray(),invalid);
    }

    internal static AssemblyPrefab Read(PrefabEntry entry)
    {
        var prefab = AssemblyPrefab.ReadArchive(FileFor(entry.Id),out var hash);
        if (hash!=entry.Hash) throw new InvalidDataException("Prefab changed. Reopen My Prefabs.");
        return prefab;
    }

    internal static PrefabEntry Store(AssemblyPrefab prefab, PrefabEntry? previous=null)
    {
        var entries = Index().Entries;
        if (previous!=null && !entries.Contains(previous))
            throw new InvalidDataException("Prefab changed. Reopen My Prefabs.");
        var names = entries.Where(e=>e.Id!=previous?.Id).Select(e=>e.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var original = prefab.Name.Trim();
        if (original.Length is 0 or >128) throw new InvalidDataException("Enter a name of 1–128 characters.");
        var name = original;
        for (int i=2; names.Contains(name); i++)
        {
            var suffix = $" ({i})";
            name = original[..Math.Min(original.Length,128-suffix.Length)]+suffix;
        }
        var id = previous?.Id ?? Guid.NewGuid();
        (prefab with { Name=name }).Save(FileFor(id),overwrite:previous!=null);
        return Inspect(id);
    }

    internal static void Delete(PrefabEntry entry)
    {
        if (Inspect(entry.Id)!=entry) throw new InvalidDataException("Prefab changed. Reopen My Prefabs.");
        File.Delete(FileFor(entry.Id));
    }

    private static string ThumbnailPath(string hash)
    {
        if (!DecalImage.ValidHash(hash)) throw new InvalidDataException("Invalid thumbnail key.");
        return Path.Combine(Folder,"thumbnails",hash+".png");
    }

    internal static BitmapSource? CachedThumbnail(string hash)
    {
        var path = ThumbnailPath(hash);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length <= 1024*1024)
            {
                using var input = File.OpenRead(path);
                var frame = new PngBitmapDecoder(input,BitmapCreateOptions.None,BitmapCacheOption.OnDemand).Frames[0];
                if (frame.PixelWidth>400 || frame.PixelHeight>300) return null;
                var bitmap = new WriteableBitmap(frame);
                bitmap.Freeze();
                return bitmap;
            }
        }
        catch (Exception ex) when (FileError(ex)) { /* Regenerate an unreadable cache entry. */ }
        return null;
    }

    internal static BitmapSource Thumbnail(string hash,Func<BitmapSource> render)
    {
        if (CachedThumbnail(hash) is {} cached) return cached;
        var path = ThumbnailPath(hash);
        var directory = Path.GetDirectoryName(path)!;
        var bitmap = render();
        try
        {
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory,Guid.NewGuid().ToString("N")+".tmp");
            try
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using (var output = File.Create(temp)) encoder.Save(output);
                File.Move(temp,path,true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (FileError(ex)) { /* Keep the rendered thumbnail in memory. */ }
        return bitmap;
    }
}
