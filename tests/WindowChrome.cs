using System;
using System.Drawing;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Windows.Forms;

// Build with modules/Common.cs /main:WindowChromeTests. The optional
// --window test touches only these synthetic forms on an isolated desktop.
internal sealed class Tool : Orbit
{
    internal static void UseRoot(string path) { Root = path; }
    internal readonly Label CaptionSample;
    internal readonly Button SampleAction;
    public Tool() : this(false, false) { }
    internal Tool(bool dialog, bool overlay)
    {
        Text = "sTools · Аудиохаб";
        StartPosition = FormStartPosition.Manual;
        Location = new Point(34, 41);
        if (dialog) FormBorderStyle = FormBorderStyle.FixedToolWindow;
        if (overlay) FormBorderStyle = FormBorderStyle.None;
        Size = new Size(620, 370);
        var group = new Panel { Dock = DockStyle.Fill };
        CaptionSample = new Label { Text = "Яркость · Съёмка · Аудиохаб · ЙЁЩ", Dock = DockStyle.Fill };
        SampleAction = ButtonFor("Настроить громкость", delegate { });
        SampleAction.Dock = DockStyle.Bottom;
        group.Controls.Add(CaptionSample);
        group.Controls.Add(SampleAction);
        Controls.Add(group);
    }

    internal Timer Poll() { return Every(5000, delegate { }); }
    internal void RevealAgain() { Reveal(); }
    internal void Rebuild() { RecreateHandle(); }
    internal bool Key(Keys key) { var message=new Message();return ProcessCmdKey(ref message,key); }

    internal void ChangeDpi(int dpi, Rectangle suggested)
    {
        IntPtr data = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.Copy(new[] { suggested.Left, suggested.Top, suggested.Right, suggested.Bottom }, 0, data, 4);
            var change = Message.Create(Handle, 0x02E0, (IntPtr)(dpi | (dpi << 16)), data);
            WndProc(ref change);
        }
        finally { Marshal.FreeHGlobal(data); }
    }
}

