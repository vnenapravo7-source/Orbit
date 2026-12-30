using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// The two images belong to one exposure. UI annotations and split rendering
// never touch the Bitmap returned by Frame for snapshots and other outputs.
sealed class CameraPreview : MediaView
{
    Bitmap before;
    readonly PreviewRaster raster=new PreviewRaster();
    float split=.5f;
    float centerX=.5f,centerY=.5f;
    int magnification=1;
    bool dragging,panning;
    Point last;
    GestureInfo pose;
    readonly Timer fade=new Timer{Interval=1650};
    readonly Timer guideTimer=new Timer{Interval=2100};
    int guideZone,guideFace;
    internal CameraPreview()
    {
        fade.Tick+=delegate{Feedback(null);};
        guideTimer.Tick+=delegate{ClearFraming();};
        TabStop=true;
    }
    internal void Framing(int zone,int face)
    {
        guideZone=zone;guideFace=face;
        guideTimer.Stop();guideTimer.Start();
        Invalidate();
    }
    internal void ClearFraming()
    {
        if(!guideTimer.Enabled)return;
        guideTimer.Stop();Invalidate();
    }
    // UI overlay only. The bitmap handed to the encoder, screenshots
    // and virtual camera never contains the guide.
    void DrawGuide(Graphics g,Rectangle bounds)
    {
        var target=PortraitFocus.Guide(guideZone,guideFace);
        float cx=bounds.Left+bounds.Width*(.5f+(.5f-centerX)*magnification);
        float cy=bounds.Top+bounds.Height*(.5f+(PortraitFocus.FaceY-centerY)*magnification);
        float w=target.Width*bounds.Width*magnification,h=target.Height*bounds.Height*magnification;
        float unit=Math.Max(1f,Font.Height/18f);
        var state=g.Save();
        g.SetClip(bounds,CombineMode.Intersect);
        if(before!=null)g.SetClip(new RectangleF(bounds.X+bounds.Width*split,bounds.Top,
            bounds.Width*(1-split),bounds.Height),CombineMode.Intersect);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        if(w>=3 && h>=3)
        {
            using(var fill=new SolidBrush(Color.FromArgb(38,MediaStyle.Accent)))
                g.FillRectangle(fill,cx-w/2,cy-h/2,w,h);
        }
        for(int pass=0;pass<2;pass++)
        using(var line=new Pen(pass==0?Color.FromArgb(145,0,0,0):Color.White,(pass==0?3.5f:1.5f)*unit))
        {
            if(w>=3 && h>=3)g.DrawRectangle(line,cx-w/2,cy-h/2,w,h);
            g.DrawLine(line,cx-unit*5,cy,cx+unit*5,cy);
            g.DrawLine(line,cx,cy-unit*5,cx,cy+unit*5);
        }
        g.Restore(state);
    }
    internal float Split{get{return split;}}
    internal int ZoomLevel { get{return magnification;} }
    internal void Feedback(GestureInfo value)
    {
        pose=value;fade.Stop();
        AccessibleDescription=value==null?null:value.Text;
        if(value!=null)
        {
            fade.Interval=value.Fired?1900:1150;
            fade.Start();
        }
        Invalidate();
    }
    internal void Pair(Bitmap image,Bitmap reference)
    {
        if(image==null)raster.Dispose();
        if(before!=null)before.Dispose();
        before=reference;
        Present(image);
        if(image==null){dragging=panning=Capture=false;ClearFraming();}
    }
    internal void ClearReference()
    {
        if(before!=null)before.Dispose();
        before=null;dragging=false;Invalidate();
    }
    internal Action<int> ZoomChanged;
    int wheelDelta;
    internal bool ZoomAt(Point pt,int delta)
    {
        var zone=Area;
        if(Black || Frame==null || dragging || panning || !zone.Contains(pt) || zone.Width<1 || zone.Height<1)return false;
        wheelDelta+=delta;
        while(Math.Abs(wheelDelta)>=120)
        {
            int direction=Math.Sign(wheelDelta);
            wheelDelta-=direction*120;
            int next=direction>0?Math.Min(4,magnification*2):Math.Max(1,magnification/2);
            if(next==magnification)continue;
            float u=(pt.X-zone.Left)/(float)zone.Width-.5f;
            float v=(pt.Y-zone.Top)/(float)zone.Height-.5f;
            float change=1f/magnification-1f/next;
            centerX=Limit(centerX+u*change,.5f/next);
            centerY=Limit(centerY+v*change,.5f/next);
            Zoom(next);
            if(ZoomChanged!=null)ZoomChanged(next);
        }
        return true;
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if(ZoomAt(e.Location,e.Delta))
        {
            var handled=e as HandledMouseEventArgs;
            if(handled!=null)handled.Handled=true;
            return;
        }
        base.OnMouseWheel(e);
    }
    internal void Zoom(int multiple)
    {
        magnification=multiple==2 || multiple==4 ? multiple:1;
        if(magnification==1)centerX=centerY=.5f;
        Invalidate();
    }
    Rectangle Area {get{return Frame==null?Rectangle.Empty:Fit(Frame.Size,ClientRectangle);}}
    static float Limit(float x,float edge){return Math.Max(edge,Math.Min(1-edge,x));}
    void MoveSplit(int x)
    {
        var zone=Area;
        if(zone.Width<=0)return;
        split=Limit((x-zone.Left)/(float)zone.Width,.04f);
        Invalidate();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if(Black || Frame==null || !Area.Contains(e.Location))return;
        if(before!=null && e.Button==MouseButtons.Left &&
            (magnification==1 || Math.Abs(e.X-Area.Left-Area.Width*split)<26))
        {
            dragging=Capture=true;MoveSplit(e.X);
        }
        else if(magnification>1){panning=Capture=true;last=e.Location;}
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var zone=Area;
        if(Black || zone.Width<=0 || zone.Height<=0)return;
        Cursor=before!=null && (dragging || magnification==1 || Math.Abs(e.X-zone.Left-zone.Width*split)<26)
               ?Cursors.VSplit:magnification>1?Cursors.SizeAll:Cursors.Default;
        if(dragging && Capture)MoveSplit(e.X);
        else if(panning && Capture)
        {
            centerX=Limit(centerX+(last.X-e.X)/(float)(zone.Width*magnification),.5f/magnification);
            centerY=Limit(centerY+(last.Y-e.Y)/(float)(zone.Height*magnification),.5f/magnification);
            last=e.Location;Invalidate();
        }
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if(!Capture)dragging=panning=false;
        base.OnMouseCaptureChanged(e);
    }
    protected override void OnMouseUp(MouseEventArgs e){Capture=false;base.OnMouseUp(e);}
    protected override bool ProcessCmdKey(ref Message msg,Keys key)
    {
        if(before!=null && (key==Keys.Left || key==Keys.Right))
        {
            split=Limit(split+(key==Keys.Left?-.04f:.04f),.04f);Invalidate();return true;
        }
        return base.ProcessCmdKey(ref msg,key);
    }
    void DrawBitmap(Graphics g,Bitmap b,Rectangle bounds)
    {
        float w=b.Width/(float)magnification,h=b.Height/(float)magnification;
        float x=Limit(centerX,.5f/magnification)*b.Width-w/2;
        float y=Limit(centerY,.5f/magnification)*b.Height-h/2;
        g.DrawImage(b,bounds,x,y,w,h,GraphicsUnit.Pixel);
    }
    void DrawBadge(Graphics g,string text,int left,int top,int width)
    {
        int h=Font.Height+12;
        var bg=Color.FromArgb(218,22,23,26);
        MediaStyle.Pill(g,new Rectangle(left,top,width,h),h/2,bg,bg);
        MediaStyle.Draw(g,text,Font,new Rectangle(left+6,top,width-12,h),Color.White,TextFormatFlags.HorizontalCenter);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        if(Black || Frame==null)base.OnPaint(e);
        else
        {
            var zone=Area;
            if(zone.Width<3 || zone.Height<3){g.Clear(BackColor);return;}
            var state=g.Save();
            bool scaled=Width<=8192 && Height<=8192 && (long)Width*Height<=9000000;
            if(scaled)
            {
                var target=raster.Render(ClientSize,zone,BackColor,Frame,before,(int)(zone.Width*split),
                    magnification,centerX,centerY);
                g.InterpolationMode=InterpolationMode.NearestNeighbor;
                g.CompositingMode=CompositingMode.SourceCopy;
                g.DrawImageUnscaled(target,0,0);
                g.CompositingMode=CompositingMode.SourceOver;
            }
            else
            {
                g.Clear(BackColor);
                using(var path=MediaStyle.Round(new Rectangle(0,0,Width-1,Height-1),12))g.SetClip(path);
                g.FillRectangle(Brushes.Black,ClientRectangle);
                g.InterpolationMode=magnification>1?InterpolationMode.NearestNeighbor:InterpolationMode.Bilinear;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                DrawBitmap(g,Frame,zone);
            }
            if(before!=null)
            {
                int x=zone.X+(int)(zone.Width*split),y=zone.Top+zone.Height/2;
                if(!scaled)
                {
                    var section=g.Save();
                    var left=new Rectangle(zone.X,zone.Y,x-zone.X,zone.Height);
                    g.SetClip(left,CombineMode.Intersect);
                    g.FillRectangle(Brushes.Black,left);
                    DrawBitmap(g,before,zone);
                    g.Restore(section);
                }
                using(var pen=new Pen(Color.White,2))g.DrawLine(pen,x,zone.Top,x,zone.Bottom);
                g.SmoothingMode=SmoothingMode.AntiAlias;
                g.FillEllipse(Brushes.White,x-14,y-14,28,28);
                using(var pen=new Pen(Color.FromArgb(29,31,34),2))
                {
                    g.DrawLines(pen,new[]{new Point(x-3,y-4),new Point(x-7,y),new Point(x-3,y+4)});
                    g.DrawLines(pen,new[]{new Point(x+3,y-4),new Point(x+7,y),new Point(x+3,y+4)});
                }
                if(x-zone.Left>72)DrawBadge(g,"До",zone.Left+8,zone.Top+8,54);
                if(zone.Right-x>98)DrawBadge(g,"После",zone.Right-90,zone.Top+8,82);
            }
            if(guideTimer.Enabled)DrawGuide(g,zone);
            g.Restore(state);
        }
        if(pose==null || String.IsNullOrEmpty(pose.Text) || Height<76 || Width<190)return;
        float scale=Math.Max(1f,Font.Height/18f);
        int pad=(int)(12*scale),gutter=(int)(12*scale),icon=(int)(25*scale);
        int w=Math.Min(Width-2*pad,Math.Max((int)(220*scale),TextRenderer.MeasureText(pose.Text,Font).Width+icon+3*gutter));
        int available=w-icon-3*gutter;
        if(available<64)return;
        const TextFormatFlags flags=TextFormatFlags.NoPrefix|TextFormatFlags.WordBreak|TextFormatFlags.EndEllipsis;
        int lines=TextRenderer.MeasureText(pose.Text,Font,new Size(available,Int32.MaxValue),flags).Height;
        int hintH=Math.Min(Height-2*pad,Math.Max(icon+gutter,Math.Min(3*Font.Height,lines)+(int)(19*scale)));
        if(hintH<icon)return;
        var box=new Rectangle((Width-w)/2,Height-hintH-pad,w,hintH);
        var cue=pose.Fired?Color.FromArgb(91,220,163):Color.FromArgb(255,131,82);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        MediaStyle.Pill(g,box,13,Color.FromArgb(234,20,22,26),Color.FromArgb(87,91,100));
        GestureSymbol.Draw(g,pose.Pose,new Rectangle(box.X+gutter,box.Y+(hintH-icon)/2,icon,icon),cue);
        int start=box.Left+icon+2*gutter;
        int labelH=Math.Min(lines,hintH-gutter);
        TextRenderer.DrawText(g,pose.Text,Font,new Rectangle(start,box.Top+Math.Max(1,(hintH-labelH-gutter/2)/2),
            available,labelH+1),Color.White,flags);
        using(var rail=new Pen(Color.FromArgb(86,88,94),3*scale))
        using(var progress=new Pen(cue,3*scale))
        {
            int y=box.Bottom-gutter/2;
            g.DrawLine(rail,start,y,start+available,y);
            g.DrawLine(progress,start,y,start+(int)(available*pose.Progress),y);
        }
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing){raster.Dispose();fade.Dispose();guideTimer.Dispose();ClearReference();}
        base.Dispose(disposing);
    }
}

