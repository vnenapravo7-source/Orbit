using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using System.Runtime.InteropServices;
class Tool : Orbit
{
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr h, out RECT r);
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
            if (GetWindowRect(GetForegroundWindow(), out r))
                Take(Rectangle.Intersect(SystemInformation.VirtualScreen, Rectangle.FromLTRB(r.l, r.t, r.r, r.b)));
        });
    }
    protected override void Open()
    {
        RegionShot();
    }
    void Take(Rectangle box)
    {
        if (box.Width < 2 || box.Height < 2)
            return;
        using (var bmp = new Bitmap(box.Width, box.Height, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(box.Left, box.Top, 0, 0, box.Size);
            Save(bmp);
        }
    }
    void Save(Bitmap bmp)
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Orbit");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff") + ".png");
        using (var stream = File.Open(file, FileMode.CreateNew)) bmp.Save(stream, ImageFormat.Png);
        Clipboard.SetImage(bmp);
    }
    bool busy;
    void RegionShot()
    {
        if (busy)
            return;
        busy = true;
        try
        {
            var screen = SystemInformation.VirtualScreen;
            using (var bmp = new Bitmap(screen.Width, screen.Height, PixelFormat.Format24bppRgb)) using (
                var overlay = new Form { Text = "Orbit", FormBorderStyle = FormBorderStyle.None,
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
                        box = Rectangle.Intersect(overlay.ClientRectangle,
                                                  Rectangle.FromLTRB(Math.Min(origin.X, e.X), Math.Min(origin.Y, e.Y),
                                                                     Math.Max(origin.X, e.X), Math.Max(origin.Y, e.Y)));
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
                    }
                };
                overlay.MouseUp += (s, e) =>
                {
                    if (drag && box.Width > 1 && box.Height > 1)
                        overlay.DialogResult = DialogResult.OK;
                    else
                        overlay.Close();
                };
                if (overlay.ShowDialog() == DialogResult.OK)
                    using (var copy = bmp.Clone(box, bmp.PixelFormat)) Save(copy);
            }
        }
        finally
        {
            busy = false;
        }
    }
}
