using System;
using System.Collections.Generic;
using System.Text;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

// Shared by the preview, recorder and editor. Keep the same palette as the hub.
static class MediaStyle
{
    internal static bool Dark { get { return MintTheme.Dark; } }
    internal static Color Surface { get { return MintTheme.Base; } }
    internal static Color Field { get { return MintTheme.Card; } }
    internal static Color Edge { get { return MintTheme.Edge; } }
    internal static Color Text { get { return MintTheme.Text; } }
    internal static Color Sub { get { return MintTheme.Sub; } }
    internal static Color Accent { get { return MintTheme.Accent; } }
    internal static Color Primary { get { return MintTheme.Primary; } }
    internal static Color OnPrimary { get { return MintTheme.OnPrimary; } }
    internal static GraphicsPath Round(Rectangle r, int radius)
    {
        int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        if (d < 2) p.AddRectangle(r);
        else
        {
            p.AddArc(r.Left,r.Top,d,d,180,90);
            p.AddArc(r.Right-d,r.Top,d,d,270,90);
            p.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);
            p.AddArc(r.Left,r.Bottom-d,d,d,90,90);
        }
        p.CloseFigure();
        return p;
    }
    internal static void Pill(Graphics g, Rectangle r, int radius, Color fill, Color edge)
    {
        if (r.Width < 2 || r.Height < 2) return;
        using (var shape = Round(r, radius))
        using (var brush = new SolidBrush(fill))
        using (var pen = new Pen(edge))
        {
            g.FillPath(brush, shape);
            if (edge != fill) g.DrawPath(pen, shape);
        }
    }

    internal static void SmoothShape(Graphics target,Size size,Color background,Action<Graphics> draw)
    {
        if(size.Width<1 || size.Height<1)return;
        const int scale=3;
        using(var surface=new Bitmap(size.Width*scale,size.Height*scale,PixelFormat.Format32bppPArgb))
        using(var result=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppPArgb))
        {
            using(var g=Graphics.FromImage(surface))
            {
                g.Clear(background);
                g.ScaleTransform(scale,scale);
                draw(g);
            }
            // Average coverage before sending the finished pixels to GDI+.
            // This keeps edges smooth when the host only blits whole pixels.
            var input=surface.LockBits(new Rectangle(Point.Empty,surface.Size),ImageLockMode.ReadOnly,surface.PixelFormat);
            try
            {
                var output=result.LockBits(new Rectangle(Point.Empty,size),ImageLockMode.WriteOnly,result.PixelFormat);
                try
                {
                    var source=new byte[input.Stride*surface.Height];
                    var pixels=new byte[output.Stride*size.Height];
                    Marshal.Copy(input.Scan0,source,0,source.Length);
                    for(int y=0;y<size.Height;y++)
                        for(int x=0;x<size.Width;x++)
                        {
                            int start=y*scale*input.Stride+x*scale*4;
                            int end=y*output.Stride+x*4;
                            for(int component=0;component<4;component++)
                            {
                                int sum=0;
                                for(int row=0;row<scale;row++)
                                    for(int column=0;column<scale;column++)
                                        sum+=source[start+row*input.Stride+column*4+component];
                                pixels[end+component]=(byte)((sum+scale*scale/2)/(scale*scale));
                            }
                        }
                    Marshal.Copy(pixels,0,output.Scan0,pixels.Length);
                }
                finally{result.UnlockBits(output);}
            }
            finally{surface.UnlockBits(input);}
            target.DrawImageUnscaled(result,Point.Empty);
        }
    }
    internal static void ShapeWindow(Form form, int radius)
    {
        if (form.Width < 8 || form.Height < 8) return;
        if(Orbit.NativeCorners(form,true))
        {
            var prior=form.Region;
            if(prior!=null){form.Region=null;prior.Dispose();}
            return;
        }
        using (var path = Round(form.ClientRectangle, radius))
        {
            Region old = form.Region;
            form.Region = new Region(path);
            if (old != null) old.Dispose();
        }
    }
    internal static void Draw(Graphics g, string text, Font font, Rectangle rect, Color color,
                              TextFormatFlags flags = TextFormatFlags.Left)
    {
        if (rect.Width < 1 || rect.Height < 1) return;
        TextRenderer.DrawText(g,text,font,rect,color,flags | TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix |
            TextFormatFlags.NoPadding);
    }
    internal static FlowLayoutPanel Row()
    {
        return new FlowLayoutPanel{ Dock=DockStyle.Top, AutoSize=true, WrapContents=true,
                                    Padding=new Padding(1), Margin=Padding.Empty };
    }
    internal static Label Label(string value, int width, int height=32)
    {
        return new Label{Text=value, Width=width, Height=height, TextAlign=ContentAlignment.MiddleLeft,
                         ForeColor=Sub, AutoEllipsis=true, Margin=new Padding(5,2,2,3)};
    }
    internal static void Status(Label target, string value)
    {
        if (target.Text != value) target.Text=value;
        target.AccessibleDescription=value;
    }
}