static class GestureSymbol
{
    internal static void Draw(Graphics g,Pose pose,Rectangle bounds,Color ink)
    {
        var state=g.Save();
        int side=Math.Min(bounds.Width,bounds.Height);
        g.TranslateTransform(bounds.Left+(bounds.Width-side)/2f,bounds.Top+(bounds.Height-side)/2f);
        g.ScaleTransform(side/36f,side/36f);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using(var p=new Pen(ink,2.2f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round})
        {
            if(pose==Pose.Cover)
            {
                g.DrawEllipse(p,3,3,30,30);g.DrawEllipse(p,10,10,16,16);g.DrawLine(p,6,30,30,6);
            }
            else if(pose==Pose.Shush)
            {
                g.DrawArc(p,3,2,30,30,112,276);
                g.DrawLine(p,11,12,11,14);g.DrawLine(p,25,12,25,14);
                g.DrawLine(p,11,21,15,21);g.DrawLine(p,21,21,25,21);
                g.DrawArc(p,15,14,6,6,180,180);
                g.DrawLine(p,15,17,15,27);g.DrawLine(p,21,17,21,24);
                g.DrawLines(p,new[]{new Point(21,24),new Point(27,25),new Point(29,28),new Point(28,34)});
                g.DrawBezier(p,15,27,10,23,9,29,15,34);
            }
            else if(pose==Pose.Horns)
            {
                g.DrawLine(p,7,23,4,7);g.DrawArc(p,4,4,6,6,180,180);g.DrawLine(p,10,7,13,16);
                g.DrawArc(p,13,13,6,6,180,180);g.DrawLine(p,19,16,19,20);
                g.DrawArc(p,19,14,6,6,180,180);g.DrawLine(p,25,17,27,10);
                g.DrawArc(p,27,7,6,6,180,180);g.DrawLine(p,33,10,30,24);
                g.DrawBezier(p,30,24,28,37,11,37,7,23);
                g.DrawBezier(p,8,24,10,19,19,20,22,22);
                g.DrawBezier(p,22,22,25,26,16,25,15,28);
            }
            else
            {
                bool closed=pose==Pose.Fist,v=pose==Pose.Victory;
                g.DrawArc(p,8,11,21,22,0,163);
                g.DrawLine(p,9,25,4,17);g.DrawLine(p,4,17,7,15);g.DrawLine(p,7,15,12,20);
                for(int i=0;i<4;i++)
                {
                    int x=12+5*i,y=closed||v && i>=2?15:6+Math.Abs(i-1)*2;
                    int dx=v && i<2?(i==0?-5:5):0;
                    g.DrawLine(p,x,20,x+dx,y);
                    g.DrawArc(p,x+dx,y-3,4,6,180,180);
                    g.DrawLine(p,x+dx+4,y,x+4,20);
                }
                g.DrawLine(p,31,20,29,25);
            }
        }
        g.Restore(state);
    }
}
