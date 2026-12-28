using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;

internal static class Uninstall
{
    [STAThread]
    private static int Main(string[] args)
    {
        Installation.EnableLongPaths();
        var quiet = Array.IndexOf(args, "--quiet") >= 0;
        try
        {
            if (args.Length >= 3 && args[0] == "--finish")
            {
                var previous = Int32.Parse(args[2]);
                try
                {
                    using (var original = Process.GetProcessById(previous))
                        if (!original.WaitForExit(12000))
                            throw new IOException("The uninstall launcher did not close.");
                }
                catch (ArgumentException) { }
                ScheduleHelperCleanup();
                var installation = Installation.Read(args[1]);
                EnsureStudioClosed(installation.Root);
                using (var mutex = Installation.MaintenanceMutex(installation.Root)) {
                    bool entered;
                    try { entered = mutex.WaitOne(0); }
                    catch (System.Threading.AbandonedMutexException) { entered = true; }
                    if (!entered || File.Exists(Path.Combine(installation.Root, ".studio-update", "pending.xml")))
                        throw new IOException("Finish or recover the pending update before uninstalling.");
                    try { installation.RemoveFiles(); }
                    finally { mutex.ReleaseMutex(); }
                }
                if (!quiet)
                    MessageBox.Show("Maneuver Studio was removed. Projects, missions and recordings remain in:\n\n" +
                        installation.Root, "Maneuver Studio", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            if (args.Length != 0 && !(args.Length == 1 && quiet))
                return 2;
            var installed = Installation.Read(AppDomain.CurrentDomain.BaseDirectory);
            EnsureStudioClosed(installed.Root);
            if (!quiet && MessageBox.Show("Remove Maneuver Studio? Projects, missions and recordings will be kept.",
                "Maneuver Studio", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return 0;

            var temporary = Path.Combine(Path.GetDirectoryName(installed.Root), ".maneuver-uninstall-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temporary);
            var helper = Path.Combine(temporary, Installation.Uninstaller);
            try
            {
                File.Copy(Path.Combine(installed.Root, Installation.Uninstaller), helper);
                using (Process.Start(new ProcessStartInfo(helper, "--finish " + Installation.Quote(installed.Root)
                    + " " + Process.GetCurrentProcess().Id + (quiet ? " --quiet" : "")) { UseShellExecute = false })) { }
            }
            catch
            {
                File.Delete(helper);
                if (Directory.Exists(temporary))
                    Directory.Delete(temporary);
                throw;
            }
            return 0;
        }
        catch (Exception error)
        {
            if (!quiet)
                MessageBox.Show(error.Message, "Maneuver Studio uninstall", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
    }

    private static void EnsureStudioClosed(string root)
    {
        var executable = Path.Combine(root, Installation.Executable);
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Installation.Executable)))
        {
            using (process)
            {
                string path;
                try { path = process.MainModule.FileName; }
                catch (InvalidOperationException) { continue; }
                catch (System.ComponentModel.Win32Exception) { continue; }
                if (String.Equals(executable, path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Close the installed Maneuver Studio window before uninstalling.");
            }
        }
    }

    private static void ScheduleHelperCleanup()
    {
        var path = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
        const string prefix = ".maneuver-uninstall-";
        var name = Path.GetFileName(path);
        Guid suffix;
        if (!name.StartsWith(prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.Substring(prefix.Length), "N", out suffix))
            throw new IOException("Unexpected uninstall worker location.");
        const string cleanup = "$p = $env:ManeuverUninstallHelper; $pidToWait = [int]$env:ManeuverUninstallPid; " +
            "Wait-Process -Id $pidToWait -ErrorAction SilentlyContinue; " +
            "Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue; " +
            "$d = Split-Path -LiteralPath $p; if (-not (Get-ChildItem -LiteralPath $d -Force)) { " +
            "Remove-Item -LiteralPath $d -ErrorAction SilentlyContinue }";
        var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(powershell, "-NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(cleanup)))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.EnvironmentVariables["ManeuverUninstallHelper"] = Path.Combine(path, Installation.Uninstaller);
        start.EnvironmentVariables["ManeuverUninstallPid"] = Process.GetCurrentProcess().Id.ToString();
        using (Process.Start(start)) { }
    }
}
