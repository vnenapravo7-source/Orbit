using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using System.Threading.Tasks;
class Tool : Orbit
{
    bool held, working, pressed, dragPopup;
    Point start;
    protected override bool ShowWithoutActivation
    {
        get {
            return true;
        }
    }
    protected override void StartModule()
    {
        Text = "Orbit · Перетащите на формат";
        TopMost = true;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(320, 92);
        KeyPreview = true;
        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Escape)
                Hide();
        };
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(6) };
        Controls.Add(panel);
        foreach (var ext in new[] { "PNG", "JPG", "BMP", "GIF" })
        {
            var b = new Label { Text = ext, TextAlign = ContentAlignment.MiddleCenter, Width = 70, Height = 68,
                                AllowDrop = true };
            b.DragEnter += (s, e) =>
            {
                if (!working && e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    b.BackColor = Accent;
                    e.Effect = DragDropEffects.Copy;
                }
            };
            b.DragLeave += delegate
            {
                b.BackColor = Surface;
            };
            b.DragDrop += async (s, e) =>
            {
                if (working)
                    return;
                working = true;
                Hide();
                b.BackColor = Surface;
                try
                {
                    var paths = (string[])e.Data.GetData(DataFormats.FileDrop);
                    await Task.Run(() => ConvertFiles(paths, ext));
                }
                catch (Exception ex)
                {
                    Warn(ex.Message);
                }
                finally
                {
                    working = false;
                }
            };
            panel.Controls.Add(b);
        }
        Hotkey(Keys.C, Open);
        Every(65, delegate {
            bool down = Down(Keys.LButton);
            if (down && !pressed)
                start = Cursor.Position;
            pressed = down;
            bool now = down && Down(Keys.ControlKey) &&
                       (Math.Abs(start.X - Cursor.Position.X) > 6 || Math.Abs(start.Y - Cursor.Position.Y) > 6);
            if (!down && dragPopup)
            {
                dragPopup = false;
                if (!working)
                    Hide();
            }
            if (!held && now && !working)
            {
                Open();
                dragPopup = true;
            }
            held = now;
        });
    }
    protected override void Open()
    {
        Rectangle r = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(Math.Max(r.Left, Math.Min(r.Right - Width, Cursor.Position.X - Width / 2)),
                             Math.Max(r.Top, Math.Min(r.Bottom - Height, Cursor.Position.Y + 28)));
        Show();
    }
    static void ConvertFiles(string[] paths, string ext)
    {
        foreach (var path in paths)
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 48 * 1024 * 1024 ||
                !new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff" }.Contains(
                    info.Extension.ToLowerInvariant()))
                throw new IOException("Нужны локальные изображения до 48 МБ");
            var format = ext == "PNG"   ? ImageFormat.Png
                         : ext == "JPG" ? ImageFormat.Jpeg
                         : ext == "BMP" ? ImageFormat.Bmp
                                        : ImageFormat.Gif;
            string output = Path.ChangeExtension(path, "orbit." + ext.ToLowerInvariant());
            using (var img = Image.FromFile(path))
            {
                if ((long)img.Width * img.Height > 32000000)
                    throw new IOException("Слишком большое разрешение");
                using (var buffer = new MemoryStream())
                {
                    img.Save(buffer, format);
                    using (var f = File.Open(output, FileMode.CreateNew, FileAccess.Write)) buffer.WriteTo(f);
                }
            }
        }
    }
}
