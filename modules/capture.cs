using System;
using System.Drawing;
using System.Drawing.Imaging;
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
        Hotkey(Keys.F, delegate { Take(SystemInformation.VirtualScreen); });
        Hotkey(Keys.M, delegate { Take(Screen.FromPoint(Cursor.Position).Bounds); });
        Hotkey(Keys.W, delegate {
            RECT r;
            var target = GetForegroundWindow();
            if (DwmGetWindowAttribute(target, 9, out r, Marshal.SizeOf(typeof(RECT))) == 0 ||
                GetWindowRect(target, out r))
                Take(Rectangle.Intersect(SystemInformation.VirtualScreen, Rectangle.FromLTRB(r.l, r.t, r.r, r.b)));
        });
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
            using (var bmp = new Bitmap(screen.Width, screen.Height, PixelFormat.Format32bppPArgb)) using (
                var overlay = new Overlay { Text = "sTools", FormBorderStyle = FormBorderStyle.None,
                                         StartPosition = FormStartPosition.Manual, Bounds = screen, TopMost = true,
                                         Cursor = Cursors.Cross, KeyPreview = true })
            {
                using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
                Point origin = Point.Empty;
                Rectangle box = Rectangle.Empty;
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
                };
                overlay.MouseMove += (s, e) =>
                {
                    if (drag)
                    {
                        Rectangle old = box;
                        box = Selection(overlay.ClientRectangle, origin, e.Location);
                        if (old == box) return;
                        var dirty = old.IsEmpty ? box : Rectangle.Union(old,box);
                        dirty.Inflate(140, Font.Height+6);
                        overlay.Invalidate(dirty);
                    }
                };
                overlay.Paint += (s, e) =>
                {
                    Rectangle clip = e.ClipRectangle;
                    e.Graphics.DrawImage(bmp, clip, clip, GraphicsUnit.Pixel);
                    var state = e.Graphics.Save();
                    e.Graphics.ExcludeClip(box);
                    using (var shade = new SolidBrush(Color.FromArgb(120, 0, 0, 0)))
                        e.Graphics.FillRectangle(shade, clip);
                    e.Graphics.Restore(state);
                    if (box.Width > 0 && box.Height > 0)
                    {
                        e.Graphics.DrawRectangle(Pens.White, Rectangle.Inflate(box,1,1));
                        using (var outline = new Pen(Color.OrangeRed,2)) e.Graphics.DrawRectangle(outline, box);
                        string label = box.Width + " × " + box.Height;
                        var size = TextRenderer.MeasureText(label, Font);
                        var display = overlay.RectangleToClient(Screen.FromPoint(Cursor.Position).Bounds);
                        int left = Math.Max(display.Left, Math.Min(display.Right - size.Width, box.Left));
                        int top = Math.Max(display.Top, Math.Min(display.Bottom - size.Height, box.Top - size.Height));
                        TextRenderer.DrawText(e.Graphics, label, Font, new Point(left, top), Color.White, Color.Black);
                    }
                };
                overlay.MouseUp += (s, e) =>
                {
                    if (e.Button != MouseButtons.Left) return;
                    if (drag)
                        box = Selection(overlay.ClientRectangle, origin, e.Location);
                    if (drag && box.Width > 1 && box.Height > 1)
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
