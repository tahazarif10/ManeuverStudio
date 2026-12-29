using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Shapes;

namespace ManeuverStudio;

public partial class LaboratoryView
{
    private bool animateDimensions;

    private void DrawDimensions(LabObject item)
    {
        double w=Stage.ActualWidth,h=Stage.ActualHeight;
        if (w<150 || h<140) return;
        bool animate=animateDimensions && StudioMotion.Enabled;
        animateDimensions=false;
        var used=new List<Rect>();
        // Keep mounted tags legible when the part is viewed from above.
        foreach (var tag in item.Markers)
        {
            var plane=item.MarkerFrame(tag);
            double radius=tag.TotalSize/2;
            Rect area=Rect.Empty;
            foreach (int i in new[]{-1,1})
            foreach (int j in new[]{-1,1})
                area.Union(Project(plane.Transform(new Point3D(i*radius,j*radius,.009))));
            if (area.Width<w*.7 && area.Height<h*.7) used.Add(area);
        }
        if (DirectValue.IsVisible)
            used.Add(new Rect(Canvas.GetLeft(DirectValue),Canvas.GetTop(DirectValue),106,30));
        var frame=item.Transform;
        var bounds=item.Asset.Bounds;
        double x=bounds.SizeX/2,y=bounds.SizeY/2,z=bounds.SizeZ;
        double V(string key)=>item.Value(key);
        Point Screen(Point3D local)=>Project(frame.Transform(local));

        if (highlight!=null)
        {
            // Keep highlight geometry in the editor canvas, outside exported parts.
            var group=new GeometryGroup {FillRule=FillRule.Nonzero};
            var hulls=item.Asset.Geometry.CollisionHulls;
            for (int i=0;i<hulls.Count;i++)
            {
                bool relevant=(item.AssetId,highlight) switch
                {
                    ("gate","foot" or "sole" or "base")=>i<hulls.Count-4,
                    ("gate","width")=>i==hulls.Count-4 || i==hulls.Count-2,
                    ("gate","height")=>i==hulls.Count-3 || i==hulls.Count-1,
                    ("gate",_)=>i>=hulls.Count-4,
                    ("ring","diameter" or "tube")=>i>=hulls.Count-48,
                    ("ring",_)=>i<hulls.Count-48,
                    ("tunnel","ribs" or "pitch")=>i>=48,
                    ("tunnel",_)=>i<48,
                    ("cone","band" or "bands")=>i>=2 && i%2==0,
                    _=>true
                };
                if (relevant) group.Children.Add(PolygonOf(Contour(hulls[i].Positions.Select(Screen))));
            }
            LineArt(group.GetOutlinedPathGeometry(),Brushes.Aquamarine,2,new SolidColorBrush(Color.FromArgb(42,80,250,195)));
        }

        void Measure(string key,Point3D a,Point3D b,Vector offset=default,Vector labelOffset=default,bool leader=false)
        {
            var field=Equipment.Fields(item.AssetId).First(f=>f.Key==key);
            if (DirectValue.IsVisible && ReferenceEquals(DirectValue.Tag,field)) return;
            Point p=Screen(a),q=Screen(b);
            bool hover=highlight==key;
            var mint=hover ? Brushes.White : Brushes.Aquamarine;
            if (Math.Max(p.X,q.X)<0 || Math.Min(p.X,q.X)>w || Math.Max(p.Y,q.Y)<0 || Math.Min(p.Y,q.Y)>h) return;
            var dir=q-p;
            if (dir.Length<28 || leader)
            {
                p+=dir*.5;
                q=p+new Vector(p.X>w*.75 ? -79 : 79,p.Y<115 ? 50 : -48);
                leader=true;
            }
            dir=q-p;
            dir.Normalize();
            var perpendicular=new Vector(-dir.Y,dir.X);
            var mid=p+(q-p)*.5+offset;
            string value=(Formatted(item,field)+" "+field.Unit).Trim();
            var text=new TextBlock {Text=value,FontSize=15,FontWeight=FontWeights.SemiBold,Foreground=Brushes.White};
            var label=new Button {Style=(Style)Resources["MiniAction"],Content=text,Padding=new Thickness(7,1,7,1),
                BorderBrush=mint,BorderThickness=new Thickness(1),Background=new SolidColorBrush(Color.FromArgb(242,11,18,28)),
                Cursor=System.Windows.Input.Cursors.IBeam,ToolTip="Edit "+field.Label.ToLowerInvariant(),IsEnabled=!item.Locked};
            AutomationProperties.SetAutomationId(label,"Dimension_"+key);
            AutomationProperties.SetName(label,field.Label+" "+value);
            label.Measure(new Size(140,32));
            double width=Math.Min(140,Math.Max(64,label.DesiredSize.Width+4));
            Point aim=(leader ? q : mid)+labelOffset;
            Rect box=Rect.Empty;
            for (int i=0;i<27;i++)
            {
                double d=i%2==0 ? 1 : -1;
                box=new Rect(Math.Clamp(aim.X-width/2+(i>12 ? d*width : 0),4,w-width-4),
                    Math.Clamp(aim.Y-15+d*((i+1)/2%7)*33,54,h-44),width,30);
                if (!used.Any(other=>Rect.Inflate(other,3,2).IntersectsWith(box))) break;
                box=Rect.Empty;
            }
            if (box.IsEmpty) return;
            used.Add(box);
            var anchor=new Point(box.X+box.Width/2,box.Y+15);
            var lines=new Canvas {IsHitTestVisible=false};
            Dimensions.Children.Add(lines);
            void Segment(Point from,Point to,double thickness=1.6)
            {
                lines.Children.Add(new Line {X1=from.X,Y1=from.Y,X2=to.X,Y2=to.Y,Stroke=mint,StrokeThickness=hover ? thickness+1 : thickness+.4});
            }
            if (leader)
            {
                var joint=anchor+new Vector(p.X<anchor.X ? -width*.7 : width*.7,0);
                Segment(p,joint);
                Segment(joint,anchor);
                lines.Children.Add(new Path {Data=new EllipseGeometry(p,3,3),Fill=mint,Stroke=Brushes.White});
            }
            else
            {
                if (offset.Length>0) { Segment(p,p+offset+perpendicular*4,.9); Segment(q,q+offset+perpendicular*4,.9); }
                Segment(p+offset,q+offset);
                if ((anchor-mid).Length>12) Segment(mid,anchor,1);
                foreach (int side in new[]{-1,1})
                {
                    Point tip=(side>0 ? p : q)+offset;
                    Point end=tip+dir*(8*side);
                    lines.Children.Add(new Polygon {Fill=mint,Points=new PointCollection([tip,end+perpendicular*4,end-perpendicular*4])});
                }
            }
            label.Width=width;
            label.Height=30;
            Canvas.SetLeft(label,box.X);
            Canvas.SetTop(label,box.Y);
            Dimensions.Children.Add(label);
            label.Click+=(_,_)=>{
                DirectValue.Tag=field;
                DirectValue.Text=Formatted(item,field);
                DirectValue.Visibility=Visibility.Visible;
                Canvas.SetLeft(DirectValue,Math.Clamp(anchor.X-53,0,w-106));
                Canvas.SetTop(DirectValue,box.Y);
                DirectValue.Focus();
                DirectValue.SelectAll();
                label.Visibility=Visibility.Hidden;
            };
            if (animate)
            {
                var scale=new ScaleTransform(.04,.04,mid.X,mid.Y);
                lines.RenderTransform=scale;
                StudioMotion.Move(scale,ScaleTransform.ScaleXProperty,1,210);
                StudioMotion.Move(scale,ScaleTransform.ScaleYProperty,1,210);
                var translate=new TranslateTransform(0,5);
                label.RenderTransform=translate;
                int ms=160+Math.Min(5,used.Count)*15;
                StudioMotion.Move(translate,TranslateTransform.YProperty,0,ms);
                StudioMotion.Reveal(label,ms,0);
            }
        }

        switch (item.AssetId)
        {
            case "gate":
                var left=item.Asset.Geometry.CollisionHulls[^4].Bounds;
                var sill=item.Asset.Geometry.CollisionHulls[^3].Bounds;
                double u=V("width")/2,low=sill.Z+sill.SizeZ,high=low+V("height"),v=left.Y;
                Measure("width",new(-u,v,high-V("height")*.21),new(u,v,high-V("height")*.21));
                Measure("height",new(-u,v,low),new(-u,v,high),new(26,0),new(19,0));
                Measure("base",new(u*.61,v,0),new(u*.61,v,sill.Z),default,new(43,0));
                Measure("frame",new(u,v,high-.04),new(u+left.SizeX,v,high-.04),leader:true);
                if (highlight=="depth") Measure("depth",new(u,v,low),new(u,-v,low));
                break;
            case "ring":
                double c=V("support")+V("tube")+V("diameter")/2;
                Measure("diameter",new(-V("diameter")/2,0,c),new(V("diameter")/2,0,c));
                Measure("tube",new(0,0,z-V("tube")),new(0,0,z),leader:true);
                Measure("support",new(0,0,0),new(0,0,V("support")),default,new(40,0));
                Measure("spacing",new(-V("spacing")/2,-y,0),new(V("spacing")/2,-y,0),new(0,18));
                break;
            case "tunnel":
                double r=V("diameter")/2;
                Measure("diameter",new(-r,-y,z/2),new(r,-y,z/2));
                Measure("length",new(x,-y,z/2),new(x,y,z/2),new(0,29));
                Measure("wall",new(0,-y,z/2+r),new(0,-y,z/2+r+V("wall")),leader:true);
                Measure("pitch",new(0,-V("pitch")/2,z),new(0,V("pitch")/2,z),new(0,-21));
                break;
            case "ramp":
                Measure("length",new(-x,-y,0),new(x,-y,0),new(0,24));
                Measure("height",new(x,-y,0),new(x,-y,z),new(20,0));
                Measure("width",new(x,-y,z),new(x,y,z),new(0,-19));
                Measure("angle",new(-x,-y,0),new(x,-y,z),leader:true);
                break;
            case "sphere": Measure("diameter",new(-x,0,z/2),new(x,0,z/2)); break;
            case "cone":
                Measure("base",new(-V("base")/2,0,z*2/29),new(V("base")/2,0,z*2/29),new(0,23));
                Measure("tip",new(-V("tip")/2,0,z),new(V("tip")/2,0,z),leader:true);
                Measure("height",new(0,0,0),new(0,0,z),new(-84,0));
                if (V("bands")>0) Measure("band",new(0,0,z*.5),new(0,0,z*.5+V("band")),leader:true);
                break;
            case "cylinder":
                Measure("radius",new(0,0,z),new(x,0,z),new(0,-14));
                Measure("height",new(-x,0,0),new(-x,0,z),new(-20,0));
                break;
            case "pad":
                Measure("width",new(-x,0,z),new(x,0,z),new(0,48));
                if (V("circle")==0) Measure("length",new(-x,-y,z),new(-x,y,z),new(-17,0));
                Measure("thickness",new(x,0,0),new(x,0,z),leader:true);
                break;
            default:
                Measure("width",new(-x,-y,0),new(x,-y,0),new(0,22));
                Measure("height",new(-x,-y,0),new(-x,-y,z),new(-18,0));
                Measure("depth",new(x,-y,z),new(x,y,z),new(0,-20));
                break;
        }
        if (highlight is "sole" or "foot" && item.AssetId is "gate" or "ring")
        {
            var b=item.Asset.Geometry.CollisionHulls[0].Bounds;
            Measure(highlight,b.Location,b.Location+(highlight=="sole" ? Unit(0)*b.SizeX : Unit(1)*b.SizeY),new(0,12));
        }
    }
}
