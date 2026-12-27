using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.Linq;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Map = System.Collections.Generic.Dictionary<string, object>;

using System.Net;
using System.Security.Cryptography;

static class Wardrobe
{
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
        byte[] bytes = new byte[pack.Size];
        using (var stream = typeof(Wardrobe).Assembly.GetManifestResourceStream("sTools." + Path.GetFileName(pack.Name)))
        {
            if (stream == null) throw new IOException("В пакете отсутствует " + pack.Title);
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

partial class Tool : Orbit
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
        AutoScaleMode = AutoScaleMode.None;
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
            if (dragging && e.Button == MouseButtons.Left) Location = new Point(Left + e.X - origin.X, Top + e.Y - origin.Y);
        };
        MouseCaptureChanged += delegate { if (!Capture) dragging = false; };
        MouseUp += (s,e) => {
            dragging = false;
            if (e.Button == MouseButtons.Right) Open();
            else { Clamp(); Save(); }
        };
        MouseDoubleClick += (s,e) => { if (e.Button == MouseButtons.Left) Import(); };
        MouseWheel += (s, e) => { options.Width += Math.Sign(e.Delta) * 25; Apply(); Save(); };
        animation=Every(32,Tick);
        Show();
        string path = Path.Combine(Root, options.Preset);
        BeginInvoke((Action)delegate { Install(File.Exists(path) ? path : null); });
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

        int style = GetWindowLong(Handle, -20);
        SetWindowLong(Handle, -20, options.Through ? style | 0x80020 : (style | 0x80000) & ~0x20);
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
        Present();
    }
    async void Install(string previous)
    {
        if (loading || stopping) return;
        loading = true;
        Present();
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
            failed=true; if (!stopping) Warn("Не удалось открыть встроенные пресеты. Доступен импорт JSON. " + e.Message);
            return;
        }
        finally { loading = false; if (!stopping) Present(); }
        if (!stopping) LoadSkin(previous ?? Path.Combine(Root, Wardrobe.Packs[1].Local), previous != null && options.Model, false);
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
    static Bitmap DecodeLayer(string uri)
    {
        byte[] bytes = Inline(uri);
        if (uri.StartsWith("data:image/webp;", StringComparison.OrdinalIgnoreCase))
            return DecodeWebP(bytes);
        using (var stream = new MemoryStream(bytes))
        using (var image = Image.FromStream(stream, false, true))
        {
            if (image.Width > 2048 || image.Height > 2048) throw new IOException("Слишком большой слой");
            return new Bitmap(image);
        }
    }
    async void LoadSkin(string path, bool preferModel, bool import)
    {
        if (loading || stopping) return;
        loading = true;
        Present();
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
        catch (Exception ex) { if (!stopping && !IsDisposed) {failed=true;Console.Error.WriteLine(ex.ToString());Warn(ex.Message);} }
        finally
        {
            loading = false;
            if (!stopping && !IsDisposed) Present();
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
        if (preferModel && data.ContainsKey("glb3d"))
        {
            try {
                nextModel = await Task.Run(()=>new Model(Inline((string)((Map)data["glb3d"])["dataUrl"]),
                    new JavaScriptSerializer {MaxJsonLength=12000000,RecursionLimit=32},()=>stopping));
            }
            catch (Exception ex) {
                if (nextModel != null) nextModel.Dispose();
                nextModel = null;
                Console.Error.WriteLine("3D недоступен, включён 2D. " + ex.Message);
            }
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
                if(nextModel!=null)return;
                foreach (var kv in source)
                {
                    if (stopping) throw new OperationCanceledException();
                    var frame = DecodeLayer((string)((Map)kv.Value)["dataUrl"]);
                    next.Add(kv.Key, frame);
                    pixels += (long)frame.Width * frame.Height;
                    if (frame.Width > 2048 || frame.Height > 2048 || pixels > 24000000)
                        throw new IOException("Слишком большие слои");
                }
                if (nextModel==null && !next.ContainsKey("base")) throw new IOException("Нет слоя base");
            });
            if (stopping || IsDisposed) throw new OperationCanceledException();
        }
        catch (Exception ex)
        {
            foreach (var bmp in next.Values) bmp.Dispose();
            next.Clear();
            if (nextModel == null || stopping || IsDisposed) {if(nextModel!=null) nextModel.Dispose();throw;}
            Warn("2D недоступен. " + ex.Message);
        }
        foreach (var bitmap in layers.Values) bitmap.Dispose();
        if (model != null) model.Dispose();
        layers = next;
        ClearFrames();
        foreach(var spec in source.Values)((Map)spec).Remove("dataUrl");
        failed=false;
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
                Present();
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
            blink = tick % 152 < 5;
            int cycle = options.Motion == 1 ? 12 : 16;
            left = tick % cycle < cycle / 2 - 1;
            right = tick % cycle >= cycle / 2 && tick % cycle < cycle - 1;
            if (options.Motion == 1 && !dragging)
            {
                var area = Screen.FromRectangle(Bounds).WorkingArea;
                Left = Wardrobe.Walk(Left, area.Left, area.Right - Width, Math.Max(1, Width / 117), ref direction);
            }
            Present();
            return;
        }
        if (tick % 8 == 0)
        {
            int value = (int)(GetKeyboardLayout(GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero)).ToInt64() & 1023);
            if (value != language) { language = value; Present(); }
        }
        // Current physical key state only. No hooks, input history or typed strings.
        string pressed = "";
        foreach (string row in keys) foreach (char c in row) if (Down((Keys)c)) pressed += c;
        bool l = pressed.Any(c => "QWERTASDFGZXCVB".Contains(c)) || Down(Keys.Space) || Down(Keys.Tab) ||
            Down(Keys.LShiftKey) || Down(Keys.LControlKey) || Down(Keys.D1) || Down(Keys.D2) || Down(Keys.D3) || Down(Keys.D4) || Down(Keys.D5);
        bool r = pressed.Any(c => "YUIOPHJKLNM".Contains(c)) || Down(Keys.Enter) || Down(Keys.Back) ||
            Down(Keys.RShiftKey) || Down(Keys.RControlKey) || Down(Keys.D6) || Down(Keys.D7) || Down(Keys.D8) || Down(Keys.D9) || Down(Keys.D0);
        bool m = Down(Keys.LButton) || Down(Keys.RButton);
        bool closed = tick % 152 < 5;
        bool changed = pressed != active || l != left || r != right || m != mouse || blink != closed;
        active = pressed;
        left = l;
        right = r;
        mouse = m;
        blink = closed;
        if (changed || (breath>0 && LastBreath!=Breath)) Present();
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
    protected override void StopModule()
    {
        stopping = true;
        try { Save(); } catch (IOException e) { System.Diagnostics.Trace.WriteLine(e.Message); }
        if(animation!=null)animation.Dispose();
        if(layer!=null)layer.Dispose();
        ClearFrames();
        menu.Dispose();
        if (model != null) model.Dispose();
        foreach (var b in layers.Values) b.Dispose();
    }
}
