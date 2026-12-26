using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using System.Drawing;
using System.Runtime.InteropServices;
class Tool : Orbit
{
    [DllImport("user32.dll")]
    static extern bool ShowWindowAsync(IntPtr h, int cmd);
    readonly FlowLayoutPanel strip =
        new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, AutoScroll = true };
    protected override void StartModule()
    {
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        TopMost = true;
        ShowInTaskbar = false;
        Text = "Orbit · Окна";
        StartPosition = FormStartPosition.Manual;
        var r = Screen.PrimaryScreen.WorkingArea;
        Bounds = new Rectangle(r.Left + r.Width / 10, r.Bottom - 115, r.Width * 8 / 10, 100);
        Controls.Add(strip);
        Hotkey(Keys.Space, delegate {
            if (Visible)
                Hide();
            else
                Open();
        });
        Every(3000, delegate {
            if (Visible && !Bounds.Contains(Cursor.Position))
                Reload();
        });
        Open();
    }
    protected override void Open()
    {
        Reload();
        Reveal();
    }
    void Reload()
    {
        strip.SuspendLayout();
        while (strip.Controls.Count > 0)
            strip.Controls[0].Dispose();
        strip.Controls.Add(ButtonFor("+ Запустить", delegate {
            using (var dialog = new OpenFileDialog { Filter = "Программы|*.exe;*.lnk" }) if (dialog.ShowDialog() ==
                                                                                             DialogResult.OK)
                Process.Start(dialog.FileName);
        }));
        foreach (var p in Process.GetProcesses().OrderBy(x => x.Id))
            using (p)
            {
                try
                {
                    var h = p.MainWindowHandle;
                    if (h == IntPtr.Zero || h == Handle)
                        continue;
                    var button = ButtonFor(p.ProcessName, delegate {
                        ShowWindowAsync(h, 9);
                        SetForegroundWindow(h);
                    });
                    strip.Controls.Add(button);
                }
                catch (InvalidOperationException)
                {
                    continue;
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    continue;
                }
            }
        strip.ResumeLayout();
    }
}
