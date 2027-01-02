using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.Runtime.InteropServices;

using System.IO.MemoryMappedFiles;

static class MintTheme
{
    internal sealed class Palette
    {
        internal readonly bool Dark, Enabled, Matrix;
        internal readonly Color Base, Card, Low, Edge, Text, Sub, Accent, Primary, Tint, Hover, OnPrimary, Well;
        internal Palette(byte value)
        {
            Dark=(value&1)!=0;
            Enabled=(value&2)!=0 && !SystemInformation.HighContrast;
            Matrix=(value&4)!=0;
            Base=Tone(0x222431,0xf5f4fb,0x1b1d21,0xe9e6e2);
            Card=Tone(0x2b2e3c,0xffffff,0x292c31,0xffffff);
            Low=Tone(0x484d68,0xe5e3f2,0x0f1013,0xc7c2bd);
            Edge=Tone(0x3b4056,0xe3deef,0x393b42,0xd1ccc8);
            Text=Tone(0xf4f2fc,0x252536,0xf5f4f3,0x262528);
            Sub=Tone(0xb8bdd4,0x656780,0xbbbcc2,0x625f60);
            Accent=Tone(0xb9c3ff,0x5148a8,0xff794e,0xbc3710);
            Primary=Tone(0xccd2ff,0x5146a7,0xff794e,0xce4014);
            Tint=Tone(0x3a4163,0xeae7f8,0x382923,0xf5ded3);
            Hover=Tone(0x34394e,0xf0edf8,0x32363d,0xf6f3ef);
            OnPrimary=Tone(0x20284b,0xffffff,0x321308,0xffffff);
            Well=Tone(0x25283a,0xf0eef6,0x16181c,0xf7f6f4);
        }
        // Same order as Theme in controls.slint.
        Color Tone(int mintNight,int mintDay,int night,int day)
        {
            int rgb=Enabled?(Dark?mintNight:mintDay):(Dark?night:day);
            return Color.FromArgb(unchecked((int)0xff000000)|rgb);
        }
        internal Color Replace(Color color, bool text)
        {
            if(text && color==OnPrimary)return Current.OnPrimary;
            if(color==Base)return Current.Base;
            if(color==Card)return Current.Card;
            if(color==Low)return Current.Low;
            if(color==Edge)return Current.Edge;
            if(color==Text)return Current.Text;
            if(color==Sub)return Current.Sub;
            if(color==Accent)return Current.Accent;
            if(color==Primary)return Current.Primary;
            if(color==Tint)return Current.Tint;
            if(color==Hover)return Current.Hover;
            if(color==Well)return Current.Well;
            return color;
        }
    }

    internal static byte Value=(byte)(0xa0 | (Environment.GetCommandLineArgs().Contains("dark")?1:0) |
        (Environment.GetEnvironmentVariable("STOOLS_STYLE")=="mint"?2:0) |
        (Environment.GetEnvironmentVariable("STOOLS_FONT")=="matrix"?4:0));
    internal static Palette Current=new Palette(Value);
    internal static bool Enabled { get { return Current.Enabled; } }
    internal static bool Dark { get { return Current.Dark; } }
    internal static bool Matrix { get { return Current.Matrix; } }
    internal static Color Base { get { return Current.Base; } }
    internal static Color Card { get { return Current.Card; } }
    internal static Color Low { get { return Current.Low; } }
    internal static Color Edge { get { return Current.Edge; } }
    internal static Color Text { get { return Current.Text; } }
    internal static Color Sub { get { return Current.Sub; } }
    internal static Color Accent { get { return Current.Accent; } }
    internal static Color Primary { get { return Current.Primary; } }
    internal static Color Tint { get { return Current.Tint; } }
    internal static Color Hover { get { return Current.Hover; } }
    internal static Color OnPrimary { get { return Current.OnPrimary; } }
    internal static Color Well { get { return Current.Well; } }
    internal static Color Field { get { return Enabled?Card:Well; } }

    internal static bool Set(byte value)
    {
        if(value==Value || (value&0xf8)!=0xa0)return false;
        Current=new Palette(value);
        Value=value;
        Environment.SetEnvironmentVariable("STOOLS_FONT",Matrix?"matrix":"roboto");
        Environment.SetEnvironmentVariable("STOOLS_STYLE",Enabled?"mint":"classic");
        return true;
    }

    internal static MemoryMappedViewAccessor Open(bool managed)
    {
        const string prefix=@"Local\sTools.theme.";
        string name=Environment.GetEnvironmentVariable("STOOLS_THEME_MAP");
        Environment.SetEnvironmentVariable("STOOLS_THEME_MAP",null);
        Guid session;
        if(!managed || name==null || !name.StartsWith(prefix,StringComparison.Ordinal) ||
            !Guid.TryParseExact(name.Substring(prefix.Length),"N",out session))return null;
        try
        {
            using(var map=MemoryMappedFile.OpenExisting(name,MemoryMappedFileRights.Read))
            {
                var view=map.CreateViewAccessor(0,0,MemoryMappedFileAccess.Read);
                Set(view.ReadByte(0));
                AppTypeface.Bind(view);
                return view;
            }
        }
        catch(IOException e){Console.Error.WriteLine(e.Message);}
        catch(UnauthorizedAccessException e){Console.Error.WriteLine(e.Message);}
        return null;
    }
}

static class AppTypeface
{
    [DllImport("gdi32.dll")]
    static extern IntPtr AddFontMemResourceEx(IntPtr bytes,uint size,IntPtr reserved,ref uint count);
    [DllImport("gdi32.dll")]
    static extern bool RemoveFontMemResourceEx(IntPtr handle);

    static MemoryMappedViewAccessor view;
    static readonly System.Drawing.Text.PrivateFontCollection fonts=new System.Drawing.Text.PrivateFontCollection();
    static readonly GCHandle[] pins=new GCHandle[2];
    static readonly IntPtr[] resources=new IntPtr[2];
    static readonly FontFamily[] families=new FontFamily[2];
    static readonly bool[] attempted=new bool[2];

    internal static void Bind(MemoryMappedViewAccessor access)
    {
        view=access;
        AppDomain.CurrentDomain.ProcessExit+=delegate {
            fonts.Dispose();
            for(int i=0;i<resources.Length;i++)
            {
                if(resources[i]!=IntPtr.Zero) RemoveFontMemResourceEx(resources[i]);
                if(pins[i].IsAllocated) pins[i].Free();
            }
        };
    }

    static FontFamily Selected()
    {
        int index=MintTheme.Matrix ? 1 : 0;
        if(view==null || attempted[index]) return families[index];
        attempted[index]=true;
        int offset=index==0 ? 1 : 98749;
        int length=index==0 ? 98748 : 282300;
        if(view.Capacity<offset+length) return null;
        string digest=index==0 ?
            "55c2a9e265a20b5a91bba4b4e0a0dae42c181b2cbf84884228023ed45d2af1c7" :
            "0f0c8089bec01f9c78dd77614996807454ffe4ac5aa5bd4f1cff8f734f60d948";
        var data=new byte[length];
        view.ReadArray(offset,data,0,length);
        using(var sha=System.Security.Cryptography.SHA256.Create())
            if(!BitConverter.ToString(sha.ComputeHash(data)).Replace("-","").Equals(digest,StringComparison.OrdinalIgnoreCase))
                return null;
        pins[index]=GCHandle.Alloc(data,GCHandleType.Pinned);
        var pointer=pins[index].AddrOfPinnedObject();
        uint count=0;
        try
        {
            resources[index]=AddFontMemResourceEx(pointer,(uint)length,IntPtr.Zero,ref count);
            var prior=fonts.Families.Select(f=>f.Name).ToArray();
            fonts.AddMemoryFont(pointer,length);
            families[index]=fonts.Families.FirstOrDefault(f=>!prior.Contains(f.Name));
        }
        catch(ExternalException e) { Trace.TraceWarning("Шрифт sTools: "+e.Message); }
        catch(ArgumentException e) { Trace.TraceWarning("Шрифт sTools: "+e.Message); }
        return families[index];
    }

