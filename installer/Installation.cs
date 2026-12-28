using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using Microsoft.Win32;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
internal sealed class Installation
{
    internal const string Product = "Maneuver Studio";
    internal const string Executable = "ManeuverStudio.exe";
    internal const string Uninstaller = "Uninstall.exe";
    internal const string Receipt = ".maneuver-install.xml";
    internal const string UninstallRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Prefix = "ManeuverStudio-";
    private static readonly string[] UserDirectories = { "projects", "missions", "scenarios", ".cache", "recordings" };
    internal readonly string Root;
    internal readonly string Id;
    private readonly string[] ownedFiles;
    private readonly List<string> shortcuts;

    private Installation(string root, string id, string[] ownedFiles, IEnumerable<string> shortcuts)
    {
        Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        Guid parsed;
        if (!Guid.TryParseExact(id, "N", out parsed))
            throw new InvalidDataException("Invalid installation ID.");
        Id = id;
        this.ownedFiles = ownedFiles;
        this.shortcuts = new List<string>(shortcuts);
    }

    internal static Mutex MaintenanceMutex(string root)
    {
        using (var sha = SHA256.Create()) {
            var bytes = Encoding.UTF8.GetBytes(Path.GetFullPath(root).TrimEnd('\\').ToUpperInvariant());
            var name = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            return new Mutex(false, @"Global\ManeuverStudio.Install." + name);
        }
    }

    internal static void EnableLongPaths()
    {
        AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
        AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
    }

    private string RegistryPath { get { return UninstallRoot + "\\" + Prefix + Id; } }

