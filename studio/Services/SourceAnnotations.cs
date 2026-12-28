using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Folding;
using ICSharpCode.AvalonEdit.Rendering;

namespace ManeuverStudio;

public sealed class MissionCodeEditor : TextEditor
{
    private readonly FoldingManager folds;
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly PythonColors colors = new();
    public bool Python { get; private set; }

    public MissionCodeEditor()
    {
        FontFamily = new FontFamily("Consolas");
        FontSize = 17;
        FontWeight = FontWeights.Normal;
        ShowLineNumbers = true;
        LineNumbersForeground = Brushes.LightSteelBlue;
        Foreground = Brushes.AliceBlue;
        Background = new SolidColorBrush(Color.FromRgb(8, 16, 27));
        BorderThickness = new Thickness(0);
        Padding = new Thickness(14, 5, 6, 4);
        Options.HighlightCurrentLine = true;
        Options.IndentationSize = 4;
        TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(150, 43, 107, 195));
        TextArea.SelectionCornerRadius = 0;
        TextArea.TextView.CurrentLineBackground = new SolidColorBrush(Color.FromRgb(23, 42, 72));
        TextArea.TextView.CurrentLineBorder = null;
        TextArea.TextView.BackgroundRenderers.Add(new Guides());
        folds = FoldingManager.Install(TextArea);
        var margins = TextArea.LeftMargins;
        var originalMargin = margins.OfType<FoldingMargin>().Single();
        int marginIndex = margins.IndexOf(originalMargin);
        margins.RemoveAt(marginIndex);
        margins.Insert(marginIndex, new ChevronFoldingMargin(folds));
        Document.UndoStack.SizeLimit = 200;
        refresh.Tick += (_, _) => UpdateRegions();
        TextChanged += (_, _) =>
        {
            refresh.Stop();
            if (Python && IsLoaded) refresh.Start();
        };
        Loaded += (_, _) => UpdateRegions();
        Unloaded += (_, _) => refresh.Stop();
    }

    public void LoadSource(string text, string path)
    {
        folds.Clear();
        Python = System.IO.Path.GetExtension(path).Equals(".py", StringComparison.OrdinalIgnoreCase);
        TextArea.TextView.LineTransformers.Remove(colors);
        if (Python) TextArea.TextView.LineTransformers.Add(colors);
        Text = text;
        UpdateRegions();
    }

    public void ToggleRegion()
    {
        UpdateRegions();
        var line = Document.GetLineByOffset(CaretOffset);
        var section = folds.AllFoldings.FirstOrDefault(f => f.StartOffset == line.EndOffset)
            ?? folds.GetFoldingsContaining(CaretOffset).LastOrDefault()
            ?? folds.GetNextFolding(CaretOffset);
        if (section == null) return;
        if (!section.IsFolded && CaretOffset > section.StartOffset && CaretOffset < section.EndOffset)
            CaretOffset = section.StartOffset;
        section.IsFolded = !section.IsFolded;
        TextArea.Focus();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.OemOpenBrackets && Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            ToggleRegion();
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void UpdateRegions()
    {
        refresh.Stop();
        if (!Python) return;
        var regions = new List<NewFolding>();
        var headers = new Stack<(int Indent, int Start)>();
        int lastEnd = 0;
        void Close(int indent)
        {
            while (headers.TryPeek(out var top) && top.Indent >= indent)
            {
                headers.Pop();
                if (lastEnd > top.Start)
                    regions.Add(new NewFolding(top.Start, lastEnd) { Name = " … " });
            }
        }
        foreach (var line in Document.Lines)
        {
            string text = Document.GetText(line);
            string body = text.TrimStart();
            if (body.Length == 0 || body.StartsWith('#')) continue;
            int indent = text.Length - body.Length;
            Close(indent);
            if (Regex.IsMatch(body, @"^(?:async\s+)?(?:def|class|if|elif|else|for|while|with|try|except|finally|match|case)\b.*:\s*(?:#.*)?$"))
                headers.Push((indent, line.EndOffset));
            lastEnd = line.EndOffset;
        }
        Close(-1);
        folds.UpdateFoldings(regions.OrderBy(f => f.StartOffset), -1);
    }

    private sealed class ChevronFoldingMargin : FoldingMargin
    {
        private static readonly Geometry Expanded = Geometry.Parse("M-3.5,-1.75 L0,1.75 3.5,-1.75");
        private static readonly Geometry Collapsed = Geometry.Parse("M-1.75,-3.5 L1.75,0 -1.75,3.5");
        private static readonly Pen Chevron = new(new SolidColorBrush(Color.FromRgb(115, 135, 157)), 1.15);
        private static readonly Pen HoverChevron = new(Brushes.LightSteelBlue, 1.15);

        static ChevronFoldingMargin()
        {
            foreach (var pen in new[] { Chevron, HoverChevron })
            {
                pen.StartLineCap = pen.EndLineCap = PenLineCap.Round;
                pen.LineJoin = PenLineJoin.Round;
                pen.Freeze();
            }
            Expanded.Freeze();
            Collapsed.Freeze();
        }

        public ChevronFoldingMargin(FoldingManager manager)
        {
            FoldingManager = manager;
            // Keep AvalonEdit's marker bounds and hit handling while hiding its box.
            SetFoldingMarkerBrush(this, Brushes.Transparent);
            SetFoldingMarkerBackgroundBrush(this, Brushes.Transparent);
            SetSelectedFoldingMarkerBrush(this, Brushes.Transparent);
            SetSelectedFoldingMarkerBackgroundBrush(this, Brushes.Transparent);
        }

        protected override void OnRender(DrawingContext context)
        {
            if (TextView is not { VisualLinesValid: true } view) return;
            int index = 0;
            foreach (var line in view.VisualLines)
            {
                var fold = FoldingManager.GetNextFolding(line.FirstDocumentLine.Offset);
                if (fold is null || index == VisualChildrenCount) break;
                if (fold.StartOffset > line.LastDocumentLine.EndOffset) continue;

                var marker = (UIElement)GetVisualChild(index++);
                var offset = VisualTreeHelper.GetOffset(marker);
                context.PushTransform(new TranslateTransform(
                    offset.X + marker.RenderSize.Width / 2, offset.Y + marker.RenderSize.Height / 2));
                context.DrawGeometry(null, marker.IsMouseOver ? HoverChevron : Chevron,
                    fold.IsFolded ? Collapsed : Expanded);
                context.Pop();
            }
        }
    }

    private sealed class Guides : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;
        private static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(41, 54, 72));

        static Guides() => Ink.Freeze();

        public void Draw(TextView view, DrawingContext context)
        {
            if (!view.VisualLinesValid || view.VisualLines.Count == 0) return;
            var lines = view.VisualLines;
            int tabSize = view.Options.IndentationSize;
            var columns = lines.Select(line => Indent(view.Document, line.FirstDocumentLine, tabSize)).ToArray();
            for (int first = 0; first < columns.Length; first++)
            {
                if (columns[first] >= 0) continue;
                int end = first + 1;
                while (end < columns.Length && columns[end] < 0) end++;
                int before = first > 0 ? columns[first - 1] :
                    AdjacentIndent(view.Document, lines[first].FirstDocumentLine.PreviousLine, tabSize, backward: true);
                int after = end < columns.Length ? columns[end] :
                    AdjacentIndent(view.Document, lines[end - 1].LastDocumentLine.NextLine, tabSize, backward: false);
                Array.Fill(columns, Math.Min(before, after), first, end - first);
                first = end - 1;
            }

            var starts = new List<double>();
            double pixel = 1 / VisualTreeHelper.GetDpi(view).DpiScaleX;
            double step = tabSize * view.WideSpaceWidth;
            for (int row = 0; row <= columns.Length; row++)
            {
                int depth = row < columns.Length ? (columns[row] + tabSize - 1) / tabSize : 0;
                double y = row < lines.Count ? lines[row].VisualTop : lines[^1].VisualTop + lines[^1].Height;
                y -= view.VerticalOffset;
                // Draw each contiguous run once so adjacent rows cannot leave raster gaps.
                for (int level = starts.Count - 1; level >= depth; level--)
                {
                    double x = level * step - view.HorizontalOffset;
                    if (x + pixel > 0 && x < view.ActualWidth)
                    {
                        var snap = new GuidelineSet();
                        snap.GuidelinesX.Add(x);
                        context.PushGuidelineSet(snap);
                        context.DrawRectangle(Ink, null, new Rect(x, starts[level], pixel, y - starts[level]));
                        context.Pop();
                    }
                    starts.RemoveAt(level);
                }
                while (starts.Count < depth) starts.Add(y);
            }
        }

        private static int AdjacentIndent(TextDocument document, DocumentLine? line, int tabSize, bool backward)
        {
            for (; line is not null; line = backward ? line.PreviousLine : line.NextLine)
            {
                int columns = Indent(document, line, tabSize);
                if (columns >= 0) return columns;
            }
            return 0;
        }

        private static int Indent(TextDocument document, DocumentLine line, int tabSize)
        {
            int columns = 0;
            for (int offset = line.Offset; offset < line.EndOffset; offset++)
            {
                switch (document.GetCharAt(offset))
                {
                    case ' ': columns++; break;
                    case '\t': columns += tabSize - columns % tabSize; break;
                    default: return columns;
                }
            }
            return -1;
        }
    }
}

