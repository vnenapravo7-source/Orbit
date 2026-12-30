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
    public sealed class Rate : Span
    {
        public int Percent=100;
    }
    public sealed class Focus : Span
    {
        public int X=0,Y=0,Zoom=100;
    }
    public enum Tool { Zoom, Text, Arrow, Box, Mask, Pixelate, Caption }
    public sealed class Annotation : Span
    {
        public Tool Kind=Tool.Text;
        public int X=0,Y=0,X2=0,Y2=0,Colour=0;
        public string Text="";
    }
    public int First,Last,Zoom=130,Cursor=1,Background=0,Padding,Radius=0,Gain=100;
    public bool Fade=false;
    public int Aspect=0,Resolution=0,CropX=50,CropY=50,Quality=1;
    public int Shadow=20,Opacity=100,CaptionSize=100,GifSize=1,GifRate=1;
    public bool Loop=true;
    public string Picture=null;
    public bool Crop=false;
    public int PointerSize=100,Smoothing=0,Bounce=0,ClickStyle=0,PointerColour=0,ClickTime=420;
    public bool KeepSize=true;
    public bool Camera=true,MirrorCamera=false,FollowZoom=false;
    public int CameraX=100,CameraY=100,CameraSize=20,CameraShape=1,CameraMargin=2;
    public int SystemGain=100;
    public List<Span> Parts=new List<Span>();
    public List<Rate> Speeds=new List<Rate>();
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
        Guid picture;
        Check(String.IsNullOrEmpty(Picture) || Guid.TryParseExact(Picture,"N",out picture));
        Check(Shadow>=0 && Shadow<=100 && Opacity>=0 && Opacity<=100 && CaptionSize>=60 && CaptionSize<=180 &&
              GifSize>=0 && GifSize<=4 && GifRate>=0 && GifRate<=4);
        Check(First>=0 && Last<=doc.Duration && First<Last && Zoom>=100 && Zoom<=400 && Cursor>=0 && Cursor<=3 &&
            Background>=0 && Background<Start.Length && Padding>=0 && Padding<=20 && Radius>=0 && Radius<=20 &&
            Aspect>=0 && Aspect<=4 && Resolution>=0 && Resolution<=4 && CropX>=0 && CropX<=100 &&
            CropY>=0 && CropY<=100 && Quality>=0 && Quality<=2 && PointerSize>=50 && PointerSize<=250 &&
            Smoothing>=0 && Smoothing<=100 && Bounce>=0 && Bounce<=60 && ClickStyle>=0 && ClickStyle<=5 &&
            ClickTime>=150 && ClickTime<=1200 && PointerColour>=0 && PointerColour<Colours.Length &&
            CameraX>=0 && CameraX<=100 && CameraY>=0 && CameraY<=100 &&
            CameraSize>=8 && CameraSize<=60 && CameraShape>=0 && CameraShape<=2 &&
            CameraMargin>=0 && CameraMargin<=12 &&
            Gain>=0 && Gain<=200 && SystemGain>=0 && SystemGain<=200 &&
            Parts!=null && Parts.Count<=300 && Speeds!=null && Speeds.Count<=300 && Cuts!=null && Points!=null && Layers!=null &&
            Cuts.Count<=300 && Points.Count<=300 && Layers.Count<=1200);
        foreach(var item in Cuts.Cast<Span>().Concat(Points).Concat(Layers).Concat(Speeds).Concat(Parts))
            Check(item!=null && item.First>=0 && item.Last<=doc.Duration && item.First<item.Last);
        // A reordering is a partition of the source. It cannot duplicate a
        // span, invent missing source time or unhide a cut.
        int stop=0;
        foreach(var part in Parts.OrderBy(p=>p.First))
        {
            Check(part.First==stop);
            stop=part.Last;
        }
        Check(Parts.Count==0 || stop==doc.Duration);
        int end=0;
        foreach(var rate in Speeds.OrderBy(v=>v.First))
        {
            Check(rate.First>=end && rate.Percent>=50 && rate.Percent<=400);
            end=rate.Last;
        }
        foreach (var point in Points)
            Check(point.Zoom>=100 && point.Zoom<=400 && point.X>=0 && point.X<doc.Width &&
                  point.Y>=0 && point.Y<doc.Height);
        foreach (var layer in Layers)
            Check(layer.Kind>=Tool.Text && layer.Kind<=Tool.Caption && layer.Colour>=0 && layer.Colour<Colours.Length &&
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
        Check(new FileInfo(path).Length<=4194304);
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
    // Selection coordinates are source frames, just like trims and marks.
    // Intersect with the current trim so export never restores excluded material.
    internal Edition Fragment(Project doc,int first,int last)
    {
        if(first<0 || first>=last || last>doc.Duration)
            throw new InvalidDataException("Проверьте границы отрезка.");
        var copy=Restore(Snapshot(),doc);
        copy.First=Math.Max(first,First);
        copy.Last=Math.Min(last,Last);
        if(copy.First>=copy.Last)throw new InvalidDataException("Весь отрезок за пределами обрезки.");
        return copy;
    }
    public int[] Timeline(Project doc)
    {
        int[] frames=Units(doc);
        for(int i=0;i<frames.Length;i++)frames[i]/=100;
        return frames;
    }
    // Positions are in hundredths of a source frame. Clamp every step to
    // the next edit, so faster playback never leaps across a cut or mark.
    internal int[] Units(Project doc)
    {
        Validate(doc);
        var frames=new List<int>(Last-First);
        var cuts=Cuts.OrderBy(c=>c.First).ToArray();
        var speed=Speeds.OrderBy(s=>s.First).ToArray();
        if(Parts.Count==0)AppendFrames(First,Last,cuts,speed,frames);
        else foreach(var part in Parts)
            AppendFrames(Math.Max(First,part.First),Math.Min(Last,part.Last),cuts,speed,frames);
        if(frames.Count==0)throw new InvalidDataException("За пределами вырезанных участков нет кадров.");
        return frames.ToArray();
    }
    static void AppendFrames(int start,int end,Span[] cuts,Rate[] speed,List<int> frames)
    {
        int at=start*100,cut=0,rate=0;
        while(at<end*100)
        {
            while(cut<cuts.Length && cuts[cut].Last*100<=at)cut++;
            if(cut<cuts.Length && cuts[cut].First*100<=at)
            {
                at=cuts[cut].Last*100;
                continue;
            }
            while(rate<speed.Length && speed[rate].Last*100<=at)rate++;
            frames.Add(at);
            int next=at+100;
            if(rate<speed.Length)
            {
                var clip=speed[rate];
                next=at<clip.First*100?Math.Min(next,clip.First*100):Math.Min(at+clip.Percent,clip.Last*100);
            }
            at=cut<cuts.Length?Math.Min(next,cuts[cut].First*100):next;
        }
    }
    internal int Split(int index,int length)
    {
        if(index<=0 || index>=length || Parts.Exists(x=>x.First==index))
            throw new InvalidOperationException("Поставьте курсор внутри фрагмента.");
        if(Parts.Count>=300)throw new InvalidOperationException("В проекте уже 300 фрагментов.");
        if(Parts.Count==0)Parts.Add(new Span{First=0,Last=length});
        int i=Parts.FindIndex(x=>x.Includes(index));
        if(i<0)throw new InvalidDataException("Кадр отсутствует.");
        var old=Parts[i];
        Parts.Insert(i+1,new Span{First=index,Last=old.Last});
        old.Last=index;
        return i+1;
    }
    internal void MovePart(int current,int next)
    {
        if(current<0 || next<0 || current>=Parts.Count || next>=Parts.Count)throw new ArgumentOutOfRangeException();
        var part=Parts[current];
        Parts.RemoveAt(current);
        Parts.Insert(next,part);
    }
    internal void Retime(int start,int end,int percent)
    {
        if(start<0 || start>=end || percent<50 || percent>400)throw new ArgumentOutOfRangeException();
        var list=new List<Rate>();
        foreach(var item in Speeds)
        {
            if(item.Last<=start || item.First>=end){list.Add(item);continue;}
            if(item.First<start)list.Add(new Rate{First=item.First,Last=start,Percent=item.Percent});
            if(item.Last>end)list.Add(new Rate{First=end,Last=item.Last,Percent=item.Percent});
        }
        if(percent!=100)list.Add(new Rate{First=start,Last=end,Percent=percent});
        Speeds=list.OrderBy(r=>r.First).ToList();
    }
    static double Ease(double x)
    {
        x=Math.Max(0,Math.Min(1,x));
        return x*x*(3-2*x);
    }
    internal Size Canvas(Project doc)
    {
        if(Aspect==0 && Resolution==0)return new Size(doc.Width,doc.Height);
        int target=Resolution==0?Math.Max(doc.Width,doc.Height):new[]{0,1280,1920,2560,3840}[Resolution];
        double ratio=Aspect==1?16.0/9:Aspect==2?9.0/16:Aspect==3?1:Aspect==4?4.0/3:doc.Width/(double)doc.Height;
        // Limit the short edge to 2160 in either orientation, including
        // square output, and keep sizes valid for NV12 and H.264.
        double width=Math.Min(target,Math.Min(2160*Math.Max(1,ratio),target*ratio));
        double height=width/ratio;
        if(Math.Min(width,height)>2160)
        {
            double k=2160/Math.Min(width,height);width*=k;height*=k;
        }
        return new Size(Math.Max(16,(int)Math.Round(width*.5)*2),Math.Max(16,(int)Math.Round(height*.5)*2));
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
        var output=Canvas(doc);
        var original=new Rectangle(0,0,doc.Width,doc.Height);
        if(Aspect!=0 && Crop)
        {
            int cw=Math.Max(1,Math.Min(doc.Width,(int)Math.Round(doc.Height*output.Width/(double)output.Height)));
            int ch=Math.Max(1,Math.Min(doc.Height,(int)Math.Round(doc.Width*output.Height/(double)output.Width)));
            original=new Rectangle((doc.Width-cw)*CropX/100,(doc.Height-ch)*CropY/100,cw,ch);
        }
        int w=Math.Max(1,(int)Math.Round(original.Width/scale)),h=Math.Max(1,(int)Math.Round(original.Height/scale));
        source=new Rectangle((int)Math.Max(original.X,Math.Min(original.Right-w,(long)x-w/2)),
            (int)Math.Max(original.Y,Math.Min(original.Bottom-h,(long)y-h/2)),w,h);
        double fit=Math.Min(output.Width/(double)original.Width,output.Height/(double)original.Height)*(1-Padding*.02);
        int dw=Math.Max(1,(int)Math.Round(original.Width*fit));
        int dh=Math.Max(1,(int)Math.Round(original.Height*fit));
        dest=new Rectangle((output.Width-dw)/2,(output.Height-dh)/2,dw,dh);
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
    internal Point CursorAt(Project doc,int index)
    {
        var p=doc.Find(index);
        var raw=new Point(p.X,p.Y);
        if(Smoothing==0 || p.Click==index || p.X<0 || p.X>=doc.Width || p.Y<0 || p.Y>=doc.Height)return raw;
        int n=Math.Max(1,(int)Math.Round(doc.Fps*Smoothing/750.0));
        long x=0,y=0,weight=0;
        for(int i=Math.Max(0,index-n);i<=Math.Min(doc.Duration-1,index+n);i++)
        {
            var other=doc.Find(i);
            if(other.Click!=p.Click || other.X<0 || other.X>=doc.Width || other.Y<0 || other.Y>=doc.Height)continue;
            int k=n+1-Math.Abs(index-i);
            x+=other.X*k;y+=other.Y*k;weight+=k;
        }
        return weight>0?new Point((int)(x/weight),(int)(y/weight)):raw;
    }
    static Point ProjectPoint(Point p,Rectangle crop,Rectangle dest)
    {
        return new Point(dest.X+(p.X-crop.X)*dest.Width/crop.Width,dest.Y+(p.Y-crop.Y)*dest.Height/crop.Height);
    }
    void Pointer(Graphics g,Project doc,int index,Rectangle crop,Rectangle dest,Size canvas)
    {
        if(Cursor==0)return;
        var p=doc.Find(index);
        var local=CursorAt(doc,index);
        bool show=crop.Contains(local);
        double delta=p.Click<0?-1:(index-(long)p.Click)/(double)doc.Fps;
        int radius=Math.Max(5,(int)(Math.Max(8,canvas.Width/85.0)*PointerSize*.01));
        if(!KeepSize)radius=(int)Math.Min(260,radius*(doc.Width/(double)crop.Width));
        var color=Colours[PointerColour];
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int style=ClickStyle==0?(Cursor==2?1:2):ClickStyle;
        if(style>1 && delta>=0 && delta<ClickTime*.001)
        {
            var click=doc.Find(p.Click);
            var point=new Point(click.X,click.Y);
            if(crop.Contains(point))
            {
                var at=ProjectPoint(point,crop,dest);
                double progress=delta*1000/ClickTime;
                int pulse=(int)(radius*(1+1.6*Ease(progress)));
                int opacity=(int)(225*(1-progress)*Opacity*.01);
                using(var pen=new Pen(Color.FromArgb(opacity,color),Math.Max(2,radius/7)))
                {
                    if(style==4)
                    {
                        using(var path=new GraphicsPath(FillMode.Alternate))
                        using(var shade=new SolidBrush(Color.FromArgb(opacity/2,0,0,0)))
                        {
                            path.AddRectangle(dest);
                            path.AddEllipse(at.X-pulse*2,at.Y-pulse*2,pulse*4,pulse*4);
                            g.FillPath(shade,path);
                        }
                    }
                    else if(style==5)
                    {
                        for(int i=0;i<10;i++)
                        {
                            double angle=i*Math.PI/5;
                            float dx=(float)Math.Sin(angle)*pulse,dy=(float)Math.Cos(angle)*pulse;
                            g.DrawLine(pen,at.X+dx*.6f,at.Y+dy*.6f,at.X+dx,at.Y+dy);
                        }
                    }
                    else
                    {
                        g.DrawEllipse(pen,at.X-pulse,at.Y-pulse,pulse*2,pulse*2);
                        if(style==3)g.DrawEllipse(pen,at.X-pulse*.66f,at.Y-pulse*.66f,pulse*1.32f,pulse*1.32f);
                    }
                }
            }
        }
        if(!show)return;
        if(Bounce>0 && delta>=0 && delta<.25)radius=Math.Max(3,(int)Math.Round(radius*(1-Bounce*.01*Math.Sin(delta*4*Math.PI))));
        var target=ProjectPoint(local,crop,dest);
        int x=target.X,y=target.Y,r=radius;
        if (Cursor==1 || Cursor==3)
            using(var fill=new SolidBrush(Color.FromArgb(122*Opacity/100,color)))g.FillEllipse(fill,x-r,y-r,2*r,2*r);
        if(Cursor==1)
        {
            int dot=Math.Max(2,r/3);
            g.FillEllipse(Brushes.White,x-dot,y-dot,2*dot,2*dot);
        }
        else
        {
            var points=new Point[]{new Point(x,y),new Point(x+r,y+r),
                new Point(x+r/2,y+r),new Point(x+2*r/3,y+3*r/2),new Point(x+r/3,y+5*r/3),
                new Point(x+r/6,y+r),new Point(x,y+5*r/4)};
            g.FillPolygon(Brushes.White,points);
            g.DrawPolygon(Pens.Black,points);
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
    internal Rectangle CameraBox(Size canvas,Size source,double scale)
    {
        int pad=Math.Min(canvas.Width,canvas.Height)*CameraMargin/100;
        double amount=CameraSize/100.0;
        if(FollowZoom)amount/=Math.Max(1,Math.Min(1.7,Math.Sqrt(scale)));
        double ratio=CameraShape==2?1:source.Width/(double)Math.Max(1,source.Height);
        int height=Math.Max(1,(int)Math.Round(Math.Min(canvas.Height*amount*1.25,canvas.Width*amount/ratio)));
        int width=Math.Max(1,(int)Math.Round(height*ratio));
        return new Rectangle(pad+(canvas.Width-width-2*pad)*CameraX/100,
                             pad+(canvas.Height-height-2*pad)*CameraY/100,width,height);
    }
    void DrawCamera(Graphics g,Project doc,int index,Size canvas,double scale)
    {
        if(!Camera || !doc.HasCamera)return;
        using(var image=doc.CameraFrame(index))
        {
            if(image==null)return;
            var target=CameraBox(canvas,image.Size,scale);
            Rectangle source=new Rectangle(Point.Empty,image.Size);
            if(CameraShape==2)
            {
                int side=Math.Min(image.Width,image.Height);
                source=new Rectangle((image.Width-side)/2,(image.Height-side)/2,side,side);
            }
            if(MirrorCamera)image.RotateFlip(RotateFlipType.RotateNoneFlipX);
            var prior=g.Save();
            using(var clip=Rounded(target,CameraShape==0?0:CameraShape==2?target.Height:target.Height/8))
            {
                g.SmoothingMode=SmoothingMode.AntiAlias;
                g.TranslateTransform(0,Math.Max(1,target.Height/36));
                using(var brush=new SolidBrush(Color.FromArgb(62,0,0,0)))g.FillPath(brush,clip);
                g.Restore(prior);
                prior=g.Save();
                g.SetClip(clip);
                g.InterpolationMode=InterpolationMode.Bilinear;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                g.DrawImage(image,target,source,GraphicsUnit.Pixel);
                g.Restore(prior);
            }
        }
    }
    void DrawCaption(Graphics g,Size canvas,int index,int fps)
    {
        var cue=Layers.LastOrDefault(x=>x.Kind==Tool.Caption && x.Includes(index));
        if(cue==null || String.IsNullOrWhiteSpace(cue.Text))return;
        int edge=Math.Min(canvas.Width,canvas.Height);
        int pad=Math.Max(2,edge/65);
        int width=Math.Max(1,canvas.Width-6*pad);
        int height=Math.Max(1,canvas.Height/2);
        int fade=Math.Max(1,Math.Min(fps/7,(cue.Last-cue.First)/4));
        float progress=(float)Ease(Math.Min(index-cue.First+1,cue.Last-index)/(double)fade);
        int alpha=(int)(255*progress);
        float size=Math.Max(8,edge*CaptionSize/2550f);
        using(var format=new StringFormat{Alignment=StringAlignment.Center,LineAlignment=StringAlignment.Center})
        {
            for(;;)
            using(var font=new Font("Segoe UI",size,FontStyle.Bold,GraphicsUnit.Pixel))
            {
                var span=g.MeasureString(cue.Text,font,width,format);
                if(span.Height>height && size>8){size=Math.Max(8,size*.85f);continue;}
                int w=Math.Min(width,(int)Math.Ceiling(span.Width))+2*pad,h=Math.Min(height,(int)Math.Ceiling(span.Height))+pad;
                var area=new Rectangle((canvas.Width-w)/2,canvas.Height-3*pad-h,w,h);
                using(var shape=Rounded(area,pad))
                using(var fill=new SolidBrush(Color.FromArgb(alpha*3/4,cue.Colour==4?Color.White:Color.Black)))
                using(var ink=new SolidBrush(Color.FromArgb(alpha,Colours[cue.Colour])))
                {
                    g.SmoothingMode=SmoothingMode.AntiAlias;
                    g.FillPath(fill,shape);
                    g.DrawString(cue.Text,font,ink,area,format);
                }
                break;
            }
        }
    }
    public bool Direct { get { return Aspect==0 && Resolution==0 && Zoom==100 && Cursor==0 && Padding==0 && Radius==0 &&
                                      Points.Count==0 && Layers.Count==0; } }
    public Bitmap Render(Project doc,Bitmap source,int index,Size preview=default(Size))
    {
        if(Layers.Exists(layer=>layer.Kind!=Tool.Caption && layer.Includes(index)))
        {
            foreach(var layer in Layers)
                if(layer.Includes(index) && layer.Kind==Tool.Pixelate)Pixelate(source,Bounds(layer));
            using(var g=Graphics.FromImage(source))
            {
                g.SmoothingMode=SmoothingMode.AntiAlias;
                foreach(var layer in Layers)
                    if(layer.Includes(index) && layer.Kind!=Tool.Caption)Draw(g,layer,doc.Width);
            }
        }
        Rectangle crop,dest;
        View(doc,index,out crop,out dest);
        var output=Canvas(doc);
        // The source crop is determined at export resolution. Reduce only
        // the display canvas to avoid allocating and scaling a 4K bitmap on
        // every preview tick. Small panes must not change annotation anchors.
        if(preview.Width>0 && preview.Height>0 && preview.Width<=output.Width && preview.Height<=output.Height)
        {
            double x=preview.Width/(double)output.Width,y=preview.Height/(double)output.Height;
            dest=new Rectangle((int)Math.Round(dest.X*x),(int)Math.Round(dest.Y*y),
                Math.Max(1,(int)Math.Round(dest.Width*x)),Math.Max(1,(int)Math.Round(dest.Height*y)));
            output=preview;
        }
        var result=new Bitmap(output.Width,output.Height,PixelFormat.Format32bppArgb);
        try
        {
            using(var g=Graphics.FromImage(result))
            {
                if (Padding>0 || Radius>0 || dest.Size!=output)
                {
                    using(var fill=new LinearGradientBrush(new Rectangle(Point.Empty,result.Size),Start[Background],
                                                           End[Background],42f))
                        g.FillRectangle(fill,0,0,result.Width,result.Height);
                    if(!String.IsNullOrEmpty(Picture))doc.DrawBackdrop(g,output,Picture);
                    using(var clip=Rounded(dest,Math.Min(dest.Width,dest.Height)*Radius/100))
                    {
                        if (Padding>0 && Shadow>0)
                        {
                            g.TranslateTransform(0,Math.Max(2,Math.Min(dest.Width,dest.Height)/100));
                            using(var shadow=new SolidBrush(Color.FromArgb(255*Shadow/100,0,0,0))) g.FillPath(shadow,clip);
                            g.ResetTransform();
                        }
                        g.SetClip(clip);
                    }
                }
                if (crop.Size==dest.Size && crop.Size==source.Size) g.DrawImageUnscaled(source,dest.Location);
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
                if(Cursor!=0)
                {
                    g.SetClip(dest,CombineMode.Intersect);
                    foreach(var layer in Layers)
                    {
                        if(!layer.Includes(index) || layer.Kind!=Tool.Mask && layer.Kind!=Tool.Pixelate)continue;
                        var box=Rectangle.Intersect(Bounds(layer),crop);
                        if(box.IsEmpty)continue;
                        var a=ProjectPoint(box.Location,crop,dest);
                        var b=ProjectPoint(new Point(box.Right,box.Bottom),crop,dest);
                        g.ExcludeClip(Rectangle.FromLTRB(a.X-1,a.Y-1,b.X+1,b.Y+1));
                    }
                    Pointer(g,doc,index,crop,dest,output);
                }
                g.ResetClip();
                DrawCamera(g,doc,index,result.Size,doc.Width/(double)Math.Max(1,crop.Width));
                DrawCaption(g,result.Size,index,doc.Fps);
            }
            return result;
        }
        catch { result.Dispose();throw; }
    }
}

// Preview and both video exporters use the same source positions, mix,
// fades and rounding. Each input is independent and only opened if enabled.
sealed class EditedPcm : IDisposable
{
    sealed class Track : IDisposable
    {
        readonly Stream source;
        readonly long begin,end;
        readonly byte[] pcm;
        readonly double level;
        internal Track(Stream input,int frameRate,int gain)
        {
            source=input;level=gain*.01;
            end=Movie.SeekPcm(source,0);begin=source.Position;
            pcm=new byte[2*(4*Movie.AudioRate/frameRate+2)];
        }
        internal void Add(double[] mix,int count,long first,int requested)
        {
            source.Position=Math.Min(end,begin+2*first);
            int length=Math.Min(pcm.Length,requested*2),at=0;
            while(at<length && source.Position<end)
            {
                int n=source.Read(pcm,at,(int)Math.Min(end-source.Position,length-at));
                if(n==0)break;
                at+=n;
            }
            if(length<2)return;
            Array.Clear(pcm,at,length-at);
            // Linear interpolation changes pitch with clip speed. No samples
            // from the far side of a trim, speed change or cut are read.
            for(int i=0;i<count;i++)
            {
                long t=(long)i*(length/2);
                int p=2*(int)(t/count);
                int v=(short)(pcm[p]|pcm[p+1]<<8);
                double value=v;
                if(p+3<length && t%count!=0)
                    value+=((short)(pcm[p+2]|pcm[p+3]<<8)-v)*(t%count)/(double)count;
                mix[i]+=value*level;
            }
        }
        public void Dispose(){source.Dispose();}
    }
    readonly List<Track> tracks=new List<Track>();
    readonly long total;
    readonly int fps;
    readonly bool fade;
    readonly double[] mix;
    int[] units;
    int[] boundaries;
    internal readonly byte[] Block;
    EditedPcm(int frameRate,int outputFrames,bool ramp)
    {
        if(frameRate<1 || frameRate>60)throw new ArgumentOutOfRangeException();
        fps=frameRate;fade=ramp;
        total=(long)outputFrames*Movie.AudioRate/fps;
        mix=new double[Movie.AudioRate/fps+1];Block=new byte[2*mix.Length];
    }
    public EditedPcm(Stream input,int frameRate,int outputFrames,int level,bool ramp)
        :this(frameRate,outputFrames,ramp)
    {
        if(input==null)throw new ArgumentNullException("input");
        try{tracks.Add(new Track(input,fps,level));}
        catch{input.Dispose();throw;}
    }
    internal static string SystemPath(string path) {return Path.ChangeExtension(path,".system.wav");}
    internal static bool Available(Project doc,Edition plan)
    {
        return plan.Gain>0 && doc.HasMic || plan.SystemGain>0 && doc.HasWindows;
    }
    void Include(string path,int level)
    {
        if(level==0 || !File.Exists(path))return;
        var stream=File.OpenRead(path);
        try{tracks.Add(new Track(stream,fps,level));}
        catch{stream.Dispose();throw;}
    }
    public static EditedPcm Open(Project doc,Edition plan,int count)
    {
        if(!Available(doc,plan))return null;
        var pcm=new EditedPcm(doc.Fps,count,plan.Fade);
        try
        {
            if(doc.HasMic)pcm.Include(Path.ChangeExtension(doc.Name,".wav"),plan.Gain);
            if(doc.HasWindows)pcm.Include(SystemPath(doc.Name),plan.SystemGain);
            if(plan.Speeds.Count>0)
            {
                pcm.units=plan.Units(doc);
                pcm.boundaries=plan.Cuts.Select(s=>s.First*100).Concat(plan.Parts.Select(p=>p.Last*100))
                    .Concat(new[]{plan.Last*100}).OrderBy(v=>v).ToArray();
            }
            return pcm;
        }
        catch{pcm.Dispose();throw;}
    }
    public int Read(int outputFrame,int sourceFrame)
    {
        long start=(long)outputFrame*Movie.AudioRate/fps;
        int n=(int)(((long)outputFrame+1)*Movie.AudioRate/fps-start);
        long from=sourceFrame*100L,to=from+100;
        if(units!=null)
        {
            from=units[outputFrame];
            int i=Array.BinarySearch(boundaries,(int)from+1);
            if(i<0)i=~i;
            to=boundaries[i];
            if(outputFrame+1<units.Length && units[outputFrame+1]>from)
                to=Math.Min(to,units[outputFrame+1]);
        }
        long first=from*Movie.AudioRate/(100*fps);
        int requested=(int)(to*Movie.AudioRate/(100*fps)-first);
        Array.Clear(mix,0,n);
        foreach(var track in tracks)track.Add(mix,n,first,requested);
        for(int i=0;i<n;i++)
        {
            long t=start+i;
            double v=mix[i];
            if(fade)v*=Math.Max(0,Math.Min(1,Math.Min(t,total-1-t)*2.0/Movie.AudioRate));
            int sample=(int)Math.Max(-32768,Math.Min(32767,Math.Round(v)));
            Block[2*i]=(byte)sample;Block[2*i+1]=(byte)(sample>>8);
        }
        return n*2;
    }
    public void Dispose() {foreach(var track in tracks)track.Dispose();}
}
