using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Threading;
using System.Runtime.InteropServices;

sealed class StudioTimeline : Control
{
    readonly Bitmap[] pictures=new Bitmap[14];
    int first,last,position,total,drag=-1;
    Edition plan;
    public Action<int> Seek;
    public Action<int,int> Trim;

    internal StudioTimeline()
    {
        Dock=DockStyle.Bottom;
        Height=105;
        TabStop=true;
        DoubleBuffered=true;
        ResizeRedraw=true;
        AccessibleName="Шкала записи";
        AccessibleRole=AccessibleRole.Slider;
        Cursor=Cursors.Hand;
    }
    public int Tiles { get {return pictures.Length;} }
    public void SetThumbnail(int i,Bitmap value)
    {
        if(pictures[i]!=null) pictures[i].Dispose();
        pictures[i]=value;Invalidate();
    }
    public void SetPlan(Edition edit,int frames)
    {
        plan=edit;total=frames;
        first=plan.First;last=plan.Last;
        Invalidate();
    }
    public void SetPosition(int index)
    {
        position=index;
        AccessibleDescription="Кадр "+(index+1)+" из "+total;
        Invalidate();
    }
    int Edge { get { return Math.Max(12,Height/8); } }
    int At(int frame)
    {
        return Edge+(int)((long)(Width-2*Edge)*frame/Math.Max(1,total));
    }
    int Frame(int x)
    {
        return Math.Max(0,Math.Min(total,(int)Math.Round((x-Edge)*(double)total/Math.Max(1,Width-2*Edge))));
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(BackColor);
        if (Width<60 || Height<36 || total==0 || plan==null) return;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int pad=Edge,left=At(first),right=At(last),y=Height/4,bottom=Height-Edge;
        var strip=new Rectangle(pad,y,Width-2*pad,bottom-y);
        MediaStyle.Pill(g,strip,7,MediaStyle.Field,MediaStyle.Edge);
        var state=g.Save();
        using(var path=MediaStyle.Round(strip,7)) g.SetClip(path);
        for (int i=0;i<Tiles;i++)
        {
            if(pictures[i]==null) continue;
            int x=pad+strip.Width*i/Tiles;
            int next=pad+strip.Width*(i+1)/Tiles;
            var target=new Rectangle(x,y,next-x,bottom-y);
            g.DrawImage(pictures[i],target);
        }
        using(var shade=new SolidBrush(Color.FromArgb(172,0,0,0)))
        {
            g.FillRectangle(shade,pad,y,left-pad,strip.Height);
            g.FillRectangle(shade,right,y,Width-pad-right,strip.Height);
        }
        using(var cut=new HatchBrush(HatchStyle.ForwardDiagonal,Color.FromArgb(180,226,79,64),
                                     Color.FromArgb(204,40,26,27)))
            foreach(var part in plan.Cuts)
                g.FillRectangle(cut,At(part.First),y,Math.Max(1,At(part.Last)-At(part.First)),strip.Height);
        g.Restore(state);
        foreach (var part in plan.Points)
            MediaStyle.Pill(g,new Rectangle(At(part.First),2,Math.Max(3,At(part.Last)-At(part.First)),7),
                4,Color.MediumSlateBlue,Color.MediumSlateBlue);
        foreach (var part in plan.Layers)
            MediaStyle.Pill(g,new Rectangle(At(part.First),13,Math.Max(3,At(part.Last)-At(part.First)),7),
                4,Color.Teal,Color.Teal);
        using(var pen=new Pen(MediaStyle.Accent,2))
        {
            g.DrawLine(pen,left,y,right,y);
            g.DrawLine(pen,left,bottom,right,bottom);
        }
        foreach(int x in new[]{left,right})
        {
            var box=new Rectangle(x-pad/2,y-2,pad,strip.Height+4);
            MediaStyle.Pill(g,box,pad/3,MediaStyle.Primary,MediaStyle.Primary);
            g.DrawLine(Pens.White,x,y+strip.Height/3,x,bottom-strip.Height/3);
        }
        int head=At(position);
        using(var pen=new Pen(MediaStyle.Text,3))
        {
            g.DrawLine(pen,head,Edge,head,Height-4);
            g.FillEllipse(pen.Brush,head-5,Edge-5,10,10);
        }
        if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,ClientRectangle);
    }
    void MoveHead(int x)
    {
        int f=Frame(x);
        if (drag==1) first=Math.Min(last-1,f);
        if (drag==2) last=Math.Max(first+1,f);
        if (Seek!=null) Seek(drag==1?first:drag==2?last-1:Math.Min(total-1,f));
        Invalidate();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(total<1 || e.Button!=MouseButtons.Left) return;
        Focus();Capture=true;
        int a=Math.Abs(e.X-At(first)),b=Math.Abs(e.X-At(last));
        drag=e.Y<Height/4?0:a<=Edge && a<b?1:b<=Edge?2:0;
        MoveHead(e.X);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(Capture && drag>=0) MoveHead(e.X);
        else Cursor=Math.Min(Math.Abs(e.X-At(first)),Math.Abs(e.X-At(last)))<Edge?Cursors.SizeWE:Cursors.Hand;
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int mode=drag;drag=-1;Capture=false;
        if (mode>0 && Trim!=null) Trim(first,last);
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key)
    {
        if(Seek!=null && (key==Keys.Left || key==Keys.Right || key==Keys.Home || key==Keys.End))
        {
            int frame=key==Keys.Home?0:key==Keys.End?total-1:position+(key==Keys.Left?-1:1);
            Seek(Math.Max(0,Math.Min(total-1,frame)));return true;
        }
        return base.ProcessCmdKey(ref msg,key);
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing) foreach(var b in pictures) if(b!=null)b.Dispose();
        base.Dispose(disposing);
    }
}

