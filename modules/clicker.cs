using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.IO;
using System.Web.Script.Serialization;

sealed class ClickPlan
{
    public readonly int Rate, Limit, Seconds;
    public int Sent { get; private set; }
    long next;
    public ClickPlan(int rate, int limit, int seconds)
    {
        if (rate < 1 || rate > 40 || limit < 0 || limit > 1000000 || seconds < 0 || seconds > 3600)
            throw new ArgumentOutOfRangeException();
        Rate = rate;
        Limit = limit;
        Seconds = seconds;
    }
    public bool Done(long ms)
    {
        return Limit > 0 && Sent >= Limit || Seconds > 0 && ms >= Seconds * 1000;
    }
    public bool Due(long ms)
    {
        return ms >= next && !Done(ms);
    }
    public void Count(long ms)
    {
        if (!Due(ms))
            throw new InvalidOperationException();
        Sent++;
        next = Math.Max(ms + 1, next + (1000 + Rate - 1) / Rate);
        if (next == ms + 1)
            next = ms + 1000 / Rate;
    }
}
class Tool : Orbit
{
    [StructLayout(LayoutKind.Sequential)]
    struct Mouse
    {
        public int x, y;
        public uint data, flags, time;
        public UIntPtr extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Input
    {
        public uint type;
        public Mouse mouse;
    }
    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint count, Input[] list, int size);
    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    static extern IntPtr GetAncestor(IntPtr h, int flags);
    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);
    readonly NumericUpDown rate = Number(1, 40, 8), limit = Number(0, 1000000, 0), seconds = Number(0, 3600, 0);
    readonly CheckBox hold = Option("Только при удержании", false), lockFocus = Option("Стоп при смене окна", true),
                      fixedPoint = Option("Фиксированная точка", false);
    readonly Timer timer = new Timer { Interval = 10 };
    readonly Stopwatch clock = new Stopwatch();
    readonly Label state = new Label { Dock = DockStyle.Bottom, Height = 50, TextAlign = ContentAlignment.MiddleLeft };
    readonly FlowLayoutPanel config =
        new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                              AutoScroll = true };
    readonly Button pick;
    Point target;
    bool chosen, picking;
    ClickPlan plan;
    IntPtr focus;
    Keys key;
    int shown;
    static CheckBox Option(string label, bool value)
    {
        return new CheckBox { Text = label, Checked = value, AutoSize = true, Margin = new Padding(8, 10, 5, 0) };
    }
    static NumericUpDown Number(int min, int max, int value)
    {
        return new NumericUpDown { Minimum = min, Maximum = max, Value = value, Width = 116,
                                   Margin = new Padding(8, 8, 3, 0) };
    }
    static Label Caption(string text, int width)
    {
        return new Label { Text = text, Width = width, Height = 38, TextAlign = ContentAlignment.MiddleLeft,
                           AutoEllipsis = true };
    }
    void Row(params Control[] children)
    {
        var panel = new FlowLayoutPanel { Width = 614, Height = 45, WrapContents = false };
        panel.Controls.AddRange(children);
        config.Controls.Add(panel);
    }
    public Tool()
    {
        Text = "sTools · Автокликер";
        Size = new Size(694, 454);
        MinimumSize = new Size(666, 445);
        Row(Caption("ЛКМ   ·   " + HotkeyLabel(Keys.F6), 200), Caption("ПКМ   ·   " + HotkeyLabel(Keys.F7), 200),
            Caption("Стоп   ·   " + HotkeyLabel(Keys.F8), 194));
        Row(Caption("Кликов в секунду", 192), rate, Caption("От 1 до 40", 228));
        Row(Caption("Остановить после", 192), limit, Caption("кликов   ·   0 без лимита", 255));
        Row(Caption("Остановить через", 192), seconds, Caption("секунд   ·   0 без лимита", 255));
        Row(hold, lockFocus);
        pick = ButtonFor("Выбрать за 3 секунды", Pick);
        pick.AutoSize = false;
        pick.Size = new Size(270, 36);
        Row(fixedPoint, pick);
        var stop = ButtonFor("Стоп · " + HotkeyLabel(Keys.F8) + "   /   Esc", () => Stop("Остановлено"));
        stop.Dock = DockStyle.Bottom;
        stop.Height = 40;
        Controls.AddRange(new Control[] { config, stop, state });
        state.Text = "Нажмите сочетание в нужном окне. Повторное нажатие остановит клики.";
        timer.Tick += delegate
        {
            try
            {
                TickClicks();
            }
            catch (Exception e)
            {
                Stop(e.Message);
            }
        };
        VisibleChanged += delegate
        {
            if (!Visible)
                Stop("Остановлено");
        };
        if (File.Exists(settings))
        {
            var prefs = new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(settings));
            if (prefs != null)
            {
                rate.Value = Math.Max(1, Math.Min(40, prefs.Rate));
                limit.Value = Math.Max(0, Math.Min(1000000, prefs.Limit));
                seconds.Value = Math.Max(0, Math.Min(3600, prefs.Seconds));
                hold.Checked = prefs.Hold;
                lockFocus.Checked = prefs.LockFocus;
            }
        }
        foreach (var number in new[] { rate, limit, seconds })
            number.ValueChanged += delegate
            {
                SaveSettings();
            };
        hold.CheckedChanged += delegate
        {
            SaveSettings();
        };
        lockFocus.CheckedChanged += delegate
        {
            SaveSettings();
        };
    }
    readonly string settings = Path.Combine(Root, "clicker-settings.json");
    public sealed class Preferences
    {
        public int Rate = 8, Limit, Seconds;
        public bool Hold, LockFocus = true;
    }
    void SaveSettings()
    {
        try
        {
            var prefs =
                new Preferences { Rate = (int)rate.Value, Limit = (int)limit.Value, Seconds = (int)seconds.Value,
                                  Hold = hold.Checked, LockFocus = lockFocus.Checked };
            File.WriteAllText(settings, new JavaScriptSerializer().Serialize(prefs));
        }
        catch (IOException e)
        {
            state.Text = e.Message;
        }
        catch (UnauthorizedAccessException e)
        {
            state.Text = e.Message;
        }
    }
    protected override void StartModule()
    {
        Hotkey(Keys.F8, () => Stop("Остановлено"));
        Hotkey(Keys.F6, () => Begin(Keys.F6));
        Hotkey(Keys.F7, () => Begin(Keys.F7));
    }
    protected override void StopModule()
    {
        Stop("Остановлено");
        timer.Dispose();
    }
    protected override void Open()
    {
        Stop(hold.Checked ? "Удерживайте сочетание для серии кликов." :
            "Нажмите сочетание в нужном окне. Повторное нажатие остановит клики.");
        Reveal();
    }
    void Pick()
    {
        if (picking)
        {
            Stop("Выбор отменён");
            return;
        }
        Stop("Выбор точки");
        picking = true;
        clock.Restart();
        timer.Start();
    }
    void Begin(Keys button)
    {
        if (plan != null && hold.Checked && key == button) return;
        if (plan != null || picking)
        {
            Stop("Остановлено");
            return;
        }
        if (fixedPoint.Checked && !chosen)
        {
            Open();
            state.Text = "Сначала выберите точку.";
            return;
        }
        focus = GetForegroundWindow();
        if (focus == IntPtr.Zero || focus == Handle)
        {
            Open();
            state.Text = "Сначала перейдите в другое окно.";
            return;
        }
        plan = new ClickPlan((int)rate.Value, (int)limit.Value, (int)seconds.Value);
        key = button;
        shown = 0;
        config.Enabled = false;
        clock.Restart();
        timer.Start();
    }
    void Stop(string reason)
    {
        timer.Stop();
        clock.Stop();
        picking = false;
        config.Enabled = true;
        state.Text = reason + (plan == null ? "" : "   ·   Кликов " + plan.Sent);
        plan = null;
    }
    void TickClicks()
    {
        long ms = clock.ElapsedMilliseconds;
        if (Down(Keys.Escape) || HotkeyDown(Keys.F8))
        {
            Stop("Остановлено");
            return;
        }
        if (picking)
        {
            state.Text = "Наведите курсор на цель. Осталось " + (3 - ms / 1000) + " с. Esc отменяет выбор.";
            if (ms >= 3000)
            {
                target = Cursor.Position;
                chosen = true;
                fixedPoint.Checked = true;
                pick.Text = "X " + target.X + "    Y " + target.Y + "    ·    Изменить";
                Stop("Точка сохранена до выключения модуля.");
            }
            return;
        }
        if (plan == null || plan.Done(ms) || hold.Checked && !HotkeyDown(key))
        {
            Stop("Завершено");
            return;
        }
        if (!plan.Due(ms))
            return;
        var point = fixedPoint.Checked ? target : Cursor.Position;
        IntPtr window = GetAncestor(WindowFromPoint(point), 2);
        if (window == IntPtr.Zero || window == Handle ||
            lockFocus.Checked && (focus != GetForegroundWindow() || window != focus))
        {
            Stop("Курсор вышел за пределы активного окна.");
            return;
        }
        if (fixedPoint.Checked && (!SetCursorPos(point.X, point.Y) || Cursor.Position != point))
        {
            Stop("Точка недоступна");
            return;
        }
        uint down = key == Keys.F6 ? 2u : 8u;
        var inputs = new[] { new Input { mouse = new Mouse { flags = down } },
                             new Input { mouse = new Mouse { flags = down * 2 } } };
        uint sent = SendInput(2, inputs, Marshal.SizeOf(typeof(Input)));
        if (sent != 2)
        {
            if (sent == 1)
                SendInput(1, new[] { inputs[1] }, Marshal.SizeOf(typeof(Input)));
            Stop("Windows отклонила нажатие.");
            return;
        }
        plan.Count(ms);
        if (plan.Sent == 1 || ms - shown >= 200)
        {
            state.Text = (down == 2 ? "ЛКМ" : "ПКМ") + "   ·   " + plan.Sent + "   ·   " + ms / 1000 + " с";
            shown = (int)ms;
        }
        if (plan.Done(ms))
            Stop("Достигнут лимит");
    }
}
