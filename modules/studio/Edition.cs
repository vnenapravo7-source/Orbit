using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Collections.Generic;
using System.Linq;
using System.Web.Script.Serialization;

// A small non-destructive edit list. All times are source frame numbers with
// exclusive ends, all coordinates are relative to the original recording.
sealed class Edition
{
    public class Span
    {
        public int First=0, Last=0;
        public bool Includes(int t) { return t>=First && t<Last; }
    }
    public sealed class Focus : Span
    {
        public int X=0,Y=0,Zoom=100;
    }
    public enum Tool { Zoom, Text, Arrow, Box, Mask, Pixelate }
    public sealed class Annotation : Span
    {
        public Tool Kind=Tool.Text;
        public int X=0,Y=0,X2=0,Y2=0,Colour=0;
        public string Text="";
    }
    public int First,Last,Zoom=130,Cursor=1,Background=0,Padding,Radius=0,Gain=100;
    public bool Fade=false;
    public List<Span> Cuts=new List<Span>();
    public List<Focus> Points=new List<Focus>();
    public List<Annotation> Layers=new List<Annotation>();
    static readonly Color[] Colours={Color.FromArgb(245,93,42),Color.White,Color.FromArgb(65,210,198),
                                     Color.FromArgb(255,209,71),Color.FromArgb(26,27,30)};
    static readonly Color[] Start={Color.FromArgb(27,29,33),Color.FromArgb(236,232,226),Color.FromArgb(45,76,166),
                                   Color.FromArgb(53,42,89),Color.FromArgb(249,125,72)};
    static readonly Color[] End={Color.FromArgb(27,29,33),Color.FromArgb(236,232,226),Color.FromArgb(67,205,208),
                                 Color.FromArgb(185,122,238),Color.FromArgb(124,48,67)};
    public static Edition Original(Project project)
    {
        return new Edition{Last=project.Duration};
    }
    static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Проверьте файл правок. Параметры вне допустимого диапазона.");
    }
    public void Validate(Project doc)
    {
        Check(First>=0 && Last<=doc.Duration && First<Last && Zoom>=100 && Zoom<=400 && Cursor>=0 && Cursor<=3 &&
            Background>=0 && Background<Start.Length && Padding>=0 && Padding<=20 && Radius>=0 && Radius<=20 &&
            Gain>=0 && Gain<=200 && Cuts!=null && Points!=null && Layers!=null &&
            Cuts.Count<=300 && Points.Count<=300 && Layers.Count<=300);
        foreach(var item in Cuts.Cast<Span>().Concat(Points).Concat(Layers))
            Check(item!=null && item.First>=0 && item.Last<=doc.Duration && item.First<item.Last);
        foreach (var point in Points)
            Check(point.Zoom>=100 && point.Zoom<=400 && point.X>=0 && point.X<doc.Width &&
                  point.Y>=0 && point.Y<doc.Height);
        foreach (var layer in Layers)
            Check(layer.Kind>=Tool.Text && layer.Kind<=Tool.Pixelate && layer.Colour>=0 && layer.Colour<Colours.Length &&
                  layer.X>=0 && layer.X<doc.Width && layer.X2>=0 && layer.X2<doc.Width &&
                  layer.Y>=0 && layer.Y<doc.Height && layer.Y2>=0 && layer.Y2<doc.Height &&
                  (layer.Text==null || layer.Text.Length<=250));
    }
    public string Snapshot() { return new JavaScriptSerializer().Serialize(this); }
    public static Edition Restore(string value,Project doc)
    {
        var edition=new JavaScriptSerializer().Deserialize<Edition>(value);
        Check(edition!=null);
        edition.Validate(doc);
        return edition;
    }
    public static Edition Load(Project doc)
    {
        string path=doc.Name+".json";
        if (!File.Exists(path)) return Original(doc);
        Check(new FileInfo(path).Length<=1048576);
        return Restore(File.ReadAllText(path),doc);
    }
    public void Save(Project doc)
    {
        Validate(doc);
        string path=doc.Name+".json",tmp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(tmp,Snapshot());
            if (File.Exists(path)) File.Replace(tmp,path,null);
            else File.Move(tmp,path);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
    public int[] Timeline(Project doc)
    {
        Validate(doc);
        var frames=new List<int>(Last-First);
        int next=First;
        foreach (var cut in Cuts.OrderBy(q=>q.First))
        {
            if (cut.Last<=next) continue;
            int stop=Math.Min(Last,cut.First);
            while (next<stop) frames.Add(next++);
            next=Math.Max(next,cut.Last);
        }
        while (next<Last) frames.Add(next++);
        if (frames.Count==0) throw new InvalidDataException("За пределами вырезанных участков нет кадров.");
        return frames.ToArray();
    }
    static double Ease(double x)
    {
        x=Math.Max(0,Math.Min(1,x));
        return x*x*(3-2*x);
    }
    public void View(Project doc,int index,out Rectangle source,out Rectangle dest)
    {
        var frame=doc.Find(index);
        var focus=doc.Find(Math.Max(0,frame.Click));
        double t=(index-(long)frame.Click)/(double)doc.Fps;
        double scale=1+(Zoom/100.0-1)*Ease(Math.Min(t*4,(1.6-t)*3));
        int x=focus.X,y=focus.Y;
        var point=Points.LastOrDefault(k=>k.Includes(index));
        if (point!=null)
        {
            int fade=Math.Max(1,Math.Min(doc.Fps/3,(point.Last-point.First)/4));
            x=point.X;y=point.Y;
            double start=point.First==0?1:(index-point.First+1)/(double)fade;
            double end=point.Last==doc.Duration?1:(point.Last-index)/(double)fade;
            scale=1+(point.Zoom/100.0-1)*Ease(Math.Min(start,end));
        }
        int w=(int)Math.Round(doc.Width/scale),h=(int)Math.Round(doc.Height/scale);
        source=new Rectangle((int)Math.Max(0,Math.Min(doc.Width-w,(long)x-w/2)),
            (int)Math.Max(0,Math.Min(doc.Height-h,(long)y-h/2)),w,h);
        int inset=Math.Min(doc.Width,doc.Height)*Padding/100;
        // Scale both dimensions by the same factor to retain the source aspect ratio.
        int dx=doc.Width*inset/Math.Min(doc.Width,doc.Height),dy=doc.Height*inset/Math.Min(doc.Width,doc.Height);
        dest=new Rectangle(dx,dy,doc.Width-2*dx,doc.Height-2*dy);
    }
    public Point ToSource(Project doc,int index,Point target)
    {
        Rectangle src,dst;
        View(doc,index,out src,out dst);
        return new Point(Math.Max(0,Math.Min(doc.Width-1,src.X+(target.X-dst.X)*src.Width/dst.Width)),
            Math.Max(0,Math.Min(doc.Height-1,src.Y+(target.Y-dst.Y)*src.Height/dst.Height)));
    }
    static Rectangle Bounds(Annotation layer)
    {
        return Rectangle.FromLTRB(Math.Min(layer.X,layer.X2),Math.Min(layer.Y,layer.Y2),
            Math.Max(layer.X,layer.X2)+1,Math.Max(layer.Y,layer.Y2)+1);
    }
    static void Pixelate(Bitmap src,Rectangle rect)
    {
        using (var tiny=new Bitmap(Math.Max(1,rect.Width/18),Math.Max(1,rect.Height/18)))
        {
            using(var g=Graphics.FromImage(tiny))
            {
                g.InterpolationMode=InterpolationMode.HighQualityBilinear;
                g.DrawImage(src,new Rectangle(Point.Empty,tiny.Size),rect,GraphicsUnit.Pixel);
            }
            using(var g=Graphics.FromImage(src))
            {
                g.InterpolationMode=InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                g.DrawImage(tiny,rect,0,0,tiny.Width,tiny.Height,GraphicsUnit.Pixel);
            }
        }
    }
    static void Draw(Graphics g,Annotation layer,int width)
    {
        var colour=Colours[layer.Colour];
        using(var fill=new SolidBrush(colour))
        using(var line=new Pen(colour,Math.Max(2,width/360f)))
        {
            switch(layer.Kind)
            {
                case Tool.Arrow:
                    using (var head=new AdjustableArrowCap(4,5,true))
                    {
                        line.CustomEndCap=head;
                        g.DrawLine(line,layer.X,layer.Y,layer.X2,layer.Y2);
                    }
                    break;
                case Tool.Box:g.DrawRectangle(line,Bounds(layer));break;
                case Tool.Text:
                    using(var font=new Font("Segoe UI",Math.Max(13,width/36f),FontStyle.Bold,GraphicsUnit.Pixel))
                    {
                        var layout=new RectangleF(layer.X,layer.Y,Math.Max(1,width-layer.X),font.Height*5);
                        var shadow=layout;
                        shadow.Offset(2,2);
                        g.DrawString(layer.Text??"",font,Brushes.Black,shadow);
                        g.DrawString(layer.Text??"",font,fill,layout);
                    }
                    break;
                case Tool.Mask:g.FillRectangle(Brushes.Black,Bounds(layer));break;
            }
        }
    }
    void Pointer(Graphics g,Project doc,Project.Frame p,int index)
    {
        if (Cursor==0 || p.X<0 || p.X>=doc.Width || p.Y<0 || p.Y>=doc.Height) return;
        int x=p.X,y=p.Y,r=Math.Max(8,doc.Width/85);
        if (Cursor==1 || Cursor==3)
            using(var fill=new SolidBrush(Color.FromArgb(122,255,109,59)))
                g.FillEllipse(fill,x-r,y-r,2*r,2*r);
        if (Cursor==1) g.FillEllipse(Brushes.White,x-4,y-4,8,8);
        else
        {
            var points=new Point[]{new Point(x,y),new Point(x+r,y+r),
                new Point(x+r/2,y+r),new Point(x+2*r/3,y+3*r/2),new Point(x+r/3,y+5*r/3),
                new Point(x+r/6,y+r),new Point(x,y+5*r/4)};
            g.FillPolygon(Brushes.White,points);
            g.DrawPolygon(Pens.Black,points);
        }
        double delta=(index-(long)p.Click)/(double)doc.Fps;
        if (Cursor!=2 && delta>=0 && delta<.42)
        {
            int pulse=(int)(r*(1+3.1*delta));
            using(var pen=new Pen(Color.FromArgb((int)(220*(1-delta/.42)),255,129,75),Math.Max(2,r/7)))
                g.DrawEllipse(pen,x-pulse,y-pulse,pulse*2,pulse*2);
        }
    }
    static GraphicsPath Rounded(Rectangle area,int r)
    {
        var path=new GraphicsPath();
        int d=Math.Min(Math.Min(area.Width,area.Height),2*r);
        if (d<2) path.AddRectangle(area);
        else
        {
            path.AddArc(area.Left,area.Top,d,d,180,90);
            path.AddArc(area.Right-d,area.Top,d,d,270,90);
            path.AddArc(area.Right-d,area.Bottom-d,d,d,0,90);
            path.AddArc(area.Left,area.Bottom-d,d,d,90,90);
        }
        path.CloseFigure();return path;
    }
    public bool Direct { get { return Zoom==100 && Cursor==0 && Padding==0 && Radius==0 &&
                                      Points.Count==0 && Layers.Count==0; } }
    public Bitmap Render(Project doc,Bitmap source,int index)
    {
        var frame=doc.Find(index);
        foreach(var layer in Layers)
            if(layer.Includes(index) && layer.Kind==Tool.Pixelate) Pixelate(source,Bounds(layer));
        using(var g=Graphics.FromImage(source))
        {
            g.SmoothingMode=SmoothingMode.AntiAlias;
            Pointer(g,doc,frame,index);
            foreach(var layer in Layers)
                if(layer.Includes(index)) Draw(g,layer,doc.Width);
        }
        Rectangle crop,dest;
        View(doc,index,out crop,out dest);
        var result=new Bitmap(doc.Width,doc.Height,PixelFormat.Format32bppArgb);
        try
        {
            using(var g=Graphics.FromImage(result))
            {
                if (Padding>0 || Radius>0)
                {
                    using(var fill=new LinearGradientBrush(new Rectangle(Point.Empty,result.Size),Start[Background],
                                                           End[Background],42f))
                        g.FillRectangle(fill,0,0,result.Width,result.Height);
                    using(var clip=Rounded(dest,Math.Min(dest.Width,dest.Height)*Radius/100))
                    {
                        if (Padding>0)
                        {
                            g.TranslateTransform(0,Math.Max(2,Math.Min(dest.Width,dest.Height)/100));
                            using(var shadow=new SolidBrush(Color.FromArgb(51,0,0,0))) g.FillPath(shadow,clip);
                            g.ResetTransform();
                        }
                        g.SetClip(clip);
                    }
                }
                if (crop.Size==dest.Size) g.DrawImageUnscaled(source,dest.Location);
                else
                {
                    g.InterpolationMode=InterpolationMode.Bilinear;
                    g.PixelOffsetMode=PixelOffsetMode.Half;
                    using(var mirror=new ImageAttributes())
                    {
                        mirror.SetWrapMode(WrapMode.TileFlipXY);
                        g.DrawImage(source,dest,crop.Left,crop.Top,crop.Width,crop.Height,GraphicsUnit.Pixel,mirror);
                    }
                }
            }
            return result;
        }
        catch { result.Dispose();throw; }
    }
}

