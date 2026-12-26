using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Runtime.InteropServices;
class Tool : Orbit
{
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out RECT r, int size);
    sealed class Overlay : Form
    {
        public Overlay() { DoubleBuffered = true; }
    }
    struct RECT
    {
        public int l, t, r, b;
    }
    protected override void StartModule()
    {
        Hotkey(Keys.S, RegionShot);
        Hotkey(Keys.F, delegate { Take(SystemInformation.VirtualScreen); });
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
        if (busy || saving || box.Width < 2 || box.Height < 2)
            return;
        var bmp = new Bitmap(box.Width, box.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(box.Left, box.Top, 0, 0, box.Size);
        }
        catch { bmp.Dispose(); throw; }
        Save(bmp);
    }
    bool saving;
    static void WritePng(Bitmap image, string path)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                image.Save(stream, ImageFormat.Png);
            File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    async void Save(Bitmap image)
    {
        saving = true;
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Orbit");
            string file = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + ".png");
            await Task.Run(() => { Directory.CreateDirectory(dir); WritePng(image, file); });
            if (IsDisposed) return;
            try { Clipboard.SetImage(image); }
            catch (ExternalException ex) { Warn("PNG сохранён в " + file + ". Буфер недоступен. " + ex.Message); }
        }
        catch (Exception ex) { if (!IsDisposed) Warn(ex.Message); }
        finally { image.Dispose(); saving = false; }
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
        if (busy || saving)
            return;
        busy = true;
        try
        {
            var screen = SystemInformation.VirtualScreen;
            using (var bmp = new Bitmap(screen.Width, screen.Height, PixelFormat.Format24bppRgb)) using (
                var overlay = new Overlay { Text = "Orbit", FormBorderStyle = FormBorderStyle.None,
                                         StartPosition = FormStartPosition.Manual, Bounds = screen, TopMost = true,
                                         Cursor = Cursors.Cross, BackgroundImage = bmp,
                                         BackgroundImageLayout = ImageLayout.None, KeyPreview = true })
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
                        box = Selection(overlay.ClientRectangle, origin, e.Location);
                        overlay.Invalidate();
                    }
                };
                overlay.Paint += (s, e) =>
                {
                    using (var shade = new SolidBrush(Color.FromArgb(95, 0, 0, 0)))
                        e.Graphics.FillRectangle(shade, overlay.ClientRectangle);
                    if (!box.IsEmpty)
                    {
                        e.Graphics.DrawImage(bmp, box, box, GraphicsUnit.Pixel);
                        e.Graphics.DrawRectangle(Pens.OrangeRed, box);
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
                    Save(bmp.Clone(box, bmp.PixelFormat));
            }
        }
        finally
        {
            busy = false;
        }
    }
}
