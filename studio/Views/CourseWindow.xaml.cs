using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace ManeuverStudio;

public partial class CourseWindow : Window
{
    private readonly List<CourseObject> course;
    internal CourseObject[] Course => course.ToArray();

    internal CourseWindow(CourseObject[] existing)
    {
        InitializeComponent();
        course = [.. existing];
        Refresh(0);
    }

    private void Refresh(int selected)
    {
        Objects.ItemsSource = course.Select((item, index) => FormattableString.Invariant(
            $"{index + 1:D2}   {item.Kind,-9}   X {item.X:0.###}     Y {item.Y:0.###}     Z {item.Z:0.###}     {item.YawDeg:0.#}°")).ToArray();
        Objects.SelectedIndex = Math.Min(selected, course.Count - 1);
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Objects.SelectedIndex < 0)
            return;
        var item = course[Objects.SelectedIndex];
        PositionX.Text = item.X.ToString(CultureInfo.InvariantCulture);
        PositionY.Text = item.Y.ToString(CultureInfo.InvariantCulture);
        PositionZ.Text = item.Z.ToString(CultureInfo.InvariantCulture);
        CourseStatus.Text = "";
    }

    private void AddGate(object sender, RoutedEventArgs e) => Add("gate", 1.65);
    private void AddObstacle(object sender, RoutedEventArgs e) => Add("obstacle", 0.25);

    private void Add(string kind, double z)
    {
        var x = course.Count == 0 ? 1 : course.Max(item => item.X) + 1.3;
        course.Add(new CourseObject(kind, x, kind == "gate" ? 0 : 1, z));
        Refresh(course.Count - 1);
    }

    private bool CommitPosition()
    {
        var index = Objects.SelectedIndex;
        if (index < 0)
            return true;
        static double Number(TextBox field) =>
            double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
                ? value : double.NaN;
        var moved = course[index] with { X = Number(PositionX), Y = Number(PositionY), Z = Number(PositionZ) };
        try
        {
            moved.Validate();
            course[index] = moved;
            Refresh(index);
            return true;
        }
        catch (InvalidDataException ex)
        {
            CourseStatus.Text = ex.Message;
            return false;
        }
    }

    private void MoveSelected(object sender, RoutedEventArgs e) => CommitPosition();
    private void ApplyCourse(object sender, RoutedEventArgs e)
    {
        if (CommitPosition())
            DialogResult = true;
    }

    private void RemoveSelected(object sender, RoutedEventArgs e)
    {
        var index = Objects.SelectedIndex;
        if (index < 0)
            return;
        course.RemoveAt(index);
        Refresh(index);
    }
}
