using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// The first nine identifiers are also the original tool shortcuts 1..9.
internal enum Instrument { Arrow, Number, Highlight, Crop, Blur, Text, Brush, Rectangle, Lens, Pointer, Extend }

internal sealed class Mark
{
    internal Instrument Kind;
    internal Point A, B;
    internal Color Color;
    internal int Weight, Number;
    internal bool RoundLens = true;
    internal int Power = 2;
    internal string Caption;
    internal bool Bold, ContinueEdges;
    internal Rectangle Sample;
    Rectangle? clip;
    List<Point> stroke = new List<Point>();
    internal Mark Copy()
    {
        var copy=(Mark)MemberwiseClone();
        // Keep old snapshots independent of translated brush strokes.
        if (Kind==Instrument.Brush) copy.stroke=new List<Point>(stroke);
        return copy;
    }
    int Radius { get { return 11+Weight*2+Math.Max(0,Number.ToString().Length-2)*5; } }
    internal Rectangle Limit(Rectangle view)
    {
        return clip.HasValue?Rectangle.Intersect(clip.Value,view):view;
    }
    internal Rectangle Bounds(Graphics g)
    {
        if (Kind==Instrument.Text)
        {
            using (var f=LabelFont())
            using (var fmt=TextStyle())
                return new Rectangle(A,Size.Ceiling(g.MeasureString(Caption??"",f,PointF.Empty,fmt)));
        }
        if (Kind==Instrument.Number)
            return new Rectangle(A.X-Radius,A.Y-Radius,2*Radius,2*Radius);
        var result=Box;
        if (Kind==Instrument.Brush)
        {
            int left=A.X,top=A.Y,right=A.X,bottom=A.Y;
            foreach (var p in stroke)
            {
                left=Math.Min(left,p.X);top=Math.Min(top,p.Y);
                right=Math.Max(right,p.X);bottom=Math.Max(bottom,p.Y);
            }
            result=Rectangle.FromLTRB(left,top,right,bottom);
        }
        if (Kind==Instrument.Arrow || Kind==Instrument.Brush)
            result=Rectangle.Inflate(result,Math.Max(1,Weight/2),Math.Max(1,Weight/2));
        return result;
    }
    static bool Near(Point p,Point a,Point b,int margin)
    {
        double x=b.X-a.X,y=b.Y-a.Y,n=x*x+y*y;
        double t=n==0?0:Math.Max(0,Math.Min(1,((p.X-a.X)*x+(p.Y-a.Y)*y)/n));
        double dx=p.X-a.X-x*t,dy=p.Y-a.Y-y*t;
        return dx*dx+dy*dy<=(double)margin*margin;
    }
    internal bool Hit(Graphics g,Point point,int margin,Rectangle view)
    {
        if (!Limit(view).Contains(point)) return false;
        int pad=margin+Weight/2;
        if (Kind==Instrument.Arrow)
            return Near(point,A,B,pad) || Near(point,B,B,margin+Weight*2);
        if (Kind==Instrument.Brush)
        {
            Point previous=A;
            foreach(var next in stroke)
            {
                if(Near(point,previous,next,pad))return true;
                previous=next;
            }
            return Near(point,previous,previous,pad);
        }
        var bounds=Bounds(g);
        if (!Rectangle.Inflate(bounds,margin,margin).Contains(point)) return false;
        if (Kind==Instrument.Number || Kind==Instrument.Lens && RoundLens)
        {
            var center=new Point(bounds.X+bounds.Width/2,bounds.Y+bounds.Height/2);
            return Near(point,center,center,margin+Math.Min(bounds.Width,bounds.Height)/2);
        }
        return Kind!=Instrument.Rectangle || !Rectangle.Inflate(bounds,-Weight-margin,-Weight-margin).Contains(point);
    }
    static int Keep(int distance,int low,int high)
    {
        // Preserve the starting position of a partly cropped object.
        return Math.Max(Math.Min(0,low),Math.Min(Math.Max(0,high),distance));
    }
    Mark Translate(int dx,int dy,bool withSource)
    {
        var copy=Copy();
        copy.A.Offset(dx,dy);copy.B.Offset(dx,dy);
        for(int i=0;i<copy.stroke.Count;i++)
        {
            var p=copy.stroke[i];p.Offset(dx,dy);copy.stroke[i]=p;
        }
        if(withSource && !copy.Sample.IsEmpty)copy.Sample.Offset(dx,dy);
        if(clip.HasValue)
        {
            var r=clip.Value;r.Offset(dx,dy);copy.clip=r;
        }
        return copy;
    }
    internal Mark Rebase(Rectangle previous,int dx,int dy)
    {
        var next=Translate(dx,dy,true);
        var slice=Limit(previous);slice.Offset(dx,dy);
        next.clip=slice;
        return next;
    }
    internal Mark Moved(Graphics g,Rectangle view,int dx,int dy,bool sourceOnly)
    {
        var box=sourceOnly?Source(view):Rectangle.Intersect(Bounds(g),Limit(view));
        if (box.Width<1 || box.Height<1) return this;
        dx=Keep(dx,view.Left-box.Left,view.Right-box.Right);
        dy=Keep(dy,view.Top-box.Top,view.Bottom-box.Bottom);
        if(dx==0 && dy==0) return this;
        if(sourceOnly)
        {
            var next=Copy();
            box.Offset(dx,dy);next.Sample=box;
            return next;
        }
        var moved=Translate(dx,dy,false);
        if(Kind==Instrument.Lens && moved.Sample.IsEmpty)moved.Sample=Source(view);
        return moved;
    }
    internal static StringFormat TextStyle()
    {
        var fmt=new StringFormat(StringFormat.GenericTypographic);
        fmt.FormatFlags|=StringFormatFlags.MeasureTrailingSpaces|StringFormatFlags.NoWrap;
        return fmt;
    }
    internal void MoveTo(Point point)
    {
        B = point;
        if (Kind != Instrument.Brush) return;
        if (stroke.Count == 0) stroke.Add(A);
        if (point != stroke[stroke.Count-1]) stroke.Add(point);
    }
    internal Rectangle Box
    {
        get { return Rectangle.FromLTRB(Math.Min(A.X,B.X), Math.Min(A.Y,B.Y),
                                         Math.Max(A.X,B.X), Math.Max(A.Y,B.Y)); }
    }
    internal bool Valid
    {
        get
        {
            if (Kind == Instrument.Text) return !string.IsNullOrWhiteSpace(Caption);
            if (Kind == Instrument.Number || Kind == Instrument.Brush) return true;
            if (Kind == Instrument.Arrow) return Box.Width + Box.Height >= 4;
            if (Kind == Instrument.Lens) return Math.Min(Box.Width,Box.Height) >= 6;
            return Box.Width >= 2 && Box.Height >= 2;
        }
    }
    internal static int LabelPixels(int weight) {return 13+3*weight;}
    internal Font LabelFont()
    {
        return new Font("Segoe UI", LabelPixels(Weight), Bold?FontStyle.Bold:FontStyle.Regular, GraphicsUnit.Pixel);
    }
    internal void Draw(Graphics g)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var ink = new SolidBrush(Color))
        using (var pen = new Pen(Color, Weight))
        {
            if (Kind == Instrument.Arrow)
            {
                if (!Valid) return;
                using (var cap = new AdjustableArrowCap(3.6f, 4.5f, true))
                {
                    pen.StartCap = LineCap.Round;
                    pen.CustomEndCap = cap;
                    g.DrawLine(pen, A, B);
                }
            }
            else if (Kind == Instrument.Brush)
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                if (stroke.Count > 1) g.DrawLines(pen, stroke.ToArray());
                else g.FillEllipse(ink, A.X-Weight/2f, A.Y-Weight/2f, Weight, Weight);
            }
            else if (Kind == Instrument.Highlight)
            {
                using (var highlighter = new SolidBrush(Color.FromArgb(52, Color)))
                    g.FillRectangle(highlighter, Box);
                g.DrawRectangle(pen, Box);
            }
            else if (Kind == Instrument.Rectangle)
            {
                pen.Alignment=PenAlignment.Inset;
                g.DrawRectangle(pen, Box);
            }
            else if (Kind == Instrument.Number)
            {
                string s = Number.ToString();
                int r=Radius;
                var circle = new Rectangle(A.X - r, A.Y - r, 2*r, 2*r);
                using (var border = new Pen(Color.White, 2))
                using (var f = new Font("Segoe UI", 12 + Weight, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillEllipse(ink, circle);
                    g.DrawEllipse(border, circle);
                    g.DrawString(s, f, Color.GetBrightness() > 0.62 ? Brushes.Black : Brushes.White, circle, fmt);
                }
            }
            else if (Kind == Instrument.Text)
            {
                using (var f = LabelFont())
                using (var fmt = TextStyle())
                {
                    g.DrawString(Caption, f, ink, A.X,A.Y,fmt);
                }
            }
        }
    }

    // The selection specifies the exact pixels to enlarge. Sample stays in
    // image coordinates when the user moves the lens out of the way.
    internal Rectangle Source(Rectangle view)
    {
        if(!Sample.IsEmpty)return Rectangle.Intersect(Sample,view);
        var box=Box;
        int n=Math.Max(1,Math.Min(box.Width,box.Height)/Math.Max(2,Math.Min(6,Power)));
        return Rectangle.Intersect(new Rectangle(box.X+(box.Width-n)/2,box.Y+(box.Height-n)/2,n,n),view);
    }
    static Rectangle Centred(Point at,int width,Rectangle view)
    {
        int side=Math.Min(width,Math.Min(view.Width,view.Height));
        int left=Math.Max(view.X,Math.Min(view.Right-side,at.X-side/2));
        int top=Math.Max(view.Y,Math.Min(view.Bottom-side,at.Y-side/2));
        return new Rectangle(left,top,side,side);
    }
    internal void SetLens(Point first,Point end,Rectangle view)
    {
        var middle=new Point((first.X+end.X)/2,(first.Y+end.Y)/2);
        var selected=Rectangle.Intersect(view,Rectangle.FromLTRB(
            Math.Min(first.X,end.X),Math.Min(first.Y,end.Y),
            Math.Max(first.X,end.X),Math.Max(first.Y,end.Y)));
        Sample=selected.Width>=3 && selected.Height>=3 ? selected :
            Centred(middle,Math.Max(3,Math.Min(54,Math.Min(view.Width,view.Height)/4)),view);
        ResizeLens(view,middle);
    }
    internal void ResizeLens(Rectangle view,Point center)
    {
        var source=Source(view);
        int side=Math.Max(source.Width,source.Height)*Math.Max(1,Math.Min(6,Power));
        var target=Centred(center,side,view);
        A=target.Location;
        B=new Point(target.Right,target.Bottom);
    }
    internal void PlaceLens(Point first,Point end,Rectangle view)
    {
        int dx=end.X-first.X,dy=end.Y-first.Y;
        int span=Math.Max(Math.Abs(dx),Math.Abs(dy));
        if(Sample.Width<1 || span==0){ResizeLens(view,first);return;}
        int size=Math.Min(Math.Min(view.Width,view.Height),
            Math.Max(6,span));
        int x=first.X+(dx<0?-size:0),y=first.Y+(dy<0?-size:0);
        A=new Point(Math.Max(view.Left,Math.Min(view.Right-size,x)),
                    Math.Max(view.Top,Math.Min(view.Bottom-size,y)));
        B=new Point(A.X+size,A.Y+size);
        Power=Math.Max(1,Math.Min(6,(int)Math.Round((double)size/Math.Max(Sample.Width,Sample.Height))));
    }
    internal Mark ResizePlacedLens(Point fixedCorner,Point target,Rectangle view)
    {
        var next=Copy();
        next.Sample=Source(view);
        next.PlaceLens(fixedCorner,target,view);
        return next.Valid ? next:this;
    }
    internal void ConnectLens(Graphics g,Rectangle view,float width)
    {
        Rectangle area=Box,source=Source(view);
        if(!Valid || source.IsEmpty || source.IntersectsWith(area))return;
        var a=new PointF(source.X+source.Width/2f,source.Y+source.Height/2f);
        var b=new PointF(area.X+area.Width/2f,area.Y+area.Height/2f);
        float dx=b.X-a.X,dy=b.Y-a.Y;
        float start=Math.Min(dx==0?float.MaxValue:source.Width/2f/Math.Abs(dx),
                             dy==0?float.MaxValue:source.Height/2f/Math.Abs(dy));
        float finish=RoundLens ? area.Width/2f/(float)Math.Sqrt(dx*dx+dy*dy) :
            Math.Min(dx==0?float.MaxValue:area.Width/2f/Math.Abs(dx),
                     dy==0?float.MaxValue:area.Height/2f/Math.Abs(dy));
        using(var line=new Pen(Color,width){DashStyle=DashStyle.Dash})
            g.DrawLine(line,a.X+dx*start,a.Y+dy*start,b.X-dx*finish,b.Y-dy*finish);
    }
    internal void DrawLens(Graphics g,Bitmap pixels,Rectangle view,Point origin)
    {
        var area=Box;
        var source=Source(view);
        if(!Valid || source.Width<1 || source.Height<1)return;
        source.Offset(-origin.X,-origin.Y);
        var state=g.Save();
        try
        {
            using(var shape=new GraphicsPath())
            using(var rim=new Pen(Color,Math.Max(1,Math.Min(area.Width/4,Weight))))
            {
                if(RoundLens)shape.AddEllipse(area);else shape.AddRectangle(area);
                g.SetClip(shape,CombineMode.Intersect);
                g.InterpolationMode=InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                float scale=Math.Min(area.Width/(float)source.Width,area.Height/(float)source.Height);
                float width=source.Width*scale,height=source.Height*scale;
                var sample=new RectangleF(area.X+(area.Width-width)/2,area.Y+(area.Height-height)/2,width,height);
                if(width<area.Width || height<area.Height)
                    using(var fill=new SolidBrush(Color.FromArgb(24,26,30)))g.FillPath(fill,shape);
                g.DrawImage(pixels,sample,source,GraphicsUnit.Pixel);
                g.SmoothingMode=SmoothingMode.AntiAlias;
                rim.Alignment=PenAlignment.Inset;
                g.DrawPath(rim,shape);
            }
        }
        finally {g.Restore(state);}
    }
}

