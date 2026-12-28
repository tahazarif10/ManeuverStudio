using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;

internal static class Maintenance
{
    internal const string Executable = "StudioMaintenance.exe";

    internal static string PublicKey()
    {
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("UpdatePublicKey"))
            return stream == null ? null : new StreamReader(stream).ReadToEnd();
    }

    internal static int Run(string[] args)
    {
        bool restart = args[0] == "--apply-update";
        try {
            var key = PublicKey();
            if (key == null) throw new IOException("This installer has no release signing key configured.");
            if (args.Length != 1 && args.Length != 2) throw new ArgumentException("Invalid update operation.");
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            string root = AppDomain.CurrentDomain.BaseDirectory;
            var engine = new UpdateEngine(root,key,Console.WriteLine);
            if (args[0] == "--check-update" && args.Length == 1) engine.Check(false,null);
            else if (args[0] == "--stage-update" && args.Length == 2) engine.Check(true,args[1]);
            else if ((restart && args.Length == 2) || (args[0] == "--recover-update" && args.Length == 1)) {
                if (restart) {
                    Process studio = null;
                    try { studio = Process.GetProcessById(Int32.Parse(args[1])); }
                    catch (ArgumentException) { /* Already closed. */ }
                    using (studio)
                        if (studio != null && !studio.WaitForExit(30000))
                            throw new IOException("Maneuver Studio did not close. The update was not applied.");
                }
                using (var mutex = Installation.MaintenanceMutex(root)) {
                    bool entered;
                    try { entered = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
                    catch (AbandonedMutexException) { entered = true; }
                    if (!entered) throw new IOException("Close every Maneuver Studio window before installing the update.");
                    try {
                        if (restart) engine.Apply(); else engine.Recover();
                    }
                    finally { mutex.ReleaseMutex(); }
                }
            } else throw new ArgumentException("Unrecognized update operation.");
            if (restart)
                using (Process.Start(new ProcessStartInfo(Path.Combine(root,Installation.Executable)) {
                    WorkingDirectory = root, UseShellExecute = false })) { }
            return 0;
        }
        catch (Exception e) {
            if (restart) MessageBox.Show(e.Message,"Maneuver Studio update",MessageBoxButtons.OK,MessageBoxIcon.Error);
            else Console.Error.WriteLine(e.Message);
            return 1;
        }
    }
}
