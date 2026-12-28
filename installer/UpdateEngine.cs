using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;

// Compiled into the existing online installer and used in place as its maintenance helper.
internal sealed class UpdateEngine
{
    internal const string Area = ".studio-update";
    internal const string Feed = "https://github.com/tahazarif10/ManeuverStudio/releases/download/updates/";
    const string Releases = "https://github.com/tahazarif10/ManeuverStudio/releases/download/";
    const int ManifestLimit = 8 * 1024 * 1024;
    internal readonly string Root, Work;
    readonly string publicKey;
    readonly Action<string> report;

    internal UpdateEngine(string root, string key, Action<string> report)
    {
        Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        Work = SafePath(Root, Area);
        publicKey = key;
        this.report = report;
    }

    static readonly Regex SemVer = new Regex(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z");
    internal static int Compare(string a, string b)
    {
        var x = ParseVersion(a);
        var y = ParseVersion(b);
        for (int i = 1; i <= 3; i++) {
            int c = Numeric(x.Groups[i].Value, y.Groups[i].Value);
            if (c != 0) return c;
        }
        var ap = x.Groups[4];
        var bp = y.Groups[4];
        if (!ap.Success || !bp.Success) return bp.Success.CompareTo(ap.Success);
        string[] aa = ap.Value.Split('.'), bb = bp.Value.Split('.');
        for (int i = 0; i < Math.Min(aa.Length, bb.Length); i++) {
            bool an = aa[i].All(char.IsDigit), bn = bb[i].All(char.IsDigit);
            int c = an && bn ? Numeric(aa[i], bb[i]) : an != bn ? bn.CompareTo(an) : String.CompareOrdinal(aa[i], bb[i]);
            if (c != 0) return c;
        }
        return aa.Length.CompareTo(bb.Length);
    }

    static Match ParseVersion(string version)
    {
        if (version == null || version.Length > 100) throw new InvalidDataException("Invalid release version.");
        var match = SemVer.Match(version);
        if (!match.Success || match.Groups[4].Value.Split('.').Any(p => p.Length > 1 && p[0] == '0' && p.All(char.IsDigit)))
            throw new InvalidDataException("Invalid release version.");
        return match;
    }

    static int Numeric(string a, string b) { return a.Length != b.Length ? a.Length.CompareTo(b.Length) : String.CompareOrdinal(a,b); }

    static string SafePath(string root, string relative)
    {
        var parts = relative.Replace('\\','/').Split('/');
        if (parts.Any(p => p.Length == 0 || p == "." || p == ".." ||
            p.EndsWith(".") || p.EndsWith(" ") || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            Regex.IsMatch(p, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("Unsafe update path.");
        var file = Path.Combine(root, Path.Combine(parts));
        for (var p = file; p != null; p = Path.GetDirectoryName(p)) {
            try {
                if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("An update path is a link: " + p);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return file;
    }

    static string Hash(Stream stream)
    {
        using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    static bool Matches(string path, long size, string hash)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != size) return false;
        using (var f = File.OpenRead(path)) return Hash(f) == hash;
    }

    static void CopyBounded(Stream src, Stream dest, long limit, Action<long> progress)
    {
        byte[] buffer = new byte[131072];
        long count = 0;
        int n;
        while ((n = src.Read(buffer, 0, buffer.Length)) != 0) {
            count += n;
            if (count > limit) throw new InvalidDataException("Download exceeds expected size.");
            dest.Write(buffer, 0, n);
            if (progress != null) progress(count);
        }
    }

    static void Download(string location, Stream dest, long limit, Action<long> progress)
    {
        Uri url = new Uri(location);
        for (int i = 0; i < 6; i++) {
            if (url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo.Length != 0 ||
                !new[] {"github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"}.Contains(url.Host))
                throw new IOException("Untrusted update download destination.");
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.AllowAutoRedirect = false;
            req.Timeout = req.ReadWriteTimeout = 30000;
            req.UserAgent = "ManeuverStudio-Setup";
            using (var response = (HttpWebResponse)req.GetResponse()) {
                if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400) {
                    url = new Uri(url, response.Headers["Location"]);
                    continue;
                }
                if (response.StatusCode != HttpStatusCode.OK) throw new IOException("Unexpected update response.");
                using (var body = response.GetResponseStream()) CopyBounded(body, dest, limit, progress);
                return;
            }
        }
        throw new IOException("Too many update redirects.");
    }

    byte[] Fetch(string name, int limit)
    {
        using (var output = new MemoryStream()) {
            Download(Feed + name, output, limit, null);
            return output.ToArray();
        }
    }

    internal XElement Latest()
    {
        return Verify(Fetch("win-x64.xml", ManifestLimit), Fetch("win-x64.sig", 1024));
    }

    internal XElement Verify(byte[] manifest, byte[] signature)
    {
        using (var rsa = new RSACryptoServiceProvider(3072)) {
            rsa.PersistKeyInCsp = false;
            rsa.FromXmlString(publicKey);
            if (rsa.KeySize < 3072 || !rsa.VerifyData(manifest, CryptoConfig.MapNameToOID("SHA256"), signature))
                throw new InvalidDataException("Update manifest signature verification failed.");
        }
        var data = XElement.Parse(Encoding.UTF8.GetString(manifest));
        var version = (string)data.Attribute("version");
        if (data.Name != "release" || (string)data.Attribute("protocol") != "1" ||
            (string)data.Attribute("platform") != "win-x64" || version == null || Compare(version, version) != 0)
            throw new InvalidDataException("Incompatible update manifest.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in data.Elements("package")) {
            string tag = (string)package.Attribute("tag"), name = (string)package.Attribute("name");
            string sha = (string)package.Attribute("sha");
            if (tag == null || !tag.StartsWith("v", StringComparison.Ordinal) || !SemVer.IsMatch(tag.Substring(1)) ||
                name == null || !Regex.IsMatch(name, @"\A[A-Za-z0-9_.-]+\.zip\z") ||
                !IsHash(sha) || (long)package.Attribute("size") <= 0 ||
                !package.Elements("file").Any())
                throw new InvalidDataException("Invalid update component.");
            foreach (var file in Files(package)) {
                if (file.Path.IndexOf('\\') >= 0 || !paths.Add(file.Path) || !IsHash(file.Hash) || file.Size < 0 ||
                    file.Path.Equals(Installation.Receipt, StringComparison.OrdinalIgnoreCase) ||
                    file.Path.Equals("StudioMaintenance.exe", StringComparison.OrdinalIgnoreCase) ||
                    file.Path.Equals(Installation.Uninstaller, StringComparison.OrdinalIgnoreCase) ||
                    file.Path.Split('/')[0].Equals(Area, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Invalid update file.");
                SafePath(Root, file.Path);
            }
        }
        if (!paths.Contains(Installation.Executable) || !paths.Contains("ManeuverStudio.dll"))
            throw new InvalidDataException("Incomplete update manifest.");
        return data;
    }

    static bool IsHash(string value) { return value != null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z"); }

    internal sealed class Entry
    {
        internal string Path, Name, Hash;
        internal long Size;
    }

    internal static IEnumerable<Entry> Files(XElement package)
    {
        foreach (string target in ((string)package.Attribute("targets")).Split('|'))
            foreach (var f in package.Elements("file")) {
                string name = (string)f.Attribute("path");
                yield return new Entry { Path = target == "." ? name : target + "/" + name,
                    Name = name, Hash = (string)f.Attribute("sha"), Size = (long)f.Attribute("size") };
            }
    }

    internal IEnumerable<XElement> Missing(XElement manifest)
    {
        return manifest.Elements("package").Where(p => Files(p).Any(f =>
            !Installation.IsUserData(f.Path) && !Matches(SafePath(Root, f.Path), f.Size, f.Hash)));
    }

    internal XElement Current()
    {
        Installation.Read(Root);
        return XElement.Load(SafePath(Root, Installation.Receipt));
    }

    internal string Version { get { return (string)Current().Attribute("version") ?? OnlineInstall.Version; } }

    void Publish(string destination, Action<Stream> write)
    {
        string temp = Path.Combine(Path.GetDirectoryName(destination), ".ms-" + Path.GetRandomFileName());
        Directory.CreateDirectory(Path.GetDirectoryName(destination));
        try {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                write(stream);
                stream.Flush(true);
            }
            if (File.Exists(destination)) File.Replace(temp,destination,null);
            else File.Move(temp,destination);
        }
        finally { File.Delete(temp); }
    }

    internal void Check(bool stage, string requested)
    {
        var current = Version;
        var bytes = Fetch("win-x64.xml", ManifestLimit);
        var signature = Fetch("win-x64.sig", 1024);
        var manifest = Verify(bytes, signature);
        string version = (string)manifest.Attribute("version");
        if (Compare(version,current) <= 0) { report("current"); return; }
        if (!stage && requested == null) {
            long size = Missing(manifest).Where(p => !ArchivePresent(p)).Sum(p => (long)p.Attribute("size"));
            var notes = (string)manifest.Element("notes") ?? "";
            report("available|" + version + "|" + size + "|" + Convert.ToBase64String(Encoding.UTF8.GetBytes(notes)));
            return;
        }
        if (version != requested) throw new IOException("The available version changed. Check for updates again.");
        using (OpenGate()) {
            foreach (var p in Missing(manifest)) DownloadAndStage(p);
            Publish(SafePath(Work,"manifest.sig"), stream => stream.Write(signature,0,signature.Length));
            Publish(SafePath(Work,"manifest.xml"), stream => stream.Write(bytes,0,bytes.Length));
        }
        report("staged");
    }

    string Archive(XElement p) { return SafePath(Work, "archives/" + (string)p.Attribute("sha") + ".zip"); }
    bool ArchivePresent(XElement p) { return Matches(Archive(p), (long)p.Attribute("size"), (string)p.Attribute("sha")); }

    void DownloadAndStage(XElement p)
    {
        string name = (string)p.Attribute("name");
        string path = Archive(p);
        if (!ArchivePresent(p)) {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = SafePath(Work, "archives/" + (string)p.Attribute("sha") + ".download");
            long size = (long)p.Attribute("size");
            var clock = Stopwatch.StartNew();
            using (var file = new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None))
                Download(Releases + (string)p.Attribute("tag") + "/" + name,file,size,n => {
                    if (clock.ElapsedMilliseconds < 200) return;
                    report("progress|" + name + "|" + (100*n/size));
                    clock.Restart();
                });
            if (!Matches(temp,size,(string)p.Attribute("sha"))) throw new InvalidDataException("Payload SHA-256 mismatch: " + name);
            if (File.Exists(path)) File.Replace(temp,path,null);
            else File.Move(temp,path);
        }
        ExtractVerified(p,path);
    }

    internal void ExtractVerified(XElement p, string path)
    {
        if (!Matches(path,(long)p.Attribute("size"),(string)p.Attribute("sha")))
            throw new InvalidDataException("Invalid update archive SHA-256.");
        using (var zip = ZipFileRead(path))
            foreach (var f in Files(p)) {
                if (Installation.IsUserData(f.Path) || Matches(SafePath(Root,f.Path),f.Size,f.Hash)) continue;
                string dest = SafePath(Work,"stage/" + f.Path);
                if (Matches(dest,f.Size,f.Hash)) continue;
                var entry = zip.GetEntry(f.Name);
                if (entry == null || entry.Length != f.Size) throw new InvalidDataException("Invalid ZIP entry: " + f.Name);
                Publish(dest, output => { using (var src = entry.Open()) CopyBounded(src,output,f.Size,null); });
                if (!Matches(dest,f.Size,f.Hash)) throw new InvalidDataException("Invalid extracted file: " + f.Name);
            }
    }

    static ZipArchive ZipFileRead(string path) { return new ZipArchive(File.OpenRead(path),ZipArchiveMode.Read); }

    FileStream OpenGate()
    {
        Directory.CreateDirectory(Work);
        return new FileStream(SafePath(Work,"staging.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
    }

    internal void Apply()
    {
        using (OpenGate()) {
            Recover();
            var manifest = Verify(File.ReadAllBytes(SafePath(Work,"manifest.xml")),File.ReadAllBytes(SafePath(Work,"manifest.sig")));
            ApplyManifest(manifest, Current());
        }
    }

    internal void ApplyManifest(XElement manifest, XElement current)
    {
        string version = (string)manifest.Attribute("version");
        if (Compare(version,(string)current.Attribute("version") ?? OnlineInstall.Version) <= 0)
            throw new IOException("That update is no longer newer than the installed release.");
        var declared = manifest.Elements("package").SelectMany(Files).Where(f => !Installation.IsUserData(f.Path)).ToArray();
        var owned = new HashSet<string>(current.Element("files").Elements("file").Select(f => f.Value.Replace('\\','/')),StringComparer.OrdinalIgnoreCase);
        foreach (var f in declared)
            if (File.Exists(SafePath(Root,f.Path)) && !owned.Contains(f.Path))
                throw new IOException("Update would claim an unowned file: " + f.Path);
        var changes = declared.Where(f => !Matches(SafePath(Root,f.Path),f.Size,f.Hash)).ToArray();
        foreach (var f in changes) {
            if (!Matches(SafePath(Work,"stage/" + f.Path),f.Size,f.Hash))
                throw new IOException("Staged update failed verification: " + f.Path);
        }
        // Keep the receipt and shortcut registration. Remove only files formerly claimed by a signed manifest.
        var keep = new HashSet<string>(declared.Select(f => f.Path),StringComparer.OrdinalIgnoreCase);
        var obsolete = current.Element("updateFiles") == null ? new string[0] :
            current.Element("updateFiles").Elements("file").Select(f => f.Value)
                .Where(p => !keep.Contains(p) && owned.Contains(p) && !Installation.IsUserData(p)).ToArray();
        current.SetAttributeValue("version",version);
        current.Element("files").ReplaceNodes(owned.Except(obsolete,StringComparer.OrdinalIgnoreCase)
            .Union(keep,StringComparer.OrdinalIgnoreCase).Select(p => new XElement("file",p.Replace('/','\\'))));
        current.SetElementValue("updateFiles",null);
        current.Add(new XElement("updateFiles", keep.Select(p => new XElement("file",p))));
        Transaction(changes.Select(f => f.Path).Concat(obsolete).Concat(new[]{Installation.Receipt}), path => {
            if (path == Installation.Receipt) Publish(SafePath(Root,path),s => current.Save(s));
            else if (keep.Contains(path)) ReplaceFrom(SafePath(Work,"stage/" + path),SafePath(Root,path));
            else File.Delete(SafePath(Root,path));
        }, () => {
            if (changes.Any(f => !Matches(SafePath(Root,f.Path),f.Size,f.Hash)))
                throw new InvalidDataException("Installed update failed final hash verification.");
        });
        foreach (var f in changes) TryDelete(SafePath(Work,"stage/" + f.Path));
        foreach (var p in manifest.Elements("package")) TryDelete(Archive(p));
    }

    static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    void ReplaceFrom(string src, string dst)
    {
        Publish(dst, output => { using (var input = File.OpenRead(src)) input.CopyTo(output); });
    }

    internal void Transaction(IEnumerable<string> paths, Action<string> replace, Action verify = null)
    {
        string journal = SafePath(Work,"pending.xml");
        if (File.Exists(journal)) throw new IOException("An update recovery is pending.");
        var entries = paths.Select(path => {
            var dest = SafePath(Root,path);
            bool exists = File.Exists(dest);
            if (exists) ReplaceFrom(dest,SafePath(Work,"backup/" + path));
            return new XElement("file",new XAttribute("path",path),new XAttribute("exists",exists));
        }).ToArray();
        Publish(journal, s => new XElement("transaction",entries).Save(s));
        try {
            foreach (var f in entries) replace((string)f.Attribute("path"));
            if (verify != null) verify();
            File.Delete(journal);
        }
        catch {
            Recover();
            throw;
        }
        foreach (var f in entries.Where(e => (bool)e.Attribute("exists")))
            TryDelete(SafePath(Work,"backup/" + (string)f.Attribute("path")));
    }

    internal void Recover()
    {
        string journal = SafePath(Work,"pending.xml");
        if (!File.Exists(journal)) return;
        foreach (var f in XElement.Load(journal).Elements("file").Reverse()) {
            string path = (string)f.Attribute("path");
            string dest = SafePath(Root,path);
            if ((bool)f.Attribute("exists")) {
                string backup = SafePath(Work,"backup/" + path);
                using (var source = File.OpenRead(backup))
                    if (Matches(dest,source.Length,Hash(source))) continue;
                ReplaceFrom(backup,dest);
            }
            else File.Delete(dest);
        }
        File.Delete(journal);
    }
}
