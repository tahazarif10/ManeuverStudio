using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace ManeuverStudio;

internal sealed class StudioWorkspace
{
    internal static readonly string StateDirectory =
        Environment.GetEnvironmentVariable("MANEUVER_STUDIO_DATA") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ManeuverStudio");
    internal static string UserBatteries => Path.Combine(StateDirectory, "components", "batteries");
    private static string Preference => Path.Combine(StateDirectory, "workspace.json");

    public StudioWorkspace(bool readPreference = true)
    {
        Root = readPreference && File.Exists(Preference)
            ? JsonSerializer.Deserialize<string>(File.ReadAllText(Preference))
                ?? throw new InvalidDataException("Workspace path is missing.")
            : Path.Combine(StateDirectory, "Workspace");
    }

    public string Root { get; private set; }
    private string Imports => Path.Combine(Root, "Imports");
    public string Recordings => Path.Combine(Root, "recordings");
    private static readonly string[] DataFolders = ["projects", "missions", "scenarios"];

    public void Select(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        Directory.CreateDirectory(path);
        Directory.CreateDirectory(StateDirectory);
        var staging = Path.Combine(StateDirectory, $"workspace-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(staging, JsonSerializer.Serialize(path));
            File.Move(staging, Preference, overwrite: true);
            Root = path;
        }
        finally
        {
            File.Delete(staging);
        }
    }

    public void CopyExamples(string installation)
    {
        foreach (var name in DataFolders)
        {
            var source = Path.Combine(installation, name);
            var destination = Path.Combine(Root, name);
            if (!Directory.Exists(source) || Directory.Exists(destination))
                continue;
            Directory.CreateDirectory(destination);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }
    }

    public string? LatestRecording()
    {
        var folders = new List<string> { Recordings };
        if (Directory.Exists(Imports))
            folders.AddRange(Directory.EnumerateDirectories(Imports)
                .Where(path => !Path.GetFileName(path).StartsWith('.'))
                .Select(path => Path.Combine(path, "recordings")));
        return folders.Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateDirectories(folder))
            .Select(folder => new FileInfo(Path.Combine(folder, "telemetry.jsonl")))
            .Where(file => file.Exists && file.Length > 0)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .Select(file => file.FullName)
            .FirstOrDefault();
    }

    public (string Folder, int Files) Import(string source)
    {
        source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source));
        var sources = DataFolders.Select(name => (Input: Path.Combine(source, name), Output: name)).ToList();
        sources.Add((Path.Combine(source, ".cache", "landings"), "recordings"));
        sources.Add((Path.Combine(source, "recordings"), "recordings"));
        var available = sources.Where(entry => Directory.Exists(entry.Input)).ToArray();
        var rootProjects = Directory.GetFiles(source, "*.maneuver.json");
        if (available.Length == 0 && rootProjects.Length == 0)
            throw new InvalidDataException("No projects, missions, scenarios, or recordings were found in this folder.");
        var imports = Path.GetFullPath(Imports);
        foreach (var entry in available)
        {
            var relative = Path.GetRelativePath(entry.Input, imports);
            if (!Path.IsPathRooted(relative) && relative != ".." &&
                !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                throw new InvalidDataException("Choose a workspace outside the folders being imported.");
        }

        Directory.CreateDirectory(imports);
        var id = Guid.NewGuid().ToString("N");
        var staging = Path.Combine(imports, $".{id}");
        var destination = Path.Combine(imports, $"{DateTime.Now:yyyyMMdd-HHmmss}-{id[..8]}");
        Directory.CreateDirectory(staging);
        try
        {
            var count = available.Sum(entry => CopyTree(entry.Input, Path.Combine(staging, entry.Output)));
            foreach (var file in rootProjects)
                count += CopyFile(file, Path.Combine(staging, Path.GetFileName(file)));
            if (count == 0)
                throw new InvalidDataException("The selected folders contain no files.");
            Directory.Move(staging, destination);
            return (destination, count);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static int CopyTree(string source, string destination)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Import does not follow linked folders: {source}");
        Directory.CreateDirectory(destination);
        var count = 0;
        foreach (var file in Directory.EnumerateFiles(source))
            count += CopyFile(file, Path.Combine(destination, Path.GetFileName(file)));
        return count + Directory.EnumerateDirectories(source)
            .Sum(folder => CopyTree(folder, Path.Combine(destination, Path.GetFileName(folder))));
    }

    private static int CopyFile(string file, string copy)
    {
        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"Import does not follow linked files: {file}");
        using var input = File.OpenRead(file);
        var isNew = !File.Exists(copy);
        if (isNew)
        {
            using (var output = new FileStream(copy, FileMode.CreateNew))
                input.CopyTo(output);
            input.Position = 0;
            File.SetLastWriteTimeUtc(copy, File.GetLastWriteTimeUtc(file));
        }
        using var verification = File.OpenRead(copy);
        if (!SHA256.HashData(input).AsSpan().SequenceEqual(SHA256.HashData(verification)))
            throw new IOException($"Could not verify the import of {file}.");
        return isNew ? 1 : 0;
    }
}