    internal static Font Create(int pixels)
    {
        var family=Selected();
        return family==null ? new Font("Segoe UI",pixels,FontStyle.Regular,GraphicsUnit.Pixel,1) :
            new Font(family,pixels,FontStyle.Regular,GraphicsUnit.Pixel,1);
    }

    internal static void Refresh(Form form)
    {
        var orbit=form as Orbit;
        if(orbit!=null) orbit.RefreshTypeface();
    }
}

// Independent Windows 11 utilities. No network or telemetry in the launcher.
abstract class Orbit : Form
{
    int lastCardReading=Int32.MinValue;
    protected void ReportCardReading(int value)
    {
        if(value==lastCardReading)return;
        lastCardReading=value;
        Console.WriteLine("card "+value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }
    [DllImport("user32.dll")]
    protected static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    protected static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll",SetLastError=true)]
    static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll",EntryPoint="GetWindow")]
    static extern IntPtr EnabledPopup(IntPtr window, uint command);
    // Portable launchers own a second process. Forward activation only
    // while delivering an explicit show request to that running child.
    protected static void PassActivation(Process child)
    {
        if (!Windows || child == null || child.HasExited || child.Id <= 0) return;
        if (!AllowSetForegroundWindow((uint)child.Id))
            Console.Error.WriteLine("Windows не передала фокус окну · " + Marshal.GetLastWin32Error());
    }
    [DllImport("user32.dll")]
    protected static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint key);
    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern IntPtr OpenProcess(uint rights, bool inherit, int id);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool QueryFullProcessImageName(IntPtr process,uint flags,System.Text.StringBuilder path,ref int length);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    protected internal static string HostPath(int pid)
    {
        // A module snapshot can legitimately be empty while Windows loads the
        // host. Querying the executable needs only limited read permission.
        IntPtr h=OpenProcess(0x1000,false,pid);
        if(h==IntPtr.Zero)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        try{
            int length=32768;
            var text=new System.Text.StringBuilder(length);
            if(!QueryFullProcessImageName(h,0,text,ref length))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return text.ToString();
        }finally{CloseHandle(h);}
    }
    // Decode in a short-lived worker so even a large sheet can be released to the OS.
    protected static Bitmap DecodeWebP(byte[] data)
    {
        if (data == null || data.Length < 12 || data.Length > 32*1024*1024)
            throw new InvalidDataException("Проверьте размер WebP");
        int pid;
        var args = Environment.GetCommandLineArgs();
        if (args.Length < 2 || !int.TryParse(args[1],out pid))
            throw new InvalidOperationException("Для WebP включите модуль из каталога sTools.");
        string host=HostPath(pid);
        var info = new ProcessStartInfo(host, "--decode-webp") {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardInput=true
        };
        using (var process=Process.Start(info))
        {
            var task=System.Threading.Tasks.Task.Run(delegate {
                using(var writer=process.StandardInput.BaseStream)
                    writer.Write(data,0,data.Length);
                using(var reader=new BinaryReader(process.StandardOutput.BaseStream))
                {
                    return ReadWebPPixels(reader);
                }
            });
            try {
                if(!task.Wait(50000)) {
                    task.ContinueWith(t=>t.Result.Dispose(),System.Threading.Tasks.TaskContinuationOptions.OnlyOnRanToCompletion);
                    throw new TimeoutException("Превышено время декодирования WebP");
                }
                return task.Result;
            } catch(AggregateException ex) {throw new InvalidDataException("Не удалось прочитать WebP",ex.GetBaseException());}
            finally { if(!process.WaitForExit(600))process.Kill(); }
        }
    }
    protected static Bitmap ReadWebPPixels(BinaryReader reader)
    {
        int w=reader.ReadInt32(),h=reader.ReadInt32();
        if(w<1 || h<1 || w>16384 || h>16384 || (long)w*h>16000000)
            throw new InvalidDataException("Некорректное разрешение WebP");
        var bitmap=new Bitmap(w,h,System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try {
            var pixels=bitmap.LockBits(new Rectangle(0,0,w,h),System.Drawing.Imaging.ImageLockMode.WriteOnly,bitmap.PixelFormat);
            try {
                var row=new byte[w*4];
                for(int y=0;y<h;y++){
                    int off=0;
                    while(off<row.Length){
                        int count=reader.Read(row,off,row.Length-off);
                        if(count==0) throw new EndOfStreamException();
                        off+=count;
                    }
                    Marshal.Copy(row,0,IntPtr.Add(pixels.Scan0,y*pixels.Stride),row.Length);
                }
            } finally {bitmap.UnlockBits(pixels);}
            return bitmap;
        } catch { bitmap.Dispose(); throw; }
    }
    protected static bool Down(Keys k)
    {
        return GetAsyncKeyState((int)k) < 0;
    }
    protected static string Root =
        Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "sTools");
    static bool Dark { get { return MintTheme.Dark; } }
    protected static Color Surface { get { return MintTheme.Base; } }
    protected static Color Ink { get { return MintTheme.Text; } }
    protected static Color Accent { get { return MintTheme.Accent; } }
    static string Id = Path.GetFileNameWithoutExtension(Application.ExecutablePath);
    protected const string IpcPrefix = @"Local\Orbit03-";
    readonly System.ComponentModel.Container timers=new System.ComponentModel.Container();
    protected Timer Every(int ms, Action tick)
    {
        var t = new Timer(timers) { Interval = ms };
        t.Tick += delegate
        {
            try
            {
                tick();
            }
            catch (Exception e)
            {
                t.Stop();
                Warn(e.Message);
            }
        };
        t.Start();
        return t;
    }
    sealed class Notice : Orbit
    {
        internal Notice(string msg)
        {
            Text = "sTools";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            Padding = new Padding(18,0,18,16);
            ClientSize = new Size(480, 186);
            var body = new TextBox { ReadOnly=true, Multiline=true, Text=msg,
                Dock=DockStyle.Fill, ScrollBars=ScrollBars.Vertical, TabStop=false, BorderStyle=BorderStyle.None };
            var ok = ButtonFor("Понятно", () => DialogResult = DialogResult.OK);
            ok.Dock=DockStyle.Bottom;
            Controls.Add(body);
            Controls.Add(ok);
            AcceptButton=CancelButton=ok;
        }
    }
    protected static void Warn(string msg)
    {
        if (!Application.MessageLoop || SystemInformation.HighContrast)
        {
            MessageBox.Show(msg, "sTools · " + Id, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using (var dialog = new Notice(msg)) dialog.ShowDialog(Form.ActiveForm);
    }
    static readonly bool Windows = Environment.OSVersion.Platform == PlatformID.Win32NT;
    static Color High { get { return MintTheme.Card; } }
    static Color Low { get { return MintTheme.Low; } }
    static Color Muted { get { return MintTheme.Sub; } }
    static Color Field { get { return MintTheme.Field; } }
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr param, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int key, ref int value, int size);

    [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int awareness);
    internal static void ConfigureDpi()
    {
        if (!Windows) return;
        try
        {
            if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
        }
        catch (EntryPointNotFoundException) { } // Windows 10 before 1607
        // Per-monitor V1 remains available on older Windows 10 builds.
        int hr = SetProcessDpiAwareness(2);
        if (hr < 0 && hr != unchecked((int)0x80070005))
            Console.Error.WriteLine("Масштаб Windows · 0x" + hr.ToString("X8"));
    }

    // Form creates a HWND for hotkeys and modal owners before OnLoad.
    // Strip the caption in the initial CREATESTRUCT as well as later style
    // changes. Acting only in OnLoad leaves a native frame visible briefly.
    const int WindowStyleIndex = -16, ExtendedStyleIndex = -20;
    const int PopupStyle = unchecked((int)0x80000000), ChildStyle = 0x40000000;
    const int Caption = 0x00C00000, Sizing = 0x00040000, SystemMenu = 0x00080000;
    const int MinBox = 0x00020000, MaxBox = 0x00010000;
    const int Edges = 0x00000001 | 0x00000100 | 0x00000200 | 0x00020000;

    internal static int FrameStyle(int style, int index, bool resize, bool minimize, bool maximize)
    {
        if (index == ExtendedStyleIndex) return style & ~Edges;
        if (index != WindowStyleIndex || (style & ChildStyle) != 0) return style;
        style = (style & ~(Caption | Sizing | SystemMenu | MinBox | MaxBox)) | PopupStyle;
        if (resize)
        {
            // Keep native sizing, snap, Alt+Space and taskbar semantics.
            style |= Sizing | SystemMenu;
            if (minimize) style |= MinBox;
            if (maximize) style |= MaxBox;
        }
        return style;
    }

    bool Resizable
    {
        get
        {
            if (framed) return !fixedSize;
            return FormBorderStyle == FormBorderStyle.Sizable ||
                   FormBorderStyle == FormBorderStyle.SizableToolWindow;
        }
    }

    int OwnStyle(int style, int index)
    {
        return FrameStyle(style, index, Resizable, MinimizeBox, MaximizeBox);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            if (Windows && TopLevel && !IsMdiChild && (p.Style & ChildStyle) == 0)
            {
                p.Style = OwnStyle(p.Style, WindowStyleIndex);
                p.ExStyle = OwnStyle(p.ExStyle, ExtendedStyleIndex);
            }
            return p;
        }
    }

