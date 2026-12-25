using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Collections.Generic;

sealed class Face : FrameworkElement {
    public const int Size=416;
    const double C=Size/2;
    static readonly string[] Ink={"#00866D","#2169DF","#8247DE","#D8326D","#BE5909","#007F9E","#936000","#497510","#BF4435","#4950BC","#AF3345","#946115","#29657C","#006C68","#9E4714","#94610B","#8452A9","#866100","#924B34"};
    static readonly string[] Light={"#55E7BC","#73CBFF","#DD9FFF","#FF9FBD","#FFCB76","#71E5F7","#FFE677","#BEF578","#FFA995","#ABB5FF","#FF99A7","#FFDB97","#A0DFEE","#69F3E0","#FFC18D","#FFD076","#E5BBFF","#FFE961","#FFBCA5"};
    static readonly string[] Mid={"#0AB892","#4786FE","#A271FB","#F26090","#F59135","#0EB8D8","#DFAD11","#88BD3D","#F3705B","#727DF6","#E14C60","#E4A046","#4898AE","#16B8A9","#EB803E","#D89129","#BA81E6","#F0BE17","#C57554"};
    static readonly string[] FillTop={"#B0F2DA","#B3DCFF","#E0C8FF","#FFC7DA","#FFDEAD","#BBF5FF","#FFF6B2","#E3F9B9","#FFD5CA","#D8DEFF","#FFCDD4","#FFE8B8","#CFEDF6","#A0F0E6","#FFE2CD","#FFEAC2","#F4E3FF","#FFF6B6","#F6DFD4"};
    static readonly string[] FillEnd={"#63DBB7","#83B9FF","#C0A0FF","#FF91B3","#FFB461","#6BDBEE","#FFDC51","#B2E569","#FF9982","#A0ABFF","#FF8498","#FFC258","#89CDDD","#51D4C3","#FFAB70","#F9BA53","#D7AEFF","#FFE465","#EBA488"};
    static readonly string[] FillDark={"#16594F","#214B85","#513780","#863456","#81471D","#13546B","#695618","#405A21","#873E33","#353D82","#832D40","#73501C","#244B60","#104B50","#78421E","#684416","#593A76","#675513","#673C2F"};
    static readonly BitmapSource[] Avatars=new BitmapSource[Profiles.Count];
    static readonly BitmapSource[] grayAvatars=new BitmapSource[Profiles.Count];
    internal static BitmapSource Portrait(int i)=>Avatars[i]??(Avatars[i]=Icon(i));
    internal static BitmapSource Portrait(int i,bool gray)=>gray?
        grayAvatars[i]??(grayAvatars[i]=Monochrome(Portrait(i))):Portrait(i);
    static BitmapSource Monochrome(BitmapSource source){
        // Gray8 drops alpha. Preserve the premultiplied icon edges.
        int stride=source.PixelWidth*4;
        var pixels=new byte[source.PixelHeight*stride];
        if(source.Format!=PixelFormats.Pbgra32)
            source=new FormatConvertedBitmap(source,PixelFormats.Pbgra32,null,0);
        source.CopyPixels(pixels,stride,0);
        for(int p=0;p<pixels.Length;p+=4){
            byte y=(byte)((29*pixels[p]+150*pixels[p+1]+77*pixels[p+2]+128)>>8);
            pixels[p]=pixels[p+1]=pixels[p+2]=y;
        }
        var gray=BitmapSource.Create(source.PixelWidth,source.PixelHeight,96,96,PixelFormats.Pbgra32,null,pixels,stride);
        gray.Freeze();
        return gray;
    }
    static BitmapSource Icon(int i){
        string id=i==0?"Default":i.ToString("D2",CultureInfo.InvariantCulture);
        using(var stream=typeof(Face).Assembly.GetManifestResourceStream("avatars."+id+".ico")){
            if(stream==null)throw new InvalidDataException("缺少头像 "+id);
            var decoder=new IconBitmapDecoder(stream,BitmapCreateOptions.PreservePixelFormat,BitmapCacheOption.OnLoad);
            var image=new WriteableBitmap(decoder.Frames[0]);
            image.Freeze();
            return image;
        }
    }
    double Sweep=>360.0/BySlot.Length;
    static readonly int[] Slots={18,1,2,17,0,6,13,7,12,8,3,16,11,9,10,4,15,5,14};
    int[] BySlot;
    readonly double[] angles=new double[Profiles.Count];
    readonly double[] start=new double[Profiles.Count],span=new double[Profiles.Count];
    readonly Matrix[] inverse=new Matrix[Profiles.Count];
    readonly Geometry[] hits=new Geometry[Profiles.Count];
    int[] order;
    int compactMask=-1,weeklyMask,fiveMask;
    int liveMask;
    internal int openMask {
        get=>liveMask;
        set{
            if(value==liveMask)return;
            liveMask=value;
            InvalidateVisual();
        }
    }
    internal bool HideEmpty {get;private set;}
    internal bool centerHot;
    internal static bool Center(Point p)=>(p-new Point(C,C)).LengthSquared<=61*61;
    public Face(){
        RenderOptions.SetBitmapScalingMode(this,BitmapScalingMode.HighQuality);
        SetCount(Profiles.EnabledCount);
    }
    internal void SetCount(int count){
        if(count<2 || count>Profiles.Count)throw new ArgumentOutOfRangeException(nameof(count));
        BySlot=Enumerable.Range(0,count).OrderBy(i=>Slots[i]).ToArray();
        for(int k=0;k<count;k++)angles[BySlot[k]]=-90+k*Sweep;
        hover=-1;
        if(active>=count)active=-1;
        compactMask=-1;
        Reflow(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        InvalidateVisual();
    }
    internal void Filter(bool hide){
        if(HideEmpty==hide)return;
        HideEmpty=hide;
        ArrangeSectors(compactMask);
        InvalidateVisual();
    }
    bool Compact(int i)=>(compactMask & (1<<i))!=0;
    bool WeeklyEmpty(int i)=>(weeklyMask & (1<<i))!=0;
    internal bool Reflow(long now){
        int five=0,weekly=0;
        foreach(int i in BySlot){
            var q=quotas[i];
            if(q?.shortTerm?.LeftAt(now)==0)five|=1<<i;
            if(q?.week?.LeftAt(now)==0)weekly|=1<<i;
        }
        fiveMask=five;
        int mask=five|weekly;
        weeklyMask=weekly;
        if(mask==compactMask)return false;
        ArrangeSectors(mask);
        return true;
    }
    void ArrangeSectors(int mask){
        compactMask=mask;
        int empty=BySlot.Count(Compact),available=BySlot.Length-empty;
        // Small wheels already have quarter-circle or larger sectors.
        double narrow=empty==0 || BySlot.Length<=4?Sweep:Math.Max(Sweep*.98,(360.0-90*available)/empty);
        double wide=available==0?Sweep:(360-empty*narrow)/available;
        double angle=-90-Sweep/2;
        order=BySlot;
        if(HideEmpty && empty>0){
            order=BySlot.Where(i=>!Compact(i)).ToArray();
            wide=available==0?0:360.0/available;
            angle=-90-wide/2;
        }else if(empty>0 && available>0){
            // Center one contiguous bank at six o'clock. Clockwise across the
            // bottom runs right to left, so reverse the profile numbers there.
            angle=-90-wide*available/2;
            var usable=BySlot.Where(i=>!Compact(i)).ToArray();
            // Rotate the existing clockwise order to keep familiar positions.
            // If 04 is available, reserve one of the positions nearest the top.
            double best=double.MaxValue;
            int rotation=0;
            for(int k=0;k<available;k++){
                double score=0;
                for(int j=0;j<available;j++){
                    int id=usable[(j+k)%available];
                    double shift=Math.IEEERemainder(angle+(j+.5)*wide-angles[id],360);
                    score+=shift*shift*(Slots[id]==0?100:1);
                }
                if(score<best){best=score;rotation=k;}
            }
            order=usable.Skip(rotation).Concat(usable.Take(rotation))
                .Concat(BySlot.Where(Compact).OrderByDescending(i=>i)).ToArray();
        }
        LayoutSectors(angle,narrow,wide);
    }
    internal string relayAction,relayHint;
    internal void RelayTargets(Quota[] data,int[] targets){
        quotas=data;order=targets;compactMask=weeklyMask=0;
        hover=-1;active=order.Length>0?order[0]:-1;
        double width=360.0/Math.Max(1,order.Length);
        LayoutSectors(order.Length==2?-90:-90-width/2,width,width);
        InvalidateVisual();
    }
    void LayoutSectors(double angle,double narrow,double wide){
        Array.Clear(span,0,span.Length);
        Array.Clear(hits,0,hits.Length);
        foreach(int i in order){
            start[i]=angle;
            span[i]=Compact(i)?narrow:wide;
            hits[i]=Tile(190,span[i]);
            inverse[i]=new RotateTransform(-angle,C,C).Value;
            angle+=span[i];
        }
        if(hover>=0 && hits[hover]==null)hover=-1;
        Array.Clear(sectors,0,sectors.Length);
    }
    // One normal and one hover drawing per sector. Replacing a drawing releases
    // its previous data, even if the percentages change on every refresh.
    sealed class Sector {
        internal bool dark,active,live,completed,failed;
        internal int count;
        internal LimitFailure cause;
        internal double? left,week;
        internal int? minutes;
        internal long? weekReset;
        internal DrawingGroup art;
    }
    readonly Sector[] sectors=new Sector[2*Profiles.Count];
    public Quota[] quotas=new Quota[Profiles.Count];
    public int hover=-1, active=-1;
    public bool dark;
    public int[] running=new int[Profiles.Count];
    public bool[] completed=new bool[Profiles.Count];
    public bool[] failed=new bool[Profiles.Count];
    const string Navy="#0A2030",Gold="#FFCF45",Cyan="#37E8FF";
    static string Id(int i)=>i==0?"默认":i.ToString("D2");
    static readonly DrawingGroup[] alerts=new DrawingGroup[4];
    static void Warning(DrawingContext d,LimitFailure cause,double x,double y,double scale){
        if(cause==LimitFailure.None)return;
        int id=(int)cause;
        if(alerts[id]==null){
            var art=new DrawingGroup();
            using(var a=art.Open()){
                void Line(double x1,double y1,double x2,double y2,string color,double width){
                    var pen=new Pen(Paint(color),width){StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round};
                    a.DrawLine(pen,new Point(x1,y1),new Point(x2,y2));
                }
                void Cross(double cx,double cy,double r,double w){
                    Line(cx-r,cy-r,cx+r,cy+r,"#FFFFFF",w);
                    Line(cx-r,cy+r,cx+r,cy-r,"#FFFFFF",w);
                }
                if(cause==LimitFailure.Five){
                    a.DrawEllipse(Paint("#FF9932"),null,new Point(-1,-1),9.5,9.5);
                    Line(-1,-6,-1,-1,"#552400",2);
                    Line(-1,-1,-4,1,"#552400",2);
                    a.DrawEllipse(Paint("#E22843"),new Pen(Paint("#FFFFFF"),.9),new Point(6,5),5.5,5.5);
                    Cross(6,5,2,1.6);
                }else if(cause==LimitFailure.Week){
                    a.DrawRoundedRectangle(Paint("#F03461"),null,new Rect(-10,-9,20,19),4,4);
                    Line(-4.6,-10,-4.6,-6,"#FFFFFF",2);
                    Line(4.6,-10,4.6,-6,"#FFFFFF",2);
                    Line(-7,-3,7,-3,"#FFFFFF",1.5);
                    Cross(0,3.5,2.8,2);
                }else{
                    a.DrawEllipse(Paint("#9753D6"),null,new Point(),9.5,9.5);
                    Cross(0,0,3.3,2.4);
                }
            }
            art.Freeze();
            alerts[id]=art;
        }
        d.PushTransform(new TranslateTransform(x,y));
        d.PushTransform(new ScaleTransform(scale,scale));
        d.DrawDrawing(alerts[id]);
        d.Pop();d.Pop();
    }
    bool Lit(int i)=>hits[i]!=null && (openMask & (1<<i))!=0;
    int HiddenLive=>HideEmpty?openMask & compactMask:0;
    void Badge(DrawingContext d,int i){
        int count=running[i];
        if(count==0 && !completed[i] && !failed[i])return;
        var edge=Paint(dark?"#151B29":"#FFFFFF");
        if(completed[i]){
            d.DrawEllipse(Paint("#11C876"),new Pen(edge,1.6),new Point(26,10),7,7);
        }
        if(failed[i]){
            d.DrawEllipse(Paint("#DB4300"),new Pen(edge,1.6),new Point(-26,10),8.5,8.5);
            Text(d,"!",-26,9.5,13,"#FFFFFF",true);
        }
        if(count<0){
            d.DrawEllipse(edge,null,new Point(20,-20),8,8);
            Text(d,"?",20,-20,12,Primary,true);
        }
        if(count<=0)return;
        string text=count>99?"99+":count.ToString();
        double w=count<10?21:count<100?26:32;
        d.DrawRoundedRectangle(Paint("#E92343"),new Pen(edge,2),new Rect(20-w/2,-30.5,w,21),10.5,10.5);
        Text(d,text,20,-20.5,count>99?11:13,"#FFFFFF",true);
    }
    static readonly Dictionary<(string,double),SolidColorBrush> brushes=new Dictionary<(string,double),SolidColorBrush>();
    static Color Col(string s)=>(Color)ColorConverter.ConvertFromString(s);
    static SolidColorBrush Paint(string color,double a=1) {
        if(!brushes.TryGetValue((color,a),out var b)){
            b=new SolidColorBrush(Col(color)){Opacity=a};b.Freeze();
            brushes[(color,a)]=b;
        }
        return b;
    }
    static LinearGradientBrush Fade(string a,string b,double degree=70) {
        var g=new LinearGradientBrush(Col(a),Col(b),degree);g.Freeze();return g;
    }
    static Point P(double r,double degrees) {
        var a=degrees*Math.PI/180;
        return new Point(C+Math.Cos(a)*r,C+Math.Sin(a)*r);
    }
    static readonly Dictionary<(double,double),Geometry> tiles=new Dictionary<(double,double),Geometry>();
    static Geometry Tile(double r,double width) {
        if(tiles.TryGetValue((r,width),out var cached))return cached;
        if(width==360){
            var center=new Point(C,C);
            var ring=new CombinedGeometry(GeometryCombineMode.Exclude,
                new EllipseGeometry(center,r,r),new EllipseGeometry(center,67,67));
            ring.Freeze();tiles[(r,width)]=ring;return ring;
        }
        var g=new StreamGeometry();
        using(var s=g.Open()){
            // Polar offsets keep the gutters the same width on both sides.
            Point Edge(double dist,double margin,bool far=false){
                double angle=Math.Atan2(margin,dist)*180/Math.PI;
                return P(Math.Sqrt(dist*dist+margin*margin),far?width-angle:angle);
            }
            s.BeginFigure(Edge(79,3),true,true);
            s.LineTo(Edge(r-17,3),true,false);
            s.QuadraticBezierTo(Edge(r,3),Edge(r-1.1,20),true,false);
            s.ArcTo(Edge(r-1.1,20,true),new Size(r,r),0,false,SweepDirection.Clockwise,true,false);
            s.QuadraticBezierTo(Edge(r,3,true),Edge(r-17,3,true),true,false);
            s.LineTo(Edge(79,3,true),true,false);
            // Narrow sectors need space between the two rounded inner corners.
            double inner=Math.Min(15,65*Math.Tan(Math.Min(width,90)*Math.PI/360)-1);
            s.QuadraticBezierTo(Edge(67,3,true),Edge(65,inner,true),true,false);
            s.ArcTo(Edge(65,inner),new Size(67,67),0,false,SweepDirection.Counterclockwise,true,false);
            s.QuadraticBezierTo(Edge(67,3),Edge(79,3),true,false);
        }
        g.Freeze();tiles[(r,width)]=g;return g;
    }
    static readonly Dictionary<(double,double),Geometry> fills=new Dictionary<(double,double),Geometry>();
    // The gutter and corner radii remove more area near the axes. Measure the actual
    // tile intersection so a percentage describes area even near 0 and 100.
    static Geometry Slice(Geometry tile,double angle) {
        var wedge=new StreamGeometry();
        using(var s=wedge.Open()){
            s.BeginFigure(new Point(C,C),true,true);
            s.LineTo(P(300,0),true,false);
            if(angle>0)s.ArcTo(P(300,angle),new Size(300,300),0,angle>180,SweepDirection.Clockwise,true,false);
        }
        return Geometry.Combine(tile,wedge,GeometryCombineMode.Intersect,null,.03,ToleranceType.Absolute);
    }
    static double Area(Geometry g)=>g.GetArea(.03,ToleranceType.Absolute);
    static Geometry Fill(double percent,double width) {
        if(percent<=0)return Geometry.Empty;
        var tile=Tile(172,width);
        if(percent>=100)return tile;
        Geometry g;
        if(fills.TryGetValue((width,percent),out g))return g;
        double lo=0,hi=width,goal=Area(tile)*percent/100;
        for(int k=0;k<15;k++){
            double angle=(lo+hi)/2;
            g=Slice(tile,angle);
            if(Area(g)<goal)lo=angle;else hi=angle;
        }
        if(fills.Count>=256)fills.Clear();
        g.Freeze();fills[(width,percent)]=g;return g;
    }
    internal static void CheckArea(){
        foreach(double width in new[]{360.0/Profiles.Count*.98,360.0/Profiles.Count,60,67.5,72,80,90,120,180,360})
        foreach(double n in new double[]{0,1,10,25,50,57,75,99,100}){
            var measured=Area(Fill(n,width))*100/Area(Tile(172,width));
            if(Math.Abs(measured-n)>.05)throw new Exception("area "+n+" / "+measured);
        }
    }
    static void Arc(DrawingContext d,double r,double a,double degrees,string color,double thickness,double opacity){
        if(degrees<=0)return;
        var g=new StreamGeometry();
        using(var s=g.Open()){
            s.BeginFigure(P(r,a),false,false);
            s.ArcTo(P(r,a+degrees),new Size(r,r),0,degrees>180,SweepDirection.Clockwise,true,false);
        }
        var p=new Pen(Paint(color,opacity),thickness){StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round};
        d.DrawGeometry(null,p,g);
    }
    static readonly FontFamily font=new FontFamily("Segoe UI Variable Display, Microsoft YaHei UI");
    static readonly Typeface regular=new Typeface(font,FontStyles.Normal,FontWeights.Normal,FontStretches.Normal);
    static readonly Typeface strong=new Typeface(font,FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal);
    static void Text(DrawingContext d,string text,double x,double y,double size,string color,bool bold=false,int align=0){
        var t=new FormattedText(text,CultureInfo.GetCultureInfo("zh-CN"),FlowDirection.LeftToRight,
            bold?strong:regular,
            size,Paint(color),1.0);
        d.DrawText(t,new Point(x-(align==0?t.Width/2:align<0?0:t.Width),y-t.Height/2));
    }
    static readonly Geometry pointer=Geometry.Parse("M 198,-12 L 191,0 198,12");
    void ForegroundMark(DrawingContext d,Geometry tile,double width,bool hot){
        // A warm rim and a chevron outside the quota arc remain visible on
        // both themes, independent of the account's own color and task count.
        double weight=(width<20?2.6:3.8)+(hot?.8:0);
        void Rim(string ink,double w,double opacity){
            d.DrawGeometry(null,new Pen(Paint(ink,opacity),w){LineJoin=PenLineJoin.Round},tile);
        }
        Rim("#FFB700",weight+6,.18);
        Rim("#FFB700",weight+3,.24);
        Rim("#B26808",weight+1.6,dark?.47:.86);
        Rim(Gold,weight,1);
        Rim("#FFF2B6",1.1,1);
        d.PushTransform(new TranslateTransform(C,C));
        d.PushTransform(new RotateTransform(width/2));
        for(int i=0;i<2;i++){
            var pen=new Pen(i==0?Paint("#814800",.72):Paint(Gold),i==0?6:4){
                StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round,LineJoin=PenLineJoin.Round};
            d.DrawGeometry(null,pen,pointer);
        }
        d.Pop();d.Pop();
    }
    void Mark(DrawingContext d,int i,Point avatar,bool hot) {
        bool gray=WeeklyEmpty(i),live=Lit(i),front=live && i==active;
        bool selected=relayAction!=null && active==i;
        double scale=SectorScale(i);
        double zoom=scale*((front || selected)?(hot?1.115:1.08):(hot?1.045:1));
        d.PushTransform(new TranslateTransform(avatar.X,avatar.Y));
        d.PushTransform(new ScaleTransform(zoom,zoom));
        var center=new Point();
        string signal=front?Gold:Cyan;
        if(live){
            for(int n=front?5:3;n>0;--n){
                double r=32+n*1.7;
                d.DrawEllipse(Paint(signal,front?.135:.12),null,center,r,r);
            }
            d.DrawEllipse(Paint(front?"#9E5A00":"#045368",.88),null,center,33,33);
            d.DrawEllipse(Paint(signal),null,center,32,32);
            d.DrawEllipse(Paint(front?"#FFF5C1":"#CAFFFF"),null,center,29,29);
            d.DrawEllipse(Paint(Navy),null,center,28,28);
        }else if(selected){
            d.DrawEllipse(Paint(Accent(i)),null,center,32,32);
        }else{
            d.DrawEllipse(Paint("#102341",.13),null,new Point(0,1.7),28,28);
        }
        double rim=live?26:28;
        d.DrawEllipse(Paint("#FFFFFF"),null,center,rim,rim);
        d.PushClip(new EllipseGeometry(center,26,26));
        d.DrawImage(Portrait(i,gray),new Rect(-26,-26,52,52));
        d.Pop();
        if(Compact(i))d.PushTransform(new ScaleTransform(.9,.9));
        Badge(d,i);
        if(Compact(i))d.Pop();
        d.Pop();
        d.Pop();
    }
    double SectorScale(int i)=>Compact(i)?Math.Min(.60,span[i]/51):Math.Min(1,span[i]/45);
    double CompactInfoScale(int i)=>Math.Min(.76,span[i]/27);
    // Keep text horizontal. On the two sides there is room beside the avatar.
    (Point avatar,Point label,Point battery) AccountLayout(int i){
        double angle=start[i]+span[i]/2;
        if(!Compact(i)){
            if(span[i]<30)return (P(106,angle),P(148,angle),new Point());
            double scale=SectorScale(i);
            var p=P(118+18*(1-scale),angle);
            return (new Point(p.X,p.Y-(i==active?15:12)*scale),new Point(p.X,p.Y+30*scale),new Point());
        }
        double dy=Math.Sin(angle*Math.PI/180);
        var avatar=P(span[i]<24?101:94,angle);
        // Keep both corners of a horizontal countdown inside the gold rim.
        double dx=Math.Cos(angle*Math.PI/180);
        var info=P(147-6*Math.Abs(dx*dy),angle);
        info.X+=2.25*dy*dx;
        info.Y-=2.25*dx*dx;
        double offset=9*CompactInfoScale(i);
        return (avatar,new Point(info.X,info.Y-offset),new Point(info.X,info.Y+offset));
    }
    static readonly Geometry bolt=Geometry.Parse("M -11,-9 L -16,-3 -13,-3 -14,1 -9,-5 -12,-5 Z");
    static readonly string[] rainbowDark={"#FF596F","#FF9A43","#FFE04B","#51E683","#35D8F7","#668FFF","#CB81FF"};
    static readonly string[] rainbowLight={"#E5254A","#F66F0C","#E7AE00","#12AC55","#00A9CD","#3366EF","#9D43ED"};
    void Recovery(DrawingContext d,Point center,int? minutes,bool weekly,DateTimeOffset? reset){
        d.PushTransform(new TranslateTransform(center.X,center.Y));
        if(weekly){
            d.DrawRoundedRectangle(Paint(dark?"#161616":"#FFFFFF",.86),null,new Rect(-20,-7.5,40,15),5,5);
            Text(d,reset?.ToString("M/d")??"—",0,-.5,10.5,Silver,true);
        }else if(minutes==null){
            Text(d,"待重置",0,0,10.5,Muted,true);
        }else{
            int m=minutes.Value;
            d.DrawGeometry(Paint(dark?"#FFDC56":"#CB7100"),null,bolt);
            Text(d,$"{m/60}:{m%60:00}",4,-4.5,11.5,Primary,true);
            var colors=dark?rainbowDark:rainbowLight;
            double charged=colors.Length*(1.0-(double)m/Quota.Slot.FiveHours);
            for(int n=0;n<colors.Length;n++){
                var cell=new Rect((n-3)*6.25-2.5,3,5,8);
                double fraction=charged-n;
                if(fraction<1)d.DrawRoundedRectangle(Paint(dark?"#444956":"#CBD1DC"),null,cell,1.2,1.2);
                if(fraction<=0)continue;
                if(fraction<1)cell.Width*=fraction;
                d.DrawRoundedRectangle(Paint(colors[n]),null,cell,1.2,1.2);
            }
        }
        d.Pop();
    }
    // Process, task and quota marks are part of the same frozen drawing.
    // Hover only switches between the two cached variants of a sector.
    void DrawAccount(DrawingContext d,int i)=>d.DrawDrawing(SectorArt(i,hover==i).art);
    void FilterGlyph(DrawingContext d){
        var p=new Pen(Paint(centerHot?(dark?"#71E5F7":"#2169DF"):Primary),1.8){
            LineJoin=PenLineJoin.Round,StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round};
        d.PushTransform(new TranslateTransform(C,C-28));
        d.DrawGeometry(null,p,Geometry.Parse("M -13,0 Q 0,-17 13,0 Q 0,17 -13,0 Z"));
        d.DrawEllipse(null,p,new Point(),3.5,3.5);
        if(!HideEmpty)d.DrawLine(p,new Point(-10,-10),new Point(10,10));
        d.Pop();
    }
    string Primary=>dark?"#F5F7FD":"#263044";
    string Muted=>dark?"#B3BED1":"#687187";
    string Silver=>dark?"#DEDEDE":"#373737";
    string Accent(int i)=>WeeklyEmpty(i)?Silver:dark?Light[i]:Ink[i];
    static string Value(Quota.Slot s)=>s?.Left is double left?left.ToString("0")+"%":s?.Display??"—";
    static string Reset(Quota.Slot s) {
        if(s?.EstimatedFull==true)return "重置后估算";
        var t=s?.Reset;
        if(!t.HasValue || t.Value<=DateTimeOffset.Now)return "";
        return t.Value.ToString(t.Value.Date==DateTime.Today?"HH:mm:ss 重置":"M/d HH:mm 重置");
    }
    public int Index(Point pt) {
        double x=pt.X-C,y=pt.Y-C,r=Math.Sqrt(x*x+y*y);
        if(r<66 || r>191 || order.Length==0)return -1;
        double first=start[order[0]];
        double angle=first+(Math.Atan2(y,x)*180/Math.PI-first+360)%360;
        foreach(int i in order){
            if(angle<start[i]+span[i])return hits[i].FillContains(inverse[i].Transform(pt))?i:-1;
        }
        return -1;
    }
    internal void CheckCounts(){
        for(int i=0;i<Profiles.Count;i++){
            foreach(bool gray in new[]{false,true}){
                var image=Portrait(i,gray);
                if(!image.IsFrozen || image.PixelWidth!=64 || image.PixelHeight!=64)throw new Exception("avatar "+i);
            }
        }
        for(int count=Profiles.Count;count>=2;count--){
            SetCount(count);
            if(!order.OrderBy(i=>i).SequenceEqual(Enumerable.Range(0,count)))throw new Exception("visible profiles");
            for(int i=count;i<Profiles.Count;i++)if(hits[i]!=null)throw new Exception("hidden profile hit");
            foreach(int mask in new[]{0,1,(1<<count)-2,(1<<count)-1,0x55555 & ((1<<count)-1)}){
                for(int i=0;i<Profiles.Count;i++)
                    quotas[i]=i>=count || (mask & (1<<i))!=0?new Quota{week=new Quota.Slot{used_percent=100}}:null;
                Reflow(1700000000);
                if(mask!=compactMask)throw new Exception("hidden quota");
                foreach(bool hide in new[]{true,false}){
                    Filter(hide);
                    Warm();
                    if(Math.Abs(span.Sum()-(order.Length==0?0:360))>.0001)throw new Exception("profile span");
                    for(int i=0;i<count;i++){
                        if((hits[i]==null)!=(hide && Compact(i)))throw new Exception("profile visibility");
                        if(hits[i]==null)continue;
                        var layout=AccountLayout(i);
                        if(Index(layout.avatar)!=i || Index(layout.label)!=i || Index(P(182,start[i]+span[i]/2))!=i)
                            throw new Exception($"profile hit {count}/{mask}/{hide}/{i}");
                        if(Compact(i)){
                            var icon=new Point(layout.label.X-(i==0?13:11)*Math.Min(1,span[i]/25),layout.label.Y-2);
                            if(Index(icon)!=i || Index(layout.battery)!=i)throw new Exception($"warning or reset hit {count}/{mask}/{i}");
                        }
                    }
                }
            }
        }
        SetCount(Profiles.Count);
        if(order.Length!=Profiles.Count)throw new Exception("restore profile count");
    }
    internal void CheckHitAreas(){
        for(int x=0;x<Size;x+=4)for(int y=0;y<Size;y+=4){
            var pt=new Point(x,y);
            int expected=-1;
            double r=(pt-new Point(C,C)).Length;
            if(r>=66 && r<=191)
                foreach(int i in order)
                    if(hits[i].FillContains(inverse[i].Transform(pt))){expected=i;break;}
            if(Index(pt)!=expected)throw new Exception("hit mismatch "+pt);
        }
    }
    internal void CheckCompactLayouts(){
        int all=(1<<Profiles.Count)-1;
        const long now=1700000000;
        if(!Center(new Point(C,C)) || !Center(new Point(C+60,C)) || Center(new Point(C+64,C)))
            throw new Exception("filter target");
        // Rotate every bank size across the wheel, plus scattered restrictions.
        var masks=new HashSet<int>{0,all,all & 0x55555,all & 0xAAAAA};
        for(int first=0;first<Profiles.Count;first++){
            int bank=0;
            for(int n=0;n<Profiles.Count;n++){
                bank|=1<<BySlot[(first+n)%Profiles.Count];
                masks.Add(bank);
            }
        }
        var random=new Random(42);
        for(int n=0;n<1024;n++)masks.Add(random.Next(all+1));
        foreach(int mask in masks){
            for(int i=0;i<Profiles.Count;i++){
                bool empty=(mask & (1<<i))!=0;
                quotas[i]=new Quota{
                    shortTerm=new Quota.Slot{window_minutes=300,used_percent=empty && i%2==0?100:50,resets_at=now+1},
                    week=new Quota.Slot{window_minutes=10080,used_percent=empty && i%2==1?100:50,resets_at=now+1}
                };
            }
            Reflow(now);
            if(mask!=compactMask || Math.Abs(span.Sum()-360)>.0001)throw new Exception("sector allocation");
            if(mask>0 && mask<all){
                var bank=order.Where(Compact).ToArray();
                if(!order.Skip(Profiles.Count-bank.Length).SequenceEqual(bank.OrderByDescending(i=>i)) ||
                   Math.Abs(start[bank[0]]+bank.Sum(i=>span[i])/2-90)>.0001 ||
                   span[bank[0]]>=span[order[0]])throw new Exception("compact bank");
            }
            foreach(int i in order){
                double middle=start[i]+span[i]/2;
                var layout=AccountLayout(i);
                if(Index(layout.label)!=i || Index(layout.avatar)!=i ||
                   Index(P(182,middle))!=i || Index(P(130,start[i]))!=-1)
                    throw new Exception("compact hit "+mask+" / "+i);
                if(Compact(i)){
                    double k=CompactInfoScale(i);
                    foreach(double dx in new[]{-21.25,21.25})
                    foreach(double dy in new[]{-9.0,11.0})
                        if(Index(new Point(layout.battery.X+dx*k,layout.battery.Y+dy*k))!=i)
                            throw new Exception("battery outside sector "+mask+" / "+i+" / "+middle);
                }
            }
            var original=order;
            Filter(true);
            if(!order.SequenceEqual(BySlot.Where(i=>!Compact(i))) ||
               Math.Abs(span.Sum()-(mask==all?0:360))>.0001)throw new Exception("filtered order");
            openMask=0x155;
            for(int i=0;i<Profiles.Count;i++){
                if((hits[i]==null)!=Compact(i) || Lit(i)!=(!Compact(i) && (openMask & (1<<i))!=0))
                    throw new Exception("hidden sector or live ring");
            }
            for(int deg=0;deg<360;deg++){
                int index=Index(P(130,deg));
                if(index>=0 && Compact(index))throw new Exception("hidden hit");
            }
            foreach(int i in order){
                double middle=start[i]+span[i]/2;
                if(Index(P(118,middle))!=i || Index(P(182,middle))!=i)throw new Exception("filtered hit");
            }
            Filter(false);
            if(!order.SequenceEqual(original))throw new Exception("unhide order");
            Filter(true);
            Reflow(now+1);
            if(compactMask!=0 || !order.SequenceEqual(BySlot))throw new Exception("reset layout");
            Filter(false);
        }
        quotas=new Quota[Profiles.Count];
        quotas[1]=new Quota{shortTerm=new Quota.Slot{window_minutes=300,used_percent=100,resets_at=now},
            week=new Quota.Slot{window_minutes=10080,used_percent=100,resets_at=now+5}};
        Filter(true);
        Reflow(now-1);
        if(fiveMask!=2 || weeklyMask!=2 || order.Contains(1))throw new Exception("double restriction");
        Reflow(now);
        if(compactMask!=2 || fiveMask!=0 || weeklyMask!=2 || order.Contains(1))throw new Exception("weekly limit still empty");
        Reflow(now+5);
        if(compactMask!=0 || !order.Contains(1))throw new Exception("both limits restored");
        Filter(false);
        Console.WriteLine($"Passed: {masks.Count} quota layouts, grouping, filter toggle, hidden hits, live rings and reset.");
    }
    // Fractures use the sector's radial axis. Keep every shard inside the
    // original tile so cracks never change hit testing or reach the next tile.
    static readonly Geometry split=Geometry.Parse(
        "M 56 -29 L 81 -11 88 -13 101 -3 98 4 118 16 124 14 144 31 163 21 175 25 "+
        "M 101 -3 L 119 -12 125 -10 151 -45 M 144 31 L 137 39 "+
        "M 118 16 L 138 3 134 -2 157 -13 161 -21 180 -28 M 98 4 L 83 14 82 25");
    static readonly Geometry splinters=Geometry.Parse(
        "M 119 -12 L 113 -20 114 -34 M 138 3 L 150 7 166 3 180 9 "+
        "M 157 -13 L 161 -8 178 -2 M 163 21 L 154 12 150 7 M 88 -13 L 95 -25 "+
        "M 124 14 L 128 26 123 37 M 83 14 L 69 10 58 13");
    static readonly Geometry glints=Geometry.Parse(
        "M 101 -3 L 119 -12 125 -10 Z M 118 16 L 138 3 134 -2 Z M 144 31 L 163 21 154 12 Z "+
        "M 134 -2 L 157 -13 161 -21 Z M 81 -11 L 88 -13 95 -25 Z M 98 4 L 83 14 82 25 Z");
    void Fractures(DrawingContext d,Geometry tile,double width,int i){
        d.PushClip(tile);
        d.PushTransform(new TranslateTransform(C,C));
        d.PushTransform(new RotateTransform(width/2));
        d.PushTransform(new ScaleTransform(1,(i%2==0?1:-1)*Math.Tan(Math.Min(width,120)*Math.PI/360)/Math.Tan(Math.PI/12)));
        d.PushTransform(new TranslateTransform((i%3-1)*5,0));
        d.DrawGeometry(Paint("#FFFFFF",dark?.09:.42),null,glints);
        d.PushTransform(new TranslateTransform(0,1.15));
        d.DrawGeometry(null,new Pen(Paint("#FFFFFF",dark?.32:.94),1),split);
        d.DrawGeometry(null,new Pen(Paint("#FFFFFF",dark?.23:.76),.7),splinters);
        d.Pop();
        d.DrawGeometry(null,new Pen(Paint("#080808",dark?.94:.5),1.8){LineJoin=PenLineJoin.Bevel},split);
        d.DrawGeometry(null,new Pen(Paint("#090909",dark?.71:.39),.85),splinters);
        d.Pop();d.Pop();d.Pop();d.Pop();d.Pop();
    }
    Sector SectorArt(int i,bool hot){
        int key=i+(hot?Profiles.Count:0);
        var old=sectors[key];
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var five=quotas[i]?.shortTerm;
        bool gray=WeeklyEmpty(i);
        bool live=Lit(i);
        var cause=quotas[i]?.FailedAt(now)??LimitFailure.None;
        long? weekReset=gray?quotas[i]?.week?.resets_at:null;
        double? left=gray?null:five?.LeftAt(now),week=gray?0:quotas[i]?.week?.LeftAt(now);
        int? minutes=gray?null:five?.RecoveryMinutes(now);
        if(old!=null && old.dark==dark && old.active==(active==i) && old.live==live && old.cause==cause &&
           old.count==running[i] && old.completed==completed[i] && old.failed==failed[i] &&
           old.left==left && old.week==week && old.minutes==minutes && old.weekReset==weekReset)return old;
        var art=new DrawingGroup();
        using(var d=art.Open()){
            var a=start[i];
            double width=span[i];
            bool small=Compact(i);
            var tile=Tile(172,width);
            bool dim=small && !hot && !gray && !(live && i==active);
            if(dim)d.PushOpacity(.56);
            d.PushTransform(new RotateTransform(a,C,C));
            var neutral=gray && cause!=LimitFailure.None?(dark?Fade("#482C3A","#27262F",45):Fade("#FFECF1","#DEC7D0",45)):
                gray?(dark?Fade("#414141","#232323",45):Fade("#E6E6E6","#BBBBBB",45)):
                dark?Fade("#2B2E39","#232632"):Fade("#F3F5F8","#E9EDF3");
            d.DrawGeometry(neutral,null,tile);
            if(gray){
                var labelPoint=AccountLayout(i).label;
                var local=new RotateTransform(-a,C,C).Transform(labelPoint);
                var mask=new RadialGradientBrush{
                    MappingMode=BrushMappingMode.Absolute,Center=local,GradientOrigin=local,RadiusX=34,RadiusY=32
                };
                mask.GradientStops.Add(new GradientStop(Color.FromArgb(18,0,0,0),.53));
                mask.GradientStops.Add(new GradientStop(Colors.Black,1));
                d.PushOpacityMask(mask);
                if(cause!=LimitFailure.None)d.PushOpacity(.45);
                Fractures(d,tile,width,i);
                if(cause!=LimitFailure.None)d.Pop();
                d.Pop();
            }
            if(left>0) {
                var fill=dark?Fade(FillDark[i],Mid[i],45):Fade(FillTop[i],FillEnd[i],45);
                d.DrawGeometry(fill,null,Fill(left.Value,width));
            }
            if(live && i==active)ForegroundMark(d,tile,width,hot);
            else if(hot)d.DrawGeometry(null,new Pen(Paint(gray?Silver:dark?Light[i]:Mid[i],.9),2),tile);
            d.Pop();
            double r=182;
            double gap=small?3:5;
            Arc(d,r,a+gap,width-2*gap,Accent(i),small?4:6,gray?.22:dark?.17:.12);
            Arc(d,r,a+gap,(width-2*gap)*(week??0)/100,dark?Light[i]:Mid[i],small?4:6,1);
            if(dim)d.Pop();
            double scale=SectorScale(i);
            var layout=AccountLayout(i);
            Mark(d,i,layout.avatar,hot);
            var label=layout.label;
            if(cause!=LimitFailure.None){
                double k=Math.Min(1,width/25);
                Warning(d,cause,label.X-(i==0?13:11)*k,label.Y-2,.81*k);
                Text(d,Id(i),label.X+10*k,label.Y-2,(i==0?11:13)*k,Primary,true);
            }else{
                Text(d,width<24?Id(i):Profiles.Names[i],label.X,label.Y,Math.Max(11,15*scale),gray?Silver:small && !hot?Muted:Primary,true);
            }
            if(relayAction!=null && i==active)
                d.DrawRoundedRectangle(Paint(Accent(i)),null,new Rect(label.X-9,label.Y+10,18,3),1.5,1.5);
            if(small){
                double k=CompactInfoScale(i);
                d.PushTransform(new ScaleTransform(k,k,layout.battery.X,layout.battery.Y));
                Recovery(d,layout.battery,minutes,gray,gray?quotas[i]?.week?.Reset:null);
                d.Pop();
            }
        }
        art.Freeze();
        return sectors[key]=new Sector{art=art,dark=dark,active=active==i,live=live,cause=cause,
            count=running[i],completed=completed[i],failed=failed[i],left=left,week=week,minutes=minutes,weekReset=weekReset};
    }
    internal void Warm(){
        foreach(int i in order)SectorArt(i,false);
    }
    internal void CheckStatusArt(){
        int i=BySlot[0];
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var q=quotas[i]=new Quota{
            week=new Quota.Slot{window_minutes=10080,used_percent=100,resets_at=now+86400}};
        Reflow(now);
        var initial=SectorArt(i,false);
        openMask=1<<i;
        var background=SectorArt(i,false);
        active=i;
        var front=SectorArt(i,false);
        q.failure=LimitFailure.Week;
        var alert=SectorArt(i,false);
        running[i]=1;completed[i]=failed[i]=true;
        var tasks=SectorArt(i,false);
        if(initial.live || !background.live || background.active || !front.active ||
           front.cause!=LimitFailure.None || alert.cause!=LimitFailure.Week || alert.count!=0 ||
           tasks.count!=1 || !tasks.failed || !tasks.completed || !tasks.art.IsFrozen ||
           SectorArt(i,false)!=tasks || SectorArt(i,true)==tasks)
            throw new Exception("cached process, failure or task marks");
        active=-1;
        q.failure=LimitFailure.None;
        var cleared=SectorArt(i,false);
        if(cleared.active || cleared.cause!=LimitFailure.None || !cleared.live || !cleared.failed)
            throw new Exception("stale foreground or quota failure");
        Filter(true);
        if(Lit(i) || HiddenLive!=(1<<i))throw new Exception("filtered background account");
        openMask=0;
        if(HiddenLive!=0)throw new Exception("closed account still lights filter");
        Console.WriteLine("Passed: cached foreground, background, colored task badges and quota marks on weekly sectors.");
    }
    void LimitSummary(DrawingContext d){
        int week=0,five=0,ambiguous=0;
        long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach(int i in BySlot){
            switch(quotas[i]?.FailedAt(now)){
                case LimitFailure.Five:five++;break;
                case LimitFailure.Week:week++;break;
                case LimitFailure.Unclear:ambiguous++;break;
            }
        }
        if(five+week+ambiguous==0){
            Text(d,$"周 {BySlot.Count(WeeklyEmpty)} · 5 小时 {BySlot.Count(i=>(fiveMask & (1<<i))!=0)}",C,C+32,10.5,Muted);
            return;
        }
        int groups=(week>0?1:0)+(five>0?1:0)+(ambiguous>0?1:0);
        double step=groups==3?30:38,x=C-(groups-1)*step*.5;
        void Item(LimitFailure cause,int count){
            if(count==0)return;
            Warning(d,cause,x-7,C+34,groups==3?.62:.75);
            Text(d,count.ToString(),x+9,C+33,11,Primary,true);
            x+=step;
        }
        Item(LimitFailure.Five,five);
        Item(LimitFailure.Week,week);
        Item(LimitFailure.Unclear,ambiguous);
    }
    protected override void OnRender(DrawingContext d) {
        var center=new Point(C,C);
        for(int n=13;n>0;n--)d.DrawEllipse(Paint("#071125",.024),null,new Point(C,C+4),190+n,190+n);
        d.DrawEllipse(Paint(dark?"#14161D":"#FAFBFE"),new Pen(Paint(dark?"#454751":"#FFFFFF"),1),center,194,194);
        foreach(int i in order)DrawAccount(d,i);
        if(order.Length==0 && relayAction==null){
            Text(d,"所有账号额度已用尽",C,C-106,15,Primary,true);
            Text(d,"额度恢复后会自动显示",C,C+104,12,Muted);
        }
        if(order.Length==0 && relayHint!=null){
            Text(d,"暂无可接手的空闲账号",C,C-106,15,Primary,true);
            Text(d,relayHint,C,C+104,12,Muted);
        }
        for(int n=6;n>0;n--)d.DrawEllipse(Paint("#11223B",.022),null,new Point(C,C+2),60+n,60+n);
        int hidden=HiddenLive;
        if(hidden!=0){
            bool front=active>=0 && (hidden & (1<<active))!=0;
            string rim=front?(dark?Gold:"#DE9200"):(dark?Cyan:"#00ABC5");
            d.DrawEllipse(null,new Pen(Paint(rim),front?3.5:2),center,62,62);
        }
        string outline=centerHot?(dark?"#71E5F7":"#4786FE"):hover>=0?(WeeklyEmpty(hover)?Silver:Mid[hover]):(dark?"#414553":"#E9ECF2");
        d.DrawEllipse(Paint(dark?"#292D37":"#FFFFFF"),new Pen(Paint(outline,centerHot?.8:.5),centerHot?1.6:1),center,61,61);
        if(relayAction==null && hover>=0 && Lit(hover)){
            int count=running[hover];
            Text(d,count>0?"任务运行中":count<0?"右键尝试退出":"右键退出",C,C+(quotas[hover]==null?32:46),10.5,Muted);
        }
        if(relayAction!=null && hover<0){
            var color=active<0?Muted:Accent(active);
            var pen=new Pen(Paint(color),2){LineJoin=PenLineJoin.Round,StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round};
            d.PushTransform(new TranslateTransform(C,C-24));
            d.DrawGeometry(null,pen,Geometry.Parse("M -10,-4 H10 L5,-9 M10,4 H-10 L-5,9"));
            d.Pop();
            Text(d,relayAction,C,C+4,15,Primary,true);
            if(active>=0)Text(d,Profiles.Names[active],C,C+26,12,color,true);
        }else if(hover<0) {
            FilterGlyph(d);
            Text(d,HideEmpty?"显示全部":"隐藏空额度",C,C-5,14,Primary,true);
            int empty=BySlot.Count(Compact);
            Text(d,(HideEmpty?"已隐藏 ":"已用尽 ")+empty+" 个",C,C+15,11,Muted);
            if(empty>0)LimitSummary(d);
        }else if(quotas[hover]==null){
            Text(d,Profiles.Names[hover],C,C-11,15,Accent(hover),true);
            Text(d,"暂无额度记录",C,C+12,12,Muted);
        }else{
            var q=quotas[hover];
            bool weekly=WeeklyEmpty(hover);
            if(weekly){
                Text(d,Profiles.Names[hover],C,C-36,13,Silver,true);
                Text(d,"5 小时 "+Value(q.shortTerm)+(q.shortTerm?.EstimatedFull==true?" (估)":""),
                    C,C+14,10.5,Muted);
            }
            for(int j=weekly?1:0;j<2;j++) {
                var s=j==0?q?.shortTerm:q?.week;
                double y=C+(weekly?-16:j==0?-33:17);
                Text(d,j==0?"5 小时":"周额度",C-37,y,11.5,Muted,false,-1);
                Text(d,Value(s),C+37,y,s?.Left!=null?15:11,Accent(hover),true,1);
                Text(d,Reset(s),C,y+15,10.5,Muted);
            }
            string stamp=q.stamp.ToString(q.stamp.Date==DateTime.Today?"HH:mm":"M/d HH:mm");
            string hint=relayAction==null?stamp+" 记录":Profiles.Names[hover]+(hover==active?" · 已选":"");
            if(relayAction==null && Compact(hover) && !Lit(hover))hint="未运行 · 左键打开";
            Text(d,hint,C,C+(weekly?32:0),10.5,Muted);
        }
    }
    public void Save(string path) {
        Reflow(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        InvalidateVisual();
        Measure(new Size(Size,Size));Arrange(new Rect(0,0,Size,Size));UpdateLayout();
        var bmp=new RenderTargetBitmap(Size*2,Size*2,192,192,PixelFormats.Pbgra32);
        bmp.Render(this);
        var enc=new PngBitmapEncoder();enc.Frames.Add(BitmapFrame.Create(bmp));
        using(var f=File.Create(path))enc.Save(f);
    }
}
