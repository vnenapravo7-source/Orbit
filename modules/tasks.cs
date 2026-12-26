using System;
using System.Diagnostics;
using System.Linq;
using System.Windows.Forms;
using System.Collections.Generic;
class Tool : Orbit
{
    readonly TextBox filter = new TextBox { Dock = DockStyle.Top };
    readonly ListView view =
        new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
                       BackColor = Surface,   ForeColor = Ink,     BorderStyle = BorderStyle.None };
    Dictionary<int, double> before = new Dictionary<int, double>();
    DateTime last = DateTime.UtcNow;
    int sort = 1;
    protected override void StartModule()
    {
        Text = "Процессы · поиск по имени или PID";
        Padding = new Padding(16);
        foreach (var c in new[] { "Процесс", "CPU, %", "ОЗУ, МБ", "PID", "Потоки" })
            view.Columns.Add(c, c == "Процесс" ? 240 : 85);
        view.ColumnClick += (s, e) =>
        { sort = e.Column; };
        Controls.Add(view);
        Controls.Add(filter);
        filter.TextChanged += delegate
        {
            RefreshRows();
        };
        Every(2000, delegate {
            if (Visible)
                RefreshRows();
        });
        Open();
    }
    protected override void Open()
    {
        Reveal();
        RefreshRows();
    }
    void RefreshRows()
    {
        var now = DateTime.UtcNow;
        var delta = Math.Max((now - last).TotalMilliseconds, 1) * Environment.ProcessorCount;
        var current = new Dictionary<int, double>();
        var rows = new List<string[]>();
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    double old;
                    double elapsed = p.TotalProcessorTime.TotalMilliseconds;
                    double cpu = before.TryGetValue(p.Id, out old) ? Math.Max(0, elapsed - old) * 100 / delta : 0;
                    current[p.Id] = elapsed;
                    if ((p.ProcessName + " " + p.Id).IndexOf(filter.Text, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    rows.Add(new[] { p.ProcessName, cpu.ToString("F1"), (p.WorkingSet64 >> 20).ToString(),
                                     p.Id.ToString(), p.Threads.Count.ToString() });
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    continue;
                }
                catch (InvalidOperationException)
                {
                    continue;
                }
            }
        before = current;
        last = now;
        view.BeginUpdate();
        view.Items.Clear();
        foreach (var r in sort == 0 ? rows.OrderBy(r => r[0]) : rows.OrderByDescending(r => double.Parse(r[sort])))
            view.Items.Add(new ListViewItem(r));
        view.EndUpdate();
    }
}