    // MMI positions are relative to the monitor, not to the primary
    // desktop. A frameless maximized window must leave the taskbar usable.
    [StructLayout(LayoutKind.Sequential)]
    struct Limits
    {
        public Point Reserved, MaxSize, MaxPosition, MinTrack, MaxTrack;
    }

    internal static Rectangle WorkBounds(Rectangle monitor, Rectangle work)
    {
        return new Rectangle(work.Left - monitor.Left, work.Top - monitor.Top,
            work.Width, work.Height);
    }

    void ConstrainMaximum(IntPtr window, IntPtr data)
    {
        if (!MaximizedBounds.IsEmpty) return;
        var screen = Screen.FromHandle(window);
        var bounds = WorkBounds(screen.Bounds, screen.WorkingArea);
        if (bounds.Width < 1 || bounds.Height < 1) return;
        var limits = (Limits)Marshal.PtrToStructure(data, typeof(Limits));
        limits.MaxPosition = bounds.Location;
        limits.MaxSize = new Point(
            MaximumSize.Width > 0 ? Math.Min(MaximumSize.Width, bounds.Width) : bounds.Width,
            MaximumSize.Height > 0 ? Math.Min(MaximumSize.Height, bounds.Height) : bounds.Height);
        limits.MinTrack = new Point(Math.Min(limits.MinTrack.X, limits.MaxSize.X),
            Math.Min(limits.MinTrack.Y, limits.MaxSize.Y));
        Marshal.StructureToPtr(limits, data, false);
    }

    internal static int HitEdge(Point p, Size size, int dpi)
    {
        int grip = Math.Max(4, dpi / 16);
        bool l = p.X < grip, r = p.X >= size.Width - grip;
        bool t = p.Y < grip, b = p.Y >= size.Height - grip;
        return t ? (l ? 13 : r ? 14 : 12) : b ? (l ? 16 : r ? 17 : 15) : l ? 10 : r ? 11 : 0;
    }

    bool HandleFrame(ref Message m)
    {
        if (!Windows || !TopLevel || IsMdiChild) return false;
        switch (m.Msg)
        {
            case 0x007C: // WM_STYLECHANGING, STYLESTRUCT contains two DWORDs
                if (m.LParam != IntPtr.Zero)
                {
                    int index = unchecked((int)m.WParam.ToInt64());
                    int style = Marshal.ReadInt32(m.LParam, 4);
                    int next = OwnStyle(style, index);
                    if (next != style) Marshal.WriteInt32(m.LParam, 4, next);
                }
                return false;
            case 0x0083: // WM_NCCALCSIZE
            case 0x0085: // WM_NCPAINT
                m.Result = IntPtr.Zero;
                return true;
            case 0x0086: // WM_NCACTIVATE. Retain activation but skip non-client painting.
                if (WindowState != FormWindowState.Minimized)
                {
                    var previous = m.LParam;
                    m.LParam = new IntPtr(-1);
                    try { base.WndProc(ref m); }
                    finally { m.LParam = previous; }
                    return true;
                }
                return false;
            case 0x0024: // WM_GETMINMAXINFO
                if (framed && !fixedSize && m.LParam != IntPtr.Zero)
                {
                    base.WndProc(ref m);
                    ConstrainMaximum(m.HWnd, m.LParam);
                    return true;
                }
                return false;
            case 0x0084: // WM_NCHITTEST
                if (!framed) return false;
                int edge = !fullscreen && !fixedSize && WindowState == FormWindowState.Normal
                    ? HitEdge(PointToClient(new Point(unchecked((int)m.LParam.ToInt64()))), ClientSize, windowDpi)
                    : 0;
                m.Result = (IntPtr)(edge == 0 ? 1 : edge); // HTCLIENT, or a resize edge
                return true;
        }
        return false;
    }

    static readonly TextFormatFlags CaptionFlags =
        TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter |
        TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping;

    // One GDI font for a given physical pixel size. A change of focus or
    // visibility must never switch units from points to pixels and back.
    readonly System.Collections.Generic.Dictionary<int, Font> faces =
        new System.Collections.Generic.Dictionary<int, Font>();
    internal static int TextPixels(int dpi)
    {
        return Math.Max(10, (14 * dpi + 48) / 96);
    }
    Font Face(int dpi)
    {
        int pixels = TextPixels(dpi);
        Font font;
        int key=MintTheme.Matrix ? -pixels : pixels;
        if (!faces.TryGetValue(key, out font))
        {
            font=AppTypeface.Create(pixels);
            faces.Add(key,font);
        }
        return font;
    }

    internal void RefreshTypeface() { Font=Face(windowDpi); }

