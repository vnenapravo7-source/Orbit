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
        Text = "sTools · Перетащите на формат";
        TopMost = true;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(354, 150);
        KeyPreview = true;
        KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Escape)
                Hide();
        };
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(6) };
        Controls.Add(panel);
        foreach (var ext in new[] { "PNG", "JPG", "BMP", "GIF", "TIFF", "ICO" })
        {
            var b = new Label { Text = ext, TextAlign = ContentAlignment.MiddleCenter, Width = 108, Height = 62, Cursor = Cursors.Hand,
                                AllowDrop = true };
            b.DragEnter += (s, e) =>
            {
                if (!working && (e.AllowedEffect & DragDropEffects.Copy) != 0 && e.Data.GetDataPresent(DataFormats.FileDrop))
                {
                    b.BackColor = Accent;
                    e.Effect = DragDropEffects.Copy;
                }
            };
            b.DragLeave += delegate
            {
                b.BackColor = Surface;
            };
            b.DragDrop += (s, e) =>
            {
                b.BackColor = Surface;
                if (!working && (e.AllowedEffect & DragDropEffects.Copy) != 0)
                {
                    e.Effect = DragDropEffects.Copy;
                    ConvertBatch(e.Data.GetData(DataFormats.FileDrop) as string[], ext);
                }
            };
            b.Click += delegate {
                if (working) return;
                using (var picker = new OpenFileDialog {
                    Title = "Преобразовать в " + ext, Multiselect = true,
                    Filter = "Изображения|*.png;*.jpg;*.jpeg;*.gif;*.bmp;*.tif;*.tiff;*.ico" })
                {
                    if (picker.ShowDialog(this) == DialogResult.OK) ConvertBatch(picker.FileNames, ext);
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
    async void ConvertBatch(string[] paths, string ext)
    {
        if (paths == null || paths.Length == 0) return;
        working = true;
        Hide();
        try
        {
            await Task.Run(() => ConvertFiles(paths, ext));
            Warn("Готово файлов: " + paths.Length + ". Копии .orbit." + ext.ToLowerInvariant() +
                 " сохранены рядом с оригиналами.");
        }
        catch (Exception ex) { Warn(ex.Message); }
        finally { working = false; }
    }
    protected override void Open()
    {
        Rectangle r = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(Math.Max(r.Left, Math.Min(r.Right - Width, Cursor.Position.X - Width / 2)),
                             Math.Max(r.Top, Math.Min(r.Bottom - Height, Cursor.Position.Y + 28)));
        Show();
        if (!Down(Keys.LButton)) Activate();
    }
    static void ConvertFiles(string[] paths, string ext)
    {
        foreach (var path in paths)
        {
            var info = new FileInfo(path);
            if (info.FullName.StartsWith(@"\\") || new DriveInfo(info.FullName.Substring(0, 3)).DriveType == DriveType.Network ||
                !info.Exists || info.Length > 48 * 1024 * 1024 ||
                !new[] { ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".tif", ".tiff", ".ico" }.Contains(
                    info.Extension.ToLowerInvariant()))
                throw new IOException("Нужны локальные изображения до 48 МБ");
            var format = ext == "PNG"   ? ImageFormat.Png
                         : ext == "JPG" ? ImageFormat.Jpeg
                         : ext == "TIFF" ? ImageFormat.Tiff
                         : ext == "BMP" ? ImageFormat.Bmp
                                        : ImageFormat.Gif;
            string output = Path.ChangeExtension(path, "orbit." + ext.ToLowerInvariant());
            using (var img = Image.FromFile(path))
            {
                if ((long)img.Width * img.Height > 32000000)
                    throw new IOException("Слишком большое разрешение");
                using (var buffer = new MemoryStream())
                {
                    if (ext == "ICO")
                    {
                        using (var square = new Bitmap(256, 256))
                        using (var graphics = Graphics.FromImage(square))
                        {
                            float factor = 256f / Math.Max(img.Width, img.Height);
                            float w = img.Width * factor, h = img.Height * factor;
                            graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                            graphics.DrawImage(img, (256 - w) / 2, (256 - h) / 2, w, h);
                            square.Save(buffer, ImageFormat.Png);
                        }
                    }
                    else if (ext == "JPG" || ext == "BMP")
                    {
                        using (var flat = new Bitmap(img.Width, img.Height, PixelFormat.Format24bppRgb))
                        using (var graphics = Graphics.FromImage(flat))
                        {
                            graphics.Clear(Color.White);
                            graphics.DrawImageUnscaled(img, 0, 0);
                            flat.Save(buffer, format);
                        }
                    }
                    else img.Save(buffer, format);
                    string temporary = Path.Combine(info.DirectoryName, Guid.NewGuid().ToString("N") + ".part");
                    try
                    {
                        using (var f = File.Open(temporary, FileMode.CreateNew, FileAccess.Write))
                        using (var writer = new BinaryWriter(f))
                        {
                            if (ext == "ICO")
                            {
                                // ICONDIR, one 256 × 256 PNG entry, 32 bits per pixel.
                                writer.Write(new byte[] { 0, 0, 1, 0, 1, 0, 0, 0, 0, 0, 1, 0, 32, 0 });
                                writer.Write((int)buffer.Length);
                                writer.Write(22);
                            }
                            buffer.WriteTo(f);
                        }
                        File.Move(temporary, output);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
            }
        }
    }
}
