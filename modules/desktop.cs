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
                pins.AddRange(lines.Skip(3).Where(LocalProgram).Distinct(StringComparer.OrdinalIgnoreCase).Take(32));
            }
        }
        var settings = ButtonFor("☰", delegate {});
        settings.Click += delegate { BuildMenu(); menu.Show(settings, new Point(0, settings.Height)); };
        tools.Controls.Add(settings);
        search.Margin = new Padding(6, 11, 6, 0);
        search.TextChanged += delegate { Reload(); };
        search.KeyDown += (s, e) => {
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
        Hotkey(Keys.Space, delegate { if (Visible && !collapsed) Hide(); else Open(); });
        Every(300, Tick);
        Open();
        IndexPrograms();
    }
    protected override void StopModule() { hint.Dispose(); menu.Dispose(); }
    void Save()
    {
        File.WriteAllLines(config, new[] { monitor ?? "", upper ? "top" : "bottom", autoHide ? "auto" : "fixed" }.Concat(pins));
    }
    static bool LocalProgram(string path)
    {
        return path.Length > 3 && path[1] == ':' && path[2] == '\\' && path.IndexOf(':', 2) < 0 &&
            new[] { ".exe", ".lnk" }.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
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
                if (!pin) { Process.Start(path); return; }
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
        foreach (var item in menu.Items.Cast<ToolStripItem>().ToArray()) item.Dispose();
        Add("Запустить…", () => Pick(false));
        Add("Закрепить…", () => Pick(true));
        foreach (var path in pins)
            Add("Открепить   " + Path.GetFileNameWithoutExtension(path), delegate { pins.Remove(path); Save(); Reload(); });
        menu.Items.Add(new ToolStripSeparator());
        foreach (var screen in Screen.AllScreens)
            Add((screen.WorkingArea == working ? "✓ " : "") + screen.DeviceName, delegate {
                monitor = screen.DeviceName; Save(); Place(false);
            });
        Add(upper ? "Переместить вниз" : "Переместить вверх", delegate { upper = !upper; Save(); Place(false); });
        Add(autoHide ? "✓ Автоскрытие" : "Автоскрытие", delegate { autoHide = !autoHide; Save(); Place(false); });
        Add("Дисплей", delegate { Process.Start("ms-settings:display"); });
        Add("Звук", delegate { Process.Start("ms-settings:sound"); });
        Add("Сеть", delegate { Process.Start("ms-settings:network-status"); });
        menu.Items.Add(new ToolStripSeparator());
        Device("Звук", 1);
        Device("Заряд", 2);
        Device("Яркость", 3);
        foreach (var module in new[] { "tasks", "history", "layout", "convert", "capture" })
        {
            System.Threading.EventWaitHandle signal;
            if (!System.Threading.EventWaitHandle.TryOpenExisting(IpcPrefix + module, out signal)) continue;
            signal.Dispose();
            Add("sTools · " + module, delegate {
                using (var open = System.Threading.EventWaitHandle.OpenExisting(IpcPrefix + module)) open.Set();
            });
        }
        Add("Скрыть   Ctrl + Alt + Пробел", Hide);
    }
    Rectangle Area()
    {
        return (Screen.AllScreens.FirstOrDefault(x => x.DeviceName == monitor) ?? Screen.PrimaryScreen).WorkingArea;
    }
    void Place(bool shrink)
    {
        working = Area();
        int height = shrink ? 5 : Math.Max(68, Font.Height * 3 + SystemInformation.HorizontalScrollBarHeight);
        int margin = working.Width / 16;
        Bounds = new Rectangle(working.Left + margin, upper ? working.Top : working.Bottom - height,
                               working.Width - 2 * margin, height);
        strip.Visible = tools.Visible = !shrink;
        collapsed = shrink;
        idle = DateTime.UtcNow;
    }
    void Tick()
    {
        if (!Visible || dialog || menu.Visible) return;
        var now = DateTime.UtcNow;
        if (now >= refresh)
        {
            if (working != Area()) Place(collapsed);
            if (!collapsed && !Bounds.Contains(Cursor.Position) && !ContainsFocus) Reload();
            refresh = now.AddSeconds(3);
        }
        if (!autoHide) return;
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
            hint.RemoveAll();
            hint.SetToolTip(search, "Поиск окон и программ · Enter открывает первый результат");
            while (strip.Controls.Count > 0) strip.Controls[0].Dispose();
            foreach (var path in pins.Concat(query.Length == 0 ? new string[0] : programs)
                         .Distinct(StringComparer.OrdinalIgnoreCase).Where(p => match(Path.GetFileNameWithoutExtension(p))).Take(32))
            {
                var button = ButtonFor((pins.Contains(path) ? "★ " : "") + Path.GetFileNameWithoutExtension(path),
                    delegate { Process.Start(path); });
                hint.SetToolTip(button, path);
                strip.Controls.Add(button);
            }
            EnumWindows(delegate(IntPtr h, IntPtr data) {
                if (h == Handle || !IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;
                int cloaked;
                if (DwmGetWindowAttribute(h, 14, out cloaked, 4) == 0 && cloaked != 0) return true;
                var text = new StringBuilder(512);
                if (GetWindowText(h, text, text.Capacity) == 0) return true;
                string title = text.ToString();
                if (!match(title) || title == "Program Manager") return true;
                var button = ButtonFor(title.Length > 27 ? title.Substring(0, 26) + "…" : title, delegate {
                    if (IsIconic(h)) ShowWindowAsync(h, 9);
                    SetForegroundWindow(h);
                });
                hint.SetToolTip(button, title);
                strip.Controls.Add(button);
                return true;
            }, IntPtr.Zero);
        }
        finally { strip.ResumeLayout(); }
    }
}
