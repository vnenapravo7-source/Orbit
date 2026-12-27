using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Security.AccessControl;
using System.Security.Principal;

// Commands from the camera only carry a mode byte, never a path or process
// argument. The per-hub server verifies both the user's SID and client image.
sealed class StudioCommands : IDisposable
{
    readonly Control owner;
    readonly Func<int,bool> request;
    readonly Action<string> failure;
    volatile bool stopping;
    volatile NamedPipeServerStream current;
    public StudioCommands(Control window,Func<int,bool> handle,Action<string> warn)
    {
        owner=window;request=handle;failure=warn;
        Run();
    }
    static NamedPipeServerStream Open(string name,PipeSecurity rules)
    {
        return new NamedPipeServerStream(name,PipeDirection.InOut,2,PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,128,128,rules);
    }
    async void Run()
    {
        NamedPipeServerStream listening=null;
        try
        {
            string name=MediaPeer.Pipe("studio");
            var rules=new PipeSecurity();
            using (var identity=WindowsIdentity.GetCurrent())
            {
                rules.SetAccessRuleProtection(true,false);
                rules.AddAccessRule(new PipeAccessRule(identity.User,PipeAccessRights.FullControl,AccessControlType.Allow));
            }
            listening=Open(name,rules);
            while(!stopping)
            using(var pipe=listening)
            {
                listening=null;
                current=pipe;
                if(stopping) return;
                await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                if (stopping) return;
                // Reserve the next endpoint before replying to this client.
                // Otherwise a quick second command races the destruction of
                // the last named pipe. Dispatch remains strictly sequential.
                listening=Open(name,rules);
                using(var timeout=new System.Threading.Timer(delegate{pipe.Dispose();},null,5500,-1))
                try
                {
                    MediaPeer.Check(pipe,"camera",false);
                    int command=pipe.ReadByte();
                    bool accepted=false;
                    if (!stopping && (command==1 || command==2 || command==3))
                        accepted=(bool)owner.Invoke((Func<bool>)(()=>!stopping && pipe.IsConnected && request(command)));
                    pipe.WriteByte(accepted?(byte)1:(byte)0);
                }
                catch(IOException ex) { if (!stopping) System.Diagnostics.Debug.WriteLine(ex.Message); }
                catch(ObjectDisposedException) { if (!stopping) System.Diagnostics.Debug.WriteLine("Camera command timeout"); }
                finally { current=null; }
            }
        }
        catch(Exception ex)
        {
            if (!stopping) failure("Управление жестами недоступно. "+ex.GetBaseException().Message);
        }
        finally
        {
            current=null;
            if(listening!=null)listening.Dispose();
        }
    }
    public void Dispose()
    {
        stopping=true;
        var pipe=current;
        if(pipe!=null) pipe.Dispose();
    }
}