// Owner-drawn button with a standard accessible button role and keyboard handling.
class MediaButton : Button
{
    bool hover, pressed, highlighted;
    public bool Primary { get; set; }
    internal bool SmoothChrome { get; set; }
    public bool Highlighted { get { return highlighted; } set { highlighted=value; Invalidate(); } }
    internal MediaButton(string title, int width, Action action=null, bool primary=false)
    {
        Text=title;
        AutoSize=false;
        Cursor=Cursors.Hand;
        UseMnemonic=false;
        DoubleBuffered=true;
        FlatStyle=FlatStyle.Flat;
        FlatAppearance.BorderSize=0;
        Size=new Size(width,34);
        Margin=new Padding(3,3,5,4);
        Primary=primary;
        if (action!=null) Click += delegate { action(); };
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
        var g=e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        Color fill=Primary && Enabled ? MediaStyle.Primary : MediaStyle.Field;
        bool active=Enabled && (hover || highlighted || pressed || Focused && ShowFocusCues);
        if(MintTheme.Enabled && active && !Primary)
            fill=highlighted || pressed ? MintTheme.Tint : MintTheme.Hover;
        int radius=SmoothChrome || MintTheme.Enabled && this is MediaChoice ? Math.Min(Height/2,13) : Height/2;
        var shape=new Rectangle(1,1,Width-3,Height-3);
        Color edge=active ? MediaStyle.Accent : Primary && Enabled ? fill : MediaStyle.Edge;
        if(SmoothChrome)MediaStyle.SmoothShape(g,ClientSize,BackColor,layer=>MediaStyle.Pill(layer,shape,radius,fill,edge));
        else MediaStyle.Pill(g,shape,radius,fill,edge);
        DrawContent(g, !Enabled ? MediaStyle.Sub : Primary ? MediaStyle.OnPrimary :
            active ? MediaStyle.Accent : MediaStyle.Text);
    }
    protected virtual void DrawContent(Graphics g, Color color)
    {
        MediaStyle.Draw(g,Text,Font,Rectangle.Inflate(ClientRectangle,-6,0),color,TextFormatFlags.HorizontalCenter);
    }
    protected override void OnMouseEnter(EventArgs e) { hover=true; base.OnMouseEnter(e); Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hover=false; base.OnMouseLeave(e); Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { pressed=true; base.OnMouseDown(e); Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { pressed=false; base.OnMouseUp(e); Invalidate(); }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) pressed=false;
        base.OnMouseCaptureChanged(e);
        Invalidate();
    }
}

