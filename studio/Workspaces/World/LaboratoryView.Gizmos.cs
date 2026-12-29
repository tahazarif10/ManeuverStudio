using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private record Handle(int Axis, bool Plane, Geometry Shape);
    private readonly List<Handle> handles=[];
    private Handle? handle;
    private Point dragPixel;
    private Point3D pivot;
    private Vector3D[] basis=[];
    private double handleLength;
    private readonly Pen pickPen=new(Brushes.Black,14);

    private Point Project(Point3D world)
    {
        var f=Forward(current);
        var right=Vector3D.CrossProduct(f,Unit(2));
        right.Normalize();
        double depth=Vector3D.DotProduct(world-Lens.Position,f);
        double factor=Stage.ActualWidth/(2*Math.Tan(Lens.FieldOfView*Math.PI/360)*Math.Max(.02,depth));
        return new(Stage.ActualWidth*.5+Vector3D.DotProduct(world-Lens.Position,right)*factor,
            Stage.ActualHeight*.5-Vector3D.DotProduct(world-Lens.Position,Vector3D.CrossProduct(right,f))*factor);
    }

    private static Geometry PolygonOf(IEnumerable<Point> points,bool closed=true)
    {
        var result=new StreamGeometry();
        using var c=result.Open();
        bool first=true;
        foreach (var p in points)
        {
            if (first) c.BeginFigure(p,closed,closed);
            else c.LineTo(p,true,false);
            first=false;
        }
        return result;
    }

    private static List<Point> Contour(IEnumerable<Point> projected)
    {
        var points=projected.Distinct().OrderBy(p=>p.X).ThenBy(p=>p.Y).ToArray();
        var hull=new List<Point>();
        void Half(IEnumerable<Point> sorted)
        {
            int start=hull.Count;
            foreach (var p in sorted)
            {
                while (hull.Count>=start+2 && Vector.CrossProduct(hull[^1]-hull[^2],p-hull[^1])<=0)
                    hull.RemoveAt(hull.Count-1);
                hull.Add(p);
            }
            if (hull.Count>start) hull.RemoveAt(hull.Count-1);
        }
        Half(points);
        Half(points.Reverse());
        return hull;
    }

    private void LineArt(Geometry shape,Brush brush,double thickness,Brush? fill=null)
    {
        Overlay.Children.Add(new Path {Data=shape,Stroke=brush,StrokeThickness=thickness,Fill=fill,
            StrokeLineJoin=PenLineJoin.Round,StrokeEndLineCap=PenLineCap.Round});
    }

    private void Caption(string text,Point at,Brush color,bool badge=false)
    {
        var label=new TextBlock {Text=text,Foreground=color,FontSize=badge ? 13 : 17,FontWeight=FontWeights.SemiBold};
        var border=new Border {Child=label,CornerRadius=new CornerRadius(6),Padding=badge ? new Thickness(12,4,12,4) : new Thickness(),
            Background=badge ? new SolidColorBrush(Color.FromArgb(230,13,18,27)) : null};
        border.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
        Canvas.SetLeft(border,at.X-border.DesiredSize.Width/2);
        Canvas.SetTop(border,at.Y-border.DesiredSize.Height/2);
        Overlay.Children.Add(border);
    }

    private readonly ScaleTransform toolScale=new();

    private void RevealTools()
    {
        StudioMotion.Reveal(Overlay,160,.25);
        if (!StudioMotion.Enabled || handles.Count==0) return;
        toolScale.BeginAnimation(ScaleTransform.ScaleXProperty,null);
        toolScale.BeginAnimation(ScaleTransform.ScaleYProperty,null);
        toolScale.ScaleX=toolScale.ScaleY=.9;
        StudioMotion.Move(toolScale,ScaleTransform.ScaleXProperty,1,160);
        StudioMotion.Move(toolScale,ScaleTransform.ScaleYProperty,1,160);
    }

    private void DrawTools(LabObject? previewItem=null)
    {
        if (!editingReady) return;
        Dimensions.Children.Clear();
        Overlay.Children.Clear();
        handles.Clear();
        if (DrawWorldRobotTools()) return;
        if (placement!=null && pending!=null)
        {
            var p=Project((Point3D)pending[^1].Position);
            LineArt(new EllipseGeometry(p,9,9),valid ? Brushes.Aquamarine : Brushes.Red,1.5);
            return;
        }
        if (Active is not {Visible:true} active || Stage.ActualWidth<1) return;
        var scene=pending??Objects;
        var item=previewItem??scene.First(o=>o.Id==active.Id);
        var frame=item.Transform;
        var center=groupMotion?.Pivot ?? frame.Transform(new Point3D(0,0,item.Asset.Bounds.SizeZ/2));
        if (groupMotion!=null && handle!=null && tool==Tool.Move)
            center+=item.Position-active.Position;
        double depth=Vector3D.DotProduct(center-Lens.Position,Forward(current));
        if (depth<=.04) return;
        var screen=Project(center);
        double top=screen.Y;
        var color=pending!=null && !valid ? Brushes.OrangeRed : Brushes.Aquamarine;
        foreach (var o in scene.Where(o=>o.Visible && selected.Contains(o.Id)))
        {
            var source=o.Id==active.Id ? item : o;
            var transform=source.Transform;
            var hulls=source.Asset.Geometry.CollisionHulls;
            IEnumerable<Point> Points(MeshGeometry3D h) => h.Positions.Select(p=>Project(transform.Transform(p)));
            // All hulls wind the same way. Outline their union so feet, joins and
            // openings follow the silhouette without internal construction edges.
            var silhouette=new GeometryGroup {FillRule=FillRule.Nonzero};
            foreach (var contour in hulls.Select(h=>Contour(Points(h))))
            {
                if (contour.Count<3) continue;
                silhouette.Children.Add(PolygonOf(contour));
                if (o.Id==active.Id) top=Math.Min(top,contour.Min(p=>p.Y));
            }
            LineArt(silhouette.GetOutlinedPathGeometry(),color,1.15);
            // The through-outline should never strike through a printed tag.
            if (source.Markers.Length>0)
            {
                var clip=new GeometryGroup {FillRule=FillRule.EvenOdd};
                clip.Children.Add(new RectangleGeometry(new Rect(Stage.RenderSize)));
                foreach (var tag in source.Markers)
                {
                    var plane=source.MarkerFrame(tag);
                    double r=tag.OuterRadius;
                    Point Corner(int a,int b)=>Project(plane.Transform(new Point3D(a*r,b*r,tag.Plate ? .009 : .0015)));
                    clip.Children.Add(PolygonOf([Corner(-1,-1),Corner(1,-1),Corner(1,1),Corner(-1,1)]));
                }
                Overlay.Children[Overlay.Children.Count-1].Clip=clip;
            }
        }
        foreach (var tag in item.Markers)
        {
            double extent=tag.OuterRadius;
            var tagFrame=item.MarkerFrame(tag);
            foreach (double a in new[]{-extent,extent})
            foreach (double b in new[]{-extent,extent})
                top=Math.Min(top,Project(tagFrame.Transform(new Point3D(a,b,.01))).Y);
        }
        if (groupMotion==null && !item.StandaloneMarker && editingDimensions && pendingMarker==null && handle==null)
        {
            DrawDimensions(item);
            return;
        }
        Caption(item.Name,new(screen.X,Math.Max(65,top-20)),Brushes.White,true);
        if (pendingMarker!=null)
        {
            if (markerPoint is {} target)
            {
                var p=Project(target);
                LineArt(new LineGeometry(p-new Vector(38,0),p+new Vector(38,0)),color,1);
                LineArt(new LineGeometry(p-new Vector(0,38),p+new Vector(0,38)),color,1);
            }
            return;
        }
        if (tool==Tool.Select || groupMotion is { Editable:false } || (groupMotion!=null && tool==Tool.Scale)
            || scene.Any(o=>IsLocked(o) && selected.Contains(o.Id))) return;
        if (handle==null)
        {
            pivot=center;
            handleLength=2*depth*Math.Tan(Lens.FieldOfView*Math.PI/360)*78/Stage.ActualWidth;
            basis=Enumerable.Range(0,3).Select(i=>Space.SelectedIndex==1 || tool==Tool.Scale
                ? item.Frame.Transform(Unit(i)) : Unit(i)).ToArray();
        }
        int firstTool=Overlay.Children.Count;
        toolScale.CenterX=screen.X;
        toolScale.CenterY=screen.Y;
        Point Offset(Vector3D offset) => Project(center+offset*handleLength);
        for (int i=0;i<3;i++)
        {
            var axis=basis[i];
            var u=basis[(i+1)%3];
            var v=basis[(i+2)%3];
            var paint=handle?.Axis==i ? Brushes.White : axes[i];
            if (tool==Tool.Rotate)
            {
                var ring=PolygonOf(Enumerable.Range(0,97).Select(j=>
                    Offset(u*Math.Cos(j*Math.Tau/96)+v*Math.Sin(j*Math.Tau/96))),false);
                LineArt(ring,paint,2.5);
                handles.Add(new(i,false,ring));
                Caption(axisNames[i],Offset(u*1.16),paint);
                continue;
            }
            if (tool==Tool.Move)
            {
                var plane=PolygonOf([Offset((u+v)*.08),Offset(u*.34+v*.08),Offset((u+v)*.34),Offset(u*.08+v*.34)]);
                var fill=paint.Clone();
                fill.Opacity=.28;
                LineArt(plane,paint,1,fill);
                handles.Add(new(i,true,plane));
            }
            var end=Offset(axis);
            var delta=end-screen;
            if (delta.Length<3) continue;
            double projectedLength=delta.Length;
            delta.Normalize();
            // Keep a foreshortened axis selectable even at grazing angles.
            if (projectedLength<54) end=screen+delta*54;
            var tangent=new Vector(-delta.Y,delta.X);
            var shaft=new LineGeometry(screen,end);
            LineArt(shaft,Brushes.Black,4);
            LineArt(shaft,paint,2.6);
            Geometry cap=tool==Tool.Move
                ? PolygonOf([end+delta*5,end-delta*12+tangent*6,end-delta*12-tangent*6])
                : new RectangleGeometry(new Rect(end-new Vector(5,5),new Size(10,10)));
            LineArt(cap,paint,1,paint);
            handles.Add(new(i,false,shaft));
            Caption(axisNames[i],end+delta*16,paint);
        }
        if (tool!=Tool.Rotate)
        {
            var hub=new RectangleGeometry(new Rect(screen-new Vector(6,6),new Size(12,12)),2,2);
            LineArt(hub,Brushes.Silver,1,Brushes.White);
            handles.Add(new(3,false,hub));
        }
        for (int i=firstTool;i<Overlay.Children.Count;i++)
            Overlay.Children[i].RenderTransform=toolScale;
    }

    private bool StartHandle(Point pt)
    {
        handle=handles.LastOrDefault(h=>h.Shape.FillContains(pt) || h.Shape.StrokeContains(pickPen,pt));
        if (handle==null) return false;
        Stop();
        goal=current;
        dragPixel=pt;
        Stage.Focus();
        Stage.CaptureMouse();
        return true;
    }

    private Vector3D PlaneVector(Point pixel,Vector3D normal)
    {
        var (eye,ray)=RayAt(pixel);
        double dot=Vector3D.DotProduct(normal,ray);
        if (Math.Abs(dot)<1e-6) return new();
        return eye+ray*(Vector3D.DotProduct(pivot-eye,normal)/dot)-pivot;
    }

    internal static Vector3D Euler(Matrix3D m, bool precise=false)
    {
        double cosY=Math.Sqrt(m.M11*m.M11+m.M12*m.M12);
        bool singular=precise ? cosY<1e-12 : Math.Abs(m.M13)>.9999999;
        double y=precise ? Math.Atan2(-m.M13,cosY) : Math.Asin(Math.Clamp(-m.M13,-1,1));
        double x=singular ? 0 : Math.Atan2(m.M23,m.M33);
        double z=singular ? Math.Atan2(-m.M21,m.M22) : Math.Atan2(m.M12,m.M11);
        return new Vector3D(x,y,z)*(180/Math.PI);
    }

    private void DragHandle(Point pt)
    {
        if (handle==null || Active==null) return;
        int index=handle.Axis;
        var axis=index==3 ? Unit(2) : basis[index];
        Vector3D delta=new();
        double degrees=0, factor=1;
        if (tool==Tool.Rotate)
        {
            var a=PlaneVector(dragPixel,axis);
            var b=PlaneVector(pt,axis);
            degrees=Quantize(Math.Atan2(Vector3D.DotProduct(axis,Vector3D.CrossProduct(a,b)),Vector3D.DotProduct(a,b))*180/Math.PI,AngleIncrement);
        }
        else if (tool==Tool.Move && (handle.Plane || index==3))
        {
            var diff=PlaneVector(pt,axis)-PlaneVector(dragPixel,axis);
            foreach (var direction in index==3 ? new[]{Unit(0),Unit(1)} : basis)
                delta+=direction*Quantize(Vector3D.DotProduct(diff,direction),Step);
        }
        else
        {
            var view=Lens.Position-pivot;
            var n=Vector3D.CrossProduct(axis,Vector3D.CrossProduct(view,axis));
            var length=Vector3D.DotProduct(PlaneVector(pt,n)-PlaneVector(dragPixel,n),axis);
            if (tool==Tool.Move) delta=axis*Quantize(length,Step);
            else factor=Math.Max(.01,1+Quantize(index==3 ? (dragPixel.Y-pt.Y)/90 : length/handleLength,ScaleIncrement));
        }
        LabObject Change(LabObject o)
        {
            if (!selected.Contains(o.Id)) return o;
            if (tool==Tool.Move) return o with {Position=o.Position+delta};
            if (tool==Tool.Scale)
                return o with {Scale=index==3 ? o.Scale*factor : o.Scale+Unit(index)*Component(o.Scale,index)*(factor-1)};
            var m=o.Frame;
            m.RotateAt(new Quaternion(axis,degrees),pivot);
            return o with {Rotation=Euler(m),Position=new Vector3D(m.OffsetX,m.OffsetY,m.OffsetZ)};
        }
        if (groupMotion is {} motion)
        {
            var transform=Matrix3D.Identity;
            if (tool==Tool.Move) transform.Translate(delta);
            else if (tool==Tool.Rotate) transform.RotateAt(new Quaternion(axis,degrees),pivot);
            (pending,pendingGroups)=motion.Apply(transform);
        }
        else pending=Objects.Select(Change).ToArray();
        var error=Check(pending);
        valid=error==null;
        string feedback=tool switch
        {
            Tool.Rotate=>$"{degrees:F1}°",
            Tool.Scale=>$"× {factor:F2}",
            _=>$"{delta.X:F2}, {delta.Y:F2}, {delta.Z:F2} m"
        };
        StatusText=error??(Snap.IsChecked==true ? $"Snapped · {feedback}" : feedback);
        RenderScene(pending);
        UpdateValues(pending.First(o=>o.Id==selected[^1]));
    }
}
