using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// Marks use current bitmap coordinates. A crop narrows View. Extending a view
// creates a new coordinate space from its visible pixels only.
internal enum Instrument { Arrow, Number, Highlight, Crop, Blur, Text, Brush, Rectangle, Lens, Extend }

internal sealed class Mark
{
    internal Instrument Kind;
    internal Point A, B;
    internal Color Color;
    internal int Weight, Number;
    internal bool RoundLens = true, Mirror;
    internal int Power = 2;
    internal string Caption;
    readonly List<Point> stroke = new List<Point>();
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
        return new Font("Segoe UI", LabelPixels(Weight), FontStyle.Bold, GraphicsUnit.Pixel);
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
                int r = 11 + Weight * 2 + Math.Max(0,s.Length - 2) * 5;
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
                using (var fmt = new StringFormat(StringFormat.GenericTypographic))
                {
                    g.DrawString(Caption, f, ink, A.X,A.Y,fmt);
                }
            }
        }
    }

    // The sample lies wholly inside the destination. Never magnify pixels hidden
    // by a crop, even when the lens touches a cropped edge.
    internal void DrawLens(Graphics g, Bitmap image, Rectangle view)
    {
        var target = Rectangle.Intersect(Box,view);
        int side = Math.Min(target.Width,target.Height);
        if (side < 6) return;
        var area = new Rectangle(target.X+(target.Width-side)/2,
            target.Y+(target.Height-side)/2, side, side);
        int sample = Math.Max(1,side/Math.Max(2,Math.Min(6,Power)));
        int inset = (side-sample)/2;
        var source = new Rectangle(area.X+inset,area.Y+inset,sample,sample);
        var state = g.Save();
        try
        {
            using (var shape=new GraphicsPath())
            using (var rim=new Pen(Color, Math.Max(1, Math.Min(side/4,Weight))))
            {
                if (RoundLens) shape.AddEllipse(area); else shape.AddRectangle(area);
                g.SetClip(shape, CombineMode.Intersect);
                g.InterpolationMode=InterpolationMode.NearestNeighbor;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                g.DrawImage(image,area,source,GraphicsUnit.Pixel);
                g.SmoothingMode=SmoothingMode.AntiAlias;
                rim.Alignment=PenAlignment.Inset;
                g.DrawPath(rim,shape);
            }
        }
        finally { g.Restore(state); }
    }
}

internal sealed class ShotDocument : IDisposable
{
    readonly Bitmap original;
    readonly List<Mark> edits = new List<Mark>();
    int position;
    internal Bitmap Canvas { get; private set; }
    internal Rectangle View { get; private set; }
    internal int NextNumber { get; private set; }
    internal bool CanUndo { get { return position > 0; } }
    internal bool CanRedo { get { return position < edits.Count; } }

