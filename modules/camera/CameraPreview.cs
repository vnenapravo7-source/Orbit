using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

// The two images belong to one exposure. UI annotations and split rendering
// never touch the Bitmap returned by Frame for snapshots and other outputs.
sealed class CameraPreview : MediaView
{
    Bitmap before;
    float split=.5f;
    float centerX=.5f,centerY=.5f;
    int magnification=1;
    bool dragging,panning;
    Point last;
    GestureInfo pose;
    readonly Timer fade=new Timer{Interval=1650};
    internal CameraPreview()
    {
        fade.Tick+=delegate{fade.Stop();pose=null;Invalidate();};
        TabStop=true;
    }
    internal float Split{get{return split;}}
    internal int ZoomLevel { get{return magnification;} }
    internal void Feedback(GestureInfo value)
    {
        pose=value;fade.Stop();
        if(value!=null)
        {
            AccessibleDescription=value.Text;
            fade.Interval=value.Fired?1900:1150;
            fade.Start();
        }
        Invalidate();
    }
    internal void Pair(Bitmap image,Bitmap reference)
    {
        if(before!=null)before.Dispose();
        before=reference;
        Present(image);
        if(image==null){dragging=panning=Capture=false;}
    }
    internal void ClearReference()
    {
        if(before!=null)before.Dispose();
        before=null;dragging=false;Invalidate();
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
        if(Black || Frame==null || before==null && magnification==1)base.OnPaint(e);
        else
        {
            g.Clear(BackColor);
            var zone=Area;
            if(zone.Width<3 || zone.Height<3)return;
            var state=g.Save();
            using(var path=MediaStyle.Round(new Rectangle(0,0,Width-1,Height-1),12))
            {
                g.SetClip(path);g.FillRectangle(Brushes.Black,ClientRectangle);
                g.InterpolationMode=magnification>1?InterpolationMode.NearestNeighbor:InterpolationMode.Bilinear;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                DrawBitmap(g,Frame,zone);
                if(before!=null)
                {
                    int x=zone.X+(int)(zone.Width*split),y=zone.Top+zone.Height/2;
                    var section=g.Save();
                    var left=new Rectangle(zone.X,zone.Y,x-zone.X,zone.Height);
                    g.SetClip(left,CombineMode.Intersect);
                    g.FillRectangle(Brushes.Black,left);
                    DrawBitmap(g,before,zone);
                    g.Restore(section);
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
            }
            g.Restore(state);
        }
        if(pose==null || String.IsNullOrEmpty(pose.Text) || Height<76 || Width<190)return;
        int pad=12,hintH=Font.Height+19;
        int w=Math.Min(Width-2*pad,Math.Max(220,TextRenderer.MeasureText(pose.Text,Font).Width+62));
        var box=new Rectangle((Width-w)/2,Height-hintH-pad,w,hintH);
        var cue=pose.Fired?Color.FromArgb(91,220,163):Color.FromArgb(255,131,82);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        MediaStyle.Pill(g,box,13,Color.FromArgb(234,20,22,26),Color.FromArgb(87,91,100));
        GestureSymbol.Draw(g,pose.Pose,new Rectangle(box.X+10,box.Y+6,26,box.Height-13),cue);
        MediaStyle.Draw(g,pose.Text,Font,new Rectangle(box.X+42,box.Y+1,w-52,hintH-7),Color.White);
        int start=box.Left+43,len=w-59;
        using(var rail=new Pen(Color.FromArgb(86,88,94),3))
        using(var progress=new Pen(cue,3))
        {
            g.DrawLine(rail,start,box.Bottom-6,start+len,box.Bottom-6);
            g.DrawLine(progress,start,box.Bottom-6,start+(int)(len*pose.Progress),box.Bottom-6);
        }
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing){fade.Dispose();ClearReference();}
        base.Dispose(disposing);
    }
}

static class GestureSymbol
{
    internal static void Draw(Graphics g,Pose pose,Rectangle bounds,Color ink)
    {
        var state=g.Save();
        g.TranslateTransform(bounds.Left,bounds.Top);
        g.ScaleTransform(bounds.Width/36f,bounds.Height/36f);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using(var p=new Pen(ink,2.2f){StartCap=LineCap.Round,EndCap=LineCap.Round,LineJoin=LineJoin.Round})
        {
            if(pose==Pose.Cover)
            {
                g.DrawEllipse(p,3,3,30,30);g.DrawEllipse(p,10,10,16,16);g.DrawLine(p,6,30,30,6);
            }
            else if(pose==Pose.Clap)
            {
                g.DrawLines(p,new[]{new Point(9,32),new Point(2,20),new Point(13,10),new Point(17,14),
                    new Point(12,21),new Point(17,23),new Point(9,32)});
                g.DrawLines(p,new[]{new Point(28,32),new Point(35,20),new Point(24,10),new Point(20,14),
                    new Point(25,21),new Point(20,23),new Point(28,32)});
                g.DrawLine(p,18,3,18,7);g.DrawLine(p,12,4,14,7);g.DrawLine(p,24,4,22,7);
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
                if(pose==Pose.Wave)
                {
                    g.DrawArc(p,-1,1,13,16,145,86);
                    g.DrawArc(p,25,0,10,15,-42,80);
                }
            }
        }
        g.Restore(state);
    }
}
