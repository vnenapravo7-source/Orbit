using System;
using System.Windows.Forms;
using System.Drawing;
using System.Runtime.InteropServices;
class Tool : Orbit
{
    delegate bool EnumProc(IntPtr w, IntPtr l);
    [DllImport("user32.dll")]
    static extern bool EnumWindows(EnumProc fn, IntPtr l);
    [DllImport("user32.dll")]
    static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll")]
    static extern IntPtr FindWindowEx(IntPtr parent, IntPtr prev, string cls, string title);
    [DllImport("user32.dll")]
    static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll")]
    static extern IntPtr GetParent(IntPtr child);
    [DllImport("user32.dll")]
    static extern IntPtr SendMessageTimeout(IntPtr w, uint msg, IntPtr a, IntPtr b, uint flags, uint timeout,
                                            out IntPtr result);
    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr h, out RECT r);
    struct RECT
    {
        public int l, t, r, b;
    }
    int frame;
    bool paused;
    protected override void StartModule()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.Manual;
        var shell = FindWindow("Progman", null);
        if (shell == IntPtr.Zero)
            throw new InvalidOperationException("Не найден рабочий стол Windows");
        IntPtr result, worker = IntPtr.Zero;
        SendMessageTimeout(shell, 0x052c, IntPtr.Zero, IntPtr.Zero, 2, 1000, out result);
        EnumWindows(delegate(IntPtr h, IntPtr unused) {
            if (FindWindowEx(h, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                worker = FindWindowEx(IntPtr.Zero, h, "WorkerW", null);
            return worker == IntPtr.Zero;
        }, IntPtr.Zero);
        if (worker == IntPtr.Zero)
            throw new InvalidOperationException("Explorer не предоставил слой обоев");
        SetParent(Handle, worker);
        if (GetParent(Handle) != worker)
            throw new InvalidOperationException("Слой обоев недоступен");
        Bounds = new Rectangle(Point.Empty, SystemInformation.VirtualScreen.Size);
        Show();
        Every(100, delegate {
            if (paused || SystemInformation.PowerStatus.PowerLineStatus == PowerLineStatus.Offline)
                return;
            var fg = GetForegroundWindow();
            RECT r;
            if (fg != shell && fg != worker && GetWindowRect(fg, out r) &&
                Rectangle.FromLTRB(r.l, r.t, r.r, r.b).Contains(Screen.PrimaryScreen.Bounds))
                return;
            frame = (frame + 1) % 100000;
            Invalidate();
        });
    }
    protected override void Open()
    {
        paused = !paused;
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Color.FromArgb(22, 24, 28));
        string letters = "   .:-+*#@";
        using (var font = new Font("Consolas", 13)) using (var brush = new SolidBrush(Accent))
        {
            for (int y = 0; y < Height; y += 22)
            {
                var line = new System.Text.StringBuilder();
                for (int x = 0; x < Width; x += 10)
                {
                    double wave = Math.Sin(x * 0.009 + frame * 0.04) +
                                  Math.Cos(y * 0.014 + Math.Sin(x * 0.003 + frame * 0.03) * 2);
                    line.Append(letters[(int)((wave + 2) * 2.25)]);
                }
                e.Graphics.DrawString(line.ToString(), font, brush, 0, y);
            }
        }
    }
}
