using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Diagnostics;
partial class Tool : Orbit
{
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out RECT r, int size);
    sealed class Overlay : Form
    {
        public Overlay() { DoubleBuffered = true; SetStyle(ControlStyles.Opaque, true); }
    }
    struct RECT
    {
        public int l, t, r, b;
    }
    System.Threading.EventWaitHandle folderSignal;
    Timer poll;
    protected override void StopModule()
    {
        if (poll!=null) poll.Dispose();
        if (folderSignal!=null) folderSignal.Dispose();
    }
    protected override void StartModule()
    {
        int self;
        using(var process=Process.GetCurrentProcess()) self=process.Id;
        folderSignal=new System.Threading.EventWaitHandle(false,System.Threading.EventResetMode.AutoReset,IpcPrefix+"folder-"+self);
        poll=Every(160,delegate {
            if(!choosing && !busy && !saving && folderSignal.WaitOne(0)) ChooseFolder(this);
        });
        Hotkey(Keys.S, RegionShot);
        Hotkey(Keys.F,()=>CatalogAction('F',0));
        Hotkey(Keys.M,()=>CatalogAction('M',0));
        Hotkey(Keys.W,()=>CatalogAction('W',0));
    }
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out int pid);
    protected override void CatalogAction(char code,int hostPid)
    {
        if(code=='S')RegionShot();
        else if(code=='F')Take(SystemInformation.VirtualScreen);
        else if(code=='M')Take(Screen.FromPoint(Cursor.Position).Bounds);
        else if(code=='W')
        {
            RECT r;
            var target=GetForegroundWindow();
            int pid;
            if(target==IntPtr.Zero || hostPid!=0 &&
               (GetWindowThreadProcessId(target,out pid)==0 || pid==hostPid))return;
            if(DwmGetWindowAttribute(target,9,out r,Marshal.SizeOf(typeof(RECT)))==0 ||
                GetWindowRect(target,out r))
                Take(Rectangle.Intersect(SystemInformation.VirtualScreen,Rectangle.FromLTRB(r.l,r.t,r.r,r.b)));
        }
    }
    protected override void Open()
    {
        RegionShot();
    }
    void Take(Rectangle box)
    {
        if (busy || saving || choosing || box.Width < 2 || box.Height < 2)
            return;
        var bmp = new Bitmap(box.Width, box.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(box.Left, box.Top, 0, 0, box.Size);
        }
        catch { bmp.Dispose(); throw; }
        Edit(bmp);
    }
    void Edit(Bitmap image)
    {
        busy=true;
        try { using(image)ShowShot(image); }
        finally { busy=false; }
    }
    static Rectangle Selection(Rectangle bounds, Point origin, Point cursor)
    {
        return Rectangle.Intersect(bounds, Rectangle.FromLTRB(
            Math.Min(origin.X, cursor.X), Math.Min(origin.Y, cursor.Y),
            Math.Max(origin.X, cursor.X), Math.Max(origin.Y, cursor.Y)));
    }
    static Rectangle SelectionLabel(Overlay overlay,Rectangle box,Font font,string label)
    {
        var display=overlay.RectangleToClient(Screen.FromPoint(Cursor.Position).Bounds);
        var size=TextRenderer.MeasureText(label,font);
        int width=size.Width+16,height=size.Height+8;
        int x=Math.Max(display.Left,Math.Min(display.Right-width,box.Left));
        int y=box.Top-height-6;
        if(y<display.Top)y=box.Bottom+height+6<=display.Bottom ? box.Bottom+6 : box.Top+6;
        return new Rectangle(x,Math.Max(display.Top,Math.Min(display.Bottom-height,y)),width,height);
    }
    static void InvalidateSelection(Overlay overlay,Rectangle old,Rectangle box,Rectangle badge,Rectangle next)
    {
        // The intersecting interior already shows the very same frozen
        // pixels. Only repaint the exposed strips, outlines and both labels.
        using(var dirty=new Region(Rectangle.Inflate(box,3,3)))
        {
            if(!old.IsEmpty)dirty.Union(Rectangle.Inflate(old,3,3));
            var common=Rectangle.Intersect(old,box);
            if(common.Width>6 && common.Height>6)dirty.Exclude(Rectangle.Inflate(common,-3,-3));
            if(!badge.IsEmpty)dirty.Union(Rectangle.Inflate(badge,1,1));
            if(!next.IsEmpty)dirty.Union(Rectangle.Inflate(next,1,1));
            overlay.Invalidate(dirty);
        }
    }
    bool busy;
    void RegionShot()
    {
        if (busy || saving || choosing)
            return;
        busy = true;
        try
        {
            var screen = SystemInformation.VirtualScreen;
            Bitmap selection=null;
            // Desktop BitBlt does not promise a meaningful alpha byte.
            // Treat the desktop as opaque, including on mixed-DPI displays.
            using (var bmp = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppRgb)) using (
                var overlay = new Overlay { Text = "sTools", FormBorderStyle = FormBorderStyle.None,
                                         StartPosition = FormStartPosition.Manual, Bounds = screen, TopMost = true,
                                         Cursor = Cursors.Cross, KeyPreview = true })
            {
                using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
                Point origin = Point.Empty;
                Rectangle box = Rectangle.Empty;
                Rectangle badge = Rectangle.Empty;
                string label="";
                bool drag = false;
                overlay.KeyDown += (s, e) =>
                {
                    if (e.KeyCode == Keys.Escape)
                        overlay.Close();
                };
                overlay.MouseDown += (s, e) =>
                {
                    if (e.Button != MouseButtons.Left)
                    {
                        overlay.Close();
                        return;
                    }
                    origin = e.Location;
                    drag = true;
                    overlay.Capture=true;
                };
                overlay.MouseMove += (s, e) =>
                {
                    if (drag)
                    {
                        Rectangle old = box;
                        box = Selection(overlay.ClientRectangle, origin, e.Location);
                        if (old == box) return;
                        label=box.Width+" × "+box.Height;
                        var next=box.Width>0 && box.Height>0?SelectionLabel(overlay,box,Font,label):Rectangle.Empty;
                        InvalidateSelection(overlay,old,box,badge,next);
                        badge=next;
                    }
                };
                overlay.Paint += (s, e) =>
                {
                    Rectangle clip = e.ClipRectangle;
                    e.Graphics.CompositingMode=CompositingMode.SourceCopy;
                    e.Graphics.DrawImage(bmp, clip, clip, GraphicsUnit.Pixel);
                    e.Graphics.CompositingMode=CompositingMode.SourceOver;
                    var state = e.Graphics.Save();
                    e.Graphics.ExcludeClip(box);
                    using (var shade = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
                        e.Graphics.FillRectangle(shade, clip);
                    e.Graphics.Restore(state);
                    if (box.Width > 0 && box.Height > 0)
                    {
                        e.Graphics.DrawRectangle(Pens.White, Rectangle.Inflate(box,1,1));
                        using (var outline = new Pen(Accent,2)) e.Graphics.DrawRectangle(outline, box);
                        if(!badge.IsEmpty)
                        {
                            using(var shape=new GraphicsPath())
                            using(var brush=new SolidBrush(Surface))
                            {
                                shape.AddArc(badge.Left,badge.Top,badge.Height,badge.Height,90,180);
                                shape.AddArc(badge.Right-badge.Height,badge.Top,badge.Height,badge.Height,270,180);
                                shape.CloseFigure();
                                e.Graphics.SmoothingMode=SmoothingMode.AntiAlias;
                                e.Graphics.FillPath(brush,shape);
                            }
                            TextRenderer.DrawText(e.Graphics,label,Font,badge,Ink,TextFormatFlags.VerticalCenter|
                                TextFormatFlags.HorizontalCenter|TextFormatFlags.SingleLine);
                        }
                    }
                };
                overlay.MouseUp += (s, e) =>
                {
                    if (e.Button != MouseButtons.Left) return;
                    if (drag)
                        box = Selection(overlay.ClientRectangle, origin, e.Location);
                    bool valid=drag && box.Width>1 && box.Height>1;
                    drag=false;
                    overlay.Capture=false;
                    if (valid)
                        overlay.DialogResult = DialogResult.OK;
                    else
                        overlay.Close();
                };
                if (overlay.ShowDialog() == DialogResult.OK)
                    selection=bmp.Clone(box, bmp.PixelFormat);
            }
            if (selection!=null) Edit(selection);
        }
        finally
        {
            busy = false;
        }
    }
}
