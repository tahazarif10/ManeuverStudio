using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Setup
{
    private const string Product = "Maneuver Studio";
    private const string Executable = "ManeuverStudio.exe";

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length == 4 && args[0] == "--install" && args[2] == "--log")
        {
            try
            {
                Install(args[1]);
                File.WriteAllText(args[3], "Installed successfully.");
                return 0;
            }
            catch (Exception error)
            {
                File.WriteAllText(args[3], error.ToString());
                return 1;
            }
        }
        if (args.Length != 0)
            return 2;

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var picker = new FolderBrowserDialog())
        {
            picker.Description = "Choose a parent folder for a new Maneuver Studio installation.";
            picker.SelectedPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            picker.ShowNewFolderButton = true;
            if (picker.ShowDialog() != DialogResult.OK)
                return 0;
            var destination = Path.Combine(picker.SelectedPath, Product);
            using (var progress = new Form())
            {
                progress.Text = Product + " Setup";
                progress.StartPosition = FormStartPosition.CenterScreen;
                progress.FormBorderStyle = FormBorderStyle.FixedDialog;
                progress.ControlBox = false;
                progress.ClientSize = new System.Drawing.Size(440, 95);
                var label = new Label { Text = "Installing Maneuver Studio…", Left = 18, Top = 18, AutoSize = true };
                var bar = new ProgressBar { Left = 18, Top = 48, Width = 404, Style = ProgressBarStyle.Marquee };
                progress.Controls.Add(label);
                progress.Controls.Add(bar);
                Exception failure = null;
                progress.Shown += async delegate
                {
                    try { await Task.Run(() => Install(destination)); }
                    catch (Exception error) { failure = error; }
                    finally { progress.Close(); }
                };
                progress.ShowDialog();
                if (failure != null)
                {
                    MessageBox.Show(failure.Message, Product + " Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
            }
            if (MessageBox.Show("Installed to " + destination + "\n\nOpen Maneuver Studio now?",
                               Product + " Setup", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
            {
                Process.Start(new ProcessStartInfo(Path.Combine(destination, Executable))
                {
                    WorkingDirectory = destination,
                    UseShellExecute = true,
                });
            }
        }
        return 0;
    }

    private static void Install(string requestedPath)
    {
        if (!Environment.Is64BitOperatingSystem || Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE") != "AMD64")
            throw new PlatformNotSupportedException("This installer requires x64 Windows.");
        var target = Path.GetFullPath(requestedPath);
        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException("That installation already exists. Choose a new location to keep its files.");

        var parent = Path.GetDirectoryName(target);
        if (String.IsNullOrEmpty(parent))
            throw new IOException("Choose a folder for the installation.");
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, ".maneuver-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var pythonDir = Path.Combine(staging, "python");
            Directory.CreateDirectory(pythonDir);
            using (var bootstrap = Resource("ManeuverStudio.Python"))
            using (var zip = new ZipArchive(bootstrap, ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName != entry.Name || String.IsNullOrEmpty(entry.Name) ||
                        entry.Name == "." || entry.Name == ".." ||
                        entry.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                        throw new InvalidDataException("Unexpected file in the Python runtime archive.");
                    using (var source = entry.Open())
                    using (var output = File.Open(Path.Combine(pythonDir, entry.Name), FileMode.CreateNew))
                        source.CopyTo(output);
                }
            }
            const string unpack = "import sys, tarfile; tarfile.open(fileobj=sys.stdin.buffer, mode='r|xz').extractall(filter='data')";
            using (var payload = Resource("ManeuverStudio.Payload"))
            {
                using (var extractor = Process.Start(new ProcessStartInfo(Path.Combine(pythonDir, "python.exe"), "-I -S -B -c \"" + unpack + "\"")
                {
                    WorkingDirectory = staging,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardError = true,
                }))
                {
                    var diagnostics = extractor.StandardError.ReadToEndAsync();
                    using (var input = extractor.StandardInput.BaseStream)
                        payload.CopyTo(input);
                    extractor.WaitForExit();
                    if (extractor.ExitCode != 0)
                        throw new IOException("Could not extract Maneuver Studio. " + diagnostics.GetAwaiter().GetResult());
                }
            }
            if (!File.Exists(Path.Combine(staging, Executable)) ||
                !File.Exists(Path.Combine(staging, "python", "python.exe")) ||
                !File.Exists(Path.Combine(staging, ".runtime", "Python313", "python.exe")) ||
                !File.Exists(Path.Combine(staging, "ManeuverStudio.Core.dll")))
                throw new InvalidDataException("The extracted installation is incomplete.");
            using (var resource = Resource("ManeuverStudio.Uninstall"))
            using (var output = File.Open(Path.Combine(staging, Installation.Uninstaller), FileMode.CreateNew))
                resource.CopyTo(output);
            var registration = Installation.Register(staging, target);
            try
            {
                Directory.Move(staging, target);
            }
            catch
            {
                registration.Abandon(staging);
                throw;
            }
        }
        finally
        {
            if (Directory.Exists(staging) && Path.GetDirectoryName(Path.GetFullPath(staging)) == parent
                && (File.GetAttributes(staging) & FileAttributes.ReparsePoint) == 0)
                Directory.Delete(staging, true);
        }
    }

    private static Stream Resource(string name)
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (stream == null)
            throw new InvalidDataException("This installer does not contain its application payload.");
        return stream;
    }
}