sealed class StudioOverlay : Form
{
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr hwnd,uint affinity);
    [DllImport("user32.dll")] static extern bool GetWindowDisplayAffinity(IntPtr hwnd,out uint affinity);
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd,int message,IntPtr wp,IntPtr lp);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);

    sealed class Key : Button
    {
        public readonly int Role;
        public bool Active;
        bool over;
        public Key(int role,string label,Action action)
        {
            Role=role;AccessibleName=label;
            Size=new Size(34,34);Margin=new Padding(2);
            Cursor=Cursors.Hand;DoubleBuffered=true;
            FlatStyle=FlatStyle.Flat;FlatAppearance.BorderSize=0;
            MouseEnter+=delegate{over=true;Invalidate();};
            MouseLeave+=delegate{over=false;Invalidate();};
            Click+=delegate{action();};
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            int x=Width/2,r=Math.Max(4,x*2/5);
            bool on=over || Focused && ShowFocusCues;
            using(var fill=new SolidBrush(Role==2?Color.FromArgb(224,66,33):MediaStyle.Field))
                g.FillEllipse(fill,1,1,Width-2,Height-2);
            using(var ink=new SolidBrush(Role==2?Color.White:on || Active ? MediaStyle.Accent : MediaStyle.Text))
            using(var pen=new Pen(ink,Math.Max(1.6f,Width/18f)))
            {
                if(on) g.DrawEllipse(pen,1,1,Width-3,Height-3);
                if(Role==2) g.FillRectangle(ink,x-r/1.5f,x-r/1.5f,r*1.35f,r*1.35f);
                else if(Role==1)
                {
                    if (Active)
                        g.FillPolygon(ink,new[]{new Point(x-r/2,x-r),new Point(x-r/2,x+r),new Point(x+r,x)});
                    else
                    {
                        g.FillRectangle(ink,x-r+1,x-r,r/2,2*r);
                        g.FillRectangle(ink,x+r/2-1,x-r,r/2,2*r);
                    }
                }
                else if(Role==3)
                {
                    g.FillPolygon(ink,new[]{new Point(x-r-1,x-3),new Point(x-r/2,x-3),new Point(x,x-r-1),
                        new Point(x,x+r+1),new Point(x-r/2,x+3),new Point(x-r-1,x+3)});
                    if(!Active)g.DrawArc(pen,x-r+3,x-r,2*r,2*r,-55,110);
                    else
                    {
                        g.DrawLine(pen,x+3,x-3,x+9,x+3);g.DrawLine(pen,x+3,x+3,x+9,x-3);
                    }
                }
                else
                {
                    MediaStyle.Pill(g,new Rectangle(x-r/2,x-r-2,r,r*2),r/2,ink.Color,ink.Color);
                    g.DrawArc(pen,x-r,x-r-1,2*r,2*r,0,180);
                    g.DrawLine(pen,x,x+r-1,x,x+r+3);
                    if (Active) g.DrawLine(pen,x-r-2,x-r-2,x+r+2,x+r+2);
                }
            }
        }
    }

    readonly ToolTip hint=new ToolTip();
    readonly Key mic,speaker,pause,stop;
    readonly Label clock=new Label{AutoSize=false,TextAlign=ContentAlignment.MiddleLeft,Cursor=Cursors.SizeAll};
    readonly Label speed=new Label{AutoSize=false,TextAlign=ContentAlignment.MiddleLeft,Cursor=Cursors.SizeAll};
    readonly int nominal;
    uint windowDpi=96;
    public readonly MediaView Camera;
    public StudioOverlay(Point anchor,bool audio,bool video,Action toggle,Action end,Action mute,Action windows=null)
    {
        AutoScaleMode=AutoScaleMode.None;
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.Manual;
        TopMost=true;ShowInTaskbar=false;
        BackColor=MediaStyle.Surface;ForeColor=MediaStyle.Text;
        Font=new Font("Segoe UI",13,GraphicsUnit.Pixel);
        DoubleBuffered=true;
        Text="sTools · Идёт запись";
        int x=10;
        if(video)
        {
            Camera=new MediaView{Dock=DockStyle.None,Bounds=new Rectangle(x,7,78,44),AccessibleName="Камера"};
            Controls.Add(Camera);x+=87;
            Camera.MouseDown+=Drag;
        }
        clock.Bounds=new Rectangle(x,8,66,21);
        speed.Bounds=new Rectangle(x,29,75,18);speed.ForeColor=MediaStyle.Sub;
        speed.Font=new Font("Segoe UI",11,GraphicsUnit.Pixel);
        clock.Text="00:00:00";speed.Text="Запуск…";
        clock.MouseDown+=Drag;speed.MouseDown+=Drag;MouseDown+=Drag;
        Controls.AddRange(new Control[]{clock,speed});
        x+=75;
        if (audio)
        {
            mic=new Key(0,"Выключить микрофон",mute){Location=new Point(x,12)};
            Controls.Add(mic);
            hint.SetToolTip(mic,mic.AccessibleName);x+=38;
        }
        if(windows!=null)
        {
            speaker=new Key(3,"Заглушить звук Windows в записи",windows){Location=new Point(x,12)};
            Controls.Add(speaker);hint.SetToolTip(speaker,speaker.AccessibleName);x+=38;
        }
        pause=new Key(1,"Пауза",toggle){Location=new Point(x,12)};
        stop=new Key(2,"Остановить запись",end){Location=new Point(x+38,12)};
        hint.SetToolTip(pause,pause.AccessibleName);hint.SetToolTip(stop,stop.AccessibleName);
        Controls.AddRange(new Control[]{pause,stop});
        nominal=x+82;
        ClientSize=new Size(nominal,58);
        Location=anchor;
        FormClosing+=(s,e)=>{if(e.CloseReason==CloseReason.UserClosing){e.Cancel=true;end();}};
        Resize+=delegate{Round();};
        Round();
    }
    void Round()
    {
        MediaStyle.ShapeWindow(this,Math.Max(12,Height/3));
    }
    void ResizeDpi(uint dpi)
    {
        if(dpi<72 || dpi>768 || dpi==windowDpi)return;
        float s=dpi/(float)windowDpi;
        windowDpi=dpi;
        Scale(new SizeF(s,s));
        Font=new Font("Segoe UI",13*dpi/96f,GraphicsUnit.Pixel);
        speed.Font=new Font("Segoe UI",11*dpi/96f,GraphicsUnit.Pixel);
        Round();
    }
    internal static Point Fit(Rectangle working,Size size,Point anchor)
    {
        return new Point(Math.Max(working.Left,Math.Min(working.Right-size.Width,anchor.X)),
                         Math.Max(working.Top,Math.Min(working.Bottom-size.Height,anchor.Y)));
    }
    protected override void WndProc(ref Message message)
    {
        if(message.Msg==0x2e0 && message.LParam!=IntPtr.Zero && speed!=null)
        {
            var p=new Point(Marshal.ReadInt32(message.LParam),Marshal.ReadInt32(message.LParam,4));
            ResizeDpi((uint)(message.WParam.ToInt64()&65535));
            Location=Fit(Screen.FromPoint(p).WorkingArea,Size,p);
            return;
        }
        base.WndProc(ref message);
    }
    public bool Protect()
    {
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT) return false;
        ResizeDpi(GetDpiForWindow(Handle));
        Location=Fit(Screen.FromPoint(Location).WorkingArea,Size,Location);
        return SetWindowDisplayAffinity(Handle,0x11) && Protected();
    }
    internal bool Protected()
    {
        uint actual;
        return IsHandleCreated && GetWindowDisplayAffinity(Handle,out actual) && actual==0x11;
    }
    static void Drag(object sender,MouseEventArgs e)
    {
        if (e.Button!=MouseButtons.Left || Environment.OSVersion.Platform!=PlatformID.Win32NT) return;
        var form=((Control)sender).FindForm();
        if (form==null) return;
        ReleaseCapture();
        SendMessage(form.Handle,0x112,(IntPtr)0xF012,IntPtr.Zero);
    }
    public void SetStats(string elapsed,string frames,bool paused,bool muted,string details,bool silent=false)
    {
        if (elapsed!=clock.Text) clock.Text=elapsed;
        string label=paused?"Пауза":frames;
        if (speed.Text!=label) speed.Text=label;
        if(hint.GetToolTip(speed)!=details) hint.SetToolTip(speed,details);
        if(pause.Active!=paused)
        {
            pause.Active=paused;
            pause.AccessibleName=paused?"Продолжить":"Пауза";
            hint.SetToolTip(pause,pause.AccessibleName);
            pause.Invalidate();
        }
        if(speaker!=null && speaker.Active!=silent)
        {
            speaker.Active=silent;
            speaker.AccessibleName=silent?"Вернуть звук Windows в запись":"Заглушить звук Windows в записи";
            hint.SetToolTip(speaker,speaker.AccessibleName);
            speaker.Invalidate();
        }
        if(mic!=null && mic.Active!=muted)
        {
            mic.Active=muted;
            mic.AccessibleName=muted?"Включить микрофон":"Выключить микрофон";
            hint.SetToolTip(mic,mic.AccessibleName);
            mic.Invalidate();
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) hint.Dispose();
        base.Dispose(disposing);
    }
}