    // The caller owns the source. Keep a single composite, not a 4K bitmap per edit.
    internal ShotDocument(Bitmap source)
    {
        original = source;
        Canvas = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb);
        Rebuild();
    }
    internal void Commit(Mark mark)
    {
        if (!mark.Valid) return;
        if (mark.Kind == Instrument.Number) mark.Number = NextNumber;
        if ((mark.Kind == Instrument.Crop || mark.Kind == Instrument.Extend) && mark.Box == View) return;
        Apply(mark);
        edits.RemoveRange(position, edits.Count-position);
        edits.Add(mark);
        position++;
    }
    void Apply(Mark mark)
    {
        if (mark.Kind == Instrument.Extend)
        {
            Expand(mark.Box,mark.Mirror);
            return;
        }
        if (mark.Kind == Instrument.Lens)
        {
            // Read a clone to avoid GDI+ reading pixels it already overwrote.
            var box = Rectangle.Intersect(mark.Box,View);
            if (Math.Min(box.Width,box.Height)<6) return;
            using (var excerpt=Canvas.Clone(box,PixelFormat.Format32bppArgb))
            using (var g=Graphics.FromImage(Canvas))
            {
                g.TranslateTransform(box.X,box.Y);
                var lens = new Mark { Kind=Instrument.Lens,A=Point.Empty,
                    B=new Point(box.Width,box.Height),Power=mark.Power,
                    Weight=mark.Weight,RoundLens=mark.RoundLens,Color=mark.Color };
                lens.DrawLens(g,excerpt,new Rectangle(Point.Empty,box.Size));
            }
            return;
        }
        if (mark.Kind == Instrument.Crop || mark.Kind == Instrument.Blur)
        {
            var box = Rectangle.Intersect(mark.Box, View);
            if (box.Width < 2 || box.Height < 2) throw new ArgumentOutOfRangeException("box");
            if (mark.Kind == Instrument.Crop) View = box;
            else Blur(Canvas, box, 4 + 2 * mark.Weight);
            return;
        }
        using (var g = Graphics.FromImage(Canvas))
        {
            g.SetClip(View);
            mark.Draw(g);
        }
        if (mark.Kind == Instrument.Number) NextNumber++;
    }
    void Rebuild()
    {
        NextNumber = 1;
        View = new Rectangle(Point.Empty, original.Size);
        if (Canvas.Size != original.Size)
        {
            var replacement=new Bitmap(original.Width,original.Height,PixelFormat.Format32bppArgb);
            Canvas.Dispose();
            Canvas=replacement;
        }
        using (var g = Graphics.FromImage(Canvas))
        {
            g.CompositingMode=CompositingMode.SourceCopy;
            g.DrawImageUnscaled(original, Point.Empty);
        }
        for (int i=0; i<position; ++i) Apply(edits[i]);
    }
    internal void Undo() { if (CanUndo) { position--; Rebuild(); } }
    internal void Redo() { if (CanRedo) { Apply(edits[position]); position++; } }
    internal Bitmap Export() { return Canvas.Clone(View, PixelFormat.Format32bppArgb); }
    public void Dispose() { Canvas.Dispose(); }

    internal static bool Fits(Rectangle size)
    {
        return size.Width >= 2 && size.Height >= 2 && size.Width <= 32767 &&
               size.Height <= 32767 && (long)size.Width*size.Height <= 64000000;
    }
    static int Reflect(int p,int count)
    {
        int cycle = count*2;
        p=((p%cycle)+cycle)%cycle;
        return p<count ? p : cycle-1-p;
    }
    void Expand(Rectangle box, bool mirror)
    {
        if (!Fits(box) || !box.Contains(View))
            throw new ArgumentOutOfRangeException("box","Холст должен умещаться в 64 Мп и 32 767 пикселей по стороне.");
        int dx=View.Left-box.Left, dy=View.Top-box.Top;
        var target = new Bitmap(box.Width,box.Height,PixelFormat.Format32bppArgb);
        try
        {
            var source=Canvas.LockBits(new Rectangle(Point.Empty,Canvas.Size),ImageLockMode.ReadOnly,
                PixelFormat.Format32bppArgb);
            try
            {
                var dest=target.LockBits(new Rectangle(Point.Empty,target.Size),ImageLockMode.WriteOnly,
                    PixelFormat.Format32bppArgb);
                try
                {
                    int[] visible = new int[View.Width], row = new int[box.Width];
                    for (int y=0; y<box.Height; y++)
                    {
                        bool inside=y>=dy && y<dy+View.Height;
                        if (inside || mirror)
                        {
                            int sy=View.Top + Reflect(y-dy,View.Height);
                            Marshal.Copy(IntPtr.Add(source.Scan0,sy*source.Stride+View.Left*4),
                                visible,0,View.Width);
                        }
                        if (mirror)
                        {
                            for (int x=0; x<dx; x++) row[x]=visible[Reflect(x-dx,View.Width)];
                            for (int x=dx+View.Width; x<box.Width; x++) row[x]=visible[Reflect(x-dx,View.Width)];
                        }
                        else if (y==0 || y==dy+View.Height)
                        {
                            for (int x=0; x<box.Width; x++) row[x]=unchecked((int)0xffffffff);
                        }
                        if (inside || mirror) Array.Copy(visible,0,row,dx,View.Width);
                        Marshal.Copy(row,0,IntPtr.Add(dest.Scan0,y*dest.Stride),box.Width);
                    }
                }
                finally { target.UnlockBits(dest); }
            }
            finally { Canvas.UnlockBits(source); }
        }
        catch { target.Dispose(); throw; }
        Canvas.Dispose();
        Canvas=target;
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
