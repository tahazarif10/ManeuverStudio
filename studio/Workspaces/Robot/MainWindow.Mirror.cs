using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace ManeuverStudio;

public partial class MainWindow
{
    private PlanarMirror? mirror, cachedMirror;
    private MirrorGeometry? mirrorGeometry;
    private readonly Stack<PlanarMirror?> mirrorUndo = new(), mirrorRedo = new();

    private void OpenMirrorInspector(object sender, RoutedEventArgs e) => EditMirror();

    private void EditMirror()
    {
        MirrorFields.Children.Clear();
        var draft = mirror ?? new PlanarMirror();
        var targets = new List<string> { "tello_forward" };
        foreach (var item in telloConfiguration?.ExperimentalAttachments ?? [])
            if (item.Deserialize<SensorMount>(StudioProject.JsonOptions) is { ModuleId: SensorMount.CameraId } camera)
                targets.Add("module_camera." + camera.SensorId);

        TextBlock Label(string text)
        {
            var label = new TextBlock { Text = text, Style = (Style)FindResource("WorkspaceLabel"),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,4,0,3) };
            MirrorFields.Children.Add(label);
            return label;
        }
        Label("Target Camera");
        var target = new ComboBox
        {
            ItemsSource = targets.Select((id,i) => new { Id = id, Name = i == 0 ? "Tello forward camera" :
                targets.Count == 2 ? "Raspberry Pi Camera Module 3" : $"Camera Module 3 · {i}" }).ToArray(),
            DisplayMemberPath = "Name", SelectedValuePath = "Id", SelectedValue = draft.Camera
        };
        MirrorFields.Children.Add(target);
        Label("Mirror Preset");
        var preset = new ComboBox { ItemsSource = new[] { "Custom", "18 × 18 mm", "20 × 20 mm" },
            SelectedIndex = draft.Width != draft.Height ? 0 : draft.Width switch { 18 => 1, 20 => 2, _ => 0 } };
        MirrorFields.Children.Add(preset);
        var inputs = new List<TextBox>();
        void Row(string caption, params (string Name, double Value)[] values)
        {
            Label(caption);
            var row = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1 };
            MirrorFields.Children.Add(row);
            foreach (var (name,value) in values)
            {
                var column = new StackPanel { Margin = new Thickness(0,0,4,0) };
                column.Children.Add(new TextBlock { Text = name, Style = (Style)FindResource("WorkspaceLabel"),
                    Margin = new Thickness(0,0,0,3) });
                var field = new TextBox { Text = value.ToString(CultureInfo.CurrentCulture),
                    Style = (Style)FindResource("PropertyNumber") };
                System.Windows.Automation.AutomationProperties.SetName(field,name);
                inputs.Add(field);
                column.Children.Add(field);
                row.Children.Add(column);
            }
        }
        Row("Clear dimensions (mm)", ("Width",draft.Width),("Height",draft.Height));
        Row("Position (mm)", ("X forward",draft.X),("Y left",draft.Y),("Z up",draft.Z));
        Row("Orientation (°)", ("Roll",draft.Roll),("Pitch",draft.Pitch),("Yaw",draft.Yaw));
        Label("Side view · example mounting");
        var sketch = new Canvas { Height = 92, Width = 200, ClipToBounds = true };
        MirrorFields.Children.Add(sketch);
        TextBlock Metric(string name)
        {
            var row = new DockPanel { Margin = new Thickness(0,2,0,2) };
            row.Children.Add(new TextBlock { Text = name, Style = (Style)FindResource("WorkspaceLabel") });
            var value = new TextBlock { TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap };
            value.SetResourceReference(TextBlock.ForegroundProperty,"Text");
            row.Children.Add(value);
            MirrorFields.Children.Add(row);
            return value;
        }
        var coverage = Metric("Coverage");
        var horizontal = Metric("Horizontal FOV");
        var vertical = Metric("Vertical FOV");
        var summary = Label("");
        var actions = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2 };
        MirrorFields.Children.Add(actions);
        Button ActionButton(string name, bool enabled, Action action)
        {
            var button = new Button { Content = name, IsEnabled = enabled, Margin = new Thickness(0,3,4,0),
                Style = (Style)FindResource(actions.Children.Count == 0 ? "PrimaryButton" : "StudioSecondaryAction") };
            button.Click += (_,_) => { action(); EditMirror(); };
            actions.Children.Add(button);
            return button;
        }
        void Apply(PlanarMirror? value)
        {
            mirrorUndo.Push(mirror);
            mirrorRedo.Clear();
            mirror = value;
        }
        var apply = ActionButton(mirror == null ? "Attach" : "Apply", false, () => Apply(draft));
        ActionButton("Remove", mirror != null, () => Apply(null));
        ActionButton("Undo", mirrorUndo.Count > 0, () => { mirrorRedo.Push(mirror); mirror = mirrorUndo.Pop(); });
        ActionButton("Redo", mirrorRedo.Count > 0, () => { mirrorUndo.Push(mirror); mirror = mirrorRedo.Pop(); });

        void Refresh()
        {
            apply.IsEnabled = false;
            sketch.Children.Clear();
            coverage.Text = horizontal.Text = vertical.Text = "—";
            if (target.SelectedValue is not string id) { summary.Text = "Select an installed camera."; return; }
            var v = new double[8];
            for (int i=0; i<v.Length; i++)
                if (!double.TryParse(inputs[i].Text, NumberStyles.Float, CultureInfo.CurrentCulture, out v[i]))
                { summary.Text = "Enter numeric dimensions and pose."; return; }
            draft = new(id,v[0],v[1],v[2],v[3],v[4],v[5],v[6],v[7]);
            try { draft.Validate(); }
            catch (InvalidDataException ex) { summary.Text = ex.Message; return; }
            if (cachedMirror != draft)
            {
                // robots/tello/body.xml and simulation/model/tello_camera_module.py
                static double Limit(double degrees) => Math.Tan(degrees*Math.PI/360);
                mirrorGeometry = id == "tello_forward"
                    ? new(draft,Limit(46.60)*1280/720,Limit(46.60))
                    : new(draft,Limit(66),Limit(41));
                cachedMirror = draft;
            }
            var g = mirrorGeometry!;
            summary.Text = "";
            coverage.Text = $"{g.Coverage} · {g.Percent:F2}%";
            horizontal.Text = $"{g.Horizontal:F2}°";
            vertical.Text = $"{g.Vertical:F2}°";
            var accent = (Brush)FindResource("WorkspaceAccent");
            var muted = (Brush)FindResource("Muted");
            var extent = g.Plane.Forward*(draft.Height/2);
            var across = g.Plane.Left*(draft.Width/2);
            var scale = Math.Min(64/(Math.Abs(draft.X)+Math.Abs(extent.X)+Math.Abs(across.X)),
                40/(Math.Abs(draft.Z)+Math.Abs(extent.Z)+Math.Abs(across.Z)));
            sketch.Children.Add(new System.Windows.Shapes.Path { Stroke=muted, StrokeThickness=1.5,
                Fill=(Brush)FindResource("Well"), Data=Geometry.Parse(
                    "M32,34 H42 L46,29 H56 L60,34 H67 V58 H32 Z M67,40 L78,36 V56 L67,52 Z M38,40 H45") });
            sketch.Children.Add(new Line { X1=78,Y1=46,X2=178,Y2=46,Stroke=muted,StrokeDashArray=new(){4,3} });
            if (g.Hit(new(1,0,0),out var hit))
            {
                var start = new Point(78+hit.X*scale,46);
                var ray = new Vector(g.Virtual.Forward.X,-g.Virtual.Forward.Z);
                sketch.Children.Add(new Line { X1=78,Y1=46,X2=start.X,Y2=46,Stroke=accent,StrokeThickness=2 });
                if (ray.Length > .001)
                {
                    var end = start+40*ray;
                    ray.Normalize();
                    var wing = new Vector(-ray.Y,ray.X)*4;
                    sketch.Children.Add(new Line { X1=start.X,Y1=start.Y,X2=end.X,Y2=end.Y,Stroke=accent,StrokeThickness=2 });
                    sketch.Children.Add(new Polygon { Fill=accent, Points=new(){end,end-8*ray+wing,end-8*ray-wing} });
                }
            }
            var outline = new Polygon { Stroke=(Brush)FindResource("Text"), StrokeThickness=2 };
            foreach (var (u,w) in new[] { (-1,-1),(1,-1),(1,1),(-1,1) })
            {
                var p = g.Plane.Transform(new(u*draft.Height/2,w*draft.Width/2,0));
                outline.Points.Add(new(78+p.X*scale,46-p.Z*scale));
            }
            sketch.Children.Add(outline);
            apply.IsEnabled = draft != mirror;
        }
        preset.SelectionChanged += (_,_) =>
        {
            if (preset.SelectedIndex > 0)
                inputs[0].Text = inputs[1].Text = preset.SelectedIndex == 1 ? "18" : "20";
        };
        foreach (var input in inputs)
        {
            input.TextChanged += (_,_) => Refresh();
            input.GotKeyboardFocus += (_,_) => { if (inputs.IndexOf(input)<2) preset.SelectedIndex = 0; };
        }
        target.SelectionChanged += (_,_) => Refresh();
        Refresh();
    }
}