sealed class Selector : Form
{
    Point anchor;
    bool dragging;
    public Rectangle Chosen;
    readonly Bitmap desktop;
    public Selector()
    {
        FormBorderStyle=FormBorderStyle.None;
        StartPosition=FormStartPosition.Manual;
        Bounds=SystemInformation.VirtualScreen;
        ShowInTaskbar=false;
        TopMost=true;
        DoubleBuffered=true;
        BackColor=Color.Black;
        Cursor=Cursors.Cross;
        if ((long)Width*Height>48000000) throw new InvalidOperationException("Слишком большая область рабочего стола.");
        desktop=new Bitmap(Width,Height);
        try { using(var g=Graphics.FromImage(desktop)) g.CopyFromScreen(Location,Point.Empty,Size); }
        catch { desktop.Dispose();throw; }
        KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Escape)Close();};
        MouseDown+=(s,e)=>{
            if (e.Button!=MouseButtons.Left) {Close();return;}
            anchor=e.Location;dragging=true;Capture=true;
        };
        MouseMove+=(s,e)=>{
            if (!dragging) return;
            var p=new Point(Math.Min(Width,Math.Max(0,e.X)),Math.Min(Height,Math.Max(0,e.Y)));
            var prior=Chosen;
            Chosen=Rectangle.FromLTRB(Math.Min(p.X,anchor.X),Math.Min(p.Y,anchor.Y),
                Math.Max(p.X,anchor.X),Math.Max(p.Y,anchor.Y));
            Invalidate(Rectangle.Inflate(Rectangle.Union(prior,Chosen),3,3));
        };
        MouseUp+=(s,e)=>{
            dragging=false;Capture=false;
            if (Chosen.Width>=64 && Chosen.Height>=64)
            {
                Chosen.Offset(Left,Top);
                DialogResult=DialogResult.OK;
            }
            else Close();
        };
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.DrawImageUnscaled(desktop,Point.Empty);
        var state=e.Graphics.Save();
        e.Graphics.ExcludeClip(Chosen);
        using(var fill=new SolidBrush(Color.FromArgb(134,0,0,0)))
            e.Graphics.FillRectangle(fill,ClientRectangle);
        e.Graphics.Restore(state);
        if (Chosen.Width>0 && Chosen.Height>0)
            using(var pen=new Pen(MediaStyle.Accent,2)) e.Graphics.DrawRectangle(pen,Chosen);
        string info=dragging ? Chosen.Width+" × "+Chosen.Height : "Выделите область записи   ·   Esc — отмена";
        var area=Screen.PrimaryScreen.Bounds;
        int w=TextRenderer.MeasureText(info,Font).Width+36;
        var box=new Rectangle(area.Left-Left+(area.Width-w)/2,area.Top-Top+20,w,35);
        MediaStyle.Pill(e.Graphics,box,17,MediaStyle.Surface,MediaStyle.Edge);
        MediaStyle.Draw(e.Graphics,info,Font,box,MediaStyle.Text,TextFormatFlags.HorizontalCenter);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && desktop!=null) desktop.Dispose();
        base.Dispose(disposing);
    }
}
