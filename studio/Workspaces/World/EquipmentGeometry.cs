using System.Windows.Media.Media3D;

namespace ManeuverStudio;

internal sealed partial class AssetGeometry
{
    public void Generate(LabObject item)
    {
        double V(string key)=>item.Value(key);
        switch (item.AssetId)
        {
            case "gate":
                RaceGate(V("width"),V("height"),V("frame"),V("base"),V("depth"),V("foot"),V("sole"));
                break;
            case "ring":
                double r=V("diameter")/2,t=V("tube"),x=V("spacing")/2;
                double center=V("support")+r+t;
                double top=center-Math.Sqrt(Math.Max(0,(r+t/2)*(r+t/2)-x*x));
                Supports(x,V("foot"),V("sole"),top,Math.Min(.045,V("foot")));
                Hoop(r+t/2,center,1.375*t,t,Orange);
                break;
            case "tunnel":
                Tube(V("length"),V("diameter")/2,V("wall"),(int)V("ribs"),V("pitch"));
                break;
            case "pad":
                Landing(V("width"),V("length"),V("thickness"),V("circle")==1,(int)V("symbol"),(int)V("number"));
                break;
            case "cone":
                double h=V("height"),bottom=V("base")/2,tip=V("tip")/2,band=V("band");
                int bands=(int)V("bands");
                double baseHeight=h*2/29;
                Box(0,0,baseHeight/2,bottom*2.4,bottom*2.4,baseHeight,Graphite);
                double Radius(double z)=>bottom+(tip-bottom)*(z-baseHeight)/(h-baseHeight);
                double start=baseHeight, gap=(h-baseHeight-bands*band)/(bands+1);
                for (int i=0;i<=bands;i++)
                {
                    Round(Radius(start),Radius(start+gap),start,gap,Orange);
                    start+=gap;
                    if (i==bands) break;
                    Round(Radius(start),Radius(start+band),start,band,White);
                    start+=band;
                }
                break;
            case "wall":
                Box(0,0,V("height")/2,V("width"),V("depth"),V("height"),"#ADB7C4");
                break;
            case "box": PanelBox(V("width"),V("depth"),V("height")); break;
            case "sphere": Round(V("diameter")/2,0,0,V("diameter"),"#42D1AC",true); break;
            case "cylinder": Capped(V("radius"),V("height")); break;
            case "ramp": Ramp(V("length"),V("width"),V("height")); break;
        }
    }

    private void Supports(double x,double length,double width,double height,double depth)
    {
        double sole=Math.Min(.05,height*.45);
        foreach (int side in new[]{-1,1})
        {
            Box(side*x,0,sole/2,width,length,sole,"#50545B");
            Box(side*x,0,(height+sole)/2,width*.84,depth,height-sole,Graphite);
            foreach (int end in new[]{-1,1})
                Box(side*x,end*(length*.5-.006),sole*.51,width,.012,sole*1.02,Graphite);
        }
    }

    private void RaceGate(double width,double height,double t,double z,double depth,double foot,double sole)
    {
        double x=(width+t)/2,high=z+t+height;
        Supports(x,foot,sole,z,depth);
        // Keep the four marker-bearing hulls last, in the same order as the stock gate.
        var stripes=new MeshGeometry3D();
        var bolts=new MeshGeometry3D();
        foreach (int side in new[]{-1,1})
        {
            double rail=side<0 ? z : high;
            Box(side*x,0,z+t+height/2,t,depth,height,Mint);
            Box(0,0,rail+t/2,width+2*t,depth,t,Mint);
            foreach (int face in new[]{-1,1})
            {
                double y=face*(depth/2+.0006);
                void Stripe(double a,double b,double w,double h,double dx,double dz)
                {
                    Point3D[] p=[new(a,y,b),new(a+w,y,b+dz),new(a+w+dx,y,b+dz+h),new(a+dx,y,b+h)];
                    if (face==1) Array.Reverse(p);
                    Face(stripes,p);
                }
                double sw=Math.Min(width*.07,t*1.3);
                foreach (double offset in new[]{0,sw*1.55})
                    Stripe(-side*width*.28+offset-sw,rail,sw,t,sw*.82,0);
                double sh=Math.Min(height*.09,t*1.35);
                foreach (double offset in new[]{0,sh*1.55})
                    Stripe(side*x-t/2,z+t+height*.43+offset,t,sh,0,sh*.8);
                foreach (double boltZ in new[]{z+t*.5,high+t*.5})
                {
                    Point3D Rim(int j)=>new(side*x+t*.14*Math.Cos(j*Math.PI/8),y,boltZ+t*.14*Math.Sin(j*Math.PI/8));
                    for (int i=0;i<16;i++) Face(bolts,new(side*x,y,boltZ),Rim(i),Rim(i-face));
                }
            }
        }
        Add(stripes,White,false);
        Add(bolts,"#18222A",false);
    }

