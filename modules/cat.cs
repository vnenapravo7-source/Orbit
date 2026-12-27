using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Windows.Media.Imaging;
using System.Linq;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Media = System.Windows.Media;
using M = System.Windows.Media.Media3D;
using Map = System.Collections.Generic.Dictionary<string, object>;

using System.Net;
using System.Security.Cryptography;

static class Wardrobe
{
    const string Source = "https://raw.githubusercontent.com/vnenapravo7-source/KuroCat-Sphynx/89b8c90214f2c61d3208877310bbc0e935cc584f/outputs/";
    internal sealed class Pack
    {
        public readonly string Name, Title, Hash;
        public readonly int Size;
        public readonly bool Model;
        public string Local { get { return "sphynx-" + Hash.Substring(0,16).ToUpperInvariant() + ".json"; } }
        public Pack(string name, string title, int size, string hash, bool model)
        { Name = name; Title = title; Size = size; Hash = hash; Model = model; }
        public bool Valid(byte[] bytes)
        {
            if (bytes.Length != Size) return false;
            using (var sha = SHA256.Create())
                return String.Equals(BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", ""), Hash, StringComparison.OrdinalIgnoreCase);
        }
    }
    public static readonly Pack[] Packs = {
        new Pack("Sphynx-Portrait.json", "Портрет", 4233086, "a5d98453a8d8063f39930f394695c934de5c984376ca09e173474b5b18948b7f", true),
        new Pack("Backup/Sphynx-Backup.json", "Рисунок", 336811, "1a09f0859abb942726255f4419751432fd23641bf8ade00210adc218e56c4398", false),
        new Pack("Sphynx-Upright.json", "Сидя", 4287582, "2cb67e65c43952f3a4c90251bad6030ebb6a4b4da17e0c4885dac17a36a0ce28", true)
    };
    public static void Download(string root, Pack pack)
    {
        string path = Path.Combine(root, pack.Local);
        if (File.Exists(path) && new FileInfo(path).Length == pack.Size && pack.Valid(File.ReadAllBytes(path))) return;
        var request = (HttpWebRequest)WebRequest.Create(Source + pack.Name);
        request.AllowAutoRedirect = false;
        request.ReadWriteTimeout = request.Timeout = 15000;
        byte[] bytes = new byte[pack.Size];
        using (var response = (HttpWebResponse)request.GetResponse())
        using (var stream = response.GetResponseStream())
        {
            if (response.StatusCode != HttpStatusCode.OK) throw new IOException("Сервер не предоставил пресет.");
            for (int offset = 0; offset < bytes.Length;)
            {
                int n = stream.Read(bytes, offset, bytes.Length - offset);
                if (n <= 0) throw new EndOfStreamException();
                offset += n;
            }
            if (stream.ReadByte() != -1 || !pack.Valid(bytes)) throw new InvalidDataException("Содержимое пресета не совпадает с SHA-256.");
        }
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using (var f = File.Open(temp, FileMode.CreateNew, FileAccess.Write)) f.Write(bytes, 0, bytes.Length);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    internal static int Walk(int x, int lo, int hi, int step, ref int direction)
    {
        if (hi <= lo) return lo;
        int target = x + direction * step;
        if (target >= hi) { direction = -1; return hi; }
        if (target <= lo) { direction = 1; return lo; }
        return target;
    }
#if CAT_TEST
    static void Main(string[] args)
    {
        int direction = 1;
        if (Walk(99, -10, 100, 4, ref direction) != 100 || direction != -1 ||
            Walk(-9, -10, 100, 6, ref direction) != -10 || direction != 1) throw new Exception("Walking bounds");
        if (Packs.Sum(p => p.Model ? 2 : 1) != 5) throw new Exception("Missing variants");
        if (args.Length != 0)
        {
            var pack = Packs[Int32.Parse(args[0])];
            using (var data = new MemoryStream())
            {
                Console.OpenStandardInput().CopyTo(data);
                byte[] bytes = data.ToArray();
                if (!pack.Valid(bytes)) throw new Exception("Hash mismatch");
                bytes[0] ^= 1;
                if (pack.Valid(bytes)) throw new Exception("Modified model accepted");
            }
        }
        Console.WriteLine("Sphynx pack and bounds OK");
    }
#endif
}

class Tool : Orbit
{
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int index, int value);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
    public class Options
    {
        public int X, Y, Width = 310, Alpha = 100, Motion;
        public bool Through, Keyboard = true, Model, Paused;
        public string Preset = "sphynx.json";
    }
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 12000000, RecursionLimit = 32 };
    readonly string config = Path.Combine(Root, "sphynx-settings.json");
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    Options options;
    Map sprite;
    Model model;
    byte[] original;
    Dictionary<string, Bitmap> layers = new Dictionary<string, Bitmap>();
    Point origin;
    int tick, bodyHeight, language;
    bool blink, left, right, mouse, loading, dragging;
    int direction = 1;
    bool KeyboardVisible { get { return options.Keyboard && original != null && options.Motion == 0; } }
    volatile bool stopping;
    string active = "";
    double breath;
    DateTime check;
    static readonly string[] keys = { "QWERTYUIOP", "ASDFGHJKL", "ZXCVBNM" };
    protected override void StartModule()
    {
        Text = "Сфинкс";
        TopMost = true;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = TransparencyKey = Color.Magenta;
        StartPosition = FormStartPosition.Manual;
        var area = Screen.PrimaryScreen.WorkingArea;
        options = new Options { X = area.Right - 340, Y = area.Bottom - 460 };
        try
        {
            if (File.Exists(config))
            {
                var saved = json.Deserialize<Options>(File.ReadAllText(config));
                if (saved != null && !String.IsNullOrEmpty(saved.Preset) &&
                    Path.GetFileName(saved.Preset) == saved.Preset && saved.Preset.StartsWith("sphynx") &&
                    saved.Preset.EndsWith(".json")) options = saved;
            }

        }
        catch (Exception ex) { Warn(ex.Message); }
        Location = new Point(options.X, options.Y);
        Apply();
        MouseDown += (s, e) => { if (e.Button == MouseButtons.Left) { origin = e.Location; dragging = true; } };
        MouseMove += (s, e) => {
            if (e.Button == MouseButtons.Left) Location = new Point(Left + e.X - origin.X, Top + e.Y - origin.Y);
        };
        MouseCaptureChanged += delegate { if (!Capture) dragging = false; };
        MouseUp += (s,e) => {
            dragging = false;
            if (e.Button == MouseButtons.Right) Open();
            else { Clamp(); Save(); }
        };
        MouseDoubleClick += (s,e) => { if (e.Button == MouseButtons.Left) Import(); };
        MouseWheel += (s, e) => { options.Width += Math.Sign(e.Delta) * 25; Apply(); Save(); };
        Every(65, Tick);
        Show();
        string path = Path.Combine(Root, options.Preset);
        if (File.Exists(path)) BeginInvoke((Action)delegate { LoadSkin(path, options.Model, false); });
    }
    void Save()
    {
        options.X = Left;
        options.Y = Top;
        File.WriteAllText(config, json.Serialize(options));
    }
    void Clamp()
    {
        var r = Screen.FromRectangle(Bounds).WorkingArea;
        Location = new Point(Math.Max(r.Left, Math.Min(r.Right - Width, Left)),
                             Math.Max(r.Top, Math.Min(r.Bottom - Height, Top)));
    }
    void Apply()
    {
        options.Alpha = Math.Min(100, Math.Max(30, options.Alpha));
        Opacity = options.Alpha / 100.0;
        int style = GetWindowLong(Handle, -20);
        SetWindowLong(Handle, -20, options.Through ? style | 0x80020 : style & ~0x20);
        var r = Screen.FromRectangle(Bounds).WorkingArea;
        double ratio = sprite == null ? .65 : Num(sprite,"canvasHeight", 800) / Num(sprite,"canvasWidth", 1000);
        if (options.Model && model != null) ratio = model.Aspect;
        options.Motion = Math.Max(0, Math.Min(2, options.Motion));
        double keyboard = KeyboardVisible ? .32 : 0;
        options.Width = Math.Max(160, Math.Min(Math.Min(r.Width, (int)(r.Height / (ratio + keyboard))),
                                              Math.Min(800, options.Width)));
        bodyHeight = (int)(options.Width * ratio);
        ClientSize = new Size(options.Width, bodyHeight + (int)(options.Width * keyboard));
        Clamp();
        Invalidate();
    }
    void Add(string name, Action change)
    {
        menu.Items.Add(name, null, delegate {
            try { change(); Apply(); Save(); }
            catch (Exception e) { Warn(e.Message); }
        });
    }
    protected override void Open()
    {
        if (!Visible) Show();
        foreach (var old in menu.Items.Cast<ToolStripItem>().ToArray()) old.Dispose();
        if (loading) { menu.Items.Add("Загрузка…").Enabled = false; menu.Show(Cursor.Position); return; }
        Add("Загрузить 5 вариантов · 8,5 МБ", Install);
        foreach (var pack in Wardrobe.Packs)
        {
            string local = Path.Combine(Root, pack.Local);
            if (!File.Exists(local)) continue;
            Add(pack.Title + " · 2D", delegate { LoadSkin(local, false, false); });
            if (pack.Model) Add(pack.Title + " · 3D", delegate { LoadSkin(local, true, false); });
        }
        Add("Импорт JSON…", Import);
        if (original != null) Add("Экспорт копии…", Export);
        foreach (var path in Directory.GetFiles(Root, "sphynx-*.json").Where(f => f != config && !Wardrobe.Packs.Any(p => p.Local == Path.GetFileName(f))).Take(12))
            Add(Path.GetFileNameWithoutExtension(path).Substring(7), delegate {
                LoadSkin(path, false, false);
            });
        if (model != null && layers.Count > 0) Add(options.Model ? "Режим 2D" : "Режим 3D", delegate { options.Model = !options.Model; });
        var modes = new ToolStripMenuItem("Занятие");
        string[] labels = { "Печать", "Прогулка", "Вязание" };
        for (int i = 0; i < labels.Length; ++i)
        {
            int mode = i;
            var item = new ToolStripMenuItem(labels[i]) { Checked = options.Motion == i };
            item.Click += delegate {
                try { options.Motion = mode; options.Paused = false; tick = 0; Apply(); Save(); }
                catch (Exception e) { Warn(e.Message); }
            };
            modes.DropDownItems.Add(item);
        }
        menu.Items.Add(modes);
        Add(options.Paused ? "Продолжить" : "Пауза", delegate { options.Paused = !options.Paused; });
        if (options.Motion == 0) Add(options.Keyboard ? "Скрыть клавиатуру" : "Показать клавиатуру", delegate { options.Keyboard = !options.Keyboard; });
        Add(options.Through ? "Принимать клики" : "Пропускать клики", delegate { options.Through = !options.Through; });
        Add("Крупнее", delegate { options.Width += 40; });
        Add("Мельче", delegate { options.Width -= 40; });
        foreach (int opacity in new[] { 50, 75, 100 }) Add("Непрозрачность " + opacity + "%", delegate { options.Alpha = opacity; });
        Add("Скрыть", Hide);
        menu.Show(Cursor.Position);
    }
    async void Install()
    {
        if (loading || stopping) return;
        loading = true;
        Invalidate();
        try
        {
            foreach (var pack in Wardrobe.Packs)
            {
                if (stopping) return;
                await Task.Run(() => Wardrobe.Download(Root, pack));
            }
        }
        catch (Exception e)
        {
            if (!stopping) Warn("Не удалось получить пресеты с GitHub. Доступен импорт JSON. " + e.Message);
            return;
        }
        finally { loading = false; if (!stopping) Invalidate(); }
        if (!stopping) LoadSkin(Path.Combine(Root, Wardrobe.Packs[0].Local), false, false);
    }
    void Import()
    {
        try
        {
            using (var picker = new OpenFileDialog { Title = "Пресет KuroCat Sphynx", Filter = "KuroCat|*.json" })
            {
                if (picker.ShowDialog() != DialogResult.OK) return;
                LoadSkin(picker.FileName, false, true);
            }
        }
        catch (Exception e) { Warn(e.Message); }
    }
    void Export()
    {
        using (var picker = new SaveFileDialog { Filter = "KuroCat|*.json", FileName = "Sphynx-copy.json" })
            if (picker.ShowDialog() == DialogResult.OK)
                using (var stream = File.Open(picker.FileName, FileMode.CreateNew, FileAccess.Write))
                    stream.Write(original, 0, original.Length);
    }
    static double Num(Map data, string key, double fallback)
    {
        double n = data.ContainsKey(key) ? Convert.ToDouble(data[key]) : fallback;
        if (Double.IsNaN(n) || Double.IsInfinity(n)) throw new InvalidDataException();
        return n;
    }
    static byte[] Inline(string uri)
    {
        int comma = uri.IndexOf(',');
        if (comma < 0 || !uri.StartsWith("data:") || !uri.Substring(0, comma).EndsWith(";base64"))
            throw new InvalidDataException("Допустимы только встроенные данные.");
        return Convert.FromBase64String(uri.Substring(comma + 1));
    }
    static Bitmap Pixels(BitmapSource frame)
    {
        if (frame.Format != Media.PixelFormats.Pbgra32)
            frame = new FormatConvertedBitmap(frame, Media.PixelFormats.Pbgra32, null, 0);
        var bitmap = new Bitmap(frame.PixelWidth, frame.PixelHeight, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), System.Drawing.Imaging.ImageLockMode.WriteOnly, bitmap.PixelFormat);
        try { frame.CopyPixels(System.Windows.Int32Rect.Empty, data.Scan0, data.Stride * bitmap.Height, data.Stride); }
        finally { bitmap.UnlockBits(data); }
        return bitmap;
    }
    static Bitmap DecodeLayer(string uri)
    {
        byte[] bytes = Inline(uri);
        try
        {
            using (var stream = new MemoryStream(bytes))
            {
                var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
                var frame = decoder.Frames[0];
                if (frame.PixelWidth > 2048 || frame.PixelHeight > 2048) throw new IOException("Слишком большой слой");
                return Pixels(frame);
            }
        }
        catch (NotSupportedException)
        {
            if (!uri.StartsWith("data:image/webp;", StringComparison.OrdinalIgnoreCase)) throw;
            return DecodeWebP(bytes);
        }
    }
    async void LoadSkin(string path, bool preferModel, bool import)
    {
        if (loading || stopping) return;
        loading = true;
        Invalidate();
        try
        {
            await ReadSkin(path, preferModel);
            if (stopping || IsDisposed) return;
            if (import)
            {
                string name;
                using (var hash = System.Security.Cryptography.SHA256.Create())
                    name = "sphynx-" + BitConverter.ToString(hash.ComputeHash(original), 0, 8).Replace("-", "") + ".json";
                string target = Path.Combine(Root, name);
                if (!File.Exists(target))
                    using (var stream = File.Open(target, FileMode.CreateNew, FileAccess.Write))
                        stream.Write(original, 0, original.Length);
                options.Preset = name;
            }
            else options.Preset = Path.GetFileName(path);
            Apply();
            Save();
        }
        catch (Exception ex) { if (!stopping && !IsDisposed) Warn(ex.Message); }
        finally
        {
            loading = false;
            if (!stopping && !IsDisposed) Invalidate();
        }
    }
    async Task ReadSkin(string path, bool preferModel)
    {
        var package = await Task.Run(() => {
            if (new FileInfo(path).Length > 12000000) throw new IOException("Пресет больше 12 МБ");
            var bytes = File.ReadAllBytes(path);
            var parser = new JavaScriptSerializer { MaxJsonLength = 12000000, RecursionLimit = 32 };
            var parsed = (Map)parser.DeserializeObject(System.Text.Encoding.UTF8.GetString(bytes).TrimStart('\ufeff'));
            return new { bytes, parsed };
        });
        if (stopping || IsDisposed) return;
        var raw = package.bytes;
        var data = package.parsed;
        var nextSprite = (Map)data["sprite2d"];
        var source = (Map)nextSprite["layers"];
        double w = Num(nextSprite, "canvasWidth", 1000), h = Num(nextSprite, "canvasHeight", 800);
        if (w < 1 || h < 1 || w > 4096 || h > 4096 || h/w < .25 || h/w > 3 || source.Count > 18)
            throw new InvalidDataException("Проверьте размер холста и количество слоёв.");
        double amplitude = Math.Max(0, Math.Min(.05, Num(nextSprite, "breathAmp", 0)));
        Model nextModel = null;
        if (data.ContainsKey("glb3d"))
        {
            try { nextModel = new Model(Inline((string)((Map)data["glb3d"])["dataUrl"]), json); }
            catch (Exception ex) { Warn("3D недоступен. " + ex.Message); }
        }
        foreach (var pair in source)
        {
            var layer = (Map)pair.Value;
            if (Math.Abs(Num(layer, "pivotX", 0)) > 2 || Math.Abs(Num(layer, "pivotY", 0)) > 2 ||
                Math.Abs(Num(layer, "tapDeg", 0)) > 360) throw new InvalidDataException("Параметры слоя");
        }
        var next = new Dictionary<string, Bitmap>();
        try
        {
            await Task.Run(() => {
                long pixels = 0;
                foreach (var kv in source)
                {
                    if (stopping) throw new OperationCanceledException();
                    var frame = DecodeLayer((string)((Map)kv.Value)["dataUrl"]);
                    next.Add(kv.Key, frame);
                    pixels += (long)frame.Width * frame.Height;
                    if (frame.Width > 2048 || frame.Height > 2048 || pixels > 24000000)
                        throw new IOException("Слишком большие слои");
                }
                if (!next.ContainsKey("base")) throw new IOException("Нет слоя base");
            });
            if (stopping || IsDisposed) throw new OperationCanceledException();
        }
        catch (Exception ex)
        {
            foreach (var bmp in next.Values) bmp.Dispose();
            next.Clear();
            if (nextModel == null || stopping || IsDisposed) throw;
            Warn("2D недоступен. " + ex.Message);
        }
        foreach (var bitmap in layers.Values) bitmap.Dispose();
        if (model != null) model.Dispose();
        layers = next;
        sprite = nextSprite;
        model = nextModel;
        original = raw;
        options.Model = model != null && (layers.Count == 0 || preferModel);
        breath = amplitude;
    }
    void Tick()
    {
        if (!Visible || menu.Visible || options.Paused)
        {
            if (active.Length > 0 || left || right || mouse)
            {
                active = "";
                left = right = mouse = false;
                Invalidate();
            }
            return;
        }
        if (DateTime.UtcNow > check)
        {
            check = DateTime.UtcNow.AddSeconds(2);
            if (!Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(Bounds))) Apply();
        }
        if (original == null) return;
        tick = (tick + 1) % 1200;
        if (options.Motion != 0)
        {
            active = "";
            mouse = false;
            blink = tick % 75 < 3;
            int cycle = options.Motion == 1 ? 12 : 16;
            left = tick % cycle < cycle / 2 - 1;
            right = tick % cycle >= cycle / 2 && tick % cycle < cycle - 1;
            if (options.Motion == 1 && !dragging)
            {
                var area = Screen.FromRectangle(Bounds).WorkingArea;
                Left = Wardrobe.Walk(Left, area.Left, area.Right - Width, Math.Max(2, Width / 64), ref direction);
            }
            Invalidate();
            return;
        }
        if (tick % 8 == 0)
        {
            int value = (int)(GetKeyboardLayout(GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero)).ToInt64() & 1023);
            if (value != language) { language = value; Invalidate(); }
        }
        // Current physical key state only. No hooks, input history or typed strings.
        string pressed = "";
        foreach (string row in keys) foreach (char c in row) if (Down((Keys)c)) pressed += c;
        bool l = pressed.Any(c => "QWERTASDFGZXCVB".Contains(c)) || Down(Keys.Space) || Down(Keys.Tab) ||
            Down(Keys.LShiftKey) || Down(Keys.LControlKey) || Down(Keys.D1) || Down(Keys.D2) || Down(Keys.D3) || Down(Keys.D4) || Down(Keys.D5);
        bool r = pressed.Any(c => "YUIOPHJKLNM".Contains(c)) || Down(Keys.Enter) || Down(Keys.Back) ||
            Down(Keys.RShiftKey) || Down(Keys.RControlKey) || Down(Keys.D6) || Down(Keys.D7) || Down(Keys.D8) || Down(Keys.D9) || Down(Keys.D0);
        bool m = Down(Keys.LButton) || Down(Keys.RButton);
        bool closed = tick % 75 < 3;
        bool changed = pressed != active || l != left || r != right || m != mouse || blink != closed;
        active = pressed;
        left = l;
        right = r;
        mouse = m;
        blink = closed;
        if (changed || (!options.Model && breath > 0 && tick % 2 == 0)) Invalidate();
    }
    void Layer(Graphics g, string name, Rectangle rect, bool tapped)
    {
        Bitmap image;
        if (!layers.TryGetValue(name, out image)) return;
        var save = g.Save();
        if (tapped)
        {
            var data = (Map)((Map)sprite["layers"])[name];
            float x = Width * (float)Num(data, "pivotX", .5);
            float y = bodyHeight * (float)Num(data, "pivotY", .7);
            g.TranslateTransform(x,y);
            g.RotateTransform((float)Num(data, "tapDeg", 0));
            g.TranslateTransform(-x,-y);
        }
        g.DrawImage(image, rect);
        g.Restore(save);
    }
    void Knit(Graphics g)
    {
        var save = g.Save();
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TranslateTransform(Width * .5f, bodyHeight * .82f);
        float scale = Math.Min(Width, bodyHeight) / 300f;
        g.ScaleTransform(scale, scale);
        float phase = (float)Math.Sin(tick * Math.PI / 8);
        using (var wool = new Pen(Color.FromArgb(230, 104, 65), 4))
        using (var detail = new Pen(Color.FromArgb(255, 188, 143), 2))
        using (var stick = new Pen(Color.FromArgb(243, 206, 154), 4))
        using (var ball = new SolidBrush(wool.Color))
        {
            stick.StartCap = stick.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            g.DrawBezier(wool, 22, 8, 48, 34, 50, 0, 77, 18);
            g.FillEllipse(ball, 67, 8, 36, 36);
            for (int i = 0; i < 4; i++) g.DrawArc(detail, 68 + i * 4, 10, 19, 30, -85, 145);
            g.DrawLine(stick, -54, 18 + phase * 7, 18, -17 - phase * 3);
            g.DrawLine(stick, 54, 18 - phase * 7, -18, -17 + phase * 3);
            int rows = 3 + Math.Min(6, tick / 24);
            for (int y = 0; y < rows; y++)
            for (int x = -24; x < 24; x += 6)
            {
                float v = y * 4 + phase;
                g.DrawLine(wool, x, v, x + 6, v);
                g.DrawLine(detail, x, v, x + 3, v + 3);
            }
        }
        g.Restore(save);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        if (original == null)
        {
            e.Graphics.Clear(Surface);
            TextRenderer.DrawText(e.Graphics, loading ? "Загрузка…" : "Правый клик · 5 вариантов\nДвойной клик · импорт JSON", Font, ClientRectangle, Ink,
                                  TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
            return;
        }
        var pose = e.Graphics.Save();
        if (options.Motion == 1)
        {
            float lift = (float)Math.Abs(Math.Sin(tick * Math.PI / 6));
            e.Graphics.TranslateTransform(Width * .5f, bodyHeight * .96f - lift * bodyHeight * .018f);
            e.Graphics.RotateTransform((float)Math.Sin(tick * Math.PI / 6) * 2);
            e.Graphics.ScaleTransform(direction * .92f, .92f);
            e.Graphics.TranslateTransform(-Width * .5f, -bodyHeight);
        }
        if (options.Model && model != null)
            e.Graphics.DrawImage(model.Frame(blink, left || mouse, right), new Rectangle(0,0,Width,bodyHeight));
        else
        {
            int delta = (int)(bodyHeight * breath * (.5 + .5 * Math.Sin(tick * .1)));
            var rect = new Rectangle(0,delta,Width,bodyHeight - delta);
            Layer(e.Graphics, "tail", rect, false);
            Layer(e.Graphics, "base", rect, false);
            Layer(e.Graphics, blink ? "blink" : left && right ? "happy" : "eyes", rect, false);
            string paw = mouse && layers.ContainsKey("leftPawMouse") ? "leftPawMouse" :
                left && layers.ContainsKey("leftPawDown") ? "leftPawDown" : "leftPaw";
            Layer(e.Graphics, paw, rect, (left || mouse) && paw == "leftPaw");
            Layer(e.Graphics, right && layers.ContainsKey("rightPawDown") ? "rightPawDown" : "rightPaw",
                  rect, right && !layers.ContainsKey("rightPawDown"));
            Layer(e.Graphics, "overlay", rect, false);
        }
        e.Graphics.Restore(pose);
        if (options.Motion == 2) Knit(e.Graphics);
        if (!KeyboardVisible) return;
        int cell = Width / 11;
        using (var face = new Font("Segoe UI", Math.Max(8, cell * .52f), GraphicsUnit.Pixel))
        using (var pressed = new SolidBrush(Accent))
        using (var normal = new SolidBrush(Surface))
        for (int row = 0; row < keys.Length; row++)
        {
            string word = keys[row];
            for (int i = 0; i < word.Length; i++)
            {
                var box = new Rectangle((Width - word.Length * cell)/2 + i*cell, bodyHeight + row*cell, cell-2,cell-2);
                bool hit = active.Contains(word[i]);
                e.Graphics.FillRectangle(hit ? pressed : normal, box);
                TextRenderer.DrawText(e.Graphics, word[i].ToString(), face, box, hit ? Color.Black : Ink,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
            }
        }
        TextRenderer.DrawText(e.Graphics, language == 25 ? "RU" : language == 9 ? "EN" : "·", Font,
                              new Point(0, bodyHeight + cell*2), Ink, Surface);
    }
    protected override void StopModule()
    {
        stopping = true;
        try { Save(); } catch (IOException e) { System.Diagnostics.Trace.WriteLine(e.Message); }
        menu.Dispose();
        if (model != null) model.Dispose();
        foreach (var b in layers.Values) b.Dispose();
    }
    // KuroCat GLB 2.0 subset. Only embedded, tightly packed triangle meshes and JPEG textures.
    sealed class Model : IDisposable
    {
        readonly M.Model3DGroup group = new M.Model3DGroup();
        readonly M.Viewport3DVisual viewport = new M.Viewport3DVisual();
        readonly Dictionary<int, Bitmap> poses = new Dictionary<int, Bitmap>();
        readonly Dictionary<string, M.GeometryModel3D> parts = new Dictionary<string, M.GeometryModel3D>();
        readonly byte[] binary;
        readonly int offset;
        readonly Map data;
        readonly int width, height;
        public readonly double Aspect;
        static Map At(Map map, string name, int i) { return (Map)((object[])map[name])[i]; }
        static int Value(Map map, string name) { return Convert.ToInt32(map[name]); }
        int View(int index, int minimum)
        {
            var view = At(data, "bufferViews", index);
            int start = Value(view, "byteOffset"), length = Value(view, "byteLength");
            if (start < 0 || length < minimum || (long)offset + start + length > binary.Length)
                throw new InvalidDataException("Границы GLB");
            return offset + start;
        }
        int Access(int i, int bytes, int component, out int count)
        {
            var accessor = At(data, "accessors", i);
            count = Value(accessor, "count");
            if (Value(accessor, "componentType") != component || count < 1 || count > 180000)
                throw new InvalidDataException("Формат данных GLB");
            return View(Value(accessor, "bufferView"), count * bytes);
        }
        float Float(int pos)
        {
            float value = BitConverter.ToSingle(binary, pos);
            if (!(Math.Abs(value) <= 100)) throw new InvalidDataException("Координата GLB");
            return value;
        }
        public Model(byte[] bytes, JavaScriptSerializer json)
        {
            binary = bytes;
            if (bytes.Length < 32 || BitConverter.ToUInt32(bytes,0) != 0x46546c67 || BitConverter.ToUInt32(bytes,4) != 2)
                throw new InvalidDataException("Требуется GLB 2");
            int length = BitConverter.ToInt32(bytes,12);
            if (length <= 0 || length > 500000 || length + 28 > bytes.Length) throw new InvalidDataException();
            data = (Map)json.DeserializeObject(System.Text.Encoding.UTF8.GetString(bytes,20,length));
            offset = 28 + length;
            var materials = new M.Material[3];
            for (int i = 0; i < materials.Length; i++)
            {
                var info = At(data, "images", i);
                int view = Value(info, "bufferView");
                int size = Value(At(data, "bufferViews", view), "byteLength");
                using (var stream = new MemoryStream(bytes, View(view,1), size, false))
                {
                    var image = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
                    if (image.PixelWidth > 4096 || image.PixelHeight > 4096) throw new InvalidDataException();
                    var brush = new Media.ImageBrush(image) { ViewportUnits = Media.BrushMappingMode.Absolute,
                        Viewport = new System.Windows.Rect(0,0,1,1) };
                    materials[i] = new M.EmissiveMaterial(brush);
                    materials[i].Freeze();
                }
            }
            var nodes = (object[])data["nodes"];
            if (nodes.Length != 18) throw new InvalidDataException("Неизвестный скелет Sphynx");
            for (int i = 0; i < nodes.Length; i++)
            {
                var node = (Map)nodes[i];
                if (!node.ContainsKey("mesh")) continue;
                var primitive = At(At(data,"meshes",Value(node,"mesh")), "primitives", 0);
                var attr = (Map)primitive["attributes"];
                int count, uvCount, indices;
                int pos = Access(Value(attr,"POSITION"),12,5126,out count);
                int uv = Access(Value(attr,"TEXCOORD_0"),8,5126,out uvCount);
                int idx = Access(Value(primitive,"indices"),2,5123,out indices);
                if (uvCount != count || count > 25000 || indices % 3 != 0) throw new InvalidDataException();
                var mesh = new M.MeshGeometry3D();
                for (int j = 0; j < count; j++, pos += 12, uv += 8)
                {
                    mesh.Positions.Add(new M.Point3D(Float(pos),Float(pos+4),Float(pos+8)));
                    mesh.TextureCoordinates.Add(new System.Windows.Point(Float(uv),Float(uv+4)));
                }
                for (int j = 0; j < indices; j++, idx += 2)
                {
                    int n = BitConverter.ToUInt16(bytes,idx);
                    if (n >= count) throw new InvalidDataException();
                    mesh.TriangleIndices.Add(n);
                }
                mesh.Freeze();
                var material = materials[Value(primitive,"material")];
                var part = new M.GeometryModel3D(mesh,material) { BackMaterial = material };
                var transform = new M.Transform3DGroup();
                AddTransform(transform,node);
                if (i >= 3 && i <= 7) AddTransform(transform, (Map)nodes[2]);
                part.Transform = transform;
                parts.Add((string)node["name"],part);
                group.Children.Add(part);
            }
            if (!new[] { "ClosedLids", "LeftForeleg", "RightForeleg" }.All(parts.ContainsKey)) throw new InvalidDataException();
            var box = group.Bounds;
            double span = Math.Max(box.SizeX, .15) * 1.15;
            Aspect = Math.Max(.5,Math.Min(2.5,box.SizeY * 1.14 / span));
            height = 540;
            width = (int)(height / Aspect);
            viewport.Viewport = new System.Windows.Rect(0,0,width,height);
            viewport.Camera = new M.OrthographicCamera(new M.Point3D(box.X + box.SizeX*.5,box.Y + box.SizeY*.5,8),
                new M.Vector3D(0,0,-1),new M.Vector3D(0,1,0),span);
            viewport.Children.Add(new M.ModelVisual3D { Content = group });
        }
        static void AddTransform(M.Transform3DGroup t, Map node)
        {
            if (node.ContainsKey("rotation"))
            {
                var q = ((object[])node["rotation"]).Select(Convert.ToDouble).ToArray();
                t.Children.Add(new M.RotateTransform3D(new M.QuaternionRotation3D(new M.Quaternion(q[0],q[1],q[2],q[3]))));
            }
            if (node.ContainsKey("translation"))
            {
                var v = ((object[])node["translation"]).Select(Convert.ToDouble).ToArray();
                t.Children.Add(new M.TranslateTransform3D(v[0],v[1],v[2]));
            }
        }
        public Bitmap Frame(bool blink, bool left, bool right)
        {
            int state = (blink ? 1 : 0) | (left ? 2 : 0) | (right ? 4 : 0);
            Bitmap frame;
            if (poses.TryGetValue(state,out frame)) return frame;
            var lids = parts["ClosedLids"];
            group.Children.Remove(lids);
            if (blink) group.Children.Add(lids);
            parts["LeftForeleg"].Transform = new M.RotateTransform3D(
                new M.AxisAngleRotation3D(new M.Vector3D(1,0,0), left ? 8 : 0), 0,1,.1);
            parts["RightForeleg"].Transform = new M.RotateTransform3D(
                new M.AxisAngleRotation3D(new M.Vector3D(1,0,0), right ? 8 : 0), 0,1,.1);
            var target = new RenderTargetBitmap(width,height,96,96,Media.PixelFormats.Pbgra32);
            target.Render(viewport);
            frame = Pixels(target);
            poses.Add(state,frame);
            return frame;
        }
        public void Dispose() { foreach (var frame in poses.Values) frame.Dispose(); }
    }
}