    sealed class SoftButton : Button
    {
        bool over, down;
        public SoftButton()
        {
            DoubleBuffered = true;
            UseMnemonic = false;
            UseCompatibleTextRendering = false;
            Cursor = Cursors.Hand;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            AutoSize = true;
            Padding = new Padding(12,5,12,5);
            Margin = new Padding(3,3,5,4);
            Height = 42;
            BackColor = Surface;
            ForeColor = Ink;
        }
        protected override void OnMouseEnter(EventArgs e) { over = true; base.OnMouseEnter(e); Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { over = false; base.OnMouseLeave(e); Invalidate(); }
        protected override void OnMouseDown(MouseEventArgs e) { down = true; base.OnMouseDown(e); Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; base.OnMouseUp(e); Invalidate(); }
        protected override void OnMouseCaptureChanged(EventArgs e) { if (!Capture) down = false; base.OnMouseCaptureChanged(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            if (SystemInformation.HighContrast) { base.OnPaint(e); return; }
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int edge = Math.Max(2, Height / 16);
            int h = Math.Min(Height, Width) - edge * 2 - 1;
            if (h < 2) return;
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                path.AddArc(edge, edge, h, h, 90, 180);
                path.AddArc(Width - edge - h - 1, edge, h, h, 270, 180);
                path.CloseFigure();
                if(MintTheme.Enabled)
                {
                    using(var brush=new SolidBrush(down?MintTheme.Tint:over && Enabled?MintTheme.Hover:MintTheme.Card))
                    using(var pen=new Pen(over && Enabled?Accent:MintTheme.Edge))
                    {
                        g.FillPath(brush,path);
                        g.DrawPath(pen,path);
                    }
                }
                else using (var shadow = new SolidBrush(down ? High : Low))
                using (var light = new SolidBrush(down ? Low : High))
                using (var face = new SolidBrush(over && Enabled ? Field : Surface))
                {
                    g.TranslateTransform(edge / 2f,edge / 2f);
                    g.FillPath(shadow,path);
                    g.TranslateTransform(-edge,-edge);
                    g.FillPath(light,path);
                    g.TranslateTransform(edge / 2f,edge / 2f);
                    g.FillPath(face,path);
                }
                if (Focused && ShowFocusCues) using (var pen = new Pen(Accent, edge)) g.DrawPath(pen,path);
            }
            TextRenderer.DrawText(g,Text,Font,ClientRectangle, Enabled ? (over ? Accent : Ink) : Muted,
                CaptionFlags | TextFormatFlags.HorizontalCenter);
        }
    }
    sealed class CaptionBar : Panel
    {
        internal CaptionBar()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.StandardClick | ControlStyles.StandardDoubleClick |
                ControlStyles.ResizeRedraw, true);
            Dock = DockStyle.Top;
            Height = 46;
            BackColor = Surface;
            AccessibleRole = AccessibleRole.TitleBar;
        }
    }

    enum CaptionCommand { Minimize, Maximize, Close, Back, Keys }
    sealed class TitleAction : Button
    {
        readonly CaptionCommand command;
        bool hover, restore;
        internal TitleAction(CaptionCommand action)
        {
            command = action;
            AccessibleName = action == CaptionCommand.Back ? "В каталог sTools" : action == CaptionCommand.Keys ? "Клавиши модуля" : action == CaptionCommand.Close ? "Закрыть" :
                action == CaptionCommand.Maximize ? "Развернуть" : "Свернуть";
            AccessibleRole = AccessibleRole.PushButton;
            DoubleBuffered = true;
            FlatStyle = FlatStyle.Flat;
            FlatAppearance.BorderSize = 0;
            UseCompatibleTextRendering = false;
            Dock = DockStyle.Right;
            Width = 42;
            Cursor = Cursors.Hand;
        }
        internal void Restoring(bool value)
        {
            if (restore == value) return;
            restore = value;
            AccessibleName = value ? "Восстановить" : "Развернуть";
            Invalidate();
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            bool high = SystemInformation.HighContrast;
            bool close = command == CaptionCommand.Close;
            Color background = high ? SystemColors.Control : BackColor;
            Color symbol = high ? SystemColors.ControlText : Ink;
            g.Clear(background);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int x = Width / 2, y = Height / 2, r = Math.Max(4, Width / 8);
            if (hover)
            {
                background = high ? SystemColors.Highlight : close ? Color.FromArgb(205,55,33) : Field;
                symbol = high ? SystemColors.HighlightText : close ? Color.White : Ink;
                using (var fill = new SolidBrush(background)) g.FillEllipse(fill,x-3*r,y-3*r,6*r,6*r);
            }
            using (var pen = new Pen(symbol, Math.Max(1.5f, Width / 25f)))
            {
                if (close)
                {
                    g.DrawLine(pen,x-r,y-r,x+r,y+r);
                    g.DrawLine(pen,x-r,y+r,x+r,y-r);
                }
                else if(command==CaptionCommand.Back)
                {
                    g.DrawLine(pen,x-r,y,x+r,y);
                    g.DrawLines(pen,new[]{new Point(x,y-r),new Point(x-r,y),new Point(x,y+r)});
                }
                else if(command==CaptionCommand.Keys)
                {
                    g.DrawRectangle(pen,x-2*r,y-r,4*r,2*r);
                    g.DrawLine(pen,x-r,y+2,x+r,y+2);
                    for(int i=-1;i<=1;i++)g.DrawLine(pen,x+i*r,y-2,x+i*r+1,y-2);
                }
                else if (command == CaptionCommand.Maximize)
                {
                    int d = restore ? Math.Max(2, r/2) : 0;
                    if (restore) g.DrawRectangle(pen,x-r+d,y-r,2*r-d,2*r-d);
                    var box = new Rectangle(x-r,y-r+d,2*r-d,2*r-d);
                    if (restore) using (var fill = new SolidBrush(background)) g.FillRectangle(fill,box);
                    g.DrawRectangle(pen,box);
                }
                else g.DrawLine(pen,x-r,y,x+r,y);
            }
            if (Focused && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(g,Rectangle.Inflate(ClientRectangle,-3,-3),symbol,background);
        }
    }

    bool framed, fixedSize, preparing, changingDpi, restoreMaximized;
    Size normalSize;
    int normalDpi;
    CaptionBar title;
    TitleAction maximize;
    int windowDpi = 96;
    Size roundedSize;
    int roundedDpi;

    void ToggleMaximized()
    {
        if (fixedSize || !MaximizeBox) return;
        WindowState = WindowState == FormWindowState.Maximized
            ? FormWindowState.Normal : FormWindowState.Maximized;
    }

    bool fullscreen;
    Rectangle beforeFullscreen;
    FormWindowState beforeFullscreenState;
    TitleAction leaveFullscreen;

    void SetFullscreen(bool value)
    {
        if(!framed || fixedSize || !MaximizeBox || fullscreen==value)return;
        if(value)
        {
            var screen=Screen.FromControl(this);
            beforeFullscreenState=WindowState;
            beforeFullscreen=WindowState==FormWindowState.Normal?Bounds:RestoreBounds;
            fullscreen=true;
            WindowState=FormWindowState.Normal;
            title.Hide();
            leaveFullscreen=new TitleAction(CaptionCommand.Maximize) {
                Dock=DockStyle.None,Anchor=AnchorStyles.Top|AnchorStyles.Right,
                Size=new Size(ThemePixels(36),ThemePixels(34))
            };
            leaveFullscreen.Restoring(true);
            leaveFullscreen.Click+=delegate { SetFullscreen(false); };
            Controls.Add(leaveFullscreen);
            Bounds=screen.Bounds;
            leaveFullscreen.Location=new Point(ClientSize.Width-leaveFullscreen.Width-ThemePixels(8),ThemePixels(6));
            leaveFullscreen.BringToFront();
        }
        else
        {
            fullscreen=false;
            Controls.Remove(leaveFullscreen);
            leaveFullscreen.Dispose();
            leaveFullscreen=null;
            title.Show();
            var area=Screen.FromRectangle(beforeFullscreen).WorkingArea;
            var size=new Size(Math.Min(beforeFullscreen.Width,area.Width),Math.Min(beforeFullscreen.Height,area.Height));
            Bounds=new Rectangle(
                Math.Max(area.Left,Math.Min(beforeFullscreen.Left,area.Right-size.Width)),
                Math.Max(area.Top,Math.Min(beforeFullscreen.Top,area.Bottom-size.Height)),size.Width,size.Height);
            WindowState=beforeFullscreenState==FormWindowState.Maximized?beforeFullscreenState:FormWindowState.Normal;
        }
        UpdateCorners();
    }

    protected override bool ProcessCmdKey(ref Message message,Keys key)
    {
        if((key==Keys.F11 && framed && !fixedSize && MaximizeBox) || (key==Keys.Escape && fullscreen))
        {
            SetFullscreen(!fullscreen);
            return true;
        }
        return base.ProcessCmdKey(ref message,key);
    }

    protected Control CaptionTools {get;set;}
    protected int ThemePixels(int logical) { return (logical*windowDpi+48)/96; }
    protected void ReplaceCaptionTools(Control next)
    {
        if(CaptionTools!=null)CaptionTools.Dispose(); // callers move reusable children first
        CaptionTools=next;
        if(title==null)return;
        if(next!=null)
        {
            title.Controls.Add(next);
            title.Controls.SetChildIndex(next,0);
        }
        title.Invalidate();
    }
    void AddTitle()
    {
        title = new CaptionBar { AccessibleName = Text };
        if(CaptionTools!=null)title.Controls.Add(CaptionTools);
        var close = new TitleAction(CaptionCommand.Close);
        close.Click += delegate { Close(); };
        if (!fixedSize && MinimizeBox)
        {
            var minimize = new TitleAction(CaptionCommand.Minimize);
            minimize.Click += delegate { WindowState = FormWindowState.Minimized; };
            title.Controls.Add(minimize);
        }
        if (!fixedSize && MaximizeBox)
        {
            maximize = new TitleAction(CaptionCommand.Maximize);
            maximize.Click += delegate { ToggleMaximized(); };
            title.Controls.Add(maximize);
        }
        title.Controls.Add(close);
        if(cataloguePid>0)
        {
            var back=new TitleAction(CaptionCommand.Back){Dock=DockStyle.Left};
            back.Click+=delegate {ReturnToCatalogue();};
            title.Controls.Add(back);
            if(shortcuts.Count!=0)
            {
                var keys=new TitleAction(CaptionCommand.Keys);
                keys.Click+=delegate {SendCatalogue(6,new IntPtr(Process.GetCurrentProcess().Id));};
                title.Controls.Add(keys);
            }
        }
        title.MouseDown += delegate(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (e.Clicks >= 2) { ToggleMaximized(); return; }
            if (!Windows) return;
            Point point = title.PointToScreen(e.Location);
            int packed = unchecked((point.X & 0xFFFF) | (point.Y << 16));
            ReleaseCapture();
            SendMessage(Handle, 0x00A1, (IntPtr)2, (IntPtr)packed); // WM_NCLBUTTONDOWN, HTCAPTION
        };
        title.Paint += delegate(object sender, PaintEventArgs e)
        {
            int inset = Math.Max(4, title.Height / 5);
            int right = title.Width;
            int left=0;
            foreach (Control button in title.Controls)
                if(button.Dock==DockStyle.Left)left+=button.Width;else right-=button.Width;
            bool high = SystemInformation.HighContrast;
            var g = e.Graphics;
            g.Clear(high ? SystemColors.Control : BackColor);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            const string prefix = "sTools · ";
            string label = Text.StartsWith(prefix, StringComparison.Ordinal) ? Text.Substring(prefix.Length) : Text;
            if(CaptionTools!=null)
            {
                var area=new Rectangle(left+inset,0,Math.Max(0,right-left-2*inset),title.Height);
                using(var face=new Font(Font.FontFamily,title.Height*.46f,FontStyle.Bold,GraphicsUnit.Pixel))
                    TextRenderer.DrawText(g,label,face,area,high?SystemColors.ControlText:Ink,CaptionFlags);
                return;
            }
            using (var fill = new SolidBrush(high ? SystemColors.ControlText : Accent))
                g.FillEllipse(fill,inset,(title.Height-inset)/2,inset,inset);
            var bounds = new Rectangle(left+3*inset,0,Math.Max(0,right-left-4*inset),title.Height);
            if (bounds.Width != 0)
                TextRenderer.DrawText(g,label,Font,bounds,high ? SystemColors.ControlText : Ink,CaptionFlags);
        };
        TextChanged += delegate { title.AccessibleName = Text; title.Invalidate(); };
        Controls.Add(title);
    }

    int cataloguePid;
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern IntPtr FindWindow(string className,string title);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr window,uint command,IntPtr wparam,IntPtr lparam);
    protected void ReturnToCatalogue(){SendCatalogue(5,IntPtr.Zero);}
    void SendCatalogue(int command,IntPtr argument)
    {
        var tray=FindWindow("sTools_Tray_v031",null);
        uint owner;
        if(tray==IntPtr.Zero || GetWindowThreadProcessId(tray,out owner)==0 || owner!=cataloguePid)return;
        AllowSetForegroundWindow(owner);
        PostMessage(tray,0x8001,new IntPtr(command),argument);
    }

    void FrameResized(object sender, EventArgs e)
    {
        if (WindowState != FormWindowState.Minimized)
        {
            restoreMaximized = WindowState == FormWindowState.Maximized;
            if (!restoreMaximized && !changingDpi && Width > 0 && Height > 0)
            {
                normalSize = Size;
                normalDpi = windowDpi;
            }
            if (maximize != null) maximize.Restoring(restoreMaximized);
        }
        UpdateCorners();
    }

    protected System.Drawing.Drawing2D.GraphicsPath WindowOutline(float inset)
    {
        float x=ClientSize.Width-inset, y=ClientSize.Height-inset;
        float d=Math.Min(Math.Min(ClientSize.Width,ClientSize.Height),Math.Max(12,24*windowDpi/96))-2*inset;
        var path=new System.Drawing.Drawing2D.GraphicsPath();
        path.AddArc(inset,inset,d,d,180,90); path.AddArc(x-d,inset,d,d,270,90);
        path.AddArc(x-d,y-d,d,d,0,90); path.AddArc(inset,y-d,d,d,90,90);
        path.CloseFigure();
        return path;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        // A popup can have exactly the same background as its parent, and
        // borderless windows are not guaranteed a shadow by the compositor.
        if(!framed || (!fixedSize && !SystemInformation.HighContrast) || WindowState!=FormWindowState.Normal ||
           ClientSize.Width<32 || ClientSize.Height<32) return;
        float line=Math.Max(1f,windowDpi/96f);
        var edge=SystemInformation.HighContrast ? SystemColors.WindowText :
            MintTheme.Enabled ? MintTheme.Edge : Dark ? Color.FromArgb(86,90,99) : Color.FromArgb(163,160,156);
        var g=e.Graphics;
        var state=g.Save();
        try {
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using(var path=WindowOutline(.5f+line/2))
            using(var pen=new Pen(edge,line)) g.DrawPath(pen,path);
        } finally { g.Restore(state); }
    }
    internal static bool NativeCorners(Form window,bool rounded)
    {
        if(!Windows || !window.IsHandleCreated)return false;
        int preference=rounded?2:1;
        try { return DwmSetWindowAttribute(window.Handle,33,ref preference,sizeof(int))==0; }
        catch(DllNotFoundException){return false;}
        catch(EntryPointNotFoundException){return false;}
    }
    void UpdateCorners()
    {
        if(!framed || preparing || changingDpi || !Windows || !IsHandleCreated || IsDisposed || WindowState==FormWindowState.Minimized)return;
        // A window region is binary and disables the compositor's corner smoothing.
        bool rounded=!fullscreen && WindowState!=FormWindowState.Maximized;
        if(!rounded || NativeCorners(this,true))
        {
            if(!rounded)NativeCorners(this,false);
            roundedSize=Size.Empty;
            var old=Region;
            if(old!=null){Region=null;old.Dispose();}
            return;
        }
        int w=ClientSize.Width,h=ClientSize.Height;
        if(w<32 || h<32 || (roundedSize==ClientSize && roundedDpi==windowDpi && Region!=null))return;
        roundedSize=ClientSize;roundedDpi=windowDpi;
        var prior=Region;
        using(var path=WindowOutline(0)) Region=new Region(path);
        if(prior!=null)prior.Dispose();
    }
    void RoundWindow()
    {
        if (!Windows) return;
        int dark = Dark ? 1 : 0;
        int border = SystemInformation.HighContrast ? -1 : -2;
        DwmSetWindowAttribute(Handle, 34, ref border, sizeof(int));
        DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));
        UpdateCorners();
    }
    protected event Action<bool> AppearanceChanged;

    static void Recolor(Control c, MintTheme.Palette old)
    {
        if(c.IsDisposed)return;
        var back=old.Replace(c.BackColor,false);
        if(c is TextBoxBase || c is ListControl || c is TreeView || c is ListView || c is NumericUpDown)
        {
            if(c.BackColor==(old.Enabled?old.Card:old.Well))back=Field;
        }
        var fore=old.Replace(c.ForeColor,true);
        if(back!=c.BackColor)c.BackColor=back;
        if(fore!=c.ForeColor)c.ForeColor=fore;
        foreach(Control child in c.Controls.Cast<Control>().ToArray())Recolor(child,old);
    }

    internal void ApplyTheme(byte value)
    {
        var old=MintTheme.Current;
        if(!MintTheme.Set(value))return;
        foreach(var form in Application.OpenForms.Cast<Form>().Concat(new Form[]{this}).Distinct().ToArray())
        {
            if(form.IsDisposed || form.InvokeRequired)continue;
            var orbit=form as Orbit;
            Recolor(form,old);
            if(old.Matrix!=MintTheme.Matrix)AppTypeface.Refresh(form);
            if(orbit!=null)
            {
                if(orbit.framed && orbit.IsHandleCreated)orbit.RoundWindow();
                if(orbit.AppearanceChanged!=null)orbit.AppearanceChanged(old.Enabled!=MintTheme.Enabled);
            }
            form.Invalidate(true);
        }
    }

    void Style(Control parent)
    {
        foreach (Control c in parent.Controls)
        {
            if (c is TextBoxBase || c is ListControl || c is TreeView || c is ListView || c is NumericUpDown)
            {
                c.BackColor = SystemInformation.HighContrast ? SystemColors.Window : Field;
                c.ForeColor = SystemInformation.HighContrast ? SystemColors.WindowText : Ink;
            }
            if (c is Label)
            {
                var label=(Label)c;
                label.UseMnemonic=false;
                if (!(label is LinkLabel)) label.UseCompatibleTextRendering=false;
                if (!label.AutoSize) label.AutoEllipsis=true;
            }
            if (c is ButtonBase) ((ButtonBase)c).UseCompatibleTextRendering=false;
            if (c is ListView) ((ListView)c).BorderStyle=BorderStyle.None;
            if (c is TreeView) ((TreeView)c).BorderStyle = BorderStyle.None;
            if (c is ListBox) ((ListBox)c).BorderStyle = BorderStyle.None;
            if (c is ComboBox) ((ComboBox)c).FlatStyle = FlatStyle.Flat;
            if (c is TextBoxBase && ((TextBoxBase)c).Multiline)
                ((TextBoxBase)c).BorderStyle = BorderStyle.None;
            if (c is NumericUpDown) ((NumericUpDown)c).BorderStyle = BorderStyle.FixedSingle;
            if (c is Panel || c is GroupBox) Style(c);
        }
    }
    int HandleDpi(IntPtr window)
    {
        if (!Windows || window == IntPtr.Zero) return windowDpi;
        try
        {
            uint dpi = GetDpiForWindow(window);
            if (dpi >= 72 && dpi <= 768) return (int)dpi;
        }
        catch (EntryPointNotFoundException) { } // Windows 10 before 1607
        using (var g = Graphics.FromHwnd(window)) return (int)Math.Round(g.DpiX);
    }

    void PrepareWindow()
    {
        // Explicit borderless forms own their geometry and input (desktop, mascots, capture).
        if (framed || preparing || !TopLevel || IsMdiChild ||
            FormBorderStyle == FormBorderStyle.None || Controls.Count == 0) return;
        preparing = true;
        fixedSize = !Resizable;
        var size = fixedSize ? ClientSize : Size;
        framed = true;
        SuspendLayout();
        try
        {
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            SizeGripStyle = SizeGripStyle.Hide;
            DoubleBuffered = true;
            Style(this);
            AddTitle();
            if (!fixedSize)
            {
                Padding = new Padding(Math.Max(12,Padding.Left),6,Math.Max(12,Padding.Right),Math.Max(12,Padding.Bottom));
                if (MinimumSize.IsEmpty) MinimumSize = new Size(480, 300);
            }
            else
            {
                int space = Math.Max(0,3-Padding.Top);
                Padding = new Padding(Padding.Left,Padding.Top+space,Padding.Right,Padding.Bottom);
                size.Height += space;
            }
            // WM_NCCALCSIZE makes the whole HWND client space. Setting
            // ClientSize here would reserve a second invisible resize border.
            Size = new Size(size.Width, size.Height + (fixedSize ? title.Height : 18));
            if (Windows)
            {
                SetDpi(HandleDpi(Handle), Rectangle.Empty);
            }
            if (StartPosition == FormStartPosition.CenterScreen)
            {
                var area = Screen.FromPoint(Cursor.Position).WorkingArea;
                StartPosition = FormStartPosition.Manual;
                Size = new Size(Math.Min(area.Width,Width),Math.Min(area.Height,Height));
                Location = new Point(area.Left + (area.Width-Width)/2,area.Top + (area.Height-Height)/2);
            }
        }
        finally
        {
            preparing = false;
            ResumeLayout(true);
        }
        Resize += FrameResized;
        FrameResized(this, EventArgs.Empty);
        if (Windows && IsHandleCreated) RoundWindow();
    }

    void SetDpi(int dpi, Rectangle suggested)
    {
        if (dpi < 72 || dpi > 768 || changingDpi) return;
        if (dpi == windowDpi && suggested.IsEmpty) return;
        changingDpi = true;
        SuspendLayout();
        try
        {
            if (dpi != windowDpi)
            {
                float factor = dpi / (float)windowDpi;
                windowDpi = dpi;
                if (suggested.IsEmpty && WindowState == FormWindowState.Normal)
                    suggested = new Rectangle(Location, new Size(
                        (int)Math.Round(Width * factor), (int)Math.Round(Height * factor)));
                Scale(new SizeF(factor,factor));
                Font = Face(dpi);
                // Keep the text baseline and button hit targets independent
                // of the number of movements between differently scaled screens.
                if (title != null)
                {
                    title.Height = (46 * dpi + 48) / 96;
                    foreach (Control button in title.Controls)
                        if(button is TitleAction)button.Width = (42 * dpi + 48) / 96;
                }
            }
            if (!suggested.IsEmpty && WindowState == FormWindowState.Normal) Bounds = suggested;
        }
        finally
        {
            changingDpi = false;
            ResumeLayout(true);
        }
        UpdateCorners();
        if (title != null) title.Invalidate();
    }

    protected override void SetVisibleCore(bool value)
    {
        // Show(), ShowDialog() and Visible=true must prepare the same frame
        // before any content is visible, including after a hidden startup.
        if (value && !IsDisposed && !Disposing) PrepareWindow();
        base.SetVisibleCore(value);
    }

    protected override void OnLoad(EventArgs e)
    {
        PrepareWindow();
        base.OnLoad(e);
    }

    protected Orbit()
    {
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Surface;
        ForeColor = Ink;
        Font = Face(96);
        Disposed += delegate
        {
            timers.Dispose();
            foreach (var face in faces.Values) face.Dispose();
            faces.Clear();
        };
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(660, 460);
        Directory.CreateDirectory(Root);
    }
    protected Button ButtonFor(string label, Action action)
    {
        var b = new SoftButton { Text = label };
        b.Click += delegate
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Warn(e.Message);
            }
        };
        return b;
    }
    protected void Reveal()
    {
        PrepareWindow();
        if (WindowState == FormWindowState.Minimized)
        {
            // Some window managers restore a client size with an extra
            // native resize border every time. Keep the actual last size
            // on this DPI while respecting a changed work area.
            Size previous = normalSize;
            int dpi = normalDpi;
            WindowState = restoreMaximized && !fixedSize && MaximizeBox
                ? FormWindowState.Maximized : FormWindowState.Normal;
            if (WindowState == FormWindowState.Normal && dpi == windowDpi &&
                !previous.IsEmpty && previous != Size)
            {
                var area = Screen.FromControl(this).WorkingArea;
                if (previous.Width <= area.Width && previous.Height <= area.Height)
                    Size = previous;
            }
        }
        if (!Visible) Show();
        if (Windows)
        {
            // A modal picker/editor owns input until it closes. Trying to
            // activate the disabled owner leaves both windows behind the hub.
            IntPtr dialog = EnabledPopup(Handle, 6); // GW_ENABLEDPOPUP
            if (dialog != IntPtr.Zero && dialog != Handle)
            {
                SetForegroundWindow(dialog);
                return;
            }
        }
        BringToFront();
        Activate();
        if (Windows)
            SetForegroundWindow(Handle);
    }
    protected virtual void Open()
    {
        Reveal();
    }

    internal void TrackModuleLifetime()
    {
        FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true;
            Hide();
        };
        // The root may start hidden, so it isn't Application.Run's main
        // form. If Windows actually closes it, its IPC timer dies with it.
        // Don't leave a process accepting open requests with no window.
        FormClosed += delegate { if (Application.MessageLoop) Application.ExitThread(); };
    }
    // A single, expiring slot on a private inherited pipe. Only the reader
    // thread touches the pipe. Commands cannot queue up behind a modal dialog.
    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] static extern uint GetFileType(IntPtr handle);
    internal static string CatalogKeys(string id)
    {
        switch(id)
        {
            case "capture":return "SWMF";
            case "clicker":return "PX";
            case "studio":return "RPXLFSWAQHCMU";
            case "home":return "QJK";
            case "voice":return "XDLT";
            case "timer":return "TC";
            default:return "";
        }
    }
    long pendingAction;
    string pendingHomeSelection;
    string pendingHomeToken;
    internal void EnqueueAction(string keys,int code,int now)
    {
        if((uint)code>127 || keys.IndexOf((char)code)<0)return;
        long value=((long)now<<8)|(byte)code;
        System.Threading.Interlocked.Exchange(ref pendingAction,value);
    }
    internal char TakeAction(int now)
    {
        long value=System.Threading.Interlocked.Exchange(ref pendingAction,0);
        return unchecked((uint)(now-(int)(value>>8)))<1500 ? (char)(value&255) : '\0';
    }
    protected string TakeHomeSelection()
    {
        return System.Threading.Interlocked.Exchange(ref pendingHomeSelection,null);
    }
    protected string TakeHomeToken()
    {
        return System.Threading.Interlocked.Exchange(ref pendingHomeToken,null);
    }
    static string ReadHomeToken(Stream input)
    {
        var buffer=new System.Text.StringBuilder();
        for(int i=0;i<=4097;++i)
        {
            int value=input.ReadByte();
            if(value=='\n')return buffer.Length>=2 && (buffer[0]=='0' || buffer[0]=='1')?buffer.ToString():null;
            if(value<=32 || value>126 || value=='"' || value=='\\')return null;
            buffer.Append((char)value);
        }
        return null;
    }
    internal static string ReadHomeSelection(Stream input)
    {
        // The inherited pipe accepts only a verb and one hashed device ID.
        var command=new char[65];
        for(int i=0;i<command.Length;i++)
        {
            int value=input.ReadByte();
            if(value<0)return null;
            command[i]=(char)value;
        }
        if(input.ReadByte()!='\n' || "01SABCDEF".IndexOf(command[0])<0)return null;
        for(int i=1;i<command.Length;i++)
            if(!(command[i]>='0' && command[i]<='9' || command[i]>='A' && command[i]<='F'))return null;
        return new string(command);
    }
    protected static bool HomeSnapshotPipe()
    {
        return Environment.GetEnvironmentVariable("STOOLS_HOME_QUICK")=="1" && Windows && GetFileType(GetStdHandle(-11))==3;
    }
    void ListenCatalog()
    {
        string keys=CatalogKeys(Id);
        if(keys.Length==0 || Environment.GetEnvironmentVariable("STOOLS_QUICK")!="1" ||
           Environment.OSVersion.Platform!=PlatformID.Win32NT || GetFileType(GetStdHandle(-10))!=3)return;
        new System.Threading.Thread(delegate()
        {
            try
            {
                using(var input=Console.OpenStandardInput())
                {
                    int code;
                    while((code=input.ReadByte())>=0)
                    {
                        if(code=='J' && Id=="home")
                        {
                            string command=ReadHomeSelection(input);
                            if(command==null)break;
                            System.Threading.Interlocked.Exchange(ref pendingHomeSelection,command);
                        }
                        if(code=='K' && Id=="home")
                        {
                            string command=ReadHomeToken(input);
                            if(command==null)break;
                            System.Threading.Interlocked.Exchange(ref pendingHomeToken,command);
                        }
                        EnqueueAction(keys,code,Environment.TickCount);
                    }
                }
            }
            catch(IOException e){Console.Error.WriteLine(e.Message);}
            finally{
                System.Threading.Interlocked.Exchange(ref pendingAction,0);
                System.Threading.Interlocked.Exchange(ref pendingHomeToken,null);
            }
        }){IsBackground=true}.Start();
    }
    protected virtual void CatalogAction(char code,int hostPid) {}
    protected virtual void StartModule() {}
    protected virtual void StopModule()
    {
    }
    struct Shortcut
    {
        public readonly uint Mods;
        public readonly Keys Key;
        public Shortcut(uint mask, Keys key) { Mods = mask; Key = key; }
    }
    static System.Collections.Generic.Dictionary<string, Shortcut> shortcuts =
        ReadShortcuts(Environment.GetEnvironmentVariable("STOOLS_KEYS"));
    static System.Collections.Generic.Dictionary<string, Shortcut> ReadShortcuts(string value)
    {
        var result = new System.Collections.Generic.Dictionary<string, Shortcut>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in (value ?? "").Split(';'))
        {
            string[] parts = token.Split('=', ',');
            uint mods, vk;
            if (parts.Length != 3 || !UInt32.TryParse(parts[1], out mods) || mods > 15 ||
                !UInt32.TryParse(parts[2], out vk) || vk > 254 || (vk == 0 && mods != 0)) continue;
            result[parts[0].Trim()] = new Shortcut(mods, (Keys)vk);
        }
        return result;
    }
    static Shortcut Binding(Keys id)
    {
        Shortcut value;
        if (shortcuts.TryGetValue(id.ToString(), out value)) return value;
        return new Shortcut(0, Keys.None);
    }
