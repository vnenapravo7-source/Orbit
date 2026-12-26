using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Windows.Media.Imaging;
class Tool : Orbit
{
    readonly Dictionary<string, Bitmap> layers = new Dictionary<string, Bitmap>();
    Point origin;
    int ticks;
    protected override void StartModule()
    {
        Text = "Сфинкс";
        TopMost = true;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = TransparencyKey = Color.Magenta;
        Size = new Size(310, 248);
        StartPosition = FormStartPosition.Manual;
        var r = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(r.Right - 340, r.Bottom - 260);
        MouseDown += (s, e) => origin = e.Location;
        MouseMove += (s, e) =>
        {
            if (e.Button == MouseButtons.Left)
                Location = new Point(Left + e.X - origin.X, Top + e.Y - origin.Y);
        };
        MouseDoubleClick += delegate
        {
            Open();
        };
        MouseWheel += (s, e) =>
        {
            int w = Math.Max(120, Math.Min(800, Width + Math.Sign(e.Delta) * 25));
            Size = new Size(w, w * 4 / 5);
        };
        Every(65, delegate {
            ticks = (ticks + 1) % 75;
            Invalidate();
        });
        string file = Path.Combine(Root, "sphynx.json");
        if (File.Exists(file))
            LoadSkin(file);
        Show();
    }
    protected override void Open()
    {
        using (var picker =
                   new OpenFileDialog { Title = "Выберите пресет KuroCat Sphynx 2D", Filter = "KuroCat|*.json" })
        {
            if (picker.ShowDialog() != DialogResult.OK)
                return;
            LoadSkin(picker.FileName);
            string file = Path.Combine(Root, "sphynx.json");
            if (!string.Equals(file, picker.FileName, StringComparison.OrdinalIgnoreCase))
                File.Copy(picker.FileName, file, true);
        }
    }
    void LoadSkin(string path)
    {
        if (new FileInfo(path).Length > 12000000)
            throw new IOException("Пресет слишком большой");
        var json = new JavaScriptSerializer { MaxJsonLength = 12000000 };
        dynamic data = json.DeserializeObject(File.ReadAllText(path));
        Dictionary<string, object> source = data["sprite2d"]["layers"];
        var next = new Dictionary<string, Bitmap>();
        try
        {
            foreach (var kv in source)
            {
                if (next.Count >= 18)
                    break;
                string uri = (string)((Dictionary<string, object>)kv.Value)["dataUrl"];
                using (var stream = new MemoryStream(Convert.FromBase64String(uri.Substring(uri.IndexOf(',') + 1))))
                {
                    var d = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    var frame = d.Frames[0];
                    if (frame.PixelWidth > 2048 || frame.PixelHeight > 2048)
                        throw new IOException("Слой слишком большой");
                    var png = new PngBitmapEncoder();
                    png.Frames.Add(frame);
                    using (var bytes = new MemoryStream())
                    {
                        png.Save(bytes);
                        bytes.Position = 0;
                        using (var image = Image.FromStream(bytes)) next.Add(kv.Key, new Bitmap(image));
                    }
                }
            }
            if (!next.ContainsKey("base"))
                throw new IOException("Нет слоя base");
        }
        catch
        {
            foreach (var bmp in next.Values)
                bmp.Dispose();
            throw;
        }
        StopModule();
        layers.Clear();
        foreach (var kv in next)
            layers.Add(kv.Key, kv.Value);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (layers.Count == 0)
        {
            e.Graphics.FillRectangle(Brushes.Black, 0, 85, Width, 60);
            e.Graphics.DrawString("Двойной клик · импорт сфинкса", Font, Brushes.White, 8, 100);
            return;
        }
        bool l = Down(Keys.A) || Down(Keys.W) || Down(Keys.D) || Down(Keys.S) || Down(Keys.Space);
        bool r = Down(Keys.J) || Down(Keys.K) || Down(Keys.L) || Down(Keys.Enter);
        foreach (string id in new[] { "base", ticks < 3 ? "blink" : "eyes",
                                      Down(Keys.LButton) ? "leftPawMouse"
                                      : l                ? "leftPawDown"
                                                         : "leftPaw",
                                      r ? "rightPawDown" : "rightPaw", "overlay" })
        {
            Bitmap bmp;
            if (layers.TryGetValue(id, out bmp))
                e.Graphics.DrawImage(bmp, ClientRectangle);
        }
    }
    protected override void StopModule()
    {
        foreach (var b in layers.Values)
            b.Dispose();
    }
}