// Applies identical trim, cuts and level to AVI, MP4 and the sound preview.
// Round from absolute sample positions to avoid accumulating 24 fps drift.
sealed class EditedPcm : IDisposable
{
    readonly Stream source;
    readonly long begin,end,total;
    readonly int fps,gain;
    readonly bool fade;
    internal readonly byte[] Block;
    public EditedPcm(Stream input,int frameRate,int outputFrames,int level,bool ramp)
    {
        source=input;fps=frameRate;gain=level;fade=ramp;
        end=Movie.SeekPcm(source,0);begin=source.Position;
        total=(long)outputFrames*Movie.AudioRate/fps;
        Block=new byte[2*(Movie.AudioRate/fps+1)];
    }
    public static EditedPcm Open(Project doc,Edition plan,int count)
    {
        string path=Path.ChangeExtension(doc.Name,".wav");
        if(plan.Gain==0 || !File.Exists(path)) return null;
        var stream=File.OpenRead(path);
        try { return new EditedPcm(stream,doc.Fps,count,plan.Gain,plan.Fade); }
        catch { stream.Dispose();throw; }
    }
    public int Read(int outputFrame,int sourceFrame)
    {
        long start=(long)outputFrame*Movie.AudioRate/fps;
        int length=(int)(2*(((long)outputFrame+1)*Movie.AudioRate/fps-start));
        source.Position=Math.Min(end,begin+2*((long)sourceFrame*Movie.AudioRate/fps));
        int at=0;
        while (at<length && source.Position<end)
        {
            int n=source.Read(Block,at,(int)Math.Min(end-source.Position,length-at));
            if(n==0) break;
            at+=n;
        }
        Array.Clear(Block,at,length-at);
        if (gain!=100 || fade)
            for(int i=0;i<length;i+=2)
            {
                long t=start+i/2;
                double amount=gain*.01;
                if (fade) amount*=Math.Max(0,Math.Min(1,Math.Min(t,total-1-t)*2.0/Movie.AudioRate));
                int sample=(short)(Block[i]|(Block[i+1]<<8));
                sample=(int)Math.Max(-32768,Math.Min(32767,Math.Round(sample*amount)));
                Block[i]=(byte)sample;Block[i+1]=(byte)(sample>>8);
            }
        return length;
    }
    public void Dispose() { source.Dispose(); }
}