#if CAMERA
    protected virtual void BindCameraKeys(){}
    void ReloadCameraKeys(string path)
    {
        try
        {
            var info=new FileInfo(path);
            if(!info.Exists || info.Length>512 || (info.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Проверьте сочетания клавиш камеры.");
            string line;
            using(var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete))
            using(var input=new StreamReader(file))line=input.ReadToEnd();
            var map=ReadShortcuts(line);
            if(map.Count!=6 || new[]{"F9","F13","F14","F15","F16","F17"}.Any(k=>!map.ContainsKey(k)))
                throw new InvalidDataException("Получены не все сочетания клавиш камеры.");
            foreach(int id in hotkeys.Keys)if(Windows)UnregisterHotKey(Handle,id);
            actions.Clear();hotkeys.Clear();
            shortcuts=map;
            BindCameraKeys();
        }
        catch(Exception ex){Warn(ex.GetBaseException().Message);}
    }
#endif
    protected static Keys EffectiveKey(Keys id) { return Binding(id).Key; }
    protected static uint EffectiveModifiers(Keys id) { return Binding(id).Mods; }
    protected static uint CurrentModifiers()
    {
        return (Down(Keys.Menu) ? 1u : 0u) | (Down(Keys.ControlKey) ? 2u : 0u) |
            (Down(Keys.ShiftKey) ? 4u : 0u) | (Down(Keys.LWin) || Down(Keys.RWin) ? 8u : 0u);
    }
    protected static bool HotkeyDown(Keys id)
    {
        var binding = Binding(id);
        return binding.Key != Keys.None && Down(binding.Key) && (CurrentModifiers() & binding.Mods) == binding.Mods;
    }
    protected static bool HotkeyReleased(Keys id)
    {
        var key = EffectiveKey(id);
        // Synthetic Ctrl+C / Ctrl+V must not inherit Shift, Win or another modifier.
        return key == Keys.None || (!Down(key) && CurrentModifiers() == 0);
    }
    protected static string HotkeyLabel(Keys id)
    {
        var value = Binding(id);
        if (value.Key == Keys.None) return "отключено";
        string name = value.Key == Keys.Space ? "Пробел" : value.Key.ToString();
        if (value.Key >= Keys.D0 && value.Key <= Keys.D9) name = name.Substring(1);
        return ((value.Mods & 2) != 0 ? "Ctrl + " : "") + ((value.Mods & 1) != 0 ? "Alt + " : "") +
            ((value.Mods & 4) != 0 ? "Shift + " : "") + ((value.Mods & 8) != 0 ? "Win + " : "") + name;
    }
    protected static string CompactHotkey(Keys id)
    {
        string label=HotkeyLabel(id);
        return label.Length>18 ? label.Replace(" + ","+") : label;
    }
    protected void Hotkey(Keys key, Action action)
    {
        if (EffectiveKey(key) == Keys.None) return;
#if CAMERA
        // Disabling an action must not move another action to its WM_HOTKEY id.
        int id = (int)key;
#else
        int id = actions.Count + 1;
#endif
        actions.Add(id, action);
        hotkeys.Add(id, key);
        if (IsHandleCreated) Register(id, key);
    }
    readonly System.Collections.Generic.Dictionary<int, Action> actions =
        new System.Collections.Generic.Dictionary<int, Action>();
    readonly System.Collections.Generic.Dictionary<int, Keys> hotkeys =
        new System.Collections.Generic.Dictionary<int, Keys>();
    void Register(int id, Keys key)
    {
        if (Windows && !RegisterHotKey(Handle, id, 0x4000 | EffectiveModifiers(key), (uint)EffectiveKey(key)))
            Console.Error.WriteLine("Не удалось зарегистрировать " + HotkeyLabel(key) + ".");
    }
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        foreach (var entry in hotkeys) Register(entry.Key, entry.Value);
        if (Windows && TopLevel && !IsMdiChild)
        {
            if (framed && !preparing) SetDpi(HandleDpi(Handle), Rectangle.Empty);
            if (framed || FormBorderStyle != FormBorderStyle.None) RoundWindow();
        }
    }
    protected override void OnHandleDestroyed(EventArgs e)
    {
        if (Windows && IsHandleCreated)
            foreach (int id in hotkeys.Keys) UnregisterHotKey(Handle, id);
        base.OnHandleDestroyed(e);
    }
    protected override void WndProc(ref Message m)
    {
        if (HandleFrame(ref m)) return;
        if (framed && m.Msg == 0x02E0 && m.LParam != IntPtr.Zero)
        {
            int dpi = unchecked((int)m.WParam.ToInt64()) & 65535;
            var bounds = (NativeRect)Marshal.PtrToStructure(m.LParam, typeof(NativeRect));
            SetDpi(dpi, Rectangle.FromLTRB(bounds.left,bounds.top,bounds.right,bounds.bottom));
            m.Result = IntPtr.Zero;
            return;
        }
        Action fn;
        if (m.Msg == 0x312 && actions.TryGetValue(m.WParam.ToInt32(), out fn))
        {
#if CAMERA
            // A queued key can arrive after the live binding was changed.
            Keys action;
            int data = unchecked((int)m.LParam.ToInt64());
            if (!hotkeys.TryGetValue(m.WParam.ToInt32(), out action) ||
                ((data >> 16) & 65535) != (int)EffectiveKey(action) ||
                (uint)(data & 15) != EffectiveModifiers(action)) return;
#endif
            try
            {
                fn();
            }
            catch (Exception e)
            {
                Warn(e.Message);
            }
            return;
        }
        base.WndProc(ref m);
    }
    struct NativeRect { public int left, top, right, bottom; }