internal static class WindowChromeTests
{
    const int Caption = 0x00C00000, Thick = 0x40000, Boxes = 0xB0000;
    const int Popup = unchecked((int)0x80000000);
    const int Edges = 0x20301;
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    static extern int SetWindowLong(IntPtr h, int index, int bits);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr h, uint which);
    [DllImport("user32.dll")]
    static extern bool ShowWindow(IntPtr h, int command);

    static bool Above(Form top, Form bottom)
    {
        IntPtr candidate=bottom.Handle;
        for(int i=0;i<512;i++)
        {
            candidate=GetWindow(candidate,3); // GW_HWNDPREV
            if(candidate==IntPtr.Zero)return false;
            if(candidate==top.Handle)return true;
        }
        return false;
    }

    static void ReturnFromCatalog(Tool form)
    {
        using(var catalog=new Form { Text="Module launcher test", Bounds=form.Bounds,
            StartPosition=FormStartPosition.Manual, ShowInTaskbar=false })
        {
            catalog.Show();
            var size=form.Size;
            for(int i=0;i<5;i++)
            {
                if(i==1)form.WindowState=FormWindowState.Minimized;
                if(i==2)form.Hide();
                if(i>=3)ShowWindow(form.Handle,6); // SW_MINIMIZE, as from the taskbar
                catalog.BringToFront();
                catalog.Activate();
                Application.DoEvents();
                if(i==0)Check(Above(catalog,form),"catalog must cover the existing window");
                form.RevealAgain();
                Application.DoEvents();
                Check(form.Visible && !form.TopMost && form.WindowState==FormWindowState.Normal &&
                    Above(form,catalog),"show an obscured, minimized or hidden window above the catalog");
                Check(form.Size==size,"window grew after restore "+i+" "+size+" -> "+form.Size);
            }
        }
    }

    static void Check(bool ok, string detail)
    {
        if (!ok) throw new Exception("Window chrome: " + detail);
    }

    static void ModuleLifetime()
    {
        using(var user=new Tool())
        {
            user.TrackModuleLifetime();
            user.RevealAgain();
            SendMessage(user.Handle,0x112,new IntPtr(0xf060),IntPtr.Zero); // SC_CLOSE
            Check(!user.Visible && !user.IsDisposed && user.IsHandleCreated,"user close keeps the module available");
            user.RevealAgain();
            Check(user.Visible,"reopen after a user close");
        }
        using(var form=new Tool())
        using(var timeout=new Timer{Interval=3000})
        {
            bool expired=false;
            form.TrackModuleLifetime();
            form.RevealAgain();
            timeout.Tick+=delegate{expired=true;Application.ExitThread();};
            timeout.Start();
            // A direct WM_CLOSE is a task manager exit on a fresh root.
            form.BeginInvoke((Action)delegate{SendMessage(form.Handle,0x10,IntPtr.Zero,IntPtr.Zero);});
            Application.Run();
            Check(form.IsDisposed && !expired,"final close releases the message loop");
        }
    }
    static void Geometry()
    {
        const int keep = 0x18000000; // WS_VISIBLE and WS_DISABLED
        int raw = keep | Caption | Thick | Boxes;
        int normal = Orbit.FrameStyle(raw, -16, true, true, true);
        int fixedSize = Orbit.FrameStyle(raw, -16, false, true, true);
        Check(normal == (keep | Popup | Thick | Boxes), "resizable chrome");
        Check(fixedSize == (keep | Popup), "fixed chrome");
        Check(Orbit.FrameStyle(normal, -16, true, true, true) == normal, "activation changed style");
        Check(Orbit.FrameStyle(0x40000000 | raw, -16, true, true, true) == (0x40000000 | raw), "child style");
        const int layered = 0x080C00A0; // no-activate, layered, appwindow, toolwindow and transparent
        Check(Orbit.FrameStyle(layered | Edges, -20, false, false, false) == layered, "overlay semantics");
        Check(Orbit.WorkBounds(new Rectangle(-1920, -180, 1920, 1080), new Rectangle(-1872, -180, 1872, 1080))
            == new Rectangle(48, 0, 1872, 1080), "negative monitor and left taskbar");
        Check(Orbit.WorkBounds(new Rectangle(1920, 0, 3440, 1440), new Rectangle(1920, 68, 3440, 1372))
            == new Rectangle(0, 68, 3440, 1372), "top taskbar");
        var size = new Size(920, 660);
        int[] edges = { 13, 12, 14, 10, 0, 11, 16, 15, 17 };
        foreach (int dpi in new[] { 96, 120, 144, 168, 192, 288 })
        {
            int k = 0;
            foreach (int y in new[] { 0, size.Height / 2, size.Height - 1 })
                foreach (int x in new[] { 0, size.Width / 2, size.Width - 1 })
                    Check(Orbit.HitEdge(new Point(x, y), size, dpi) == edges[k++], "resize grip");
            Check(Orbit.TextPixels(dpi) == (int)Math.Round(dpi * 14.0 / 96, MidpointRounding.AwayFromZero),
                "font rounding");
        }
    }

    static void Styles(Form form, bool resize)
    {
        int style = GetWindowLong(form.Handle, -16);
        Check((style & Caption) == 0 && (style & Popup) != 0, "native title");
        Check(((style & Thick) != 0) == resize, "unexpected resize frame");
        // USER can synthesize WS_EX_WINDOWEDGE whenever WS_THICKFRAME is present.
        // Its non-client area must stay empty, even when USER sets this flag.
        int edges = GetWindowLong(form.Handle, -20) & Edges;
        Check(edges == 0 || (resize && edges == 0x100), "non-client edge " + edges.ToString("X"));
        if (form.Visible && form.WindowState == FormWindowState.Normal)
        {
            Check(form.ClientSize == form.Size, "native frame consumes space");
            var point = form.PointToScreen(new Point(1, form.Height / 2));
            int packed = unchecked((point.X & 0xFFFF) | (point.Y << 16));
            Check(SendMessage(form.Handle, 0x0084, IntPtr.Zero, (IntPtr)packed).ToInt32()
                == (resize ? 10 : 1), "wrong left hit-test");
            IntPtr data = Marshal.AllocHGlobal(16);
            try
            {
                Marshal.Copy(new[] { -850, 17, -210, 487 }, 0, data, 4);
                Check(SendMessage(form.Handle, 0x0083, IntPtr.Zero, data) == IntPtr.Zero &&
                    Marshal.ReadInt32(data,0) == -850 && Marshal.ReadInt32(data,4) == 17 &&
                    Marshal.ReadInt32(data,8) == -210 && Marshal.ReadInt32(data,12) == 487,
                    "WM_NCCALCSIZE added a non-client border");
            }
            finally { Marshal.FreeHGlobal(data); }
        }
    }

    static Control Header(Form form)
    {
        Control found = null;
        foreach (Control control in form.Controls)
        {
            if (control.AccessibleRole != AccessibleRole.TitleBar) continue;
            Check(found == null, "two title bars");
            found = control;
        }
        return found;
    }

    static Button CaptionButton(Form form, string name)
    {
        foreach (Control control in Header(form).Controls)
            if (control.AccessibleName == name && control is Button) return (Button)control;
        throw new Exception("Inaccessible caption button " + name);
    }

    static Size CaptionSize(Tool form)
    {
        return TextRenderer.MeasureText(form.CaptionSample.Text, form.CaptionSample.Font, Size.Empty,
            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
    }

    static void LiveTheme()
    {
        byte original=MintTheme.Value;
        string name=@"Local\sTools.theme."+Guid.NewGuid().ToString("N");
        using(var map=MemoryMappedFile.CreateNew(name,1))
        using(var writer=map.CreateViewAccessor())
        {
            writer.Write(0,(byte)0xa1);
            Environment.SetEnvironmentVariable("STOOLS_THEME_MAP",name);
            Check(MintTheme.Open(false)==null,"standalone must ignore inherited channels");
            Environment.SetEnvironmentVariable("STOOLS_THEME_MAP",name);
            using(var reader=MintTheme.Open(true))
            using(var form=new Tool())
            {
                Check(reader!=null && !reader.CanWrite && MintTheme.Value==0xa1,"read-only startup theme");
                IntPtr handle=form.Handle;
                Rectangle bounds=form.Bounds;
                foreach(byte value in new byte[]{0xa3,0xa2,0xa6,0xa0,0xa1})
                {
                    writer.Write(0,value);
                    form.ApplyTheme(reader.ReadByte(0));
                    Check(form.BackColor==MintTheme.Base && form.ForeColor==MintTheme.Text &&
                        form.SampleAction.BackColor==MintTheme.Base,"consistent live palette");
                    Check(MintTheme.Matrix==((value&4)!=0) && MintTheme.Dark==((value&1)!=0) &&
                        MintTheme.Enabled==((value&2)!=0 && !SystemInformation.HighContrast),"theme flags");
                    Check(!form.Visible && form.Handle==handle && bounds==form.Bounds,"hidden HWND and bounds");
                }
                form.ApplyTheme(0xff);
                Check(MintTheme.Value==0xa1,"reject unsupported bits");
                form.ApplyTheme(original);
            }
        }
    }

    static void Session()
    {
        Timer polling;
        int released=0;
        using (var form = new Tool())
        {
            polling=form.Poll();
            using (var temporary=form.Poll()) temporary.Disposed+=delegate { released++; };
            Styles(form, true); // same early hidden HWND as the hotkey host
            Check(!form.Visible, "early handle showed the window");
            form.RevealAgain();
            Application.DoEvents();
            Styles(form, true);
            ReturnFromCatalog(form);
            var prior=form.Bounds;
            var monitor=Screen.FromControl(form).Bounds;
            Check(form.Key(Keys.F11) && form.Bounds==monitor && !Header(form).Visible,"full mode uses the monitor and hides the header");
            Check(form.Key(Keys.Escape) && form.Bounds==prior && Header(form).Visible,"escape restores the original window");
            Check(!form.Key(Keys.Escape),"escape stays available to a normal module");
            Check(Header(form) != null && Header(form).Controls.Count == 3, "missing window controls");
            Check(!form.CaptionSample.UseCompatibleTextRendering && !form.SampleAction.UseCompatibleTextRendering,
                "different text engines");
            var normal = form.Bounds;
            var baseline = CaptionSize(form);
            for (int i = 0; i < 4; i++)
            {
                SendMessage(form.Handle, 0x0086, (IntPtr)(i & 1), IntPtr.Zero);
                SetWindowLong(form.Handle, -16, GetWindowLong(form.Handle, -16) | Caption);
                SetWindowLong(form.Handle, -20, GetWindowLong(form.Handle, -20) | Edges);
                form.Hide();
                form.RevealAgain();
                Application.DoEvents();
                Styles(form, true);
                Check(CaptionSize(form) == baseline, "Cyrillic text moved after activation");
            }
            form.Rebuild();
            Application.DoEvents();
            Styles(form, true);
            Check(Header(form).Controls.Count == 3, "handle recreation");
            Check(polling.Enabled,"hiding or recreating a window stopped polling");
            foreach (int dpi in new[] { 96, 120, 144, 192, 144, 120, 96 })
            {
                form.ChangeDpi(dpi, normal);
                Check(form.Font.Unit == GraphicsUnit.Pixel && form.Font.Size == Orbit.TextPixels(dpi),
                    "wrong font at " + dpi);
                Check(form.CaptionSample.Font.Equals(form.Font), "label stopped inheriting the font");
                Check(Header(form).Height == (46 * dpi + 48) / 96, "title drift");
            }
            var cycled = CaptionSize(form);
            form.ChangeDpi(144, normal);
            form.ChangeDpi(96, normal);
            Check(CaptionSize(form) == cycled, "Cyrillic text moved across DPI");
            CaptionButton(form,"Развернуть").PerformClick();
            Application.DoEvents();
            var work = Screen.FromControl(form).WorkingArea;
            Check(form.WindowState == FormWindowState.Maximized && work.Contains(form.Bounds), "taskbar covered");
            form.Hide();
            form.RevealAgain();
            Check(form.WindowState == FormWindowState.Maximized, "reopen reset maximization");
            CaptionButton(form,"Свернуть").PerformClick();
            form.RevealAgain();
            Check(form.WindowState == FormWindowState.Maximized, "lost previous maximized state");
            CaptionButton(form,"Восстановить").PerformClick();
            Application.DoEvents();
            Check(form.WindowState == FormWindowState.Normal, "restore button");
            Styles(form, true);
            using (var dialog = new Tool(true, false))
            {
                Styles(dialog, false);
                dialog.Shown += delegate
                {
                    Styles(dialog, false);
                    Check(Header(dialog).Controls.Count == 1, "fixed dialog resize actions");
                    CaptionButton(dialog,"Закрыть").PerformClick();
                };
                Check(dialog.ShowDialog(form) == DialogResult.Cancel, "dialog lifecycle");
            }
            Check(form.Enabled, "modal owner left disabled");
        }
        Check(!polling.Enabled && released==1,"module timers survived disposal or were released twice");
        using (var overlay = new Tool(false, true))
        {
            overlay.Show();
            Styles(overlay, false);
            Check(Header(overlay) == null, "custom overlay acquired a title");
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        Geometry();
        Check(Orbit.CatalogKeys("voice")=="XDLT" && Orbit.CatalogKeys("studio")=="RPXLFSWAQHCMU" &&
            Orbit.CatalogKeys("clicker")=="PX" && Orbit.CatalogKeys("capture")=="SWMF" &&
            Orbit.CatalogKeys("camera")=="" && Orbit.CatalogKeys("timer")=="TC" &&
            Orbit.CatalogKeys("home")=="Q","catalog allowlist");
        if (Array.IndexOf(args, "--window") >= 0)
        {
            Orbit.ConfigureDpi();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            string root = Path.Combine(Path.GetTempPath(), "sTools-Chrome-" + Guid.NewGuid().ToString("N"));
            Tool.UseRoot(root);
            try
            {
                using(var app=new Tool())
                {
                    app.EnqueueAction("PX",'P',0);
                    app.EnqueueAction("PX",'X',1);
                    app.EnqueueAction("PX",'A',2);
                    Check(app.TakeAction(3)=='X' && app.TakeAction(4)==0,"newest valid action only");
                    app.EnqueueAction("W",'W',Int32.MaxValue);
                    Check(app.TakeAction(Int32.MinValue)=='W',"tick rollover");
                    app.EnqueueAction("W",'W',0);
                    Check(app.TakeAction(1500)==0,"expired screenshot request");
                }
                LiveTheme();
                Session();
                ModuleLifetime();
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
            Console.WriteLine("Window creation, activation, recreation, DPI and restore OK");
        }
        else Console.WriteLine("Frame styles, hit testing, font and work area geometry OK");
    }
}