sealed class MediaChoice : MediaButton
{
    internal sealed class MenuPainter : ToolStripSystemRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            e.Graphics.Clear(MediaStyle.Field);
        }
        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (var p=new Pen(MediaStyle.Edge))
                e.Graphics.DrawRectangle(p,0,0,e.ToolStrip.Width-1,e.ToolStrip.Height-1);
        }
        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected) return;
            e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
            MediaStyle.Pill(e.Graphics,new Rectangle(1,1,e.Item.Width-3,e.Item.Height-3),
                            MintTheme.Enabled?13:8,MintTheme.Enabled?MintTheme.Tint:MediaStyle.Surface,MediaStyle.Edge);
        }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            MediaStyle.Draw(e.Graphics,e.Text,e.TextFont,Rectangle.Inflate(new Rectangle(Point.Empty,e.Item.Size),-12,0),
                            e.Item.Selected ? MediaStyle.Accent : e.Item.ForeColor);
        }
    }
    readonly List<object> items = new List<object>();
    readonly ContextMenuStrip menu = new ContextMenuStrip{ ShowImageMargin=false, ShowCheckMargin=false,
                                                          BackColor=MediaStyle.Field };
    readonly string empty;
    int index=-1;
    public event EventHandler SelectedIndexChanged;
    // Explicit menu selection only. Reassigning an index while syncing
    // settings must never reapply a preset or start an operation.
    public event EventHandler SelectionRepeated;
    public object SelectedItem { get { return index<0 ? null : items[index]; } }
    internal bool MenuOpen {get{return menu.Visible;}}
    public int Count { get { return items.Count; } }
    public int SelectedIndex
    {
        get { return index; }
        set
        {
            int next=items.Count==0 ? -1 : Math.Max(0,Math.Min(items.Count-1,value));
            if (next==index) return;
            index=next;
            Text=index<0 ? empty : items[index].ToString();
            if (SelectedIndexChanged!=null) SelectedIndexChanged(this,EventArgs.Empty);
            Invalidate();
        }
    }
    internal MediaChoice(string description,int width,params string[] choices) : base(description,width)
    {
        AccessibleRole=AccessibleRole.DropList;
        AccessibleName=description;
        empty=description;
        menu.Renderer=new MenuPainter();
        menu.Padding=new Padding(3);
        if (choices.Length!=0) Set(choices,0);
    }
    public void Set(IEnumerable<object> choices,int selected)
    {
        menu.Close();
        items.Clear();
        items.AddRange(choices);
        index=-2;
        SelectedIndex=selected;
    }
    public int IndexOf(string label)
    {
        return items.FindIndex(x => x.ToString()==label);
    }
    protected override void DrawContent(Graphics g,Color color)
    {
        int margin=Math.Max(8,Height/3);
        MediaStyle.Draw(g,Text,Font,new Rectangle(margin,0,Width-3*margin,Height),color);
        int x=Width-margin-3,y=Height/2,r=Math.Max(3,Height/9);
        using (var p=new Pen(color,1.8f))
            g.DrawLines(p,new[]{new Point(x-r,y-2),new Point(x,y+2),new Point(x+r,y-2)});
    }
    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        ShowChoices(null);
    }
    internal void ShowChoices(Point? anchor, Action picked=null)
    {
        if (items.Count==0 || IsDisposed) return;
        foreach (ToolStripItem old in menu.Items.Cast<ToolStripItem>().ToArray()) old.Dispose();
        menu.Font=Font;
        int available=(anchor.HasValue?Screen.FromPoint(anchor.Value):Screen.FromControl(this)).WorkingArea.Width-32;
        int w=Math.Min(available,Math.Max(Width,items.Max(o=>TextRenderer.MeasureText(o.ToString(),Font).Width)+32));
        for (int i=0;i<items.Count;i++)
        {
            int id=i;
            var option = new ToolStripMenuItem(items[i].ToString())
                {AutoSize=false,Width=w, Height=Math.Max(28,Height-2), ForeColor=i==index ? MediaStyle.Accent : MediaStyle.Text};
            option.Click += delegate {
                if(id!=index)SelectedIndex=id;
                else if(SelectionRepeated!=null)SelectionRepeated(this,EventArgs.Empty);
                if(picked!=null)picked();
            };
            menu.Items.Add(option);
        }
        if(anchor.HasValue)menu.Show(anchor.Value);
        else menu.Show(this,0,Height);
    }
    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        if (key==Keys.Up || key==Keys.Down)
        {
            SelectedIndex+=key==Keys.Up?-1:1;
            return true;
        }
        if (key==Keys.F4 || key==(Keys.Alt|Keys.Down)) { PerformClick(); return true; }
        return base.ProcessCmdKey(ref msg,key);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) menu.Dispose();
        base.Dispose(disposing);
    }
}

