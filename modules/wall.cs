using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using Microsoft.Win32;

class Tool : Orbit
{
    delegate bool EnumProc(IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc fn, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll")] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr prev, string cls, string title);
    [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr child);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr window, ref Point point);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr w, uint msg, IntPtr a, IntPtr b,
        uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    struct RECT { public int l, t, r, b; }
    static readonly string[] Modes = { "Волны", "Кольца", "Плазма", "Дождь", "Спираль", "Тоннель", "Орбиты", "Интерференция", "Соты", "Пульс", "Северное сияние", "Звёзды", "Ромб", "Шахматы", "Галактика", "Горы", "Песок", "Поток", "Муар", "Океан" };
    static readonly Color[] Colors = { Color.Coral, Color.Turquoise, Color.Goldenrod, Color.Plum, Color.LightGreen, Color.DeepSkyBlue, Color.WhiteSmoke, Color.LightPink };
    public sealed class Scene
    {
        public int Mode, Palette;
        public bool Disabled;
        public int Size = 16, Speed = 100, Fps = 10;
        public string FontName = "Consolas", Glyphs = "   .:-+*#@";
        public bool Battery = true;
        public void Validate()
        {
            if (Mode < 0 || Mode >= Modes.Length || Palette < 0 || Palette >= Colors.Length || Size < 10 || Size > 48 ||
                Speed < 10 || Speed > 300 || Fps < 1 || Fps > 24 ||
                String.IsNullOrWhiteSpace(FontName) || FontName.Length > 60 ||
                String.IsNullOrWhiteSpace(Glyphs) || Glyphs.Length > 64 || Glyphs.Any(c => Char.IsControl(c) || Char.IsSurrogate(c)))
                throw new InvalidDataException("Проверьте параметры сцены и набор символов.");
        }
    }
    static int Brightness(int mode, int i, double u, double v, double phase, int count)
    {
        double wave;
        switch (mode)
        {
        case 1: wave = 2 * Math.Sin(Math.Sqrt(u*u + v*v) - phase * 2); break;
        case 2: wave = Math.Sin(u + phase) + Math.Cos(v - phase * .8); break;
        case 3: wave = 2 * Math.Sin(v * .65 - phase * (1.2 + Math.Cos(i * 35.17)) + i * 19.3); break;
        case 4: wave = 2 * Math.Sin(Math.Atan2(v,u)*4 + Math.Sqrt(u*u+v*v)*2 - phase*3); break;
        case 5: wave = 2 * Math.Cos(32 / (.6+Math.Sqrt(u*u+v*v)) + phase*3); break;
        case 6: wave = 2 * Math.Sin(Math.Sqrt(u*u+v*v)*3 + Math.Sin(phase+Math.Atan2(v,u)*3)); break;
        case 7: wave = Math.Sin(Math.Sqrt((u+3)*(u+3)+v*v)*2-phase)+Math.Sin(Math.Sqrt((u-3)*(u-3)+v*v)*2-phase); break;
        case 8: wave = Math.Cos(u*2+phase)+Math.Cos(u+phase*.5)*Math.Cos(v*1.73); break;
        case 9: wave = 4*Math.Exp(-3*Math.Abs(v-2*Math.Sin(4*u)*Math.Exp(-Math.Pow(u-5*Math.Sin(phase),2))))-2; break;
        case 10: wave = 4*Math.Exp(-Math.Abs(v+Math.Sin(u+phase)+Math.Cos(u*.4-phase))*.7)-2; break;
        case 11: wave = 4*Math.Pow(Math.Abs(Math.Cos(i*57.41+v*917)*Math.Sin(phase+i*5+v*27)),8)-2; break;
        case 12: wave = 2*Math.Cos(Math.Abs(u)+Math.Abs(v)-phase*2); break;
        case 13: wave = 2*Math.Sin(u+phase)*Math.Cos(v+phase); break;
        case 14: wave = 2*Math.Cos(2*Math.Atan2(v,u)+Math.Log(.02+u*u+v*v)*3-phase); break;
        case 15: wave = v < Math.Cos(u*.75+phase*.3)+Math.Sin(u*2-phase)*.25 ? -2 : Math.Sin(v*3+u+phase)+Math.Cos(u*3); break;
        case 16: wave = Math.Cos(v+u*.3+phase)+Math.Sin(3*v+Math.Cos(u-phase)); break;
        case 17: wave = 2*Math.Cos(u+3*Math.Sin(v+phase)+phase); break;
        case 18: wave = Math.Sin(u*6+v*5)+Math.Cos(u*5+v*6+phase); break;
        case 19: wave = Math.Sin(2*v+phase+Math.Cos(u*.5+phase))+Math.Sin(4*v-phase+Math.Sin(u+phase)); break;
        default: wave = Math.Sin(u * .7 + phase) + Math.Cos(v + Math.Sin(u * .23 + phase * .75) * 2); break;
        }
        return (int)((Math.Max(-2, Math.Min(2, wave)) + 2) * (count - 1) / 4);
    }
#if WALL_TEST
    static void Main()
    {
        for (int m=0;m<Modes.Length;m++) {
            new Scene { Mode=m }.Validate();
            var bins=new HashSet<int>();
            for(int i=-100;i<100;i++) {
                int level=Brightness(m,i,i*.13,i*.11,i*.05,64);
                if(level<0 || level>63) throw new Exception();
                bins.Add(level);
            }
            if (bins.Count<2) throw new Exception(Modes[m]);
        }
        try { new Scene { Mode=Modes.Length }.Validate(); throw new Exception(); } catch(InvalidDataException) {}
        Console.WriteLine("OK "+Modes.Length);
    }
#endif
    sealed class Canvas : Form
    {
        readonly Scene scene;
        readonly Font face;
        readonly StringFormat layout = StringFormat.GenericTypographic;
        readonly SolidBrush brush;
        readonly int step;
        public DateTime due;
        public double phase;
        public Canvas(Scene settings)
        {
            scene = settings;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(22, 24, 28);
            face = new Font(scene.FontName, scene.Size, FontStyle.Regular, GraphicsUnit.Pixel);
            brush = new SolidBrush(Colors[scene.Palette]);
            step = Math.Max(5, (int)Math.Ceiling(face.Size * .61));
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        public void Draw(Graphics g, Size size)
        {
            g.Clear(BackColor);
            string glyphs = scene.Glyphs;
            int cols = Math.Min(1200, size.Width / step + 1);
            var row = new char[cols];
            for (int y = 0; y < size.Height; y += scene.Size + 3)
            {
                double v = (y - size.Height * .5) * .013;
                for (int i = 0; i < cols; i++)
                {
                    double u = (i * step - size.Width * .5) * .013;
                    row[i] = glyphs[Brightness(scene.Mode, i, u, v, phase, glyphs.Length)];
                }
                g.DrawString(new string(row), face, brush, 0, y, layout);
            }
        }
        protected override void OnPaint(PaintEventArgs e) { Draw(e.Graphics, ClientSize); }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { layout.Dispose(); if (face != null) face.Dispose(); if (brush != null) brush.Dispose(); }
            base.Dispose(disposing);
        }
    }
    readonly string file = Path.Combine(Root, "wall.json");
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 8 };
    Dictionary<string, Scene> scenes = new Dictionary<string, Scene>();
    readonly Dictionary<string, Canvas> layers = new Dictionary<string, Canvas>();
    readonly ComboBox display = List(), mode = List(), palette = List();
    readonly TextBox font = new TextBox { Width = 145 }, symbols = new TextBox { Width = 165, MaxLength = 64 };
    readonly NumericUpDown density = Number(10,48), speed = Number(10,300), fps = Number(1,24);
    readonly CheckBox battery = new CheckBox { Text = "Пауза от батареи", AutoSize = true, Checked = true };
    readonly CheckBox pause = new CheckBox { Text = "Пауза", AutoSize = true };
    readonly Panel preview = new Panel { Dock = DockStyle.Fill };
    readonly Label state = new Label { Dock = DockStyle.Bottom, Height = 32, AutoEllipsis = true };
    Canvas sample;
    Scene draft;
    IntPtr shell, worker;
    bool updating;
    volatile bool locked, reset;
    DateTime retry;
    static ComboBox List() { return new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 156 }; }
    static NumericUpDown Number(int min, int max) { return new NumericUpDown { Minimum = min, Maximum = max, Width = 76 }; }
    static void Field(FlowLayoutPanel row, string label, Control control)
    {
        var group = new FlowLayoutPanel { AutoSize=true, WrapContents=false, Margin=Padding.Empty };
        group.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(6,7,0,0) });
        group.Controls.Add(control);
        row.Controls.Add(group);
    }
    protected override void StartModule()
    {
        Text = "sTools · ASCII-обои";
        Size = new Size(840, 560);
        MinimumSize = new Size(580, 420);
        Padding = new Padding(14);
        var settings = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        mode.Items.AddRange(Modes);
        palette.Items.AddRange(new[] { "Коралл", "Бирюза", "Янтарь", "Сирень", "Лайм", "Лазурь", "Снег", "Роза" });
        Field(settings, "Экран", display);
        Field(settings, "Сцена", mode);
        Field(settings, "Цвет", palette);
        Field(settings, "Шрифт", font);
        Field(settings, "Символы", symbols);
        Field(settings, "Размер", density);
        Field(settings, "Скорость, %", speed);
        Field(settings, "FPS", fps);
        settings.Controls.Add(battery);
        settings.Controls.Add(pause);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true };
        buttons.Controls.Add(ButtonFor("Применить", delegate { Apply(false); }));
        buttons.Controls.Add(ButtonFor("Убрать с экрана", delegate { Apply(true); }));
        buttons.Controls.Add(ButtonFor("Импорт JSON", Import));
        buttons.Controls.Add(ButtonFor("Экспорт JSON", Export));
        buttons.Controls.Add(ButtonFor("Скрыть", Hide));
        Controls.Add(preview);
        Controls.Add(settings);
        Controls.Add(state);
        Controls.Add(buttons);
        preview.Paint += (s,e) => { if (sample != null) sample.Draw(e.Graphics, preview.ClientSize); };
        display.SelectedIndexChanged += delegate { if (!updating) Populate(Current(display.Text)); };
        mode.SelectedIndexChanged += Changed;
        palette.SelectedIndexChanged += Changed;
        font.TextChanged += Changed;
        symbols.TextChanged += Changed;
        density.ValueChanged += Changed;
        speed.ValueChanged += Changed;
        fps.ValueChanged += Changed;
        battery.CheckedChanged += Changed;
        if (File.Exists(file))
        {
            try
            {
                var saved = json.Deserialize<Dictionary<string, Scene>>(Read(file));
                if (saved == null || saved.Values.Any(x => x == null)) throw new InvalidDataException();
                foreach (var scene in saved.Values) scene.Validate();
                scenes = saved;
            }
            catch (Exception e) { state.Text = e.Message; }
        }
        SystemEvents.SessionSwitch += OnSession;
        SystemEvents.DisplaySettingsChanged += ScreensChanged;
        Rebuild();
        Every(40, Tick);
    }
    static string Read(string path)
    {
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException("JSON больше 64 КиБ");
        return File.ReadAllText(path);
    }
    Scene Current(string screen)
    {
        Scene value;
        return scenes.TryGetValue(screen, out value) ? value : new Scene();
    }
    void Populate(Scene value)
    {
        updating = true;
        mode.SelectedIndex = value.Mode;
        palette.SelectedIndex = value.Palette;
        font.Text = value.FontName;
        symbols.Text = value.Glyphs;
        density.Value = value.Size;
        speed.Value = value.Speed;
        fps.Value = value.Fps;
        battery.Checked = value.Battery;
        updating = false;
        Changed(null, EventArgs.Empty);
    }
    Scene Draft()
    {
        var scene = new Scene { Mode = mode.SelectedIndex, Palette = palette.SelectedIndex, FontName = font.Text,
            Glyphs = symbols.Text, Size = (int)density.Value, Speed = (int)speed.Value, Fps = (int)fps.Value,
            Battery = battery.Checked };
        scene.Validate();
        return scene;
    }
    void Changed(object sender, EventArgs e)
    {
        if (updating) return;
        try
        {
            var next = Draft();
            var canvas = new Canvas(next);
            if (sample != null) sample.Dispose();
            sample = canvas;
            draft = next;
            preview.Invalidate();
            state.Text = "Предпросмотр · для сохранения нажмите «Применить»";
        }
        catch (Exception error) { state.Text = error.Message; }
    }
    void Import()
    {
        using (var picker = new OpenFileDialog { Filter = "Сцена sTools|*.json" })
        {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            var scene = json.Deserialize<Scene>(Read(picker.FileName));
            if (scene == null) throw new InvalidDataException();
            scene.Validate();
            Populate(scene);
        }
    }
    void Export()
    {
        using (var picker = new SaveFileDialog { Filter = "Сцена sTools|*.json" })
            if (picker.ShowDialog(this) == DialogResult.OK) File.WriteAllText(picker.FileName, json.Serialize(Draft()));
    }
    void Apply(bool disable)
    {
        var next = new Dictionary<string, Scene>(scenes);
        var current = disable ? Current(display.Text) : Draft();
        next[display.Text] = json.Deserialize<Scene>(json.Serialize(current));
        next[display.Text].Disabled = disable;
        var tmp = file + ".new";
        File.WriteAllText(tmp, json.Serialize(next));
        if (File.Exists(file)) File.Replace(tmp,file,null);
        else File.Move(tmp,file);
        scenes = next;
        Rebuild();
        if (worker != IntPtr.Zero) state.Text = (disable ? "Обои отключены · " : "Сохранено · ") + display.Text;
    }
    protected override void Open() { Reveal(); }
    void OnSession(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.RemoteDisconnect) locked = true;
        if (e.Reason == SessionSwitchReason.SessionUnlock || e.Reason == SessionSwitchReason.RemoteConnect) locked = false;
    }
    void ScreensChanged(object sender, EventArgs e) { reset = true; }
    void Release()
    {
        foreach (var layer in layers.Values) layer.Dispose();
        layers.Clear();
        worker = IntPtr.Zero;
    }
    void Rebuild()
    {
        Release();
        reset = false;
        retry = DateTime.UtcNow.AddSeconds(5);
        var screens = Screen.AllScreens;
        var names = screens.Select(s => s.DeviceName).ToArray();
        if (!names.SequenceEqual(display.Items.Cast<string>()))
        {
            updating = true;
            var old = display.Text;
            display.Items.Clear();
            display.Items.AddRange(names);
            display.SelectedIndex = Math.Max(0, Array.IndexOf(names, old));
            updating = false;
            Populate(Current(display.Text));
        }
        shell = FindWindow("Progman", null);
        IntPtr result;
        if (shell != IntPtr.Zero)
        {
            SendMessageTimeout(shell, 0x052c, IntPtr.Zero, IntPtr.Zero, 2, 200, out result);
            EnumWindows(delegate(IntPtr h, IntPtr unused) {
                if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                    worker = FindWindowEx(IntPtr.Zero, h, "WorkerW", null);
                return worker == IntPtr.Zero;
            }, IntPtr.Zero);
            if (worker == IntPtr.Zero) worker = FindWindowEx(shell, IntPtr.Zero, "WorkerW", null);
        }
        if (worker == IntPtr.Zero) { state.Text = "Ожидание слоя WorkerW в Explorer…"; return; }
        foreach (var screen in screens)
        {
            if (Current(screen.DeviceName).Disabled) continue;
            var canvas = new Canvas(Current(screen.DeviceName));
            var pos = screen.Bounds.Location;
            SetParent(canvas.Handle, worker);
            if (GetParent(canvas.Handle) != worker || !ScreenToClient(worker, ref pos))
            {
                canvas.Dispose();
                Release();
                state.Text = "Не удалось подключиться к слою обоев";
                return;
            }
            canvas.Bounds = new Rectangle(pos, screen.Bounds.Size);
            layers.Add(screen.DeviceName, canvas);
            canvas.Show();
        }
    }
    static void Advance(Canvas canvas, Scene scene, DateTime now, Control target)
    {
        if (now < canvas.due) return;
        double delta = Math.Min(.25, (now - canvas.due).TotalSeconds + 1.0 / scene.Fps);
        canvas.phase += delta * scene.Speed * .004;
        canvas.due = now.AddSeconds(1.0 / scene.Fps);
        target.Invalidate();
    }
    void Tick()
    {
        if (locked) return;
        var now = DateTime.UtcNow;
        if (reset || now >= retry && (!IsWindow(worker) || !IsWindow(shell) || layers.Values.Any(c => c.IsDisposed)))
            Rebuild();
        if (pause.Checked) return;
        if (!Visible && layers.Count == 0) return;
        bool offline = SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline;
        var fg = GetForegroundWindow();
        RECT rect;
        var full = fg != shell && fg != worker && GetWindowRect(fg, out rect)
            ? Rectangle.FromLTRB(rect.l,rect.t,rect.r,rect.b) : Rectangle.Empty;
        if (Visible && sample != null && !(draft.Battery && offline)) Advance(sample, draft, now, preview);
        foreach (var screen in Screen.AllScreens)
        {
            Canvas layer;
            if (!layers.TryGetValue(screen.DeviceName, out layer) || layer.IsDisposed || full.Contains(screen.Bounds)) continue;
            var scene = Current(screen.DeviceName);
            if (!(scene.Battery && offline)) Advance(layer, scene, now, layer);
        }
    }
    protected override void StopModule()
    {
        SystemEvents.SessionSwitch -= OnSession;
        SystemEvents.DisplaySettingsChanged -= ScreensChanged;
        Release();
        if (sample != null) sample.Dispose();
    }
}
