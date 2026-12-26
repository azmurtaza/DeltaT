using System.Globalization;
using System.Windows;
using System.Windows.Media;
using DeltaT.Core.Scoring;

namespace DeltaT.App.Controls;

public sealed class RiseMeter : FrameworkElement
{
    public static readonly DependencyProperty ReadingProperty = DependencyProperty.Register(
        nameof(Reading), typeof(ComponentScore), typeof(RiseMeter),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public ComponentScore? Reading { get => (ComponentScore?)GetValue(ReadingProperty); set => SetValue(ReadingProperty,value); }

    public static readonly DependencyProperty FahrenheitProperty = DependencyProperty.Register(
        nameof(Fahrenheit), typeof(bool), typeof(RiseMeter),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public bool Fahrenheit { get => (bool)GetValue(FahrenheitProperty); set => SetValue(FahrenheitProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (Reading is not { Basis: { } b, ExcessC: { } delta } || ActualWidth < 300) return;
        double scale = Fahrenheit ? 1.8 : 1; // temperature differences have no offset
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // Hit-test the whole table for its explanation.
        double w = ActualWidth;
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var text = new SolidColorBrush(ThermalPalette.Text);
        var dim = new SolidColorBrush(ThermalPalette.TextDim);
        var hair = new Pen(new SolidColorBrush(ThermalPalette.Stroke),1);
        var tint = new SolidColorBrush(delta <= 1.5 ? ThermalPalette.Cool : delta <= 4 ? ThermalPalette.Warm :
            delta <= 8 ? ThermalPalette.HotWarn : ThermalPalette.Hot);
        void Type(string s, double x, double y, double size, Brush ink, double align=0, string face="Cascadia Mono", bool bold=false)
        {
            var ft = new FormattedText(s,CultureInfo.CurrentCulture,FlowDirection.LeftToRight,
                new Typeface(new FontFamily(face),FontStyles.Normal,bold ? FontWeights.Bold : FontWeights.Normal,FontStretches.Normal),size,ink,dpi);
            dc.DrawText(ft,new Point(x-ft.Width*align,y));
        }
        var ember = new SolidColorBrush(ThermalPalette.Accent);
        var steel = new SolidColorBrush(ThermalPalette.Cool);
        var amber = new SolidColorBrush(ThermalPalette.Warm);
        var track = new SolidColorBrush(ThermalPalette.Stroke);
        var plate = new SolidColorBrush(ThermalPalette.PanelHigh);
        bool stacked = w < 500;
        double split = stacked ? w : Math.Min(w * .395, w - 326);
        double right = split - (stacked ? 0 : 18);
        double center = right / 2;
        double end = Math.Max(Fahrenheit ? 12 : 6, Math.Ceiling(Math.Abs(delta)*scale / 3) * 3);
        double axis = stacked ? 39 : 78;
        string direction = delta > .05 ? "WARMER" : delta < -.05 ? "COOLER" : "ON BASELINE";
        string value = $"{delta*scale:+0.0;-0.0;0.0}°{(Fahrenheit ? "F" : "C")}";
        if (stacked)
        {
            Type("VS BASELINE",0,10,11,dim,0,"Bahnschrift",true);
            Type(value,center,-5,32,tint,.5,"Bahnschrift Condensed",true);
            Type(direction,right,10,11,tint,1,"Bahnschrift",true);
        }
        else
        {
            Type(value,center,-5,44,tint,.5,"Bahnschrift Condensed",true);
            Type(direction,center,47,11.5,tint,.5,"Bahnschrift",true);
        }

        // A mirrored segmented scale. The fixed white centre marks zero.
        // Only the measured side lights up; direction is also stated in words.
        int count = Math.Clamp((int)(center/5),12,36);
        double pitch = (center-5)/count;
        double active = Math.Abs(delta)*scale/end*count;
        for (int i=0;i<count;i++)
        {
            for (int sign=-1;sign<=1;sign+=2)
            {
                double x=center+sign*(4+(i+.5)*pitch);
                bool lit = Math.Sign(delta)==sign && i<Math.Round(active);
                double height=lit ? 14 : 9;
                dc.DrawRectangle(lit ? tint : track,null,new Rect(x-pitch*.32,axis-height/2,pitch*.64,height));
            }
        }
        dc.DrawRectangle(text,null,new Rect(center-1,axis-10,2,20));
        Type($"-{end:0}°",0,axis+13,10.5,steel);
        Type("BASELINE",center,axis+13,10,dim,.5,"Bahnschrift",true);
        Type($"+{end:0}°",right,axis+13,10.5,amber,1);

        double start = stacked ? 0 : split+16;
        double col = w-start;
        bool wide=col>=492;
        double top=stacked ? 67 : 0;
        double step=stacked ? 24 : 29;
        double baseX=start+col*(wide ? .532 : .63);
        double nowX=start+col*(wide ? .358 : .422);
        double changeX=start+col*.729;
        if (!stacked) dc.DrawLine(hair,new Point(split,0),new Point(split,111));
        double effectX=w-8;
        double bandX=w-(wide ? 99 : 86);
        dc.DrawRectangle(plate,null,new Rect(bandX,top,w-bandX,step*3+23));
        void Header(string label,double x, Brush brush,double align=1) =>
            Type(label,x,top+3,10.5,brush,align,"Bahnschrift",true);
        Header("READING",start,dim,0);
        Header("RECENT",nowX,ember);
        Header("BASELINE",baseX,dim);
        if(wide) Header("CHANGE",changeX,dim);
        Header("EFFECT",effectX,text);
        void Line(Pen pen,double x1,double y1,double x2,double y2) =>
            dc.DrawLine(pen,new Point(x1,y1),new Point(x2,y2));
        void Symbol(int row,double x,double y)
        {
            var pen = new Pen(ember,1.35);
            if(row==0)
            {
                dc.DrawEllipse(null,pen,new Point(x,y+3.6),3,3);
                Line(pen,x-1.5,y+1,x-1.5,y-6);
                Line(pen,x+1.5,y+1,x+1.5,y-6);
                Line(pen,x-1.5,y-6,x+1.5,y-6);
                Line(pen,x+3.6,y-3,x+6,y-3);
                Line(pen,x+3.6,y,x+5.3,y);
            }
            else if(row==1)
            {
                var pts=new Point[]{new(1,-7),new(-5,1),new(0,1),new(-1,7),new(5,-1),new(0,-1),new(1,-7)};
                for(int i=1;i<pts.Length;i++) Line(pen,x+pts[i-1].X,y+pts[i-1].Y,x+pts[i].X,y+pts[i].Y);
            }
            else
            {
                dc.DrawEllipse(null,pen,new Point(x,y),6,6);
                dc.DrawEllipse(ember,null,new Point(x,y),1.25,1.25);
                for(int i=0;i<4;i++)
                {
                    double angle=i*Math.PI/2;
                    Line(pen,x+1.7*Math.Cos(angle),y+1.7*Math.Sin(angle),x+4.6*Math.Cos(angle+.56),y+4.6*Math.Sin(angle+.56));
                }
            }
        }
        void Row(int i,string label,string now,string baseline,string change,double? correction)
        {
            correction *= scale;
            double y = top + 23 + step*i;
            Line(hair,start,y-3,w,y-3);
            double cy=y+step/2-3;
            Symbol(i,start+8,cy);
            Type(label,start+23,cy-8,wide ? 13 : 12,text,0,"Segoe UI");
            double size=wide ? 13.5 : 12;
            Type(now,nowX,cy-8,size,text,1,"Cascadia Mono",true);
            Type(baseline,baseX,cy-8,size,dim,1);
            if(wide) Type(change,changeX,cy-8,size,text,1);
            bool plus=correction>=.05, minus=correction<=-.05;
            Brush ink=plus ? amber : minus ? steel : dim;
            string effect=correction is null ? "--" : plus || minus ? $"{correction:+0.0;-0.0}°" : "0.0°";
            Type(effect,effectX,cy-9,wide ? 15 : 13,ink,1,"Cascadia Mono",true);
            double x=bandX+14;
            if(plus || minus)
            {
                int side=plus ? 1 : -1;
                var pen=new Pen(ink,1.7);
                Line(pen,x-4,cy+side*2,x,cy-side*2);
                Line(pen,x,cy-side*2,x+4,cy+side*2);
            }
            else if(correction.HasValue) Line(new Pen(dim,1.5),x-4,cy,x+4,cy);
        }
        double raw=b.MeasuredRiseC-b.BaselineRiseC;
        Row(0,"Temp rise",$"{b.MeasuredRiseC*scale:0.0}°",$"{b.BaselineRiseC*scale:0.0}°",$"{raw*scale:+0.0;-0.0;0.0}°",
            b.UsedAdjacentBand ? null : raw);
        Row(1,"Power",b.RecentW is {} rw ? $"{rw:0.#} W":"--",b.BaselineW is {} bw ? $"{bw:0.#} W":"--",
            b.RecentW-b.BaselineW is {} watts ? $"{watts:+0.0;-0.0;0.0} W":"--",
            b.RecentW is null || b.BaselineW is null ? null : b.PowerCorrectionC);
        Row(2,"Fan rpm",b.RecentRpm?.ToString("0") ?? "--",b.BaselineRpm?.ToString("0") ?? "--",
            b.RecentRpm-b.BaselineRpm is {} rpm ? $"{rpm:+0;-0;0}":"--",
            b.RecentRpm is null || b.BaselineRpm is null ? null : b.FanCorrectionC);
    }
}
