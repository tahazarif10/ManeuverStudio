using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media.Media3D;

namespace ManeuverStudio;

internal sealed record AssemblyPrefab(int Version, string Name, [property: JsonRequired] ProjectVector Origin,
    LabObject[] Objects, LabGroup[] Groups, WorldDecal[] Decals)
{
    private const int MetadataLimit = 4 << 20, ArchiveLimit = 128 << 20, ImageLimit = 32 << 20;
    private const int PixelLimit = 32 * 1024 * 1024;
    private static string Asset(string hash) => $"assets/decals/{hash}.png";

    internal static AssemblyPrefab Create(string name, Vector3D origin, LabObject[] items, LabGroup[] groups,
        WorldDecal[] decals, IEnumerable<Guid> selection, Guid? scope = null)
    {
        var ids = selection.ToHashSet();
        var level = new GroupLevel(groups,scope);
        if (!ids.All(level.Contains) || items.Count(o => ids.Contains(o.Id)) != ids.Count)
            throw new InvalidDataException("Invalid prefab selection.");
        var hierarchy = level.SelectedGroups(ids);
        foreach (var group in hierarchy) ids.UnionWith(group.ObjectIds);
        var objects = items.Where(o => ids.Contains(o.Id))
            .Select(o => LaboratoryView.CopyObject(o,default,false) with { Id = o.Id }).ToArray();
        var prefab = new AssemblyPrefab(1,name,origin.ToProject(),objects,hierarchy,
            decals.Where(d => d.Host is Guid id && ids.Contains(id)).ToArray());
        prefab.Validate();
        return prefab;
    }

    internal void Validate()
    {
        if (Version != 1 || string.IsNullOrWhiteSpace(Name) || Name.Length > 128 ||
            !double.IsFinite(Origin.LengthSquared) || Objects is not { Length: >0 and <=1024 } ||
            Groups is not { Length: <=1024 } || Decals is not { Length: <=1024 } ||
            Objects.Any(o => o?.Markers == null) || Objects.Sum(o => o.Markers.Length) > MarkerPatterns.Limit)
            throw new InvalidDataException("Invalid or unsupported prefab metadata.");
        LabGeometry.Require(Objects,StudioProject.LaboratoryWorld);
        LabGroup.Require(Groups,Objects,StudioProject.LaboratoryWorld);
        var hosts = Objects.ToDictionary(o => o.Id);
        var ids = new HashSet<Guid>();
        foreach (var d in Decals)
            if (d == null || !ids.Add(d.Id) || d.Host is not Guid id || !hosts.TryGetValue(id,out var host) || !d.Valid(host))
                throw new InvalidDataException("Invalid prefab decal or attachment.");
    }

    internal (LabObject[] Items, LabGroup[] Groups, WorldDecal[] Decals) Instantiate(
        Vector3D position, Vector3D rotation, LabGroup[] existing)
    {
        Validate();
        if (!double.IsFinite(position.LengthSquared + rotation.LengthSquared) || Decals.Any(d => d.Image?.Hash != d.Hash))
            throw new InvalidDataException("Invalid insertion pose or missing prefab image.");
        var delta = (Objects[0] with { Position = position.ToProject(), Rotation = rotation.ToProject() }).Frame;
        delta.TranslatePrepend(-Origin.ToVector());
        var items = Objects.Select(o => GroupMotion.Move(LaboratoryView.CopyObject(o,default,false),delta)).ToArray();
        var ids = Objects.Zip(items).ToDictionary(p => p.First.Id,p => p.Second.Id);
        var groups = GroupLevel.Remap(Groups,ids,existing,delta.ToWorldTransform().TransformPoint).ToArray();
        var decals = LaboratoryView.CopyDecals(Decals,ids).ToArray();
        return (items,groups,decals);
    }

    private static void CheckPath(string path)
    {
        if (!string.Equals(Path.GetExtension(path),".maneuverprefab",StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected a .maneuverprefab file.");
    }

    internal void Save(string path, bool overwrite=true)
    {
        CheckPath(path);
        Validate();
        var metadata = JsonSerializer.SerializeToUtf8Bytes(this,StudioProject.JsonOptions);
        var images = Decals.DistinctBy(d => d.Hash).Select(d => d.Image!).ToArray();
        if (metadata.Length > MetadataLimit || Decals.Any(d => d.Image?.Hash != d.Hash) ||
            images.Sum(i => (long)i.PngLength) + metadata.Length + 32 > ArchiveLimit ||
            images.Sum(i => (long)i.Pixels.PixelWidth*i.Pixels.PixelHeight) > PixelLimit)
            throw new InvalidDataException("Missing image or prefab exceeds storage limits.");
        var target = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            using (var output = new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                created = true;
                using (var zip = new ZipArchive(output,ZipArchiveMode.Create,true))
                {
                    using (var json = zip.CreateEntry("prefab.json").Open()) json.Write(metadata);
                    using (var digest = zip.CreateEntry("prefab.sha256").Open()) digest.Write(SHA256.HashData(metadata));
                    foreach (var image in images)
                    {
                        using var entry = zip.CreateEntry(Asset(image.Hash),CompressionLevel.NoCompression).Open();
                        image.WritePng(entry);
                    }
                }
                output.Flush(true);
            }
            File.Move(temp,target,overwrite);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }

    internal static AssemblyPrefab Load(string path)
    {
        var prefab=ReadArchive(path,out _);
        prefab.Validate();
        return prefab;
    }

    internal static AssemblyPrefab ReadArchive(string path, out string hashKey, bool metadataOnly=false)
    {
        CheckPath(path);
        using var input = File.OpenRead(path);
        if (input.Length > ArchiveLimit + MetadataLimit) throw new InvalidDataException("Prefab archive too large.");
        using var zip = new ZipArchive(input,ZipArchiveMode.Read);
        if (zip.Entries.Count > 1026) throw new InvalidDataException("Too many prefab entries.");
        var entries = new Dictionary<string,ZipArchiveEntry>(StringComparer.Ordinal);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (!entries.TryAdd(entry.FullName,entry) || entry.Length is <=0 or >ImageLimit ||
                (total += entry.Length) > ArchiveLimit)
                throw new InvalidDataException("Duplicate or oversized prefab entry.");
        }
        byte[] Read(string key,int limit)
        {
            if (!entries.Remove(key,out var entry) || entry.Length > limit)
                throw new InvalidDataException($"Missing or oversized prefab entry: {key}");
            var data = new byte[(int)entry.Length];
            using var stream = entry.Open();
            stream.ReadExactly(data);
            if (stream.ReadByte()!=-1) throw new InvalidDataException("Invalid prefab entry length.");
            return data;
        }

        var metadata = Read("prefab.json",MetadataLimit);
        var digest=SHA256.HashData(metadata);
        if (!digest.AsSpan().SequenceEqual(Read("prefab.sha256",32)))
            throw new InvalidDataException("Damaged prefab metadata.");
        hashKey=Convert.ToHexStringLower(digest);
        var prefab = JsonSerializer.Deserialize<AssemblyPrefab>(metadata,StudioProject.JsonOptions)
            ?? throw new InvalidDataException("Missing prefab metadata.");
        if (prefab.Version!=1 || string.IsNullOrWhiteSpace(prefab.Name) || prefab.Name.Length>128 ||
            prefab.Decals is not {Length: <=1024} || prefab.Decals.Any(d=>d==null || !DecalImage.ValidHash(d.Hash)))
            throw new InvalidDataException("Invalid prefab metadata.");
        // Accept only exact hash-derived names. Never extract archive paths.
        var hashes = prefab.Decals.Select(d => d.Hash).ToHashSet(StringComparer.Ordinal);
        if (entries.Count != hashes.Count || hashes.Any(hash => !entries.ContainsKey(Asset(hash))))
            throw new InvalidDataException("Missing or unexpected prefab archive entries.");
        if (metadataOnly) return prefab;
        var images = new Dictionary<string,DecalImage>();
        long pixels = 0;
        foreach (string hash in hashes)
        {
            var image = DecalImage.FromPng(Read(Asset(hash),ImageLimit),hash);
            if ((pixels += (long)image.Pixels.PixelWidth*image.Pixels.PixelHeight) > PixelLimit)
                throw new InvalidDataException("Prefab image pixel limit exceeded.");
            images.Add(hash,image);
        }
        return prefab with { Decals = prefab.Decals.Select(d => d with { Image = images[d.Hash] }).ToArray() };
    }
}

public partial class LaboratoryView
{
    internal AssemblyPrefab CreatePrefab(string name, Vector3D origin) =>
        AssemblyPrefab.Create(name,origin,Objects,Groups,Decals,selected,editingGroup);

    internal bool InsertPrefab(AssemblyPrefab prefab, Vector3D position, Vector3D rotation)
    {
        var instance = prefab.Instantiate(position,rotation,Groups);
        return Commit([..Objects,..instance.Items],instance.Items.Select(o => o.Id).ToArray(),
            "Prefab inserted",[..Decals,..instance.Decals],[..Groups,..instance.Groups]);
    }
}