#if !TIMER_FORK
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
#if COOLING
            BoardRuntime.Register();
            if (args.Length>0 && args[0]=="--fan-lease") return FanWorker.Run(args);
#endif
            ConfigureDpi();
            // .NET Framework executables without an app.config may default to
            // SSL3/TLS1.0, which GitHub rejects. Defer protocol choice to Windows.
            System.Net.ServicePointManager.SecurityProtocol = System.Net.SecurityProtocolType.SystemDefault;
            Console.SetError(new StreamWriter(Console.OpenStandardError(), new System.Text.UTF8Encoding(false)) { AutoFlush=true });
#if VOICE
            if (args.Length==1 && args[0]=="--gigaam-asr") return GigaamWorker.Run();
            if (args.Length==1 && args[0]=="--parakeet-ultra-asr") return ParakeetUltra.Worker();
#endif
#if CLEAN_ARCHIVE
            if (args.Length == 2 && args[1] == "--remove-content")
            {
                using (var owner = Process.GetProcessById(Int32.Parse(args[0])))
                using (var packages = new Portable())
                using (var cancel = new System.Threading.Timer(delegate { if (owner.HasExited) packages.Dispose(); }, null, 1000, 1000))
                    packages.RemoveContent(Root, Id);
                return Environment.ExitCode;
            }
