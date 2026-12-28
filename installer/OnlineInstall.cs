using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using System.Xml.Linq;
using Microsoft.Win32;

internal sealed class OnlineInstall
{
    internal const string Version = "0.2.0-beta";
    const string Releases = "https://github.com/tahazarif10/ManeuverStudio/releases/download/";
    const string CrtHash = "7aca0477c32519e54d888102ecf02495c8c05f83d61858a73bf75958ddc29835";
    const string CrtUrl = "https://download.visualstudio.microsoft.com/download/pr/c5d455ba-0384-409f-a5c4-c8faba4b0205/" +
                          "7ACA0477C32519E54D888102ECF02495C8C05F83D61858A73BF75958DDC29835/VC_redist.x64.exe";
    internal int Downloaded { get; private set; }
    internal int Cached { get; private set; }
    internal int Reused { get; private set; }
    readonly string cache;
    readonly Action<string, int> report;
    readonly CancellationToken cancel;
    readonly XElement catalog;
    readonly byte[] buffer = new byte[131072];
    readonly Stopwatch clock = Stopwatch.StartNew();
    string label;
    long total, done, currentSize;

    internal OnlineInstall(string cache, Action<string,int> progress, CancellationToken token, XElement signed = null)
    {
        this.cache = cache;
        report = progress;
        cancel = token;
        if (signed != null) catalog = signed;
        else using (var stream = Resource("Catalog"))
        using (var gzip = new GZipStream(stream, CompressionMode.Decompress))
            catalog = XElement.Load(gzip);
        total = catalog.Elements("package").Sum(p => (long)p.Attribute("size"));
    }

    static Stream Resource(string name)
    {
        return Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
    }

    void Progress(long partial, bool force)
    {
        if (force || clock.ElapsedMilliseconds >= 150) {
            report(label, (int)Math.Min(100, 100 * (done + partial) / total));
            clock.Restart();
        }
    }

