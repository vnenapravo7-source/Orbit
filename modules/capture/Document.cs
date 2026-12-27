using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// Coordinates are always pixels of the first frame, even after several crops.
internal enum Instrument { Arrow, Number, Highlight, Crop, Blur, Text, Brush }

internal sealed class Mark
{
    internal Instrument Kind;
    internal Point A, B;
    internal Color Color;
    internal int Weight, Number;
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
            return Box.Width >= 2 && Box.Height >= 2;
        }
    }
    internal Font LabelFont()
    {
        return new Font("Segoe UI", 13 + 3 * Weight, FontStyle.Bold, GraphicsUnit.Pixel);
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
        if (mark.Kind == Instrument.Crop && mark.Box == View) return;
        Apply(mark);
        edits.RemoveRange(position, edits.Count-position);
        edits.Add(mark);
        position++;
    }
    void Apply(Mark mark)
    {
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
        int r=0, g=0, b=0, left=0, right=0;
        for (int i=0; i<count; i++)
        {
            while (right<count && right<=i+radius)
            {
                int c=a[start+step*right++];
                r+=(c>>16)&255; g+=(c>>8)&255; b+=c&255;
            }
            if (left<i-radius)
            {
                int c=a[start+step*left++];
                r-=(c>>16)&255; g-=(c>>8)&255; b-=c&255;
            }
            int n=right-left;
            line[i]=unchecked((int)0xff000000) | ((r/n)<<16) | ((g/n)<<8) | (b/n);
        }
        for (int i=0; i<count; i++) a[start+step*i]=line[i];
    }
}