sealed class MediaCheck : CheckBox
{
    internal bool SmoothChrome { get; set; }
    public MediaCheck(string label,int width,bool initial=false)
    {
        Text=label;
        Checked=initial;
        Cursor=Cursors.Hand;
        DoubleBuffered=true;
        FlatStyle=FlatStyle.Flat;
        AutoSize=false;
        Margin=new Padding(4,2,4,3);
        Size=new Size(width,34);
        UseMnemonic=false;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
        var g=e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int h=Math.Max(14,Height/2),w=h*2,y=(Height-h)/2;
        Color fill=Checked && Enabled ? MediaStyle.Primary : MediaStyle.Field;
        Action<Graphics> chrome=layer=>{
            MediaStyle.Pill(layer,new Rectangle(2,y,w,h),h/2,fill,
                            Focused && ShowFocusCues ? MediaStyle.Accent : Checked ? fill : MediaStyle.Edge);
            using (var b=new SolidBrush(Checked && (Enabled || !MintTheme.Enabled) ? MediaStyle.OnPrimary : MediaStyle.Sub))
                layer.FillEllipse(b,Checked?w-h+5:5,y+3,h-6,h-6);
        };
        if(SmoothChrome)MediaStyle.SmoothShape(g,new Size(w+5,Height),BackColor,chrome);
        else chrome(g);
        MediaStyle.Draw(g,Text,Font,new Rectangle(w+10,0,Width-w-12,Height),Enabled?MediaStyle.Text:MediaStyle.Sub);
    }
    protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }
}

// Drag, arrow keys, Home/End and double-click to return to the supplied default.
sealed class MediaSlider : Control
{
    readonly int min,max,reset;
    int value;
    readonly string suffix;
    internal Func<int,string> Formatter {get;set;}
    string CurrentText {get{return Formatter==null?Value+suffix:Formatter(Value);}}
    public event EventHandler ValueChanged;
    public int Value
    {
        get { return value; }
        set
        {
            int v=Math.Max(min,Math.Min(max,value));
            if (this.value==v) return;
            this.value=v;
            AccessibleDescription=CurrentText;
            Invalidate();
            if (ValueChanged!=null) ValueChanged(this,EventArgs.Empty);
        }
    }
    public MediaSlider(string text,int low,int high,int initial,int width=246,string units="")
    {
        if (low>=high) throw new ArgumentOutOfRangeException();
        min=low; max=high; reset=initial;
        AccessibleName=Text=text;
        AccessibleRole=AccessibleRole.Slider;
        suffix=units;
        Value=initial;
        Cursor=Cursors.Hand;
        DoubleBuffered=true;
        SetStyle(ControlStyles.Selectable | ControlStyles.ResizeRedraw, true);
        TabStop=true;
        Size=new Size(width,46);
        Margin=new Padding(5,1,5,2);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(BackColor);
        int offset=Height/5, y=Height-offset;
        var title = new Rectangle(2,0,Math.Max(1,Width-4),Height/2);
        MediaStyle.Draw(g,Text,Font,title,Enabled?MediaStyle.Text:MediaStyle.Sub);
        MediaStyle.Draw(g,CurrentText,Font,title,Enabled?MediaStyle.Accent:MediaStyle.Sub,TextFormatFlags.Right);
        float x=offset+(Width-2*offset)*(Value-min)/(float)(max-min);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using (var p=new Pen(MediaStyle.Edge,Math.Max(3,Height/14)))
        {
            p.StartCap=p.EndCap=LineCap.Round;
            g.DrawLine(p,offset,y,Width-offset,y);
            p.Color=Enabled?MediaStyle.Accent:MediaStyle.Sub;
            g.DrawLine(p,offset,y,x,y);
            int r=Focused && ShowFocusCues?offset-1:offset-3;
            using (var b=new SolidBrush(MediaStyle.Field)) g.FillEllipse(b,x-r,y-r,2*r,2*r);
            p.Width=Math.Max(2,Height/20);
            g.DrawEllipse(p,x-r,y-r,2*r,2*r);
        }
    }
    void SetAt(int x)
    {
        int offset=Height/5;
        Value=min+(int)Math.Round((x-offset)*(double)(max-min)/Math.Max(1,Width-2*offset));
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button!=MouseButtons.Left) return;
        Focus(); Capture=true; SetAt(e.X);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Capture && e.Button==MouseButtons.Left) SetAt(e.X);
    }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); Capture=false; }
    protected override void OnDoubleClick(EventArgs e) { base.OnDoubleClick(e); Value=reset; }
    protected override bool ProcessCmdKey(ref Message msg, Keys key)
    {
        switch (key)
        {
            case Keys.Left: case Keys.Down: Value--; return true;
            case Keys.Right: case Keys.Up: Value++; return true;
            case Keys.Home: Value=min; return true;
            case Keys.End: Value=max; return true;
        }
        return base.ProcessCmdKey(ref msg,key);
    }
}