    string Transfer(Stream input, Stream output, bool hash, long limit, bool downloading)
    {
        using (var sha = hash ? SHA256.Create() : null) {
            long length = 0;
            int n;
            while ((n = input.Read(buffer, 0, buffer.Length)) > 0) {
                cancel.ThrowIfCancellationRequested();
                length += n;
                if (length > limit) throw new InvalidDataException("Payload exceeds its declared size.");
                if (output != null) output.Write(buffer, 0, n);
                if (sha != null) sha.TransformBlock(buffer, 0, n, buffer, 0);
                if (downloading) Progress(length, false);
            }
            if (length != limit) throw new InvalidDataException("Incomplete payload. Retry setup.");
            if (sha == null) return null;
            sha.TransformFinalBlock(new byte[0], 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }
    }

    void Download(Uri uri, string target, string hash, long size)
    {
        for (int hop = 0; hop < 6; ++hop) {
            if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !new[] {"github.com","release-assets.githubusercontent.com","objects.githubusercontent.com",
                        "download.visualstudio.microsoft.com"}.Contains(uri.Host, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException("Untrusted download destination.");
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.UserAgent = "ManeuverStudio-Setup/" + Version;
            request.AllowAutoRedirect = false;
            request.Timeout = request.ReadWriteTimeout = 30000;
            using (cancel.Register(request.Abort))
            using (var response = (HttpWebResponse)request.GetResponse()) {
                if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400) {
                    uri = new Uri(uri, response.Headers["Location"]);
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK) throw new IOException("Unexpected HTTP response.");
                using (var body = response.GetResponseStream())
                using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    if (Transfer(body, file, true, size, true) != hash)
                        throw new InvalidDataException("SHA-256 mismatch. Retry setup.");
                return;
            }
        }
        throw new IOException("Too many download redirects.");
    }

    static void CheckParents(string path)
    {
        for (var p = new DirectoryInfo(path); p != null; p = p.Parent)
            if (p.Exists && (p.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Choose a folder outside redirected links: " + p.FullName);
    }

    bool Matches(string path, long size, string hash)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != size || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            return false;
        using (var stream = info.OpenRead()) return Transfer(stream, null, true, size, false) == hash;
    }

    string Fetch(string url, string hash, long size, string suffix)
    {
        string path = Path.Combine(cache, hash + suffix);
        if (Matches(path, size, hash)) { Cached++; return path; }
        string tmp = path + ".partial";
        File.Delete(tmp);
        try {
            try { Download(new Uri(url), tmp, hash, size); }
            catch (WebException e) {
                cancel.ThrowIfCancellationRequested();
                throw new IOException("Could not download " + label + ". Check your connection and retry. " + e.Message, e);
            }
            Downloaded++;
            File.Delete(path);
            File.Move(tmp, path);
            return path;
        }
        finally { File.Delete(tmp); }
    }

    static bool HasCrt()
    {
        return new[] {"msvcp140.dll", "msvcp140_atomic_wait.dll", "vcruntime140_1.dll"}.All(name => {
            var path = Path.Combine(Environment.SystemDirectory, name);
            if (!File.Exists(path)) return false;
            var v = FileVersionInfo.GetVersionInfo(path);
            return v.FileMajorPart > 14 || (v.FileMajorPart == 14 && v.FileMinorPart >= 44);
        });
    }

    void EnsureCrt(List<string> used)
    {
        if (HasCrt()) return;
        label = "Microsoft Visual C++ runtime";
        const long size = 18863152;
        total += size;
        Progress(0, true);
        var exe = Fetch(CrtUrl, CrtHash, size, ".exe");
        used.Add(exe);
        cancel.ThrowIfCancellationRequested();
        using (var process = Process.Start(new ProcessStartInfo(exe, "/install /norestart") { UseShellExecute = true })) {
            process.WaitForExit(); // Microsoft owns the consent and cancel UI for its prerequisite.
            if (process.ExitCode == 1602) throw new OperationCanceledException();
            if (process.ExitCode == 3010) throw new IOException("Restart Windows, then retry setup.");
            if (process.ExitCode != 0 || !HasCrt()) throw new IOException("Microsoft runtime installation failed (" + process.ExitCode + ").");
        }
        done += size;
    }

    static IEnumerable<string> RegisteredRoots()
    {
        using (var key = Registry.CurrentUser.OpenSubKey(Installation.UninstallRoot)) {
            if (key == null) yield break;
            foreach (var name in key.GetSubKeyNames().Where(n => n.StartsWith("ManeuverStudio-", StringComparison.Ordinal))) {
                using (var sub = key.OpenSubKey(name)) {
                    var path = sub == null ? null : sub.GetValue("InstallLocation") as string;
                    if (sub != null &&
                        path != null && Path.IsPathRooted(path) && File.Exists(Path.Combine(path, Installation.Receipt)))
                        yield return path;
                }
            }
        }
    }

    bool UseInstalled(XElement package, string root, string stage)
    {
        foreach (var target in ((string)package.Attribute("targets")).Split('|')) {
            foreach (var f in package.Elements()) {
                cancel.ThrowIfCancellationRequested();
                var relative = Path.Combine(target, (string)f.Attribute("path"));
                var path = Path.Combine(root, relative);
                CheckParents(Path.GetDirectoryName(path));
                if (stage == null) {
                    if (Installation.IsUserData(relative.TrimStart('.', '\\', '/'))) continue;
                    if (!Matches(path, (long)f.Attribute("size"), (string)f.Attribute("sha"))) return false;
                } else {
                    var info = new FileInfo(path);
                    if (!info.Exists || info.Length != (long)f.Attribute("size") ||
                        (info.Attributes & FileAttributes.ReparsePoint) != 0) return false;
                    var dest = Path.Combine(stage, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    // Verify the exact bytes copied even if the previous install is being edited.
                    using (var input = File.OpenRead(path))
                    using (var output = File.Create(dest))
                        if (Transfer(input, output, true, (long)f.Attribute("size"), false) != (string)f.Attribute("sha"))
                            return false;
                }
            }
        }
        return true;
    }

    void Expand(XElement package, string archive, string stage)
    {
        using (var file = File.OpenRead(archive)) {
            if (Transfer(file, null, true, currentSize, false) != (string)package.Attribute("sha"))
                throw new InvalidDataException("Cached component failed SHA-256 verification.");
            file.Position = 0;
            using (var zip = new ZipArchive(file, ZipArchiveMode.Read)) {
                foreach (var target in ((string)package.Attribute("targets")).Split('|'))
                    foreach (var f in package.Elements()) {
                        cancel.ThrowIfCancellationRequested();
                        string name = (string)f.Attribute("path");
                        string path = Path.Combine(stage, target, name);
                        Directory.CreateDirectory(Path.GetDirectoryName(path));
                        using (var input = zip.GetEntry(name).Open())
                        using (var output = File.Create(path))
                            Transfer(input, output, false, (long)f.Attribute("size"), false);
                    }
            }
        }
    }

    internal void Run(string root, bool desktop)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var parent = Path.GetDirectoryName(root);
        if (String.IsNullOrEmpty(parent)) throw new IOException("Choose an installation folder below a drive root.");
        CheckParents(root);
        CheckParents(cache);
        Directory.CreateDirectory(cache);
        Directory.CreateDirectory(parent);
        using (var gate = new FileStream(Path.Combine(cache, "setup.lock"), FileMode.OpenOrCreate,
                                         FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose)) {
            var roots = RegisteredRoots().ToArray();
            if (roots.Contains(root, StringComparer.OrdinalIgnoreCase)) {
                label = "Verifying installed files";
                Progress(0, true);
                Installation.Read(root);
                if (File.Exists(Path.Combine(root, Installation.Uninstaller)) &&
                    catalog.Elements("package").All(p => UseInstalled(p, root, null))) return;
                throw new IOException("Installed files have changed. Choose a new folder or uninstall before retrying.");
            }
            // Reinstall into a folder left by uninstall only when it contains protected user directories.
            if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any(p =>
                !Directory.Exists(p) || !Installation.IsUserData(Path.GetFileName(p))))
                throw new IOException("Choose an empty installation folder. Existing files are protected.");
            string stage = Path.Combine(parent, ".ms-" + Path.GetRandomFileName());
            if (Directory.Exists(stage)) throw new IOException("Temporary folder collision. Retry setup.");
            Directory.CreateDirectory(stage);
            var used = new List<string>();
            try {
                EnsureCrt(used);
                foreach (var p in catalog.Elements("package")) {
                    cancel.ThrowIfCancellationRequested();
                    string name = (string)p.Attribute("name");
                    label = name;
                    currentSize = (long)p.Attribute("size");
                    Progress(0, true);
                    if (!roots.Any(source => UseInstalled(p, source, stage))) {
                        var archive = Fetch(Releases + ((string)p.Attribute("tag") ?? "v0.2.0-beta") + "/" + name, (string)p.Attribute("sha"), currentSize, ".zip");
                        used.Add(archive);
                        Expand(p, archive, stage);
                    } else { Reused++; }
                    done += currentSize;
                }
                using (var input = Resource("Uninstall"))
                using (var output = File.Create(Path.Combine(stage, Installation.Uninstaller))) input.CopyTo(output);
                if (Maintenance.PublicKey() != null)
                    File.Copy(Assembly.GetExecutingAssembly().Location, Path.Combine(stage, Maintenance.Executable));
                cancel.ThrowIfCancellationRequested();
                label = "Creating shortcuts and uninstall registration";
                Progress(0, true);
                var registration = Installation.Register(stage, root, desktop, (string)catalog.Attribute("version") ?? Version);
                var moved = new List<string>();
                var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                try {
                    if (!Directory.Exists(root)) Directory.Move(stage, root);
                    else {
                        foreach (var src in Directory.GetFiles(stage, "*", SearchOption.AllDirectories)) {
                            var relative = src.Substring(stage.Length + 1);
                            var dest = Path.Combine(root, relative);
                            CheckParents(Path.GetDirectoryName(dest));
                            if (Installation.IsUserData(relative) && File.Exists(dest)) continue;
                            var dir = Path.GetDirectoryName(dest);
                            for (var missing = dir; !Directory.Exists(missing); missing = Path.GetDirectoryName(missing))
                                created.Add(missing);
                            Directory.CreateDirectory(dir);
                            File.Move(src, dest);
                            moved.Add(dest);
                        }
                    }
                }
                catch {
                    foreach (var path in moved) File.Delete(path);
                    foreach (var dir in created.OrderByDescending(d => d.Length))
                        if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                    registration.Abandon(stage);
                    throw;
                }
                foreach (var path in used) File.Delete(path);
            }
            finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
        }
    }
}