internal sealed class PythonColors : DocumentColorizingTransformer
{
    private static readonly Regex Tokens = new(
        """"(?<comment>\#[^\r\n]*)|(?<str>(?i:(?<!\w)(?:fr|rf|br|rb|r|b|u|f))?(?:"""(?:\\[\s\S]|(?!""")[\s\S])*(?:"""|\z)|'''(?:\\[\s\S]|(?!''')[\s\S])*(?:'''|\z)|"(?:\\.|[^"\\\r\n])*"| '(?:\\.|[^'\\\r\n])*'))|(?<number>\b(?:0[xX][\da-fA-F_]+|0[bB][01_]+|0[oO][0-7_]+|\d[\d_]*(?:\.[\d_]*)?(?:[eE][+-]?[\d_]+)?)[jJ]?)|(?<word>\b[A-Za-z_]\w*\b)|(?<bracket>[()\[\]{}])"""",
        RegexOptions.Compiled | RegexOptions.IgnorePatternWhitespace);
    private static readonly HashSet<string> Keywords = new(
        "and as assert async await break class continue def del elif else except False finally for from global if import in is lambda None nonlocal not or pass raise return True try while with yield".Split(' '));
    private static readonly Brush Pink = new SolidColorBrush(Color.FromRgb(255, 131, 197));
    private static readonly Brush Cyan = new SolidColorBrush(Color.FromRgb(151, 227, 255));
    private static readonly Brush Mint = new SolidColorBrush(Color.FromRgb(101, 240, 172));

    protected override void ColorizeLine(DocumentLine line)
    {
        string source = CurrentContext.Document.GetText(line);
        bool definition = false;
        foreach (Match token in Tokens.Matches(source))
        {
            var word = token.Value;
            int end = token.Index + token.Length;
            bool call = end < source.Length && source[end] == '(';
            Brush? ink = token.Groups["comment"].Success ? Brushes.LightSteelBlue
                : token.Groups["str"].Success ? Mint
                : token.Groups["number"].Success ? Brushes.SkyBlue
                : Keywords.Contains(word) ? (word is "def" or "class" ? Brushes.Plum : Pink)
                : !token.Groups["word"].Success ? null
                : definition || call ? Brushes.Gold : Cyan;
            definition = word is "def" or "class";
            if (ink != null)
                ChangeLinePart(line.Offset + token.Index, line.Offset + end, e => e.TextRunProperties.SetForegroundBrush(ink));
        }
    }
}
