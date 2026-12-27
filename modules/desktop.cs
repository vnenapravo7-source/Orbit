using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Text;

class Tool : Orbit
{
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool EnumWindows(Visit callback, IntPtr data);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, int command);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder title, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attribute, out int value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PostMessage(IntPtr h, uint msg, IntPtr wp, IntPtr lp);
    void Device(string label, int id)
    {
        Add("sTools · " + label, delegate {
            var h = FindWindow("sTools_Tray_v031", null);
            if (h == IntPtr.Zero || !PostMessage(h, 0x8001, new IntPtr(id), IntPtr.Zero))
                Warn("Окно sTools недоступно");
        });
    }
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr param, string text);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref Memory data);
    [StructLayout(LayoutKind.Sequential)]
    struct Memory
    {
        public uint length, load;
        public ulong total, free, page, freePage, space, freeSpace, extended;
    }
    sealed class Preview : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        struct NativeRect { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)]
        struct Properties
        {
            public uint flags;
            public NativeRect destination, source;
            public byte opacity;
            public int visible, client;
        }
        [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr source, out IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(IntPtr thumb);
        [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out Size size);
        [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref Properties props);
        IntPtr thumbnail;
        protected override bool ShowWithoutActivation { get { return true; } }
        internal Preview()
        {
            ShowInTaskbar = false;
            TopMost = true;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            BackColor = Surface;
        }
        public void Present(IntPtr src, Control button, Rectangle work, bool above)
        {
            Dismiss();
            Size source;
            if (DwmRegisterThumbnail(Handle,src,out thumbnail) < 0) return;
            if (DwmQueryThumbnailSourceSize(thumbnail,out source) < 0 || source.Width < 1 || source.Height < 1)
            { Dismiss(); return; }
            double scale = Math.Min(1, Math.Min(320.0 / source.Width, 190.0 / source.Height));
            int w = Math.Max(1,(int)(source.Width * scale)), h = Math.Max(1,(int)(source.Height * scale));
            var center = button.PointToScreen(new Point(button.Width/2,above ? 0 : button.Height));
            var frame = new Properties { flags = 1 | 8, visible = 1,
                destination = new NativeRect { left=5, top=5, right=w+5, bottom=h+5 } };
            Bounds = new Rectangle(Math.Max(work.Left,Math.Min(work.Right-w-10, center.X-w/2-5)),
                 above ? center.Y-h-24 : center.Y+22,w+10,h+10);
            if (DwmUpdateThumbnailProperties(thumbnail,ref frame) < 0) { Dismiss(); return; }
            Show();
        }
        public void Dismiss()
        {
            if (thumbnail != IntPtr.Zero) DwmUnregisterThumbnail(thumbnail);
            thumbnail = IntPtr.Zero;
            Hide();
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) Dismiss();
            base.Dispose(disposing);
        }
    }
    readonly Preview preview = new Preview();
    readonly FlowLayoutPanel widgets = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false };
    readonly NotifyIcon alarm = new NotifyIcon { Text = "sTools · таймер", Icon = SystemIcons.Information };
    Button clock, usage, settings;
    DateTime deadline, nextMetrics;
    bool overlap, thumbnails = true;
    long lastTotal, lastIdle;
    bool WindowsDesktop { get { return Environment.OSVersion.Platform == PlatformID.Win32NT; } }
    static string Duration(TimeSpan left)
    {
        return left.TotalHours >= 1 ? left.ToString(@"hh\:mm\:ss") : left.ToString(@"mm\:ss");
    }
    void RefreshWidgets()
    {
        var now = DateTime.UtcNow;
        if (deadline != default(DateTime) && deadline <= now)
        {
            deadline = default(DateTime);
            alarm.Visible = true;
            alarm.ShowBalloonTip(5000, "sTools", "Время вышло", ToolTipIcon.Info);
        }
        clock.Text = deadline == default(DateTime) ? DateTime.Now.ToString("HH:mm") : Duration(deadline - now);
        if (!WindowsDesktop || now < nextMetrics) return;
        nextMetrics = now.AddSeconds(2);
        long i,k,u;
        string cpu = "—";
        var memory = new Memory { length = (uint)Marshal.SizeOf(typeof(Memory)) };
        if (GetSystemTimes(out i,out k,out u))
        {
            var total = k + u;
            if (lastTotal != 0 && total > lastTotal)
                cpu = Math.Max(0, Math.Min(100, 100 - 100.0 * (i-lastIdle)/(total-lastTotal))).ToString("F0") + "%";
            lastTotal = total;
            lastIdle = i;
        }
        usage.Text = "ЦП " + cpu + "   ОЗУ " + (GlobalMemoryStatusEx(ref memory) ? memory.load + "%" : "—");
    }
    void TimerMenu()
    {
        ResetMenu();
        var culture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
        menu.Items.Add(new ToolStripMenuItem(DateTime.Now.ToString("dddd, d MMMM yyyy",culture)) { Enabled = false });
        foreach (var n in new[] { 5, 15, 25, 45, 60 })
            Add("Таймер на " + n + " мин", delegate { deadline = DateTime.UtcNow.AddMinutes(n); RefreshWidgets(); });
        if (deadline != default(DateTime))
            Add("Остановить таймер", delegate { deadline = default(DateTime); RefreshWidgets(); });
        Add("Дата и время…", delegate { Process.Start("ms-settings:dateandtime"); });
        menu.Show(clock,new Point(0,clock.Height));
    }
    void ResetMenu()
    {
        preview.Dismiss();
        foreach (var item in menu.Items.Cast<ToolStripItem>().ToArray()) item.Dispose();
    }
    void Reorder(string path, int delta)
    {
        int index = pins.IndexOf(path);
        if (index < 0) return;
        pins.RemoveAt(index);
        if (delta != 0) pins.Insert(Math.Max(0,Math.Min(index + delta,pins.Count)),path);
        Save();
        Reload();
    }
    void FileMenu(string path)
    {
        ResetMenu();
        if (pins.Contains(path))
        {
            Add("Переместить влево", () => Reorder(path,-1));
            Add("Переместить вправо", () => Reorder(path,1));
            Add("Открепить", () => Reorder(path,0));
        }
        else Add("Закрепить", delegate {
            if (pins.Count >= 32) { Warn("Можно закрепить до 32 программ."); return; }
            pins.Add(path); Save(); Reload();
        });
        Add("Открыть папку", () => Process.Start(Path.GetDirectoryName(path)));
        menu.Show(Cursor.Position);
    }
    static void SignalModule(string module)
    {
        System.Threading.EventWaitHandle signal;
        if (!System.Threading.EventWaitHandle.TryOpenExisting(IpcPrefix + module, out signal))
        { Warn("Сначала включите модуль в каталоге sTools."); return; }
        using (signal) signal.Set();
    }
    delegate bool Visit(IntPtr hwnd, IntPtr data);
    readonly FlowLayoutPanel strip = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
    readonly TextBox search = new TextBox { Width = 175, ForeColor = Ink, BackColor = Surface };
    readonly FlowLayoutPanel tools = new FlowLayoutPanel { Dock = DockStyle.Left, AutoSize = true, WrapContents = false };
    readonly List<string> pins = new List<string>();
    readonly string config = Path.Combine(Root, "desktop.txt");
    readonly ContextMenuStrip menu = new ContextMenuStrip();
    readonly ToolTip hint = new ToolTip();
    string[] programs = {};
    string monitor;
    bool upper, autoHide, collapsed, dialog;
    DateTime idle, refresh;
    Rectangle working;
    protected override void StartModule()
    {
        FormBorderStyle = FormBorderStyle.None;
        TopMost = true;
        ShowInTaskbar = false;
        Text = "sTools · Окна";
        StartPosition = FormStartPosition.Manual;
        KeyPreview = true;
        KeyDown += (s, e) => {
            if (e.KeyCode == Keys.Escape)
            {
                if (search.TextLength > 0) search.Clear();
                else Hide();
                e.SuppressKeyPress = true;
            }
        };
        if (File.Exists(config))
        {
            var lines = File.ReadAllLines(config);
            if (lines.Length >= 3)
            {
                monitor = lines[0];
                upper = lines[1] == "top";
                autoHide = lines[2] == "auto";
                overlap = lines[2] == "overlap";
                thumbnails = !lines.Contains("preview=off");
                pins.AddRange(lines.Skip(3).Where(LocalProgram).Distinct(StringComparer.OrdinalIgnoreCase).Take(32));
            }
        }
        settings = ButtonFor("Пуск", delegate { BuildMenu(); menu.Show(settings, new Point(0, settings.Height)); });
        settings.AccessibleName = "Меню панели";
        search.AccessibleName = "Поиск программ и окон";
        search.HandleCreated += delegate {
            if (WindowsDesktop) SendMessageW(search.Handle, 0x1501, new IntPtr(1), "Поиск приложений");
        };
        usage = ButtonFor("ЦП —   ОЗУ —", () => SignalModule("tasks"));
        clock = ButtonFor(DateTime.Now.ToString("HH:mm"), TimerMenu);
        clock.AccessibleName = "Часы и таймер";
        alarm.BalloonTipClosed += delegate { alarm.Visible = false; };
        alarm.BalloonTipClicked += delegate { alarm.Visible = false; };
        widgets.Controls.Add(usage);
        widgets.Controls.Add(clock);
        menu.BackColor = Surface;
        menu.ForeColor = Ink;
        menu.ShowImageMargin = false;
        menu.Font = Font;
        VisibleChanged += delegate { if (!Visible && !preview.IsDisposed) preview.Dismiss(); };
        tools.Controls.Add(settings);
        search.Margin = new Padding(6, 11, 8, 0);
        search.BackColor = Surface.GetBrightness() < .5f ? Color.FromArgb(43,46,51) : Color.White;
        search.BorderStyle = BorderStyle.FixedSingle;
        tools.Padding = new Padding(6,4,0,0);
        widgets.Padding = new Padding(0,4,6,0);
        strip.Padding = new Padding(5,4,5,0);
        strip.Scroll += delegate { preview.Dismiss(); };
        search.TextChanged += delegate { Reload(); };
        search.KeyDown += (s, e) => {
            if (e.KeyCode == Keys.Down)
            {
                var first = strip.Controls.OfType<Button>().FirstOrDefault();
                if (first != null) first.Focus();
                e.SuppressKeyPress = true;
            }
            if (e.KeyCode == Keys.Enter)
            {
                var button = strip.Controls.OfType<Button>().FirstOrDefault();
                if (button != null) button.PerformClick();
                e.SuppressKeyPress = true;
            }
        };
        hint.SetToolTip(settings, "Настройки, закрепление и запуск");
        hint.SetToolTip(search, "Поиск окон и программ · Enter открывает первый результат");
        tools.Controls.Add(search);
        Controls.Add(strip);
        Controls.Add(tools);
        Controls.Add(widgets);
        Hotkey(Keys.Space, delegate { if (Visible && !collapsed) Hide(); else Open(); });
        Every(300, Tick);
        Place(false);
        Reload();
        Show();
        FitDock();
        IndexPrograms();
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override void StopModule()
    {
        preview.Dispose();
        alarm.Dispose();
        hint.Dispose();
        menu.Dispose();
    }
    void Save()
    {
        File.WriteAllLines(config, new[] { monitor ?? "", upper ? "top" : "bottom", autoHide ? "auto" : overlap ? "overlap" : "fixed",
            thumbnails ? "preview=on" : "preview=off" }.Concat(pins));
    }
    static bool LocalProgram(string path)
    {
        return path.Length > 3 && path[1] == ':' && path[2] == '\\' && path.IndexOf(':', 2) < 0 &&
            new[] { ".exe", ".lnk" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }
    static void Launch(string path)
    {
        string file = Path.Combine(Root,"panel-blocked.txt");
        if (File.Exists(file))
        {
            var rules = new HashSet<string>(File.ReadAllLines(file),StringComparer.OrdinalIgnoreCase);
            string target = path;
            if (rules.Count > 0 && Path.GetExtension(path).Equals(".lnk",StringComparison.OrdinalIgnoreCase))
            {
                dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application"));
                dynamic folder = shell.NameSpace(Path.GetDirectoryName(path));
                dynamic shortcut = folder.ParseName(Path.GetFileName(path)).GetLink;
                target = (string)shortcut.Path;
                if (String.IsNullOrEmpty(target)) throw new IOException("Не удалось проверить цель ярлыка.");
            }
            if (rules.Contains(path) || rules.Contains(Path.GetFullPath(target)))
            {
                Warn("Запуск с панели запрещён. Для отмены откройте «Процессы» → «Правила панели».");
                return;
            }
        }
        Process.Start(path);
    }
    void Pick(bool pin)
    {
        dialog = true;
        try
        {
            using (var picker = new OpenFileDialog { Filter = "Программы|*.exe;*.lnk", DereferenceLinks = false })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                string path = picker.FileName;
                if (!LocalProgram(path)) { Warn("Выберите локальную программу или ярлык."); return; }
                if (!pin) { Launch(path); return; }
                if (pins.Count >= 32) { Warn("Можно закрепить до 32 программ."); return; }
                if (!pins.Contains(path, StringComparer.OrdinalIgnoreCase)) pins.Add(path);
                Save();
                Reload();
            }
        }
        finally { dialog = false; }
    }
    void Add(string name, Action action)
    {
        menu.Items.Add(name, null, delegate {
            try { action(); }
            catch (Exception e) { Warn(e.Message); }
        });
    }
    void BuildMenu()
    {
        ResetMenu();
        Add("Запустить…", () => Pick(false));
        Add("Закрепить…", () => Pick(true));
        foreach (var path in pins)
            Add("Открепить   " + Path.GetFileNameWithoutExtension(path), delegate { pins.Remove(path); Save(); Reload(); });
        menu.Items.Add(new ToolStripSeparator());
        int number = 0;
        foreach (var screen in Screen.AllScreens)
            Add((screen.WorkingArea == working ? "✓ " : "") + "Экран " + (++number) + "   " +
                 screen.Bounds.Width + " × " + screen.Bounds.Height, delegate {
                monitor = screen.DeviceName; Save(); Place(false);
            });
        Add(upper ? "Переместить вниз" : "Переместить вверх", delegate { upper = !upper; Save(); Place(false); });
        Add((autoHide ? "✓ " : "") + "Скрывать при бездействии", delegate {
            autoHide = !autoHide; overlap = false; Save(); Place(false);
        });
        Add((overlap ? "✓ " : "") + "Скрывать над развёрнутым окном", delegate {
            overlap = !overlap; autoHide = false; Save(); Place(false);
        });
        Add((thumbnails ? "✓ " : "") + "Миниатюры при наведении", delegate {
            thumbnails = !thumbnails; Save();
        });
        menu.Items.Add(new ToolStripSeparator());
        Add("Bluetooth", delegate { Process.Start("ms-settings:bluetooth"); });
        Add("Питание", delegate { Process.Start("ms-settings:powersleep"); });
        Add("Дисплей", delegate { Process.Start("ms-settings:display"); });
        Add("Звук", delegate { Process.Start("ms-settings:sound"); });
        Add("Сеть", delegate { Process.Start("ms-settings:network-status"); });
        menu.Items.Add(new ToolStripSeparator());
        Device("Звук", 1);
        Device("Заряд", 2);
        Device("Яркость", 3);
        var labels = new Dictionary<string,string> {
            {"tasks","Процессы"}, {"history","История приложений"}, {"layout","Раскладка"},
            {"convert","Конвертер"}, {"capture","Снимок области"}, {"wall","Обои"},
            {"cat","Сфинкс"}, {"pets","Питомцы"}, {"voice","Диктовка"}, {"trace","Плавность"},
            {"home","Умный дом"}, {"cooling","Охлаждение"}, {"preview","Быстрый просмотр"}
        };
        foreach (var module in labels.Keys)
        {
            System.Threading.EventWaitHandle signal;
            if (!System.Threading.EventWaitHandle.TryOpenExisting(IpcPrefix + module, out signal)) continue;
            signal.Dispose();
            Add("sTools · " + labels[module], () => SignalModule(module));
        }
        Add("Скрыть   " + HotkeyLabel(Keys.Space), Hide);
    }
    Rectangle Area()
    {
        return (Screen.AllScreens.FirstOrDefault(x => x.DeviceName == monitor) ?? Screen.PrimaryScreen).WorkingArea;
    }
    void Place(bool shrink)
    {
        working = Area();

        preview.Dismiss();
        strip.Visible = tools.Visible = widgets.Visible = !shrink;
        usage.Visible = working.Width > 800;
        search.Width = Math.Min(190,working.Width/5);
        collapsed = shrink;
        FitDock();
        idle = DateTime.UtcNow;
    }
    void FitDock()
    {
        int max = working.Width - 20;
        int controls = strip.Controls.Cast<Control>().Sum(c => c.Width + c.Margin.Horizontal);
        int desired = tools.PreferredSize.Width + widgets.PreferredSize.Width + controls + 28;
        int width = collapsed ? Math.Min(540,max) : Math.Min(max,Math.Max(520,desired));
        int height = collapsed ? 5 : Math.Max(58,Font.Height*3) +
            (desired > max ? SystemInformation.HorizontalScrollBarHeight : 0);
        int gap = collapsed ? 0 : 6;
        var bounds = new Rectangle(working.Left + (working.Width-width)/2,
            upper ? working.Top+gap : working.Bottom-height-gap, width, height);
        if (Bounds == bounds) return;
        Bounds = bounds;
        if (collapsed) { Region = null; return; }
        using (var path = new System.Drawing.Drawing2D.GraphicsPath())
        {
            int dia = Math.Min(height,40);
            path.AddArc(0,0,dia,dia,180,90);
            path.AddArc(width-dia,0,dia,dia,270,90);
            path.AddArc(width-dia,height-dia,dia,dia,0,90);
            path.AddArc(0,height-dia,dia,dia,90,90);
            path.CloseFigure();
            Region = new Region(path);
        }
    }
    void Tick()
    {
        if (!Visible && deadline == default(DateTime)) return;
        RefreshWidgets();
        if (Visible && !collapsed && !ContainsFocus && !Bounds.Contains(Cursor.Position)) FitDock();
        if (!Visible || dialog || menu.Visible) return;
        var now = DateTime.UtcNow;
        if (now >= refresh)
        {
            if (working != Area()) Place(collapsed);
            if (!collapsed && !Bounds.Contains(Cursor.Position) && !ContainsFocus) Reload();
            refresh = now.AddSeconds(3);
        }
        if (!autoHide && !overlap) return;
        if (overlap && WindowsDesktop)
        {
            var window = GetForegroundWindow();
            if (window == Handle || !IsZoomed(window) || Screen.FromHandle(window).WorkingArea != working)
            {
                if (collapsed) Place(false);
                return;
            }
        }
        if (Bounds.Contains(Cursor.Position))
        {
            if (collapsed) Place(false);
            idle = now;
        }
        else if (!collapsed && !(search.Focused && search.TextLength != 0) && (now - idle).TotalSeconds > 2)
            Place(true);
    }
    protected override void Open()
    {
        Place(false);
        Reload();
        Reveal();
        search.Focus();
        search.SelectAll();
    }
    static IEnumerable<string> Shortcuts(string root)
    {
        var todo = new Stack<string>();
        todo.Push(root);
        while (todo.Count > 0)
        {
            string path = todo.Pop();
            string[] shortcuts;
            try
            {
                foreach (var sub in new DirectoryInfo(path).EnumerateDirectories())
                    if ((sub.Attributes & FileAttributes.ReparsePoint) == 0) todo.Push(sub.FullName);
                shortcuts = Directory.GetFiles(path, "*.lnk");
            }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }
            foreach (var shortcut in shortcuts) yield return shortcut;
        }
    }
    async void IndexPrograms()
    {
        try
        {
            programs = await Task.Run(() => new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms }
                .Select(Environment.GetFolderPath).Where(Directory.Exists).SelectMany(Shortcuts).Where(LocalProgram)
                .Take(3000).OrderBy(Path.GetFileNameWithoutExtension).ToArray());
            if (!IsDisposed && search.TextLength > 0) Reload();
        }
        catch (Exception e) { Warn(e.Message); }
    }
    void Reload()
    {
        string query = search.Text.Trim();
        Func<string, bool> match = title => title.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
        strip.SuspendLayout();
        try
        {
            preview.Dismiss();
            hint.RemoveAll();
            hint.SetToolTip(usage,"Использование процессора и памяти · открыть процессы");
            hint.SetToolTip(clock,"Дата и таймер");
            hint.SetToolTip(settings,"Настройки, закрепление и запуск · " + HotkeyLabel(Keys.Space));
            hint.SetToolTip(search, "Поиск окон и программ · Enter открывает первый результат");
            while (strip.Controls.Count > 0) strip.Controls[0].Dispose();
            foreach (var path in pins.Concat(query.Length == 0 ? new string[0] : programs)
                         .Distinct(StringComparer.OrdinalIgnoreCase).Where(p => match(Path.GetFileNameWithoutExtension(p))).Take(32))
            {
                var button = ButtonFor((pins.Contains(path) ? "★ " : "") + Path.GetFileNameWithoutExtension(path),
                    delegate { Launch(path); });
                hint.SetToolTip(button, path);
                button.MouseUp += (sender,e) => { if (e.Button == MouseButtons.Right) FileMenu(path); };
                if (pins.Contains(path))
                {
                    Point anchor = Point.Empty;
                    button.AllowDrop = true;
                    button.MouseDown += (sender,e) => { anchor = e.Location; };
                    button.MouseMove += (sender,e) => {
                        if (e.Button == MouseButtons.Left && Math.Abs(e.X-anchor.X) > SystemInformation.DragSize.Width)
                            button.DoDragDrop(new DataObject("sTools.Pin",path),DragDropEffects.Move);
                    };
                    button.DragEnter += (sender,e) => {
                        if (e.Data.GetDataPresent("sTools.Pin")) e.Effect = DragDropEffects.Move;
                    };
                    button.DragDrop += (sender,e) => {
                        string moving = e.Data.GetData("sTools.Pin") as string;
                        if (moving != null && moving != path && pins.Contains(moving))
                            BeginInvoke((Action)delegate { Reorder(moving,pins.IndexOf(path)-pins.IndexOf(moving)); });
                    };
                }
                strip.Controls.Add(button);
            }
            if (WindowsDesktop) EnumWindows(delegate(IntPtr h, IntPtr data) {
                if (h == Handle || (preview.IsHandleCreated && h == preview.Handle) || !IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                var text = new StringBuilder(512);
                if (GetWindowText(h, text, text.Capacity) == 0) return true;
                string title = text.ToString();
                if (!match(title) || title == "Program Manager") return true;
                int pid;
                GetWindowThreadProcessId(h,out pid);
                var button = ButtonFor(title.Length > 27 ? title.Substring(0, 26) + "…" : title, delegate {
                    int owner;
                    if (GetWindowThreadProcessId(h,out owner) == 0 || owner != pid) { Reload(); return; }
                    preview.Dismiss();
                    if (IsIconic(h)) ShowWindowAsync(h, 9);
                    SetForegroundWindow(h);
                });
                button.AccessibleName = title;
                button.MouseHover += delegate {
                    if (thumbnails && !menu.Visible && !button.IsDisposed) preview.Present(h,button,working,!upper);
                };
                button.MouseLeave += delegate { preview.Dismiss(); };
                if (!thumbnails) hint.SetToolTip(button, title);
                strip.Controls.Add(button);
                return true;
            }, IntPtr.Zero);
            if (strip.Controls.Count == 0) strip.Controls.Add(ButtonFor(query.Length > 0 ? "Нет совпадений" :
                "+ Закрепить", delegate { if (query.Length == 0) Pick(true); }));
        }
        finally { strip.ResumeLayout(); }
        if (!collapsed && !working.IsEmpty) FitDock();
    }
}
