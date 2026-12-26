using System;
using System.IO;
using System.Windows.Forms;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
class Tool : Orbit
{
    readonly ListBox log =
        new ListBox { Dock = DockStyle.Fill, BackColor = Surface, ForeColor = Ink, HorizontalScrollbar = true };
    readonly string path = Path.Combine(Root, "activity.log");
    Dictionary<int, double> previous = new Dictionary<int, double>();
    DateTime last = DateTime.UtcNow;
    protected override void StartModule()
    {
        Text = "История нагрузки · локальный журнал";
        Padding = new Padding(12);
        Controls.Add(log);
        var clear = ButtonFor("Очистить историю", delegate {
            File.Delete(path);
            log.Items.Clear();
        });
        clear.Dock = DockStyle.Bottom;
        Controls.Add(clear);
        if (File.Exists(path))
            log.Items.AddRange(File.ReadLines(path).Reverse().Take(400).Cast<object>().ToArray());
        Sample();
        Every(10000, Sample);
        Open();
    }
    void Sample()
    {
        var now = DateTime.UtcNow;
        var dt = Math.Max(1, (now - last).TotalMilliseconds * Environment.ProcessorCount);
        var current = new Dictionary<int, double>();
        double peak = 0;
        string name = "—";
        long ram = 0;
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    double cpu = p.TotalProcessorTime.TotalMilliseconds, old;
                    current[p.Id] = cpu;
                    if (previous.TryGetValue(p.Id, out old) && (cpu - old) * 100 / dt > peak)
                    {
                        peak = (cpu - old) * 100 / dt;
                        name = p.ProcessName;
                        ram = p.WorkingSet64 >> 20;
                    }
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
        if (previous.Count != 0)
        {
            string line = DateTime.Now.ToString("dd.MM HH:mm:ss") + "    " + name + "    CPU " + peak.ToString("F1") +
                          "%    " + ram + " МБ";
            log.Items.Insert(0, line);
            if (log.Items.Count > 400)
                log.Items.RemoveAt(400);
            if (File.Exists(path) && new FileInfo(path).Length > 2000000)
                File.WriteAllLines(path, File.ReadLines(path).Skip(8000).ToArray());
            File.AppendAllText(path, line + Environment.NewLine);
        }
        previous = current;
        last = now;
    }
}