sealed class EditorView : MediaView
{
    Point first,last;
    bool dragging;
    public Action<Point,Point> Place;
    public bool Drawing { get; set; }
    Rectangle Area { get { return Frame==null?Rectangle.Empty:Fit(Frame.Size,ClientRectangle); } }
    Point Convert(Point location)
    {
        var area=Area;
        return new Point(Math.Max(0,Math.Min(Frame.Width-1,(location.X-area.Left)*Frame.Width/area.Width)),
                         Math.Max(0,Math.Min(Frame.Height-1,(location.Y-area.Top)*Frame.Height/area.Height)));
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Drawing || Frame==null || !Area.Contains(e.Location) || e.Button!=MouseButtons.Left) return;
        Capture=true;dragging=true;first=last=e.Location;
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(!dragging)return;
        last=e.Location;Invalidate();
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        bool draw=dragging && Frame!=null && Area.Width>0 && Area.Height>0 && Place!=null;
        dragging=false;Capture=false;
        if(draw) Place(Convert(first),Convert(e.Location));
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!dragging) return;
        var r=Rectangle.FromLTRB(Math.Min(first.X,last.X),Math.Min(first.Y,last.Y),
            Math.Max(first.X,last.X),Math.Max(first.Y,last.Y));
        using(var line=new Pen(MediaStyle.Accent,2){DashStyle=DashStyle.Dash}) e.Graphics.DrawRectangle(line,r);
    }
}

// Preview the same edited PCM blocks as export without creating a temporary
// audio file. A bounded waveOut queue is stopped on seek, pause or close.
sealed class StudioSound : IDisposable
{
    [StructLayout(LayoutKind.Sequential,Pack=2)]
    struct Format
    {
        public ushort tag,channels;
        public uint samples,bytes;
        public ushort align,bits,extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Header
    {
        public IntPtr data;
        public int size,recorded;
        public IntPtr user;
        public int flags,loops;
        public IntPtr next,reserved;
    }
    [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr device,uint id,ref Format format,IntPtr signal,
                                                            IntPtr user,uint flags);
    [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr device,IntPtr buffer,int size);
    [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr device,IntPtr buffer,int size);
    [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr device,IntPtr buffer,int size);
    readonly int size=Marshal.SizeOf(typeof(Header));
    readonly ManualResetEvent stop=new ManualResetEvent(false);
    readonly Thread worker;
    readonly Action<string> warning;
    static void Check(int error)
    {
        if(error!=0) throw new IOException("Ошибка воспроизведения звука Windows · "+error);
    }
    public StudioSound(Project doc,Edition plan,int[] timeline,int start,Action<string> error)
    {
        warning=error;
        worker=new Thread(()=>Run(doc,plan,timeline,start)){Name="sTools Studio audio",IsBackground=true};
        worker.Start();
    }
    void Run(Project doc,Edition plan,int[] timeline,int start)
    {
        try
        {
            using(var pcm=EditedPcm.Open(doc,plan,timeline.Length))
            using(var ready=new AutoResetEvent(false))
            {
                if(pcm==null)return;
                var format=new Format{tag=1,channels=1,samples=Movie.AudioRate,bytes=Movie.AudioRate*2,align=2,bits=16};
                IntPtr device;
                Check(waveOutOpen(out device,UInt32.MaxValue,ref format,ready.SafeWaitHandle.DangerousGetHandle(),IntPtr.Zero,0x50000));
                var blocks=new IntPtr[3];
                var prepared=new bool[3];
                var events=new WaitHandle[]{stop,ready};
                int next=start;
                try
                {
                    while(!stop.WaitOne(0))
                    {
                        bool pending=false;
                        for(int i=0;i<blocks.Length;i++)
                        {
                            if(blocks[i]==IntPtr.Zero) blocks[i]=Marshal.AllocHGlobal(size+pcm.Block.Length);
                            var slot=blocks[i];
                            if (prepared[i])
                            {
                                if ((((Header)Marshal.PtrToStructure(slot,typeof(Header))).flags&1)==0)
                                { pending=true;continue; }
                                Check(waveOutUnprepareHeader(device,slot,size));prepared[i]=false;
                            }
                            if(next>=timeline.Length) continue;
                            int n=pcm.Read(next,timeline[next]);
                            var data=IntPtr.Add(slot,size);
                            Marshal.Copy(pcm.Block,0,data,n);
                            Marshal.StructureToPtr(new Header{data=data,size=n},slot,false);
                            Check(waveOutPrepareHeader(device,slot,size));prepared[i]=true;
                            Check(waveOutWrite(device,slot,size));pending=true;next++;
                        }
                        if (!pending)break;
                        if(WaitHandle.WaitAny(events,1500)==WaitHandle.WaitTimeout)
                            throw new TimeoutException("Аудиоустройство перестало отвечать.");
                    }
                }
                finally
                {
                    int result=waveOutReset(device);
                    for(int i=0;i<blocks.Length;i++)
                    {
                        if(blocks[i]==IntPtr.Zero) continue;
                        int code=prepared[i]?waveOutUnprepareHeader(device,blocks[i],size):0;
                        if(code==0) Marshal.FreeHGlobal(blocks[i]);
                        else result=code;
                    }
                    int close=waveOutClose(device);
                    Check(result==0?close:result);
                }
            }
        }
        catch(Exception ex) { if(!stop.WaitOne(0)) warning(ex.GetBaseException().Message); }
    }
    public void Dispose()
    {
        stop.Set();
        if (worker.Join(350)) stop.Dispose();
    }
}