// Only exchange data with the corresponding signed-off module in this hub directory.
// A pipe name alone is not proof of the connected process's identity.
// An idle fist should do nothing, even in the preview. The marker is
// informational only. Commands still go through the checked studio pipe.
static class RecordingIndicator
{
    static string Name { get {return @"Local\"+MediaPeer.Pipe("recording");} }
    internal static System.Threading.EventWaitHandle Start()
    {
        var signal=new System.Threading.EventWaitHandle(true,System.Threading.EventResetMode.ManualReset,Name);
        signal.Set();
        return signal;
    }
    internal static bool Running()
    {
        try
        {
            System.Threading.EventWaitHandle signal;
            if(!System.Threading.EventWaitHandle.TryOpenExisting(Name,out signal))return false;
            using(signal)return signal.WaitOne(0);
        }
        catch(InvalidOperationException){return false;}
        catch(UnauthorizedAccessException){return false;}
        catch(System.IO.IOException){return false;}
    }
}

static class MediaPeer
{
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle,out uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle,out uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool ProcessIdToSessionId(uint pid,out uint id);
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentProcessId();
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern IntPtr OpenProcess(int rights,bool inherit,uint pid);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
    static extern bool QueryFullProcessImageName(IntPtr process,int flags,StringBuilder name,ref int length);
    public static string Pipe(string module)
    {
        var args=Environment.GetCommandLineArgs();
        int pid;
        if (args.Length<2 || !Int32.TryParse(args[1],out pid) || pid<=0)
            throw new InvalidOperationException("Включите модули в одном экземпляре sTools.");
        return "sTools-"+module+"-"+pid;
    }
    public static void Check(PipeStream pipe, string module, bool server)
    {
        uint pid;
        bool known=server ? GetNamedPipeServerProcessId(pipe.SafePipeHandle,out pid) :
                            GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid);
        if (!known || pid==0 || pid>Int32.MaxValue)
            throw new IOException("Не удалось определить процесс модуля.");
        uint peer,local;
        if(!ProcessIdToSessionId(pid,out peer) || !ProcessIdToSessionId(GetCurrentProcessId(),out local) || peer!=local)
            throw new IOException("Модули запущены в разных сеансах Windows.");
        var process=OpenProcess(0x1000,false,pid);
        if (process==IntPtr.Zero) throw new IOException("Нет доступа к процессу модуля.");
        try
        {
            int length=32768;
            var name=new StringBuilder(length);
            string target=Path.Combine(AppDomain.CurrentDomain.BaseDirectory,module+".exe");
            if (!QueryFullProcessImageName(process,0,name,ref length) ||
                !String.Equals(name.ToString(),target,StringComparison.OrdinalIgnoreCase))
                throw new IOException("Подключён другой экземпляр модуля.");
        }
        finally { CloseHandle(process); }
    }
    public static int Exchange(string module, byte[] payload)
    {
        using (var pipe=new NamedPipeClientStream(".",Pipe(module),PipeDirection.InOut,PipeOptions.Asynchronous,
                                                   System.Security.Principal.TokenImpersonationLevel.Identification))
        {
            pipe.Connect(1200);
            Check(pipe,module,true);
            var write=pipe.WriteAsync(payload,0,payload.Length);
            if (!write.Wait(6000)) throw new TimeoutException("Модуль не принял данные за 6 с.");
            var response=new byte[1];
            var read=pipe.ReadAsync(response,0,1);
            if (!read.Wait(6000) || read.Result!=1) throw new TimeoutException("Модуль не ответил.");
            return response[0];
        }
    }
}

// Only transport the resolution needed by the overlay/inset. The first byte
// is 0 for privacy/timeout, 1 for premultiplied BGRA, followed by two little-
// endian 16-bit dimensions and exactly width*height*4 bytes. No file paths.
static class StudioVideo
{
    internal const int Source=-2,Header=5;
    internal const string Title="sTools · видео с эффектами";
    internal const string Channel="studio-video";
    internal static Size Limit(int request)
    {
        switch(request)
        {
            case 1:return new Size(256,144);
            case 2:return new Size(512,288);
            case 3:return new Size(960,540);
            default:throw new InvalidDataException("Версия канала камеры отличается.");
        }
    }
    internal static int Length(Size limit){return Header+limit.Width*limit.Height*4;}
    internal static Size Read(byte[] data,Size limit)
    {
        if(data==null || data.Length<Header || data[0]!=1)throw new InvalidDataException("Нет кадра камеры.");
        int w=data[1]|data[2]<<8,h=data[3]|data[4]<<8;
        if(w<1 || h<1 || w>limit.Width || h>limit.Height)
            throw new InvalidDataException("Размер кадра камеры изменился.");
        return new Size(w,h);
    }
}

// A bounded mailbox between a capture thread and the UI. Replacing an unpainted
// frame releases it immediately. UI stalls never create a backlog of frames.
sealed class FrameMailbox : IDisposable
{
    readonly Control handle;
    readonly Action<Bitmap,Bitmap> display;
    readonly object gate=new object();
    Bitmap pending,comparison;
    bool scheduled,closed;
    internal FrameMailbox(Control owner, Action<Bitmap> present)
        :this(owner,(frame,before)=>{if(before!=null)before.Dispose();present(frame);}) {}
    internal FrameMailbox(Control owner, Action<Bitmap,Bitmap> present) { handle=owner; display=present; }
    internal void Offer(Bitmap next,Bitmap original=null)
    {
        bool enqueue=false;
        Bitmap old,before;
        lock(gate)
        {
            if (closed) { next.Dispose(); if(original!=null)original.Dispose(); return; }
            old=pending;
            before=comparison;
            pending=next;
            comparison=original;
            if (!scheduled) enqueue=scheduled=true;
        }
        if (old!=null) old.Dispose();
        if (before!=null) before.Dispose();
        if (!enqueue) return;
        try { handle.BeginInvoke((Action)Show); }
        catch (InvalidOperationException) { Dispose(); } // handle destroyed during shutdown
    }
    void Show()
    {
        Bitmap frame,original;
        lock(gate)
        {
            frame=pending;
            original=comparison;
            comparison=null;
            scheduled=false;
            pending=null;
        }
        if(frame!=null) display(frame,original);
    }
    public void Dispose()
    {
        lock(gate)
        {
            closed=true;
            if (pending!=null) pending.Dispose();
            if (comparison!=null) comparison.Dispose();
            comparison=null;
            pending=null;
        }
    }
}

class MediaView : Control
{
    Bitmap current;
    string empty;
    internal bool Black { get; set; }
    internal string Placeholder
    {
        get { return empty; }
        set { empty=value; AccessibleDescription=value; Invalidate(); }
    }
    internal Bitmap Frame { get { return current; } }
    internal void Present(Bitmap value)
    {
        var old=current;
        current=value;
        if (old!=null) old.Dispose();
        Invalidate();
    }
    internal static Rectangle Fit(Size source, Rectangle target)
    {
        if (source.IsEmpty || target.Width<1 || target.Height<1) return Rectangle.Empty;
        double scale=Math.Min(target.Width/(double)source.Width,target.Height/(double)source.Height);
        int width=Math.Max(1,(int)Math.Round(source.Width*scale));
        int height=Math.Max(1,(int)Math.Round(source.Height*scale));
        return new Rectangle(target.X+(target.Width-width)/2,target.Y+(target.Height-height)/2,width,height);
    }
    internal MediaView()
    {
        DoubleBuffered=true;
        ResizeRedraw=true;
        AccessibleRole=AccessibleRole.Graphic;
        Dock=DockStyle.Fill;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width<2 || Height<2) return;
        var g=e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int radius=MintTheme.Enabled?19:Math.Max(8,(int)Font.Size);
        using (var shape=MediaStyle.Round(new Rectangle(0,0,Width-1,Height-1),radius))
        {
            g.FillPath(Brushes.Black,shape);
            if (Black) return;
            if (current!=null)
            {
                var fit=Fit(current.Size,ClientRectangle);
                var state=g.Save();
                g.SetClip(shape);
                g.InterpolationMode=InterpolationMode.Bilinear;
                g.DrawImage(current,fit);
                g.Restore(state);
                return;
            }
        }
        if (Height<90 || Width<110) return;
        int x=Width/2,y=Height/2-18;
        using (var line=new Pen(Color.FromArgb(153,154,165),2))
        {
            g.DrawRectangle(line,x-25,y-15,37,30);
            g.DrawPolygon(line,new Point[]{new Point(x+12,y-6),new Point(x+26,y-15),
                new Point(x+26,y+15),new Point(x+12,y+6)});
        }
        MediaStyle.Draw(g,Placeholder??"",Font,new Rectangle(10,y+25,Width-20,48),
                        Color.Gainsboro,TextFormatFlags.HorizontalCenter);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && current!=null) { current.Dispose(); current=null; }
        base.Dispose(disposing);
    }
}

