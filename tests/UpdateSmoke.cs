using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

internal static class UpdateSmoke
{
    static void Check(bool pass, string label)
    {
        if (!pass) throw new Exception(label);
        Console.WriteLine("PASS " + label);
    }

    static string Hash(string value)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
    }

    static XElement FileEntry(string path, string value)
    {
        return new XElement("file", new XAttribute("path",path), new XAttribute("size",value.Length), new XAttribute("sha",Hash(value)));
    }

    static XElement Package(params XElement[] files)
    {
        return new XElement("package",new XAttribute("name","release.zip"),new XAttribute("targets","."),
            new XAttribute("tag","v0.2.1-beta.10"),new XAttribute("sha",Hash("archive")),new XAttribute("size",7),files);
    }

    static void Write(string root, string path, string data)
    {
        path = Path.Combine(root,path);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path,data);
    }

    static void Main(string[] args)
    {
        Installation.EnableLongPaths();
        Check(UpdateEngine.Compare("0.2.1-beta.10","0.2.1-beta.2") > 0 &&
              UpdateEngine.Compare("0.2.1","0.2.1-rc.3") > 0 &&
              UpdateEngine.Compare("0.2.1+build","0.2.1") == 0 &&
              UpdateEngine.Compare("0.2.0","0.3.0-beta") < 0, "SemVer, beta and build metadata");
        var root = args[0];
        Write(root,"ManeuverStudio.exe","current");
        Write(root,"ManeuverStudio.dll","old");
        Write(root,"projects/personal.txt","project");
        Write(root,"recordings/personal.txt","recording");
        Write(root,"preferences.json","settings");
        var receipt = XElement.Parse("<installation version='0.2.0'><files><file>ManeuverStudio.exe</file><file>ManeuverStudio.dll</file></files><shortcuts><link>existing.lnk</link></shortcuts></installation>");
        Write(root,Installation.Receipt,receipt.ToString());
        var manifest = new XElement("release",new XAttribute("protocol","1"),new XAttribute("platform","win-x64"),
            new XAttribute("version","0.2.1-beta.10"),Package(FileEntry("ManeuverStudio.exe","current")),
            Package(FileEntry("ManeuverStudio.dll","new"),FileEntry("projects/personal.txt","replacement")));
        using (var rsa = new RSACryptoServiceProvider(3072)) {
            rsa.PersistKeyInCsp = false;
            var engine = new UpdateEngine(root,rsa.ToXmlString(false),Console.WriteLine);
            if (args.Length == 2) {
                var bundle = File.ReadAllBytes(args[1]);
                var signedBundle = rsa.SignData(bundle,CryptoConfig.MapNameToOID("SHA256"));
                var checkedBundle = engine.Verify(bundle,signedBundle);
                Check((string)checkedBundle.Attribute("version") == "0.2.1-beta","production verifier accepts signed full release catalog");
            }
            var signed = Encoding.UTF8.GetBytes(manifest.ToString());
            var signature = rsa.SignData(signed,CryptoConfig.MapNameToOID("SHA256"));
            manifest = engine.Verify(signed,signature);
            Check(engine.Missing(manifest).Count() == 1, "unchanged component reuse");
            signed[0] ^= 1;
            bool rejected = false;
            try { engine.Verify(signed,signature); } catch (InvalidDataException) { rejected = true; }
            Check(rejected,"tampered signature input rejected");
            rejected = false;
            Write(engine.Work,"stage/ManeuverStudio.dll","bad");
            try { engine.ApplyManifest(manifest,new XElement(receipt)); } catch (IOException) { rejected = true; }
            Check(rejected && File.ReadAllText(Path.Combine(root,"ManeuverStudio.dll")) == "old","corrupt staged payload rejected");
            var archive = Path.Combine(engine.Work,"component.zip");
            var component = Package(FileEntry("ManeuverStudio.dll","new"));
            using (var zip = new ZipArchive(File.Create(archive),ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("ManeuverStudio.dll").Open()))
                writer.Write("new");
            component.SetAttributeValue("size",new FileInfo(archive).Length);
            rejected = false;
            try { engine.ExtractVerified(component,archive); } catch (InvalidDataException) { rejected = true; }
            Check(rejected,"corrupt archive rejected before extraction");
            using (var sha = SHA256.Create())
            using (var file = File.OpenRead(archive))
                component.SetAttributeValue("sha",BitConverter.ToString(sha.ComputeHash(file)).Replace("-","").ToLowerInvariant());
            engine.ExtractVerified(component,archive);
            engine.ApplyManifest(manifest,new XElement(receipt));
            var installed = XElement.Load(Path.Combine(root,Installation.Receipt));
            Check((string)installed.Attribute("version") == "0.2.1-beta.10" &&
                  File.ReadAllText(Path.Combine(root,"ManeuverStudio.dll")) == "new" &&
                  File.ReadAllText(Path.Combine(root,"projects/personal.txt")) == "project" &&
                  File.ReadAllText(Path.Combine(root,"recordings/personal.txt")) == "recording" &&
                  File.ReadAllText(Path.Combine(root,"preferences.json")) == "settings" &&
                  installed.Element("shortcuts").Element("link").Value == "existing.lnk", "successful apply, receipt, shortcuts and user data");
            rejected = false;
            try { engine.ApplyManifest(manifest, installed); } catch (IOException) { rejected = true; }
            Check(rejected, "same-version or downgrade installation rejected");
            rejected = false;
            try {
                engine.Transaction(new[] {"ManeuverStudio.dll","new.dat"}, p => {
                    Write(root,p,"partial");
                    if (p == "new.dat") throw new IOException("injected replacement failure");
                });
            } catch (IOException) { rejected = true; }
            Check(rejected && !File.Exists(Path.Combine(root,"new.dat")) &&
                  File.ReadAllText(Path.Combine(root,"ManeuverStudio.dll")) == "new", "transaction rollback after write failure");
            Write(engine.Work,"backup/ManeuverStudio.dll","new");
            Write(engine.Work,"pending.xml","<transaction><file path='ManeuverStudio.dll' exists='true'/></transaction>");
            Write(root,"ManeuverStudio.dll","interrupted");
            engine.Recover();
            Check(!File.Exists(Path.Combine(engine.Work,"pending.xml")) &&
                  File.ReadAllText(Path.Combine(root,"ManeuverStudio.dll")) == "new", "interrupted transaction recovery");
        }
    }
}