    private void Tube(double length,double radius,double wall,int ribs,double pitch)
    {
        double center=radius+wall+.01;
        Hoop(radius+wall/2,center,length,wall,"#2763B9");
        var liner=new MeshGeometry3D();
        Point3D P(int i,double y)
        {
            double a=(i+.5)*Math.Tau/48;
            double r=(radius-.0006)/Math.Cos(Math.PI/48);
            return new(r*Math.Sin(a),y,center+r*Math.Cos(a));
        }
        for (int i=0;i<48;i++)
            Face(liner,P(i,-length/2),P(i,length/2),P(i+1,length/2),P(i+1,-length/2));
        Add(liner,"#112D61",false);
        for (int i=0;i<ribs;i++) Hoop(center-.005,center,.02,.01,"#9DB1C9",(i-(ribs-1)*.5)*pitch);
    }

    private void Landing(double w,double l,double h,bool circle,int symbol,int number)
    {
        if (circle) Round(w/2,w/2,0,h,Orange);
        else Box(0,0,h/2,w,l,h,Orange);
        if (symbol==2) return;
        var ink=new MeshGeometry3D();
        double unit=Math.Min(w,l);
        Point3D P(double x,double y)=>new(x*unit,y*unit,h+.00035);
        Point3D Arc(int i,double r)=>P(r*Math.Cos(i*Math.Tau/64),r*Math.Sin(i*Math.Tau/64));
        for (int i=0;i<64;i++) Face(ink,Arc(i,.31),Arc(i,.34),Arc(i+1,.34),Arc(i+1,.31));
        void Stroke(double x,double y,double dx,double dy)=>Face(ink,P(x,y),P(x+dx,y),P(x+dx,y+dy),P(x,y+dy));
        if (symbol==0)
        {
            foreach (double x in new[]{-.14,.08}) Stroke(x,-.16,.06,.32);
            Stroke(-.08,-.03,.16,.06);
        }
        else
        {
            string digits=number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            int[] mask=[63,6,91,79,102,109,125,7,127,111];
            for (int i=0;i<digits.Length;i++)
            {
                int bits=mask[digits[i]-'0'];
                double a=(i-(digits.Length-1)*.5)*.216-.083;
                if ((bits&1)!=0) Stroke(a,.13,.166,.035);
                if ((bits&2)!=0) Stroke(a+.131,.0175,.035,.1125);
                if ((bits&4)!=0) Stroke(a+.131,-.13,.035,.1125);
                if ((bits&8)!=0) Stroke(a,-.165,.166,.035);
                if ((bits&16)!=0) Stroke(a,-.13,.035,.1125);
                if ((bits&32)!=0) Stroke(a,.0175,.035,.1125);
                if ((bits&64)!=0) Stroke(a,-.0175,.166,.035);
            }
        }
        Add(ink,White,false);
    }

    // Six convex pyramids partition a box without adding a shell or decal offset.
    public void PanelBox(double width,double depth,double height)
    {
        Point3D P(int i)=>new((i%2-.5)*width,((i>>1)%2-.5)*depth,(i>>2)*height);
        int[][] faces=[[0,1,5,4],[3,2,6,7],[2,0,4,6],[1,3,7,5],[4,5,7,6],[2,3,1,0]];
        foreach (var face in faces)
        {
            var mesh=new MeshGeometry3D();
            Face(mesh,face.Select(P).ToArray());
            for (int i=0;i<4;i++) Face(mesh,P(face[(i+1)%4]),P(face[i]),new(0,0,height/2));
            Add(mesh,"#5DA3E8");
        }
    }

    public void Capped(double radius,double height)
    {
        double cap=Math.Min(.005,height*.15);
        Round(radius,radius,cap,height-2*cap,"#E7B567");
        Round(radius,radius,0,cap,"#E7B567");
        Round(radius,radius,height-cap,cap,"#E7B567");
    }
}
