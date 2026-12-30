using System;
using System.IO;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Threading;
using System.Runtime.InteropServices;

sealed partial class StudioTimeline : Control
{
    readonly Bitmap[] pictures=new Bitmap[14];
    int first,last,position,total,drag=-1,selected;
    int origin,a,b,pressX;
    internal bool Selecting;
    int[] clicks=new int[0];
    byte[] mic,system;
    Edition plan;
    Edition.Span moving;
    public Action<int> Seek,FocusAt;
    public Action<int,int> Trim,PreviewRange;
    public Action<Edition.Span,int,int> Edit;

    internal StudioTimeline()
    {
        Dock=DockStyle.Bottom;
        Height=148;
        TabStop=true;
        DoubleBuffered=true;
        ResizeRedraw=true;
        AccessibleName="Шкала записи";
        AccessibleRole=AccessibleRole.Slider;
        Cursor=Cursors.Hand;
    }
    public int Tiles { get {return pictures.Length;} }
    internal void Initialise(Project doc)
    {
        clicks=doc.Clicks();
    }
    // A compact overview. Read at most 2 MiB per track, even for long
    // sessions, using the same sample rate and time origin as the mixer.
    internal static byte[] Wave(string path,Project doc,Func<bool> cancel)
    {
        using(var file=File.OpenRead(path))
        {
            long length=Movie.SeekPcm(file,0),offset=file.Position;
            long total=doc.Duration*(long)Movie.AudioRate/doc.Fps;
            var peaks=new byte[1024];
            var data=new byte[2048];
            for(int i=0;i<peaks.Length && !cancel();i++)
            {
                long start=total*i/peaks.Length;
                long end=total*(i+1)/peaks.Length;
                file.Position=offset+2*start;
                if(file.Position>=length)break;
                int n=(int)Math.Min(Math.Min(length-file.Position,data.Length),2*(end-start));
                int count=file.Read(data,0,n),peak=0;
                for(int k=0;k<count-1;k+=2)
                    peak=Math.Max(peak,Math.Abs((int)(short)(data[k]+(data[k+1]<<8))));
                peaks[i]=(byte)Math.Min(255,(int)Math.Sqrt(peak*2));
            }
            return peaks;
        }
    }
    internal void SetAudio(byte[] speech,byte[] desktop)
    {
        mic=speech;system=desktop;Invalidate();
    }
    public void SetThumbnail(int i,Bitmap value)
    {
        if(pictures[i]!=null)pictures[i].Dispose();
        pictures[i]=value;Invalidate();
    }
    public void SetPlan(Edition edit,int frames,int begin,int end,int highlight)
    {
        plan=edit;total=frames;
        first=begin;last=end;selected=highlight;
        Invalidate();
    }
    public void SetPosition(int index)
    {
        int before=At(position);
        position=index;
        AccessibleDescription="Кадр "+(index+1)+" из "+total;
        int now=At(position);
        if(drag>0)Invalidate();
        else Invalidate(new Rectangle(Math.Min(before,now)-Edge,0,Math.Abs(before-now)+Edge*2+2,Height));
    }
    int Edge {get{return Math.Max(10,Height/13);}}
    int LabelWidth {get{return Math.Max(55,Math.Min(Width/5,Height*3/5));}}
    int Row {get{return Math.Max(12,Height/7);}}
    int Start {get{return Row*3+2;}}
    int StripBottom {get{return Height-4-(mic!=null || system!=null?(mic!=null && system!=null?2:1)*Row:0);}}
    int Pixels {get{return Math.Max(1,Width-LabelWidth-Edge);}}
    int At(int frame)
    {
        return LabelWidth+(int)((long)Pixels*frame/Math.Max(1,total));
    }
    int Frame(int x)
    {
        return Math.Max(0,Math.Min(total,(int)Math.Round((x-LabelWidth)*(double)total/Pixels)));
    }
    Rectangle Block(Edition.Span item,int row)
    {
        int x=At(item==moving?a:item.First);
        int right=At(item==moving?b:item.Last);
        return new Rectangle(x,row*Row+2,Math.Max(4,right-x),Row-4);
    }
    void Item(Graphics g,Edition.Span entry,int row,Color colour,string label,bool active)
    {
        var box=Block(entry,row);
        MediaStyle.Pill(g,box,Math.Max(2,Row/4),colour,active || entry==moving?MediaStyle.Text:colour);
        if(box.Width>Row*3)
            MediaStyle.Draw(g,label,Font,Rectangle.Inflate(box,-3,3),Color.White,TextFormatFlags.HorizontalCenter);
    }
    void Label(Graphics g,string value,int y)
    {
        MediaStyle.Draw(g,value,Font,new Rectangle(3,y,LabelWidth-9,Row),MediaStyle.Sub);
    }
    void Audio(Graphics g,string label,byte[] data,int at,Color colour,int gain)
    {
        Label(g,label,at);
        int mid=at+Row/2;
        using(var pen=new Pen(gain==0?MediaStyle.Edge:colour))
        for(int x=0;x<Pixels;x+=2)
        {
            int k=x*data.Length/Pixels;
            int h=Math.Max(1,Math.Min(Row/2-2,data[k]*(Row/2-2)*gain/25500));
            g.DrawLine(pen,LabelWidth+x,mid-h,LabelWidth+x,mid+h);
        }
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(BackColor);
        if(Width<100 || Height<92 || total==0 || plan==null)return;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int pad=LabelWidth,left=At(first),right=At(last),y=Start,bottom=StripBottom;
        var strip=new Rectangle(pad,y,Pixels,bottom-y);
        Label(g,"Зум",0);Label(g,"Метки",Row);Label(g,"Темп",2*Row);Label(g,Selecting?"Отрезок":"Экран",y+(strip.Height-Row)/2);
        for(int i=0;i<3;i++)
            MediaStyle.Pill(g,new Rectangle(pad,i*Row+2,Pixels,Row-4),4,MediaStyle.Field,MediaStyle.Edge);
        MediaStyle.Pill(g,strip,7,MediaStyle.Field,MediaStyle.Edge);
        var state=g.Save();
        using(var path=MediaStyle.Round(strip,7))g.SetClip(path);
        for(int i=0;i<Tiles;i++)
        {
            if(pictures[i]==null)continue;
            int x=pad+strip.Width*i/Tiles;
            int next=pad+strip.Width*(i+1)/Tiles;
            var target=new Rectangle(x,y,next-x,bottom-y);
            if(!target.IntersectsWith(e.ClipRectangle))continue;
            g.DrawImage(pictures[i],target);
        }
        using(var shade=new SolidBrush(Color.FromArgb(188,0,0,0)))
        {
            g.FillRectangle(shade,pad,y,left-pad,strip.Height);
            g.FillRectangle(shade,right,y,pad+Pixels-right,strip.Height);
        }
        using(var cut=new HatchBrush(HatchStyle.ForwardDiagonal,Color.FromArgb(180,226,79,64),
                                     Color.FromArgb(204,40,26,27)))
        {
            if(plan.First>0)g.FillRectangle(cut,pad,y,At(plan.First)-pad,strip.Height);
            if(plan.Last<total)g.FillRectangle(cut,At(plan.Last),y,At(total)-At(plan.Last),strip.Height);
            foreach(var part in plan.Cuts)
                g.FillRectangle(cut,At(part.First),y,Math.Max(1,At(part.Last)-At(part.First)),strip.Height);
        }
        g.Restore(state);
        for(int i=0;i<plan.Parts.Count;i++)
        {
            var part=plan.Parts[i];
            int x=At(part.First);
            g.DrawLine(Pens.White,x,y,x,bottom);
            int width=Math.Min(2*Row,At(part.Last)-x-2);
            if(width<Row)continue;
            var rect=new Rectangle(x+2,y+2,width,Row);
            MediaStyle.Pill(g,rect,5,MediaStyle.Surface,MediaStyle.Edge);
            MediaStyle.Draw(g,(i+1).ToString(),Font,rect,MediaStyle.Text,TextFormatFlags.HorizontalCenter);
        }
        var purple=Color.FromArgb(102,79,191);
        var teal=Color.FromArgb(12,120,112);
        var blue=Color.FromArgb(45,99,167);
        if(plan.Zoom>100)
            using(var dot=new SolidBrush(MediaStyle.Sub))
            {
                int previous=-100;
                foreach(int click in clicks)
                {
                    int x=At(click);
                    if(x-previous<Row/3)continue;
                    g.FillEllipse(dot,x-2,Row/2-2,5,5);
                    previous=x;
                }
            }
        int index=0;
        foreach(var part in plan.Points)Item(g,part,0,purple,part.Zoom+"%",selected==index++);
        foreach(var part in plan.Layers)
            Item(g,part,1,teal,part.Text??(part.Kind==Edition.Tool.Mask?"Маска":"Метка"),selected==index++);
        foreach(var part in plan.Speeds)Item(g,part,2,blue,part.Percent+"%",false);
        if(mic!=null)Audio(g,"Микрофон",mic,bottom,MediaStyle.Accent,plan.Gain);
        if(system!=null)Audio(g,"Windows",system,bottom+(mic!=null?Row:0),MediaStyle.Dark?Color.Turquoise:teal,plan.SystemGain);
        // The tint plus white contrast line stays visible on bright and dark recordings.
        if(first!=0 || last!=total)
        {
            using(var tint=new SolidBrush(Color.FromArgb(42,MediaStyle.Accent)))
                g.FillRectangle(tint,left,y,Math.Max(1,right-left),strip.Height);
            using(var rim=new Pen(Color.FromArgb(205,Color.White),Math.Max(3,Edge/3)))
                g.DrawRectangle(rim,left,y,Math.Max(1,right-left),strip.Height);
        }
        using(var pen=new Pen(MediaStyle.Accent,Math.Max(2,Edge/5)))
        {
            g.DrawLine(pen,left,y,right,y);
            g.DrawLine(pen,left,bottom,right,bottom);
        }
        foreach(int x in new[]{left,right})
        {
            var box=new Rectangle(x-Edge/2,y-2,Edge,strip.Height+4);
            MediaStyle.Pill(g,box,Edge/3,MediaStyle.Primary,MediaStyle.Primary);
            using(var grip=new Pen(MediaStyle.OnPrimary))g.DrawLine(grip,x,y+strip.Height/3,x,bottom-strip.Height/3);
        }
        int head=At(position);
        using(var outline=new Pen(Color.FromArgb(90,MediaStyle.Surface),4))
        using(var pen=new Pen(MediaStyle.Text,2))
        {
            g.DrawLine(outline,head,3,head,Height-4);
            g.DrawLine(pen,head,3,head,Height-4);
            g.FillEllipse(pen.Brush,head-4,0,8,8);
        }
        if(Focused && ShowFocusCues)ControlPaint.DrawFocusRectangle(g,ClientRectangle);
    }
    Edition.Span Hit(Point p,out int mode)
    {
        mode=0;
        if(p.Y>=Start || p.Y<0 || plan==null)return null;
        int row=p.Y/Row;
        if(row>=3)return null;
        int count=row==0?plan.Points.Count:row==1?plan.Layers.Count:plan.Speeds.Count;
        for(int i=count-1;i>=0;i--)
        {
            Edition.Span entry=row==0?(Edition.Span)plan.Points[i]:row==1?(Edition.Span)plan.Layers[i]:plan.Speeds[i];
            var box=Block(entry,row);
            if(!Rectangle.Inflate(box,3,2).Contains(p))continue;
            int margin=Math.Max(1,Math.Min(Edge,box.Width/4));
            mode=p.X<=box.Left+margin?4:p.X>=box.Right-margin?5:3;
            return entry;
        }
        return null;
    }
    void MoveHead(int x)
    {
        int f=Frame(x);
        if(moving!=null)
        {
            int delta=f-origin;
            if(drag==3)
            {
                a=Math.Max(0,Math.Min(total-moving.Last+moving.First,moving.First+delta));
                b=a+moving.Last-moving.First;
            }
            else if(drag==4)a=Math.Max(0,Math.Min(b-1,moving.First+delta));
            else if(drag==5)b=Math.Max(a+1,Math.Min(total,moving.Last+delta));
        }
        else if(drag==1)first=Math.Min(last-1,f);
        else if(drag==2)last=Math.Max(first+1,f);
        else if(drag==6){first=Math.Min(origin,Math.Min(total-1,f));last=Math.Min(total,Math.Max(origin,f)+1);}
        if((drag==1 || drag==2 || drag==6) && PreviewRange!=null)PreviewRange(first,last);
        if(Seek!=null)Seek(drag==1?first:drag==2?last-1:drag==4?a:drag==5?b-1:Math.Min(total-1,f));
        Invalidate();
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(total<1 || e.Button!=MouseButtons.Left || e.X<LabelWidth-Edge)return;
        Focus();Capture=true;
        pressX=e.X;
        origin=Math.Min(total-1,Frame(e.X));
        moving=Hit(e.Location,out drag);
        if((ModifierKeys&Keys.Shift)!=0){moving=null;drag=6;}
        else if(moving!=null){a=moving.First;b=moving.Last;}
        else if(e.Y>=Start && e.Y<=StripBottom)
        {
            int low=Math.Abs(e.X-At(first)),high=Math.Abs(e.X-At(last));
            drag=low<=Edge && (low<high || low==high && e.X<=At(first))?1:
                high<=Edge?2:Selecting?7:0;
        }
        MoveHead(e.X);
    }
    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if(e.Button!=MouseButtons.Left || e.Y<0 || e.Y>=Row || moving!=null || plan==null ||
           plan.Zoom<=100 || FocusAt==null)return;
        int best=-1,distance=Edge;
        foreach(int click in clicks)
        {
            int delta=Math.Abs(At(click)-e.X);
            if(delta<=distance){best=click;distance=delta;}
        }
        if(best>=0)FocusAt(best);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if(Capture && drag>=0)
        {
            // A plain click still seeks, without replacing an existing selection.
            if(drag==7 && Math.Abs(e.X-pressX)>=Math.Max(3,Edge/3))drag=6;
            MoveHead(e.X);
        }
        else
        {
            int mode;
            var span=Hit(e.Location,out mode);
            bool trim=e.Y>=Start && e.Y<=StripBottom && Math.Min(Math.Abs(e.X-At(first)),Math.Abs(e.X-At(last)))<Edge;
            Cursor=trim || mode>3?Cursors.SizeWE:span!=null?Cursors.SizeAll:
                Selecting && e.Y>=Start && e.Y<=StripBottom?Cursors.Cross:Cursors.Hand;
        }
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if(e.Button!=MouseButtons.Left)return;
        if(drag==7 && Math.Abs(e.X-pressX)>=Math.Max(3,Edge/3))drag=6;
        if(drag==1 || drag==2 || drag==6)MoveHead(e.X);
        int mode=drag;var item=moving;
        drag=-1;moving=null;Capture=false;
        if(item!=null && Edit!=null)Edit(item,a,b);
        else if((mode==1 || mode==2 || mode==6) && Trim!=null)Trim(first,last);
        Invalidate();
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
        if(disposing)foreach(var b in pictures)if(b!=null)b.Dispose();
        base.Dispose(disposing);
    }
}

sealed class EditorView : MediaView
{
    Point first,last;
    bool dragging;
    public Action<Point,Point> Place;
    public bool Drawing { get; set; }
    public bool DragCamera { get; set; }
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
        if(DragCamera)
        {
            using(var pen=new Pen(MediaStyle.Accent,2){DashStyle=DashStyle.Dash})
            {
                e.Graphics.DrawLine(pen,first,last);
                e.Graphics.DrawEllipse(pen,last.X-9,last.Y-9,18,18);
            }
            return;
        }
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
