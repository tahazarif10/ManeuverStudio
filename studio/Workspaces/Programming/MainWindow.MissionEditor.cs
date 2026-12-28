using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ShapePath = System.Windows.Shapes.Path;
using System.Windows.Threading;

namespace ManeuverStudio;

public partial class MainWindow
{
    private sealed class MissionDocument(string path, Grid surface, MissionCodeEditor editor, string saved)
    {
        public string Path { get; set; } = path;
        public Grid Surface { get; } = surface;
        public MissionCodeEditor Editor { get; } = editor;
        public string Saved { get; set; } = saved;
        public bool Closed { get; set; }
        public Border? Tab { get; set; }
        public TextBlock? Dirty { get; set; }
        public Button? Title { get; set; }
        public double Horizontal { get; set; }
        public double Vertical { get; set; }
    }

    private readonly List<MissionDocument> missionDocuments = [];
    private MissionDocument? primaryMissionDocument;
    private MissionDocument? activeMissionDocument;
    private bool missionEditorVisible;
    private bool missionOutputExpanded = true;
    private string? missionTreeRoot;
    private string? expandedProjectFolder;
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".py", ".cpp", ".cc", ".cxx", ".json", ".jsonl", ".xml", ".md", ".txt", ".yaml", ".yml", ".toml", ".ini", ".csv" };
    private const string PythonGlyph = "M6,4 L2,8 L6,12 M10,4 L14,8 L10,12 M9,2 L7,14";
    private const string FileGlyph = "M3,1 H9 L13,5 V15 H3 Z M9,1 V5 H13 M5,8 H11 M5,11 H11";
    private const string FolderGlyph = "M1,4 H6 L8,6 H15 V13 H1 Z";

    private void ApplyMissionWorkspace(bool visible)
    {
        if (!IsLoaded || missionEditorVisible == visible) return;
        RememberDocumentScroll(activeMissionDocument);
        missionEditorVisible = visible;
        if (visible)
        {
            LegacyMissionHost.Content = null;
            MissionWorkspaceHost.Content = MissionPane;
            MissionEditorWorkspace.Visibility = Visibility.Visible;
            RefreshMissionFileTree();
        }
        else
        {
            MissionWorkspaceHost.Content = null;
            LegacyMissionHost.Content = MissionPane;
            MissionEditorWorkspace.Visibility = Visibility.Collapsed;
        }
        var editorChrome = visible ? Visibility.Visible : Visibility.Collapsed;
        LegacyMissionHeading.Visibility = LegacyOutputHeading.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        ProgrammingToolbar.Visibility = MissionEditorHeading.Visibility = MissionOutputChrome.Visibility = MissionStatusBar.Visibility = editorChrome;
        DisplayMissionOutput(!visible || missionOutputExpanded, animate: false);
        DisplayMissionDocument(animate: visible);
        ConfigureCodeWorkspace(visible);
        if (visible) StudioMotion.Reveal(MissionEditorWorkspace, 250);
    }

    private void SyncPrimaryMissionDocument(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        if (primaryMissionDocument?.Path.Equals(path, StringComparison.OrdinalIgnoreCase) == true)
        {
            primaryMissionDocument.Saved = savedSource;
            primaryMissionDocument.Closed = false;
        }
        else
        {
            var duplicate = missionDocuments.FirstOrDefault(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (duplicate is not null) RemoveMissionDocument(duplicate);
            if (primaryMissionDocument is { } previous) RemoveMissionDocument(previous);
            primaryMissionDocument = new MissionDocument(path, PrimaryDocument, Editor, savedSource);
            missionDocuments.Insert(0, primaryMissionDocument);
            Editor.TextArea.Caret.PositionChanged -= MissionSourceSelectionChanged;
            Editor.TextArea.Caret.PositionChanged += MissionSourceSelectionChanged;
        }
        SelectMissionDocument(primaryMissionDocument);
        RebuildMissionTabs();
    }

    private void ReloadMissionFileTree(object sender, RoutedEventArgs e)
    {
        missionTreeRoot = null;
        RefreshMissionFileTree();
    }

    private void RefreshMissionFileTree()
    {
        if (!missionEditorVisible) return;
        string? root = workspace?.Root ?? project;
        if (projectFile is { } file)
        {
            var dir = System.IO.Path.GetDirectoryName(file)!;
            if (root is null || System.IO.Path.IsPathRooted(System.IO.Path.GetRelativePath(root, dir)) ||
                System.IO.Path.GetRelativePath(root, dir).StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                System.IO.Path.GetRelativePath(root, dir) == "..")
                root = System.IO.Path.GetFileName(dir).Equals("projects", StringComparison.OrdinalIgnoreCase) &&
                       missionFile is { } mission &&
                       System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(mission)) == System.IO.Path.GetDirectoryName(dir)
                    ? System.IO.Path.GetDirectoryName(dir) : dir;
        }
        if (projectFile is not null && missionFile is not null)
        {
            var directory=Path.GetDirectoryName(projectFile);
            if(directory!=null && !Path.GetRelativePath(directory,missionFile).StartsWith("..")) root=directory;
        }
        if (root is null || !Directory.Exists(root)) return;
        var projectFolder = projectFile is null ? null : System.IO.Path.GetDirectoryName(projectFile);
        if (root == missionTreeRoot && projectFolder == expandedProjectFolder) return;
        missionTreeRoot = root;
        expandedProjectFolder = projectFolder;
        MissionFileTree.Items.Clear();
        var folder = CreateMissionFolder(new DirectoryInfo(root));
        MissionFileTree.Items.Add(folder);
        folder.IsExpanded = true;
        if (projectFolder is null) return;
        var relative = System.IO.Path.GetRelativePath(root, projectFolder);
        if (relative == "." || System.IO.Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal)) return;
        string folderPath = root;
        foreach (var segment in relative.Split(System.IO.Path.DirectorySeparatorChar))
        {
            folderPath = System.IO.Path.Combine(folderPath, segment);
            var child = folder.Items.OfType<SceneTreeItem>().FirstOrDefault(item =>
                string.Equals(item.ToolTip as string, folderPath, StringComparison.OrdinalIgnoreCase));
            if (child is null) break;
            child.IsExpanded = true;
            folder = child;
        }
    }

    private SceneTreeItem CreateMissionFolder(DirectoryInfo folder)
    {
        var item = new SceneTreeItem { Header = FileTreeRow(folder.Name, FolderGlyph), ToolTip = folder.FullName };
        System.Windows.Automation.AutomationProperties.SetName(item, folder.Name);
        item.Items.Add(new TreeViewItem { Header = "…" });
        item.Expanded += (_, args) =>
        {
            if (args.OriginalSource != item || item.Items.Count != 1 || item.Items[0] is SceneTreeItem) return;
            item.Items.Clear();
            try
            {
                foreach (var child in folder.EnumerateDirectories().Where(d =>
                    !d.Name.StartsWith('.') && d.Name is not ("recordings" or "bin" or "obj" or "dist" or "__pycache__" or "python") &&
                    (d.Attributes & FileAttributes.ReparsePoint) == 0).OrderBy(d => d.Name))
                    item.Items.Add(CreateMissionFolder(child));
                foreach (var file in folder.EnumerateFiles().Where(f => SourceExtensions.Contains(f.Extension) &&
                    (f.Attributes & FileAttributes.ReparsePoint) == 0).OrderBy(f => f.Name))
                {
                    var node = new SceneTreeItem
                    {
                        Tag = file.FullName, Header = FileTreeRow(file.Name, file.Extension == ".py" ? PythonGlyph : FileGlyph),
                        ToolTip = file.FullName
                    };
                    System.Windows.Automation.AutomationProperties.SetName(node, file.Name);
                    item.Items.Add(node);
                    if (string.Equals(file.FullName,activeMissionDocument?.Path,StringComparison.OrdinalIgnoreCase)) node.IsSelected=true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                item.Items.Add(new TreeViewItem { Header = ex.Message, IsEnabled = false });
            }
        };
        return item;
    }

    private FrameworkElement FileTreeRow(string name, string glyph)
    {
        var row = new DockPanel { MinHeight = 31, LastChildFill = true };
        FrameworkElement icon = glyph == PythonGlyph ? (FrameworkElement)FindResource("PythonMark") : new ShapePath { Data = Geometry.Parse(glyph), Width = 16, Height = 16, StrokeThickness = 1.2,
            Stroke = (Brush)FindResource(glyph == PythonGlyph ? "Accent" : "Muted"), Margin = new Thickness(0, 0, 7, 0) };
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(new TextBlock { Text = name, FontSize=15, VerticalAlignment=VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        return row;
    }

    private void OpenMissionTreeItem(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is SceneTreeItem { Tag: string path }) OpenMissionDocument(path);
    }

    private void ReopenMissionTreeItem(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (MissionFileTree.SelectedItem is SceneTreeItem { Tag: string path })
            OpenMissionDocument(path);
    }

    private void OpenMissionDocument(string path)
    {
        var existing = missionDocuments.FirstOrDefault(d => d.Path.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            existing.Closed = false;
            SelectMissionDocument(existing);
            RebuildMissionTabs();
            return;
        }
        try
        {
            var text = File.ReadAllText(path);
            var editor = new MissionCodeEditor { IsReadOnly = Editor.IsReadOnly };
            editor.LoadSource(text, path);
            System.Windows.Automation.AutomationProperties.SetName(editor, $"Source: {System.IO.Path.GetFileName(path)}");
            var surface = new Grid { ClipToBounds = true, Visibility = Visibility.Collapsed };
            surface.Children.Add(editor);
            var document = new MissionDocument(path, surface, editor, text);
            editor.TextChanged += (_, _) => UpdateMissionTab(document);
            editor.TextArea.Caret.PositionChanged += MissionSourceSelectionChanged;
            editor.PreviewKeyDown += HandleEditorShortcut;
            missionDocuments.Add(document);
            MissionDocumentHost.Children.Add(surface);
            SelectMissionDocument(document);
            RebuildMissionTabs();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Output.AppendText(ex.Message + Environment.NewLine);
        }
    }

    private void SelectMissionDocument(MissionDocument? document)
    {
        if (document != activeMissionDocument) RememberDocumentScroll(activeMissionDocument);
        activeMissionDocument = document;
        CodeUndo.CommandTarget=CodeRedo.CommandTarget=document?.Editor.TextArea;
        DisplayMissionDocument(animate: missionEditorVisible);
        foreach (var item in missionDocuments) UpdateMissionTab(item);
        MoveCodeIndicator();
    }

    private static void RememberDocumentScroll(MissionDocument? document)
    {
        if (document is null || !document.Surface.IsVisible) return;
        document.Horizontal = document.Editor.HorizontalOffset;
        document.Vertical = document.Editor.VerticalOffset;
    }

    private void DisplayMissionDocument(bool animate)
    {
        var visible = missionEditorVisible ? activeMissionDocument : primaryMissionDocument;
        foreach (var document in missionDocuments)
            document.Surface.Visibility = document == visible ? Visibility.Visible : Visibility.Collapsed;
        if (missionEditorVisible && visible is not null)
        {
            var path = missionTreeRoot is { } root ? System.IO.Path.GetRelativePath(root, visible.Path) : visible.Path;
            MissionBreadcrumb.Text = path.Replace(System.IO.Path.DirectorySeparatorChar.ToString(), "  ›  ");
            MissionBreadcrumb.ToolTip = visible.Path;
            if (animate) StudioMotion.Reveal(visible.Surface, StudioMotion.PanelMs);
        }
        else if (missionEditorVisible) MissionBreadcrumb.Text = "";
        MissionDocumentRole.Text = visible is null ? "" : visible == primaryMissionDocument ? "Controller entry point" : "Project file";
        UpdateMissionCaret();
        RefreshOutline();
        if (missionEditorVisible && visible!=null) UpdateCodeFormat(visible);
        if (visible is not null)
            Dispatcher.InvokeAsync(() =>
            {
                if (!visible.Surface.IsVisible) return;
                visible.Editor.ScrollToHorizontalOffset(visible.Horizontal);
                visible.Editor.ScrollToVerticalOffset(visible.Vertical);
            }, DispatcherPriority.Loaded);
    }

    private void RebuildMissionTabs()
    {
        MissionFileTabs.Children.Clear();
        MoveCodeIndicator();
        foreach (var document in missionDocuments)
        {
            if (document.Closed) continue;
            var tab = new Border { BorderBrush = Brushes.SlateGray, BorderThickness = new Thickness(0,0,.5,0) };
            var row = new DockPanel();
            var title = new Button
            {
                Content = FileTreeRow(Path.GetFileName(document.Path),
                    Path.GetExtension(document.Path).Equals(".py",StringComparison.OrdinalIgnoreCase) ? PythonGlyph : FileGlyph),
                Style = (Style)FindResource("CodeAction"), ToolTip = document.Path, MaxWidth = 250
            };
            System.Windows.Automation.AutomationProperties.SetName(title, Path.GetFileName(document.Path));
            title.Click += (_, _) => SelectMissionDocument(document);
            var close = new Button { Style = (Style)FindResource("CodeAction"), Content = "×", FontSize = 20, ToolTip = "Close file tab" };
            System.Windows.Automation.AutomationProperties.SetName(close, $"Close {Path.GetFileName(document.Path)}");
            close.Click += (_, _) => CloseMissionDocument(document);
            var dirty = new TextBlock { Text = "●", Foreground = (Brush)FindResource("Accent"), VerticalAlignment = VerticalAlignment.Center, FontSize = 9 };
            DockPanel.SetDock(close, Dock.Right);
            DockPanel.SetDock(dirty, Dock.Right);
            row.Children.Add(close);
            row.Children.Add(dirty);
            row.Children.Add(title);
            tab.Child = row;
            document.Tab = tab;
            document.Dirty = dirty;
            document.Title = title;
            MissionFileTabs.Children.Add(tab);
            UpdateMissionTab(document);
        }
    }

    private void UpdateMissionTab(MissionDocument document)
    {
        if (document.Tab is null || document.Dirty is null || document.Title is null) return;
        document.Dirty.Visibility = IsMissionDocumentDirty(document) ? Visibility.Visible : Visibility.Collapsed;
        document.Tab.Background = document == activeMissionDocument ? Brushes.Transparent : (Brush)FindResource("CodeWell");
        System.Windows.Automation.AutomationProperties.SetItemStatus(document.Title,
            document == activeMissionDocument ? "Active file" : "");
    }

    private bool IsMissionDocumentDirty(MissionDocument document) =>
        document.Editor.Text != (document == primaryMissionDocument ? savedSource : document.Saved);

    private bool SaveMissionDocument(MissionDocument document)
    {
        if (document == primaryMissionDocument) return SaveSource();
        if (!IsMissionDocumentDirty(document)) return true;
        try
        {
            if (!string.Equals(File.ReadAllText(document.Path), document.Saved, StringComparison.Ordinal))
            {
                Status.Text = "File changed on disk · reopen it before saving";
                return false;
            }
            var text = document.Editor.Text;
            AtomicTextFile.Write(document.Path, text);
            document.Saved = text;
            UpdateMissionTab(document);
            StudioMotion.Reveal(MissionBreadcrumb, StudioMotion.FadeMs);
            Status.Text = $"Saved {System.IO.Path.GetFileName(document.Path)}";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ReportProjectError(ex);
            return false;
        }
    }

    private bool ConfirmMissionDocument(MissionDocument document)
    {
        if (!IsMissionDocumentDirty(document)) return true;
        return MessageBox.Show(this, $"Save changes to {System.IO.Path.GetFileName(document.Path)}?", Title,
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => SaveMissionDocument(document),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private void CloseMissionDocument(MissionDocument document)
    {
        if (!ConfirmMissionDocument(document)) return;
        if (document == primaryMissionDocument)
        {
            if (IsMissionDocumentDirty(document))
            {
                Editor.LoadSource(savedSource, document.Path);
            }
            document.Closed = true;
        }
        else RemoveMissionDocument(document);
        if (document == activeMissionDocument)
            SelectMissionDocument(missionDocuments.LastOrDefault(d => !d.Closed));
        RebuildMissionTabs();
    }

    private void RemoveMissionDocument(MissionDocument document)
    {
        missionDocuments.Remove(document);
        if (document != primaryMissionDocument) MissionDocumentHost.Children.Remove(document.Surface);
    }

    private void MissionSourceSelectionChanged(object? sender, EventArgs e) => UpdateMissionCaret();

    private void UpdateMissionCaret()
    {
        if (activeMissionDocument is not { } document)
        {
            MissionLanguage.Text = MissionCaretStatus.Text = "";
            return;
        }
        var editor = document.Editor;
        MissionCaretStatus.Text = $"Ln {editor.TextArea.Caret.Line}, Col {editor.TextArea.Caret.Column}";
        var extension = System.IO.Path.GetExtension(document.Path);
        MissionLanguage.Text = extension.ToLowerInvariant() switch
        {
            ".py" => "Python", ".cpp" or ".cc" or ".cxx" => "C++", ".json" or ".jsonl" => "JSON", ".xml" => "XML", ".md" => "Markdown",
            _ => "Plain text"
        };
    }

    private void ToggleMissionOutput(object sender, RoutedEventArgs e)
    {
        missionOutputExpanded = !missionOutputExpanded;
        DisplayMissionOutput(missionOutputExpanded, animate: true);
    }

    private double outputHeight = 158;

    private void ConstrainOutput(object sender, SizeChangedEventArgs e)
    {
        if (MissionOutputRow is not null)
            MissionOutputRow.MaxHeight = Math.Max(60, e.NewSize.Height * .45);
    }

    private void ResizeMissionOutput(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e) =>
        ResizeMissionOutputBy(-e.VerticalChange);

    private void ResizeOutputWithKeyboard(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down)) return;
        ResizeMissionOutputBy(e.Key == Key.Up ? 16 : -16);
        e.Handled = true;
    }

    private void ResizeMissionOutputBy(double delta)
    {
        outputHeight = Math.Clamp(MissionOutputRow.ActualHeight + delta, 60,
            Math.Max(60, MissionPane.ActualHeight * .45));
        MissionOutputRow.Height = new GridLength(outputHeight);
    }

    private void DisplayMissionOutput(bool show, bool animate)
    {
        MissionOutputToggle.Content = missionOutputExpanded ? "Output" : "Output  ▴";
        StudioMotion.Move(OutputAccent,OpacityProperty,show?1:0,animate?180:0);
        OutputGrip.Visibility = WrapOutput.Visibility = show && missionEditorVisible ? Visibility.Visible : Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetItemStatus(MissionOutputToggle, show ? "Expanded" : "Collapsed");
        if (show) MissionOutputRow.Height = new GridLength(outputHeight);
        if (animate)
            TransitionPanel(Output, show, 0, 10, () => MissionOutputRow.Height = new GridLength(0));
        else
        {
            panelTransitions[Output] = panelTransitions.GetValueOrDefault(Output) + 1;
            Output.BeginAnimation(OpacityProperty, null);
            Output.Opacity = 1;
            Output.RenderTransform = Transform.Identity;
            Output.IsHitTestVisible = show;
            Output.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show) MissionOutputRow.Height = new GridLength(0);
        }
    }
}
