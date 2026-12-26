using System;
using System.IO;
using System.Windows.Forms;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
class Tool : Orbit
{
    readonly ListBox view =
        new ListBox { Dock = DockStyle.Fill, BackColor = Surface, ForeColor = Ink, HorizontalScrollbar = true };
    protected override void StartModule()
    {
        Text = "Плавность · анализ CSV PresentMon";
        Padding = new Padding(16);
        Controls.Add(view);
        var open = ButtonFor("Открыть запись PresentMon", SelectLog);
        open.Dock = DockStyle.Top;
        Controls.Add(open);
        view.Items.Add("Время кадра · медиана, p99 и скачки выше двойной медианы");
        Open();
    }
    async void SelectLog()
    {
        using (var d = new OpenFileDialog { Filter = "PresentMon|*.csv" })
        {
            if (d.ShowDialog() != DialogResult.OK)
                return;
            string path = d.FileName;
            try
            {
                Enabled = false;
                var rows = await Task.Run(() => Analyze(path));
                view.Items.Clear();
                view.Items.AddRange(rows);
            }
            catch (Exception e)
            {
                Warn(e.Message);
            }
            finally
            {
                Enabled = true;
            }
        }
    }
    static string[] Analyze(string path)
    {
        if (new FileInfo(path).Length > 128 * 1024 * 1024)
            throw new IOException("Лимит 128 МБ");
        var data = new Dictionary<string, List<double>>();
        using (var file = new StreamReader(path))
        {
            string[] header = (file.ReadLine() ?? "").Replace("\"", "").Split(',');
            int ms = Array.FindIndex(header, c => c == "MsBetweenPresents" || c == "FrameTime" || c == "CPUFrameTime");
            int pid = Array.IndexOf(header, "ProcessID");
            if (ms < 0)
                throw new IOException("Нет столбца времени кадра");
            string line;
            while ((line = file.ReadLine()) != null)
            {
                string[] parts = line.Split(',');
                double v;
                if (parts.Length != header.Length ||
                    !double.TryParse(parts[ms], NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v <= 0 ||
                    v > 60000)
                    continue;
                string name = parts[0] + (pid >= 0 ? " · " + parts[pid] : "");
                if (!data.ContainsKey(name))
                    data[name] = new List<double>();
                data[name].Add(v);
            }
        }
        var result = new List<string>();
        foreach (var item in data)
        {
            var sorted = item.Value.OrderBy(x => x).ToArray();
            double median = sorted[sorted.Length / 2], threshold = Math.Max(25, median * 2);
            result.Add(string.Format("{0}    p50 {1:F1} мс    p99 {2:F1} мс    скачков {3}", item.Key, median,
                                     sorted[(int)(0.99 * sorted.Length)], sorted.Count(x => x > threshold)));
            result.AddRange(item.Value.Select((t, i) => new { t, i })
                                .Where(f => f.t > threshold)
                                .OrderByDescending(f => f.t)
                                .Take(10)
                                .Select(f => "  Кадр " + (f.i + 1) + "    " + f.t + " мс"));
        }
        if (result.Count == 0)
            throw new IOException("В записи нет подходящих кадров");
        return result.ToArray();
    }
}
