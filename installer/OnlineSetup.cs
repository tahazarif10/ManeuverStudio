using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class OnlineSetup
{
    static string DefaultPath(string folder) {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), folder);
    }

    [STAThread]
    static int Main(string[] args)
    {
        Installation.EnableLongPaths();
        if (args.Length > 0 && args[0].EndsWith("-update", StringComparison.Ordinal))
            return Maintenance.Run(args);
        string cache = DefaultPath(@"Maneuver Studio Setup\downloads");
        if (args.Length != 0) {
            // Unattended deployment accepts a verified package cache, never an alternate network origin.
            if (args.Length < 2 || args[0] != "--install") return 2;
            bool desktop = false;
            for (int i = 2; i < args.Length; i++) {
                if (args[i] == "--desktop") desktop = true;
                else if (args[i] == "--cache" && i + 1 < args.Length) cache = Path.GetFullPath(args[++i]);
                else return 2;
            }
            try {
                var setup = new OnlineInstall(cache, (s, n) => {}, CancellationToken.None);
                setup.Run(args[1], desktop);
                Console.WriteLine("Downloaded={0} Cached={1} Reused={2}", setup.Downloaded, setup.Cached, setup.Reused);
                return 0;
            } catch (Exception e) { Console.Error.WriteLine(e.ToString()); return 1; }
        }
        Application.EnableVisualStyles();
        using (var form = new Form { Text = "Maneuver Studio 0.2.0-beta Setup", ClientSize = new Size(490,198),
            StartPosition = FormStartPosition.CenterScreen, FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false, MinimizeBox = false, AutoScaleMode = AutoScaleMode.Dpi }) {
            var path = new TextBox { Left = 16, Top = 32, Width = 370, Text = DefaultPath(@"Programs\Maneuver Studio") };
            var browse = new Button { Left = 394, Top = 30, Text = "Browse…" };
            var desktop = new CheckBox { Left = 16, Top = 62, AutoSize = true, Text = "Create a desktop shortcut" };
            var status = new Label { Left = 16, Top = 93, Width = 450, Text = "Ready to install for this user." };
            var bar = new ProgressBar { Left = 16, Top = 120, Width = 454, Height = 14 };
            var install = new Button { Left = 305, Top = 153, Text = "Install" };
            var stop = new Button { Left = 395, Top = 153, Text = "Cancel" };
            form.Controls.AddRange(new Control[] { new Label { Text = "Installation folder", Left = 16, Top = 9 },
                path, browse, desktop, status, bar, install, stop });
            CancellationTokenSource active = null;
            bool finished = false;
            browse.Click += delegate {
                using (var dlg = new FolderBrowserDialog { Description = "Choose an installation folder" })
                    if (dlg.ShowDialog(form) == DialogResult.OK) path.Text = dlg.SelectedPath;
            };
            stop.Click += delegate { if (active == null) form.Close(); else active.Cancel(); };
            form.FormClosing += (s,e) => { if (active != null) { e.Cancel = true; active.Cancel(); } };
            install.Click += async delegate {
                if (finished) { form.Close(); return; }
                var destination = path.Text;
                bool shortcut = desktop.Checked;
                active = new CancellationTokenSource();
                install.Enabled = browse.Enabled = path.Enabled = desktop.Enabled = false;
                try {
                    var token = active.Token;
                    await Task.Run(() => {
                        System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.Tls12;
                        var key = Maintenance.PublicKey();
                        var manifest = key == null ? null : new UpdateEngine(destination, key, _ => {}).Latest();
                        token.ThrowIfCancellationRequested();
                        var setup = new OnlineInstall(cache, (s,n) => form.BeginInvoke((Action)delegate {
                            status.Text = s; bar.Value = n;
                        }), token, manifest);
                        setup.Run(destination, shortcut);
                    });
                    finished = true;
                    status.Text = "Installed. Open Maneuver Studio from the Start Menu.";
                    bar.Value = 100;
                    install.Text = "Finish";
                    stop.Visible = false;
                } catch (Exception ex) {
                    status.Text = "Setup stopped. Verified downloads are available for retry.";
                    if (!active.IsCancellationRequested && !(ex is OperationCanceledException))
                        MessageBox.Show(form, ex.Message, "Setup could not finish", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    install.Text = "Retry";
                    browse.Enabled = path.Enabled = desktop.Enabled = true;
                } finally {
                    active.Dispose(); active = null; install.Enabled = true;
                }
            };
            form.ShowDialog();
        }
        return 0;
    }
}