    internal static Installation Register(string staging, string installPath, bool desktop = true, string version = "0.1.0-preview")
    {
        var files = Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
            .Select(path => path.Substring(staging.Length + 1))
            .Where(relative => !IsUserData(relative) && !relative.Equals(Uninstaller, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var entry = new Installation(installPath, Guid.NewGuid().ToString("N"), files, new string[0]);
        try
        {
            if (desktop) entry.CreateShortcut(Environment.SpecialFolder.DesktopDirectory);
            entry.CreateShortcut(Environment.SpecialFolder.Programs);
            new XElement("installation", new XAttribute("id", entry.Id), new XAttribute("version", version),
                new XElement("files", files.Select(path => new XElement("file", path))),
                new XElement("shortcuts", entry.shortcuts.Select(path => new XElement("link", path))))
                .Save(Path.Combine(staging, Receipt));
            using (var key = Registry.CurrentUser.CreateSubKey(entry.RegistryPath))
            {
                var command = Quote(Path.Combine(entry.Root, Uninstaller));
                key.SetValue("DisplayName", Product);
                key.SetValue("DisplayVersion", version);
                key.SetValue("Publisher", Product);
                key.SetValue("DisplayIcon", Path.Combine(entry.Root, Executable));
                key.SetValue("InstallLocation", entry.Root);
                key.SetValue("UninstallString", command);
                key.SetValue("QuietUninstallString", command + " --quiet");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            return entry;
        }
        catch
        {
            entry.Abandon(staging);
            throw;
        }
    }

    internal void Abandon(string staging)
    {
        RemoveShortcuts();
        Registry.CurrentUser.DeleteSubKeyTree(RegistryPath, false);
        File.Delete(Path.Combine(staging, Receipt));
    }

    internal static Installation Read(string installPath)
    {
        var xml = XElement.Load(Path.Combine(installPath, Receipt));
        if (xml.Name != "installation")
            throw new InvalidDataException("Missing Maneuver Studio installation receipt.");
        var entry = new Installation(installPath, (string)xml.Attribute("id"),
            xml.Element("files").Elements("file").Select(node => node.Value).ToArray(),
            xml.Element("shortcuts").Elements("link").Select(node => node.Value));
        using (var key = Registry.CurrentUser.OpenSubKey(entry.RegistryPath))
        {
            if (key == null || !String.Equals(entry.Root, key.GetValue("InstallLocation") as string,
                                               StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The uninstall registration does not match this folder.");
        }
        return entry;
    }

    internal void RemoveFiles()
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var relative in ownedFiles)
        {
            if (IsUserData(relative) || relative.Equals(Receipt, StringComparison.OrdinalIgnoreCase) ||
                relative.Equals(Uninstaller, StringComparison.OrdinalIgnoreCase))
                continue;
            var file = OwnedPath(relative);
            if (File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                File.Delete(file);
            for (var folder = Path.GetDirectoryName(file); !String.Equals(folder, Root, StringComparison.OrdinalIgnoreCase);
                 folder = Path.GetDirectoryName(folder))
                directories.Add(folder);
        }
        foreach (var directory in directories.OrderByDescending(path => path.Length))
            RemoveEmptyDirectory(directory);

        RemoveUpdateCache();
        RemoveShortcuts();
        File.Delete(OwnedPath(Uninstaller));
        Registry.CurrentUser.DeleteSubKeyTree(RegistryPath, false);
        File.Delete(OwnedPath(Receipt));
        RemoveEmptyDirectory(Root);
    }

    private void RemoveUpdateCache()
    {
        string path = OwnedPath(".studio-update");
        if (!Directory.Exists(path)) return;
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.Count != 0) {
            var folder = pending.Pop();
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                return; // Leave linked paths untouched.
            foreach (var child in Directory.EnumerateDirectories(folder)) pending.Push(child);
        }
        Directory.Delete(path, true);
    }

    private string OwnedPath(string relative)
    {
        if (Path.IsPathRooted(relative))
            throw new InvalidDataException("The receipt contains a rooted file path.");
        var path = Path.GetFullPath(Path.Combine(Root, relative));
        if (!path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            IsUserData(path.Substring(Root.Length + 1)))
            throw new InvalidDataException("The receipt contains a path outside the installed files.");
        for (var parent = Path.GetDirectoryName(path); parent != null; parent = Path.GetDirectoryName(parent))
            if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("An installation folder is a link. Uninstall stopped to protect its target.");
        return path;
    }

    internal static bool IsUserData(string relative)
    {
        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return UserDirectories.Contains(first, StringComparer.OrdinalIgnoreCase);
    }

    private static void RemoveEmptyDirectory(string directory)
    {
        if (Directory.Exists(directory) && (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0 &&
            !Directory.EnumerateFileSystemEntries(directory).Any())
            Directory.Delete(directory);
    }

    private void CreateShortcut(Environment.SpecialFolder specialFolder)
    {
        var directory = Environment.GetFolderPath(specialFolder);
        if (String.IsNullOrEmpty(directory))
            throw new IOException("A Windows shortcut folder could not be located.");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Product + ".lnk");
        if (File.Exists(path))
            path = Path.Combine(directory, Product + " (" + Id.Substring(0, 8) + ").lnk");
        if (File.Exists(path))
            throw new IOException("The shortcut name is already in use.");
        shortcuts.Add(path);
        WithShortcut(path, link =>
        {
            var executable = Path.Combine(Root, Executable);
            Set(link, "TargetPath", executable);
            Set(link, "WorkingDirectory", Root);
            Set(link, "IconLocation", executable + ",0");
            link.GetType().InvokeMember("Save", BindingFlags.InvokeMethod, null, link, null);
        });
    }

    private void RemoveShortcuts()
    {
        var allowed = new[] { Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                              Environment.GetFolderPath(Environment.SpecialFolder.Programs) };
        var target = Path.Combine(Root, Executable);
        foreach (var path in shortcuts)
        {
            var name = Path.GetFileName(path);
            if ((name != Product + ".lnk" && name != Product + " (" + Id.Substring(0, 8) + ").lnk") ||
                !allowed.Contains(Path.GetDirectoryName(path), StringComparer.OrdinalIgnoreCase) || !File.Exists(path))
                continue;
            string linked = null;
            WithShortcut(path, link => linked = (string)link.GetType().InvokeMember(
                "TargetPath", BindingFlags.GetProperty, null, link, null));
            if (String.Equals(linked, target, StringComparison.OrdinalIgnoreCase))
                File.Delete(path);
        }
    }

    private static void WithShortcut(string path, Action<object> action)
    {
        var shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
        try
        {
            var link = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
            try { action(link); }
            finally { Marshal.FinalReleaseComObject(link); }
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    private static void Set(object target, string property, string value)
    {
        target.GetType().InvokeMember(property, BindingFlags.SetProperty, null, target, new object[] { value });
    }

    internal static string Quote(string path) { return "\"" + path + "\""; }
}