internal sealed class ShotDocument : IDisposable
{
    // Geometry is recorded separately from editable objects. History owns
    // immutable commands, not a full-size image for every drag or keystroke.
    sealed class Change
    {
        internal int Index;
        internal Mark Before,After,Geometry;
    }
    readonly Bitmap original;
    Bitmap expanded;
    readonly List<Mark> objects=new List<Mark>();
    readonly List<Change> history=new List<Change>();
    int position;
    internal Bitmap Canvas {get;private set;}
    internal Rectangle View {get;private set;}
    internal int NextNumber {get;private set;}
    internal bool CanUndo {get{return position>0;}}
    internal bool CanRedo {get{return position<history.Count;}}
    internal int Count {get{return objects.Count;}}
    internal Mark At(int index){return objects[index];}
    Bitmap Background {get{return expanded??original;}}

    internal ShotDocument(Bitmap source)
    {
        original=source;
        View=new Rectangle(Point.Empty,source.Size);
        Render();
    }
    internal int Pick(Point point,int tolerance,int below=-1)
    {
        if(!View.Contains(point) || objects.Count==0)return -1;
        using(var g=Graphics.FromImage(Canvas))
        {
            int start=below<0?objects.Count-1:below-1;
            for(int i=0;i<objects.Count;i++)
            {
                int index=(start-i+objects.Count)%objects.Count;
                if(objects[index].Hit(g,point,tolerance,View))return index;
            }
        }
        return -1;
    }
    internal Rectangle Bounds(int index)
    {
        var item=objects[index];
        using(var g=Graphics.FromImage(Canvas))
            return Rectangle.Intersect(item.Bounds(g),item.Limit(View));
    }
    internal Mark Moved(int index,int dx,int dy,bool sourceOnly=false)
    {
        var item=objects[index];
        using(var g=Graphics.FromImage(Canvas))
            return item.Moved(g,View,dx,dy,sourceOnly && item.Kind==Instrument.Lens);
    }
    internal void Commit(Mark mark)
    {
        if(!mark.Valid)return;
        if(mark.Kind==Instrument.Crop || mark.Kind==Instrument.Extend)
        {
            if(mark.Box==View)return;
            Record(new Change{Geometry=mark.Copy()});
            return;
        }
        if(mark.Kind==Instrument.Number)mark.Number=NextNumber;
        Record(new Change{Index=objects.Count,After=mark.Copy()});
    }
    internal void Replace(int index,Mark value)
    {
        if(!value.Valid || objects[index]==value || objects[index].Kind!=value.Kind)return;
        Record(new Change{Index=index,Before=objects[index],After=value.Copy()});
    }
    internal void Delete(int index)
    {
        Record(new Change{Index=index,Before=objects[index]});
    }
    void Record(Change change)
    {
        if(change.Geometry!=null)
        {
            Geometry(change.Geometry);
            Render();
        }
        else Apply(change,false,true);
        history.RemoveRange(position,history.Count-position);
        history.Add(change);
        ++position;
    }
    void Apply(Change change,bool reverse,bool paint)
    {
        var from=reverse?change.After:change.Before;
        var to=reverse?change.Before:change.After;
        if(from==null)objects.Insert(change.Index,to);
        else if(to==null)objects.RemoveAt(change.Index);
        else objects[change.Index]=to;
        if(!paint)return;
        if(from==null && change.Index==objects.Count-1)Draw(to);
        else Render();
    }
    void Geometry(Mark change)
    {
        if(change.Kind==Instrument.Crop)
        {
            var next=Rectangle.Intersect(change.Box,View);
            if(next.Width<2 || next.Height<2)throw new ArgumentOutOfRangeException("box");
            View=next;
            return;
        }
        var previous=View;
        var box=change.Box;
        Expand(box,change.ContinueEdges);
        for(int i=0;i<objects.Count;i++)objects[i]=objects[i].Rebase(previous,-box.Left,-box.Top);
    }
    void Rebuild()
    {
        if(expanded!=null){expanded.Dispose();expanded=null;}
        objects.Clear();
        View=new Rectangle(Point.Empty,original.Size);
        for(int i=0;i<position;i++)
        {
            var change=history[i];
            if(change.Geometry!=null)Geometry(change.Geometry);
            else Apply(change,false,false);
        }
        Render();
    }
    internal void Undo()
    {
        if(!CanUndo)return;
        var change=history[--position];
        if(change.Geometry!=null)Rebuild();
        else Apply(change,true,true);
    }
    internal void Redo()
    {
        if(!CanRedo)return;
        var change=history[position];
        if(change.Geometry!=null){Geometry(change.Geometry);Render();}
        else Apply(change,false,true);
        ++position;
    }
    internal void Render(int hidden=-1)
    {
        var background=Background;
        if(Canvas==null || Canvas.Size!=background.Size)
        {
            var replacement=new Bitmap(background.Width,background.Height,PixelFormat.Format32bppArgb);
            if(Canvas!=null)Canvas.Dispose();
            Canvas=replacement;
        }
        using(var g=Graphics.FromImage(Canvas))
        {
            g.CompositingMode=CompositingMode.SourceCopy;
            g.DrawImageUnscaled(background,Point.Empty);
        }
        NextNumber=1;
        for(int i=0;i<objects.Count;i++)if(i!=hidden)Draw(objects[i]);
    }
    void Draw(Mark mark)
    {
        if(mark.Kind==Instrument.Number)NextNumber=Math.Max(NextNumber,mark.Number+1);
        var clip=mark.Limit(View);
        if(clip.Width<1 || clip.Height<1)return;
        if(mark.Kind==Instrument.Lens)
        {
            var sample=mark.Source(View);
            if(sample.Width<1 || sample.Height<1)return;
            // Decode from the precise requested source, even if the lens was
            // moved elsewhere. Never read and write a shared GDI+ image.
            using(var excerpt=Canvas.Clone(sample,PixelFormat.Format32bppArgb))
            using(var g=Graphics.FromImage(Canvas))
            {
                g.SetClip(View);
                mark.ConnectLens(g,View,Math.Max(1,mark.Weight));
                g.SetClip(clip);
                mark.DrawLens(g,excerpt,View,sample.Location);
            }
        }
        else if(mark.Kind==Instrument.Blur)
        {
            var area=Rectangle.Intersect(mark.Box,clip);
            if(area.Width>0 && area.Height>0)Blur(Canvas,area,4+2*mark.Weight);
        }
        else using(var g=Graphics.FromImage(Canvas))
        {
            g.SetClip(clip);
            mark.Draw(g);
        }
    }
    internal Size OutputSize(int percent)
    {
        if(percent<25 || percent>400 || percent%25!=0)return Size.Empty;
        int w=Math.Max(1,(View.Width*percent+50)/100),h=Math.Max(1,(View.Height*percent+50)/100);
        if(w>32767 || h>32767 || (long)w*h>64000000)return Size.Empty;
        return new Size(w,h);
    }
    internal Bitmap Export(int percent=100)
    {
        var size=OutputSize(percent);
        if(size.IsEmpty)throw new ArgumentOutOfRangeException("percent","Выберите меньший размер. Предел 64 Мп и 32 767 px по стороне.");
        // Isolate the crop before filtering to prevent sampling hidden pixels.
        var source=Canvas.Clone(View,PixelFormat.Format32bppArgb);
        if(source.Size==size)return source;
        using(source)
        {
            var output=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppArgb);
            try
            {
                using(var g=Graphics.FromImage(output))
                using(var attributes=new ImageAttributes())
                {
                    attributes.SetWrapMode(WrapMode.TileFlipXY);
                    g.CompositingMode=CompositingMode.SourceCopy;
                    g.InterpolationMode=InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode=PixelOffsetMode.Half;
                    g.DrawImage(source,new Rectangle(Point.Empty,size),0,0,source.Width,source.Height,GraphicsUnit.Pixel,attributes);
                }
                return output;
            }
            catch { output.Dispose();throw; }
        }
    }
    public void Dispose()
    {
        if(expanded!=null)expanded.Dispose();
        if(Canvas!=null)Canvas.Dispose();
    }

    internal static bool Fits(Rectangle size)
    {
        return size.Width >= 2 && size.Height >= 2 && size.Width <= 32767 &&
               size.Height <= 32767 && (long)size.Width*size.Height <= 64000000;
    }
    // Continue colours, gradients and lines from inside the visible crop.
    // Infer drift by matching edge features against two parallel interior
    // scans. A flat edge stays flat. No reversed or mirrored strip is copied.
    sealed class Edge
    {
        readonly int[] lip,mid,inner;
        readonly int depth,shift;
        static int Value(int c,int bit){return c>>bit&255;}
        static int Distance(int a,int b)
        {
            return Math.Abs(Value(a,16)-Value(b,16))+Math.Abs(Value(a,8)-Value(b,8))+
                Math.Abs(Value(a,0)-Value(b,0))+Math.Abs(Value(a,24)-Value(b,24));
        }
        int Clamp(int x){return Math.Max(0,Math.Min(lip.Length-1,x));}
        static int Pixel(BitmapData data,Rectangle r,bool side,bool end,int along,int offset,Func<int,int,int?> protectedPixel)
        {
            int across=end?(side?r.Width:r.Height)-1-offset:offset;
            int x=r.X+(side?across:along),y=r.Y+(side?along:across);
            int? masked=protectedPixel==null?(int?)null:protectedPixel(x,y);
            int c=masked??Marshal.ReadInt32(IntPtr.Add(data.Scan0,checked(data.Stride*y+x*4)));
            return (c&unchecked((int)0xff000000))==0?0:c;
        }
        internal Edge(BitmapData data,Rectangle area,bool side,bool end,Func<int,int,int?> protectedPixel)
        {
            int count=side?area.Height:area.Width;
            depth=Math.Min(4,((side?area.Width:area.Height)-1)/2*2);
            lip=new int[count];mid=new int[count];inner=new int[count];
            for(int i=0;i<count;i++)
            {
                lip[i]=Pixel(data,area,side,end,i,0,protectedPixel);
                mid[i]=Pixel(data,area,side,end,i,depth/2,protectedPixel);
                inner[i]=Pixel(data,area,side,end,i,depth,protectedPixel);
            }
            if(depth==0)return;
            long score=Score(0);
            for(int k=1;k<=depth*2 && score>0;k++)
                for(int sign=-1;sign<=1;sign+=2)
                {
                    long next=Score(sign*k);
                    if(next<score){score=next;shift=sign*k;}
                }
        }
        long Score(int movement)
        {
            long error=0;
            for(int i=1;i<lip.Length;i++)
            {
                if(Distance(lip[i-1],lip[i])<36)continue;
                // Include both sides of high-contrast boundaries. Matching
                // only the foreground biases a one-pixel diagonal into a fan.
                for(int p=i-1;p<=i;p++)
                {
                    int d=Distance(lip[p],inner[Clamp(p-movement)])+
                        Distance(lip[p],mid[Clamp(p-movement/2)]);
                    error+=Math.Min(420,d)+Math.Abs(movement);
                }
            }
            return error;
        }
        internal int Continue(int along,int distance)
        {
            if(depth==0)return lip[along];
            int advance=shift*distance;
            int i=Clamp(along-(advance+Math.Sign(advance)*(depth/2))/depth);
            int a=lip[i],b=mid[Clamp(i-shift/2)],c=inner[Clamp(i-shift)];
            if(a==c || Value(a,24)!=Value(b,24) || Value(a,24)!=Value(c,24))return a;
            int colour=a&unchecked((int)0xff000000);
            for(int bit=0;bit<=16;bit+=8)
            {
                int channel=Value(a,bit);
                int step=channel-Value(c,bit);
                // Only extend a stable gradient. Discontinuities should
                // continue at their true colour, without overshoot or halos.
                if(Math.Abs(step)<=depth*12 && Math.Abs(2*Value(b,bit)-channel-Value(c,bit))<=3)
                    channel=Math.Max(0,Math.Min(255,channel+step*Math.Min(distance,depth*8)/depth));
                colour|=channel<<bit;
            }
            return colour;
        }
    }
    void Expand(Rectangle box,bool fill)
    {
        if(!Fits(box) || !box.Contains(View))
            throw new ArgumentOutOfRangeException("box","Холст должен умещаться в 64 Мп и 32 767 пикселей по стороне.");
        int dx=View.Left-box.Left,dy=View.Top-box.Top;
        Func<int,int,int?> masked=null,bandMask=null;
        if(fill && objects.Exists(m=>m.Kind==Instrument.Blur))
        {
            // Never project an unredacted pixel from beneath a blur. The
            // original stays intact so the blur itself remains movable.
            var hidden=new List<Rectangle>();
            foreach(var item in objects)if(item.Kind==Instrument.Blur)
                hidden.Add(Rectangle.Intersect(item.Box,item.Limit(View)));
            Render();
            masked=delegate(int x,int y)
            {
                foreach(var region in hidden)
                    if(region.Contains(x,y))return Canvas.GetPixel(x,y).ToArgb();
                return null;
            };
            bandMask=(x,y)=>masked(x+box.X,y+box.Y);
        }
        var target=new Bitmap(box.Width,box.Height,PixelFormat.Format32bppArgb);
        try
        {
            var background=Background;
            var source=background.LockBits(new Rectangle(Point.Empty,background.Size),ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                var dest=target.LockBits(new Rectangle(Point.Empty,target.Size),ImageLockMode.ReadWrite,
                    PixelFormat.Format32bppArgb);
                try
                {
                    int[] row=new int[box.Width];
                    const int white=unchecked((int)0xffffffff);
                    int right=dx+View.Width,bottom=dy+View.Height;
                    var leftSide=fill && dx>0?new Edge(source,View,true,false,masked):null;
                    var rightSide=fill && right<box.Width?new Edge(source,View,true,true,masked):null;
                    for(int y=0;y<View.Height;y++)
                    {
                        Marshal.Copy(IntPtr.Add(source.Scan0,(View.Top+y)*source.Stride+View.Left*4),row,dx,View.Width);
                        for(int x=0;x<dx;x++)row[x]=leftSide==null?white:leftSide.Continue(y,dx-x);
                        for(int x=right;x<box.Width;x++)row[x]=rightSide==null?white:rightSide.Continue(y,x-right+1);
                        Marshal.Copy(row,0,IntPtr.Add(dest.Scan0,(dy+y)*dest.Stride),row.Length);
                    }
                    // Continue the horizontal result up and down. This also
                    // fills the corners consistently on a two-axis resize.
                    var band=new Rectangle(0,dy,box.Width,View.Height);
                    var topSide=fill && dy>0?new Edge(dest,band,false,false,bandMask):null;
                    var bottomSide=fill && bottom<box.Height?new Edge(dest,band,false,true,bandMask):null;
                    for(int y=0;y<box.Height;y++)
                    {
                        if(y>=dy && y<bottom)continue;
                        var side=y<dy?topSide:bottomSide;
                        int distance=y<dy?dy-y:y-bottom+1;
                        for(int x=0;x<row.Length;x++)row[x]=side==null?white:side.Continue(x,distance);
                        Marshal.Copy(row,0,IntPtr.Add(dest.Scan0,y*dest.Stride),row.Length);
                    }
                }
                finally{target.UnlockBits(dest);}
            }
            finally{background.UnlockBits(source);}
        }
        catch{target.Dispose();throw;}
        if(expanded!=null)expanded.Dispose();
        expanded=target;
        View=new Rectangle(Point.Empty,target.Size);
    }

    // Two separable box passes. At the edges sample only the selected rectangle.
    static void Blur(Bitmap canvas, Rectangle region, int radius)
    {
        int w = region.Width, h = region.Height;
        var line = new int[Math.Max(w,h)];
        var pixels = new int[checked(w*h)];
        // Full lock avoids runtimes that copy sub-rectangle data back at (0,0).
        var data = canvas.LockBits(new Rectangle(Point.Empty, canvas.Size), ImageLockMode.ReadWrite,
                                   PixelFormat.Format32bppArgb);
        try
        {
            for (int y=0; y<h; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, (region.Y+y)*data.Stride + region.X*4), pixels, y*w, w);
            for (int pass=0; pass<2; pass++)
            {
                for (int y=0; y<h; y++) Smooth(pixels, y*w, 1, w, radius, line);
                for (int x=0; x<w; x++) Smooth(pixels, x, w, h, radius, line);
            }
            for (int y=0; y<h; y++)
                Marshal.Copy(pixels, y*w, IntPtr.Add(data.Scan0, (region.Y+y)*data.Stride + region.X*4), w);
        }
        finally { canvas.UnlockBits(data); }
    }
    static void Smooth(int[] a, int start, int step, int count, int radius, int[] line)
    {
        // A camera snapshot can contain a transparent background. Preserve
        // the silhouette and never blend hidden RGB into the foreground.
        int r=0, g=0, b=0, coverage=0, left=0, right=0;
        for (int i=0; i<count; i++)
        {
            while (right<count && right<=i+radius)
            {
                int c=a[start+step*right++];
                int alpha=(int)((uint)c>>24);
                coverage+=alpha;
                r+=((c>>16)&255)*alpha; g+=((c>>8)&255)*alpha; b+=(c&255)*alpha;
            }
            if (left<i-radius)
            {
                int c=a[start+step*left++];
                int alpha=(int)((uint)c>>24);
                coverage-=alpha;
                r-=((c>>16)&255)*alpha; g-=((c>>8)&255)*alpha; b-=(c&255)*alpha;
            }
            int opacity=a[start+step*i]&unchecked((int)0xff000000);
            line[i]=opacity==0 || coverage==0?0:opacity | ((r/coverage)<<16) | ((g/coverage)<<8) | (b/coverage);
        }
        for (int i=0; i<count; i++) a[start+step*i]=line[i];
    }
}
