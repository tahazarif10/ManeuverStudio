using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ManeuverStudio;

public partial class MainWindow
{
    // Approvals belong to the local account, never to the project being opened.
    private sealed record Approval(string Project, string Source, string Python, string WorkerPython, string Root,
        string? Packages, StudioExecution? Execution, string? EditedSource)
    {
        public string FileName => Path.Combine(StudioWorkspace.StateDirectory, "controller-trust",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Project))) + ".sha256");

        public bool Reuse(string fingerprint, bool review, out bool cleared)
        {
            cleared = false;
            var path = FileName;
            if (!File.Exists(path)) return false;
            if (!review && File.ReadAllText(path) == fingerprint) return true;
            File.Delete(path);
            cleared = true;
            return false;
        }

        public void Store(string fingerprint)
        {
            var path = FileName;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, fingerprint);
        }

        public string Fingerprint(CancellationToken token)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projectDirectory = Path.GetDirectoryName(Project)!;
            var sourceDirectory = Path.GetDirectoryName(Source)!;
            static bool ContainsPath(string directory, string path) =>
                path.Equals(directory, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase);
            bool IsIndependentProject(string path)
            {
                if (ContainsPath(path, sourceDirectory) || ContainsPath(sourceDirectory, path) || ContainsPath(Root, path))
                    return false;
                var attributes = File.GetAttributes(path);
                return attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint)
                    && Directory.EnumerateFiles(path, "*.maneuver.json").Any();
            }
            void Add(string value) => hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
            void Visit(string path, bool projectInputs = false)
            {
                token.ThrowIfCancellationRequested();
                if (!visited.Add(path)) return;
                var flags = File.GetAttributes(path);
                if (flags.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Linked dependency");
                Add(path);
                if (flags.HasFlag(FileAttributes.Directory))
                {
                    foreach (var child in Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal))
                    {
                        // Sibling project trees outside the controller's import root are independent.
                        if (projectInputs && IsIndependentProject(child))
                            continue;
                        Visit(child, projectInputs);
                    }
                    return;
                }
                if (path.Equals(Source, StringComparison.OrdinalIgnoreCase) && EditedSource != null) Add(EditedSource);
                else
                {
                    using var file = File.OpenRead(path);
                    hash.AppendData(SHA256.HashData(file));
                }
            }
            void VisitInterpreter(string python)
            {
                var home = Path.GetDirectoryName(python)!;
                Visit(python);
                if (!Path.GetFileName(home).Equals("Scripts", StringComparison.OrdinalIgnoreCase))
                {
                    Visit(home);
                    return;
                }
                Visit(Path.GetDirectoryName(home)!);
                var config = Path.Combine(Path.GetDirectoryName(home)!, "pyvenv.cfg");
                var baseHome = File.ReadLines(config).Select(line => line.Split('=', 2))
                    .FirstOrDefault(pair => pair.Length == 2 && pair[0].Trim().Equals("home", StringComparison.OrdinalIgnoreCase))?[1].Trim();
                if (baseHome is null || !Path.IsPathFullyQualified(baseHome))
                    throw new IOException("Unverified base Python runtime");
                Visit(baseHome);
            }
            Add(Project);
            Add(Source);
            Add(JsonSerializer.Serialize(Execution));
            Add(Root);
            foreach (var key in new[] { "PYTHONPATH", "PYTHONHOME", "PYTHONUSERBASE", "PATH" })
                Add(Environment.GetEnvironmentVariable(key) ?? "");
            if (!ContainsPath(projectDirectory, Source))
                throw new IOException("External controller");
            for (DirectoryInfo? directory = new(sourceDirectory); directory != null; directory = directory.Parent)
            {
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("Linked dependency");
                if (directory.FullName.Equals(projectDirectory, StringComparison.OrdinalIgnoreCase)) break;
            }
            Visit(projectDirectory, projectInputs: true);
            VisitInterpreter(Python);
            VisitInterpreter(WorkerPython);
            foreach (var script in Directory.EnumerateFiles(Root, "*.py").Order(StringComparer.Ordinal))
                Visit(script);
            Visit(Path.Combine(Root, "simulation"));
            foreach (var dependency in new[] { "robots", "components", "worlds" })
            {
                var path = Path.Combine(Root, dependency);
                if (Directory.Exists(path)) Visit(path);
            }
            if (!string.IsNullOrWhiteSpace(Packages)) Visit(Path.GetFullPath(Packages));
            foreach (var entry in (Environment.GetEnvironmentVariable("PYTHONPATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
                if (!Path.GetFullPath(entry).Equals(Root, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("External Python path");
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    private bool ConfirmRun(string title, string language, string label, string saveNotice,
                            StudioExecution? execution, bool singleUse)
    {
        Approval? approval = null;
        if (!singleUse && projectFile != null && missionFile != null && project != null)
        {
            try
            {
                approval = new(Path.GetFullPath(projectFile), Path.GetFullPath(missionFile),
                    execution?.Mode != StudioExecution.NativeCpp17
                        ? ScriptInterpreter() : CreateWorkerStart(project).FileName,
                    CreateWorkerStart(project).FileName, project,
                    UseManagedScriptPython || execution?.Mode == StudioExecution.PythonScript ? null : TelloPackages, execution,
                    Editor.Text == savedSource ? null : Editor.Text);
            }
            catch (Exception ex) when (IsProjectError(ex)) { Status.Text = ex.Message; return false; }
        }
        static Brush Ink(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
        var panel = new StackPanel { Margin = new Thickness(26) };
        var dialog = new Window
        {
            Owner = this, Title = title, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Width = 576, SizeToContent = SizeToContent.Height, MaxHeight = SystemParameters.WorkArea.Height,
            Background = Ink("#101824"), Foreground = Ink("#EDF2FA"), FontFamily = FontFamily,
            Content = new Border { BorderThickness = new Thickness(1), BorderBrush = Ink("#475871"),
                Child = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto } }
        };
        TextBlock Line(string value, double size = 14, string color = "#EDF2FA")
        {
            var line = new TextBlock { Text = value, FontSize = size, Foreground = Ink(color),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,10) };
            panel.Children.Add(line);
            return line;
        }
        Line(language, 14, "#68E7D1");
        Line(title + "?", 26).FontWeight = FontWeights.SemiBold;
        Line("Project   " + label + "\nController   " + missionFile, 14, "#C1D0E2");
        Line("This code runs without a sandbox.", 16, "#FFBE65").FontWeight = FontWeights.SemiBold;
        Line("It can read or change files, access the network and start programs with your Windows permissions. Only run code from a source you trust." + saveNotice);
        var notice = Line("Trust applies locally to this project and its checked dependencies. Hold Shift when running to review or revoke.", 13, "#AABBD1");
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        panel.Children.Add(actions);
        Button ActionButton(string caption)
        {
            var button = new Button { Content = caption, Padding = new Thickness(14,8,14,8),
                Margin = new Thickness(7,6,0,0), MinHeight = 38, Style = (Style)FindResource("StudioPrimaryAction"),
                Background = Ink("#222D3D"), Foreground = Ink("#EDF2FA") };
            actions.Children.Add(button);
            return button;
        }
        var cancel = ActionButton("Cancel");
        cancel.IsCancel = true;
        var trust = ActionButton("Trust this project");
        trust.IsEnabled = false;
        var once = ActionButton(singleUse ? title : "Run once");
        once.Background = Ink("#51E9CA");
        once.Foreground = Ink("#091521");
        once.Click += (_,_) => dialog.DialogResult = true;
        using var lifetime = new CancellationTokenSource();
        dialog.Closed += (_,_) => lifetime.Cancel();
        bool review = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        dialog.Loaded += async (_,_) =>
        {
            cancel.Focus();
            if (approval == null)
            {
                trust.Visibility = Visibility.Collapsed;
                notice.Text = "Approval is limited to this action.";
                return;
            }
            try
            {
                var token = lifetime.Token;
                var fingerprint = await Task.Run(() => approval.Fingerprint(token), token);
                if (token.IsCancellationRequested) return;
                if (approval.Reuse(fingerprint, review, out var cleared))
                {
                    dialog.DialogResult = true;
                    return;
                }
                if (cleared)
                    notice.Text = "Previous approval cleared. Review this project before trusting it again.";
                trust.IsEnabled = true;
                trust.Click += (_,_) =>
                {
                    try
                    {
                        approval.Store(fingerprint);
                        dialog.DialogResult = true;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    { notice.Text = "Could not store approval. Use Run once or Cancel."; }
                };
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { notice.Text = "Cannot verify all local dependencies. Approval is limited to one run."; }
        };
        return dialog.ShowDialog() == true;
    }
}