#endif
#if PRELOAD
            if (args.Length==2 && args[1]=="--download")
            {
                using (var owner=Process.GetProcessById(Int32.Parse(args[0])))
                using (var download=new Portable())
                using (var cancel=new System.Threading.Timer(delegate { if (owner.HasExited) download.Dispose(); }, null, 1000, 1000))
                    Tool.Preload(download);
                return Environment.ExitCode;
            }
#endif
#if CAMERA
            if (args.Length==2 && args[1]=="--download")
            {
                using(var owner=Process.GetProcessById(Int32.Parse(args[0])))
                using(var stop=new System.Threading.CancellationTokenSource())
                {
                    if(owner.HasExited)throw new OperationCanceledException("sTools закрыт.");
                    var watch=new System.Threading.Timer(delegate{if(owner.HasExited)stop.Cancel();},null,0,500);
                    try{CameraAssets.Preload(Path.Combine(Root,"camera-models"),stop.Token);}
                    finally
                    {
                        using(var drained=new System.Threading.ManualResetEvent(false))
                            if(watch.Dispose(drained))drained.WaitOne();
                    }
                }
                return 0;
            }
            if (args.Length==2 && args[1]=="--remove-content")
            {
                using(var owner=Process.GetProcessById(Int32.Parse(args[0])))
                {
                    if(owner.HasExited)throw new OperationCanceledException("sTools закрыт.");
                    DirectRegistration.Cleanup();
                    VirtualSetup.RemoveForUninstall(VirtualSetup.Status(), VirtualSetup.Change);
                }
                return 0;
            }
            CameraIdentity.Begin();
