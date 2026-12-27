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
        public Overlay() { DoubleBuffered = true; SetStyle(ControlStyles.Opaque, true); }
    }
    struct RECT
    {
        public int l, t, r, b;
    }
    protected override void StartModule()
    {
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
        if (busy || saving || box.Width < 2 || box.Height < 2)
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
        try
        {
            var bounds=Screen.FromPoint(Cursor.Position).WorkingArea;
            int width = Math.Min(bounds.Width * 9 / 10, Math.Max(1040, image.Width + 48));
            int height = Math.Min(bounds.Height * 9 / 10, Math.Max(640, image.Height + 200));
            bounds = new Rectangle(bounds.Left+(bounds.Width-width)/2, bounds.Top+(bounds.Height-height)/2, width, height);
            using (image)
            using (var editor=new ShotEditor(image,bounds,Surface.GetBrightness()<.5))
            {
                if (editor.ShowDialog()!=DialogResult.OK) return;
                Save(editor.Result,editor.SaveFile);
            }
        }
        finally { busy=false; }
    }
    static void CopyResult(Bitmap image, byte[] png)
    {
        // The Windows clipboard also needs CF_BITMAP for apps that ignore PNG.
        var data=new DataObject();
        if (Environment.OSVersion.Platform==PlatformID.Win32NT)
            data.SetImage(image);
        else
            data.SetData("image/png",false,png);
        data.SetData("PNG",false,new MemoryStream(png,false));
        Clipboard.SetDataObject(data,true,5,50);
    }
    bool saving;
    static void WritePng(byte[] png, string path)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                stream.Write(png,0,png.Length);
            File.Move(temporary, path);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    async void Save(Bitmap image, bool saveFile)
    {
        saving = true;
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "sTools");
            string file = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + ".png");
            byte[] png = await Task.Run(() => {
                using (var stream = new MemoryStream())
                {
                    image.Save(stream, ImageFormat.Png);
                    var bytes = stream.ToArray();
                    if (saveFile)
                    {
                        Directory.CreateDirectory(dir);
                        WritePng(bytes, file);
                    }
                    return bytes;
                }
            });
            if (IsDisposed) return;
            try { CopyResult(image,png); }
            catch (ExternalException ex)
            {
                Warn((saveFile ? "PNG сохранён в " + file + ". " : "") + "Буфер недоступен. " + ex.Message);
            }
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