// A small, keyboard-accessible scrolling page with an always visible scrollbar
// when content does not fit. Uses the same track colours in both themes.
sealed class MediaPage : Panel
{
    internal readonly FlowLayoutPanel Body=new FlowLayoutPanel{
        Padding=new Padding(1,4,0,0),Margin=Padding.Empty,WrapContents=true,AutoSize=false};
    int offset,dragAt=-1,dragOrigin;
    bool arranging;
    internal MediaPage()
    {
        DoubleBuffered=true;
        ResizeRedraw=true;
        Dock=DockStyle.Fill;
        Controls.Add(Body);
        Body.ControlAdded+=(s,e)=>{ e.Control.Enter+=Reveal; e.Control.VisibleChanged+=delegate{ Arrange(); }; };
        Body.Layout+=delegate{ Arrange(); };
        Resize+=delegate{ Arrange(); };
        VisibleChanged+=delegate{ Arrange(); };
    }
    void Reveal(object sender,EventArgs e)
    {
        var control=(Control)sender;
        // A whole inspector group can be taller than the viewport. Moving
        // its parent during MouseDown would put MouseUp on another control.
        if(control.Height>=Height || MouseButtons!=MouseButtons.None)return;
        if (control.Top<offset) ScrollTo(control.Top);
        else if (control.Bottom>offset+Height) ScrollTo(control.Bottom-Height);
    }
    public void ShowStart() { ScrollTo(0); }
    internal void ScrollToChild(Control child)
    {
        int y=0;
        for(var c=child;c!=Body;c=c.Parent)
        {
            if(c==null)return;
            y+=c.Top;
        }
        ScrollTo(y-3);
    }
    int Rail { get { return Math.Max(12,(int)Font.Size); } }
    int MaxOffset { get { return Math.Max(0,Body.Height-Height); } }
    int ThumbHeight { get { return Math.Min(Height,Math.Max(25,(int)((long)Height*Height/Math.Max(1,Body.Height)))); } }
    int ThumbY { get { return offset*(Height-ThumbHeight)/Math.Max(1,MaxOffset); } }
    void Arrange()
    {
        if (arranging || !Visible || Width<Rail+8 || Height<2) return;
        arranging=true;
        try
        {
            int w=Width-Rail;
            // Rows may wrap and change their height during a width change.
            // Measure only after SizeChanged has laid out those rows.
            if(Body.Width!=w) Body.Width=w;
            int h=Body.GetPreferredSize(new Size(w,0)).Height;
            Body.Height=Math.Max(Height,h);
            ScrollTo(offset);
        }
        finally { arranging=false; }
    }
    void ScrollTo(int target)
    {
        offset=Math.Max(0,Math.Min(MaxOffset,target));
        Body.Location=new Point(0,-offset);
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (MaxOffset<1) return;
        var g=e.Graphics;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        int pad=Rail/4;
        MediaStyle.Pill(g,new Rectangle(Width-Rail+pad,0,Rail-pad*2,Height),Rail,MediaStyle.Field,MediaStyle.Field);
        var fill=dragAt>=0 ? MediaStyle.Accent : MediaStyle.Sub;
        MediaStyle.Pill(g,new Rectangle(Width-Rail+pad,ThumbY,Rail-pad*2,ThumbHeight),Rail,fill,fill);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button!=MouseButtons.Left || MaxOffset==0) return;
        if (e.Y<ThumbY) ScrollTo(offset-Height*4/5);
        else if (e.Y>ThumbY+ThumbHeight) ScrollTo(offset+Height*4/5);
        dragAt=e.Y;dragOrigin=offset;
        Capture=true;Invalidate();
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        Cursor=MaxOffset>0 ? Cursors.Hand : Cursors.Default;
        if (dragAt>=0 && Capture)
            ScrollTo(dragOrigin+(e.Y-dragAt)*MaxOffset/Math.Max(1,Height-ThumbHeight));
    }
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) dragAt=-1;
        Invalidate();base.OnMouseCaptureChanged(e);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        Capture=false;
    }
    protected override void OnMouseWheel(MouseEventArgs e)
    {
        ScrollTo(offset-e.Delta*Math.Max(12,(int)Font.Size)/18);
        var handled=e as HandledMouseEventArgs;
        if(handled!=null) handled.Handled=true;
        base.OnMouseWheel(e);
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key)
    {
        if (key==Keys.PageDown || key==Keys.PageUp)
        {
            ScrollTo(offset+(key==Keys.PageUp?-1:1)*Height*4/5); return true;
        }
        return base.ProcessCmdKey(ref msg,key);
    }
}

// Preserve native edit/IME, selection, paste and password masking in a rounded field.
sealed class MediaInput : Panel
{
    readonly TextBox edit;
    internal MediaInput(TextBox box)
    {
        edit=box;
        edit.BorderStyle=BorderStyle.None;
        edit.GotFocus+=delegate{Invalidate();};
        edit.LostFocus+=delegate{Invalidate();};
        edit.BackColorChanged+=delegate{Invalidate();};
        SetStyle(ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
        Size=new Size(edit.Width+18,34);
        Margin=new Padding(3,3,5,4);
        Click+=delegate{edit.Focus();};
        Controls.Add(edit);
    }
    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        if(edit==null) return;
        int pad=Math.Max(8,Height/3);
        edit.SetBounds(pad,(Height-edit.Height)/2,Math.Max(1,Width-pad*2),edit.Height);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
        MediaStyle.Pill(e.Graphics,new Rectangle(1,1,Width-3,Height-3),Height/2,
                        edit.BackColor,edit.Focused?MediaStyle.Accent:MediaStyle.Edge);
    }
}
