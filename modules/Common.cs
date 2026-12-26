using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.Runtime.InteropServices;

// Independent Windows 11 utilities. No network or telemetry in the launcher.
abstract class Orbit : Form
{
    [DllImport("user32.dll")]
    protected static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    protected static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    protected static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")]
    static extern bool RegisterHotKey(IntPtr hwnd, int id, uint mods, uint key);
    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")]
    static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    protected static bool Down(Keys k)
    {
        return GetAsyncKeyState((int)k) < 0;
    }
    protected static string Root =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OrbitHub");
    static readonly bool Dark = Environment.GetCommandLineArgs().Contains("dark");
    protected static Color Surface = Dark ? Color.FromArgb(29, 31, 34) : Color.FromArgb(235, 232, 228);
    protected static Color Ink = Dark ? Color.WhiteSmoke : Color.FromArgb(36, 35, 34);
    protected static Color Accent = Color.FromArgb(248, 82, 39);
    static string Id = Path.GetFileNameWithoutExtension(Application.ExecutablePath);
    static string Signal = "Local\\Orbit02-" + Id;
    protected static Timer Every(int ms, Action tick)
    {
        var t = new Timer { Interval = ms };
        t.Tick += delegate
        {
            try
            {
                tick();
            }
            catch (Exception e)
            {
                t.Stop();
                Warn(e.Message);
            }
        };
        t.Start();
        return t;
    }
    protected static void Warn(string msg)
    {
        MessageBox.Show(msg, "Orbit · " + Id, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
    protected Orbit()
    {
        BackColor = Surface;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 11);
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(660, 460);
        Directory.CreateDirectory(Root);
    }
    protected Button ButtonFor(string label, Action action)
    {
        var b = new Button {
            Text = label,    FlatStyle = FlatStyle.Flat,       ForeColor = Ink, BackColor = Surface, Height = 42,
            AutoSize = true, Padding = new Padding(8, 3, 8, 3)
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(162, 122, 103);
        b.Click += delegate
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                Warn(e.Message);
            }
        };
        return b;
    }
    protected void Reveal()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
        if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            SetForegroundWindow(Handle);
    }
    protected virtual void Open()
    {
        Reveal();
    }
    protected virtual void StartModule()
    {
        Open();
    }
    protected virtual void StopModule()
    {
    }
    protected void Hotkey(Keys key, Action action)
    {
        int id = actions.Count + 1;
        if (!RegisterHotKey(Handle, id, 0x4003, (uint)key))
        {
            Warn("Сочетание Ctrl + Alt + " + key + " занято.");
            return;
        }
        actions.Add(id, action);
    }
    readonly System.Collections.Generic.Dictionary<int, Action> actions =
        new System.Collections.Generic.Dictionary<int, Action>();
    protected override void WndProc(ref Message m)
    {
        Action fn;
        if (m.Msg == 0x312 && actions.TryGetValue(m.WParam.ToInt32(), out fn))
        {
            try
            {
                fn();
            }
            catch (Exception e)
            {
                Warn(e.Message);
            }
            return;
        }
        base.WndProc(ref m);
    }
    [STAThread]
    static void Main(string[] args)
    {
        try
        {
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                SetProcessDpiAwarenessContext(new IntPtr(-4));
            Application.EnableVisualStyles();
            bool first;
            using (var signal = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.AutoReset,
                                                                     Signal, out first))
            {
                if (!first)
                {
                    signal.Set();
                    return;
                }
                if (args.Contains("show"))
                    return;
                using (Orbit app = new Tool())
                {
                    IntPtr handle = app.Handle;
                    Process parent = args.Length > 0 ? Process.GetProcessById(int.Parse(args[0])) : null;
                    app.FormClosing += delegate(object s, FormClosingEventArgs e)
                    {
                        if (e.CloseReason == CloseReason.UserClosing)
                        {
                            e.Cancel = true;
                            app.Hide();
                        }
                    };
                    using (var stop = new System.Threading.EventWaitHandle(
                               false, System.Threading.EventResetMode.AutoReset,
                               @"Local\Orbit02-stop-" +
                                   Process.GetCurrentProcess().Id)) using (var timer = Every(120, delegate {
                                                                               if (stop.WaitOne(0) ||
                                                                                   (parent != null && parent.HasExited))
                                                                                   Application.ExitThread();
                                                                               else if (signal.WaitOne(0))
                                                                               {
                                                                                   try
                                                                                   {
                                                                                       app.Open();
                                                                                   }
                                                                                   catch (Exception e)
                                                                                   {
                                                                                       Warn(e.Message);
                                                                                   }
                                                                               }
                                                                           }))
                    {
                        app.StartModule();
                        Application.Run();
                    }
                    app.StopModule();
                    foreach (int key in app.actions.Keys)
                        UnregisterHotKey(handle, key);
                }
            }
        }
        catch (Exception e)
        {
            Warn(e.Message);
            Environment.ExitCode = 1;
        }
    }
}