#endif
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
#if PREVIEW
            if (Tool.RunDecoder(args)) return Environment.ExitCode;
#endif
            // The hub owns one process per module. Key IPC by its PID so that
            // an orphan from a previous launch cannot receive this window request.
            int self = Process.GetCurrentProcess().Id;
            using (var full = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset,IpcPrefix+"full-"+self))
            using (var signal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset,
                                                                     IpcPrefix + "open-" + self))
            {
                int pid = 0;
                if (args.Length > 0 && !Int32.TryParse(args[0], out pid)) throw new ArgumentException("Ожидался PID sTools.");
#if CAMERA
                string keyPath=Path.ChangeExtension(Application.ExecutablePath,self+".keys");
                using(var reload=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.AutoReset,IpcPrefix+"keys-"+self))
#endif
                using (var stop = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset,
                    IpcPrefix + "stop-" + self))
                using (var parent = args.Length > 0 ? Process.GetProcessById(pid) : null)
                using (var theme=MintTheme.Open(parent!=null))
                using (Orbit app = new Tool())
                {
                    app.cataloguePid=pid;
#if CAMERA
                    CameraIdentity.Attach(app, Root, pid, HostPath);
#endif
                    app.TrackModuleLifetime();
                    IntPtr initialHandle = app.Handle;
                    bool started = false;
                    using (var timer = app.Every(100, delegate {
                        if (!started) return;
                        if (stop.WaitOne(0) || (parent != null && parent.HasExited)) Application.ExitThread();
#if CAMERA
                        else if(reload.WaitOne(0))app.ReloadCameraKeys(keyPath);
#endif
                        else
                        {
                            try
                            {
                                if(theme!=null)app.ApplyTheme(theme.ReadByte(0));
                                char code=app.TakeAction(Environment.TickCount);
                                if(code!=0)app.CatalogAction(code,pid);
                                else if(full.WaitOne(0))
                                {
                                    app.Open();
                                    app.SetFullscreen(true);
                                }
                                else if(signal.WaitOne(0))app.Open();
                            }
                            catch (Exception ex) { Warn(ex.Message); }
                        }
                    }))
                    {
                        try
                        {
                            if (stop.WaitOne(0) || (parent != null && parent.HasExited)) return Environment.ExitCode;
                            if(parent!=null)app.ListenCatalog();
                            app.StartModule();
                            app.PrepareWindow();
                            started = true;
                            if (!stop.WaitOne(0) && (parent == null || !parent.HasExited)) Application.Run();
                        }
                        finally {
                            timer.Stop();app.StopModule();
#if CAMERA
                            try{File.Delete(keyPath);}
                            catch(IOException ex){Console.Error.WriteLine(ex.Message);}
                            catch(UnauthorizedAccessException ex){Console.Error.WriteLine(ex.Message);}
#endif
                        }
                    }
                }
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e.GetType().Name + ": " + e.Message);
            if (args.Length == 0) Warn(e.Message);
#if STUTTOMETER_MODULE
            Environment.ExitCode = args.Length>1 && args[1]==Stuttometer.Mode
                ? Stuttometer.StartupCode(e) : 1;
#else
            Environment.ExitCode = 1;
#endif
        }
        return Environment.ExitCode;
    }
#endif
}
