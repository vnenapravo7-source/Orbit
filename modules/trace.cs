using System;
using System.IO;
using System.Windows.Forms;
using System.Linq;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using System.Text;
using System.Drawing;

sealed class Recording
{
    const int Window = 120000;
    sealed class Frame
    {
        public string Name;
        public double Ms;
        public long Row;
    }
    readonly Queue<Frame> samples = new Queue<Frame>();
    readonly string path;
    int ms, pid, app, columns;
    char separator;
    long offset, count, skipped, row;
    DateTime created, written;

    internal Recording(string file) { path = file; }
    internal static string[] Fields(string line, char separator)
    {
        if (line.IndexOf('"') < 0) return line.Split(separator);
        var cells = new List<string>();
        var value = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; ++i)
        {
            char c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { value.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (!quoted && c == separator) { cells.Add(value.ToString()); value.Clear(); }
            else value.Append(c);
        }
        if (quoted) return new string[0];
        cells.Add(value.ToString());
        return cells.ToArray();
    }
    void Header(string line)
    {
        separator = line.Contains(";") ? ';' : ',';
        string[] header = Fields(line.TrimStart('\uFEFF'), separator).Select(v => v.Trim().ToLowerInvariant()).ToArray();
        ms = Array.FindIndex(header, c => c == "msbetweenpresents" || c == "frametime" || c == "cpuframetime");
        if (ms < 0) throw new IOException("Нет столбца MsBetweenPresents, FrameTime или CPUFrameTime.");
        pid = Array.IndexOf(header, "processid");
        app = Array.IndexOf(header, "application");
        columns = header.Length;
    }
    void Add(string line)
    {
        if (columns == 0) { Header(line); row = 1; return; }
        ++row;
        string[] fields = Fields(line, separator);
        double value;
        if (fields.Length != columns ||
            !Double.TryParse(separator == ';' ? fields[ms].Replace(',', '.') : fields[ms],
                NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !(value > 0 && value <= 60000))
        {
            ++skipped;
            return;
        }
        string name = app >= 0 ? fields[app] : "Процесс";
        if (pid >= 0) name += " · " + fields[pid];
        if (name.Length > 240) { ++skipped; return; }
        ++count;
        if (samples.Count == Window) samples.Dequeue();
        samples.Enqueue(new Frame { Name = name, Ms = value, Row = row });
    }
    internal string[] Read(bool live)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new IOException("Файл недоступен.");
        if (created != info.CreationTimeUtc || info.Length < offset ||
            (info.Length == offset && written != info.LastWriteTimeUtc))
        {
            samples.Clear();
            count = offset = skipped = row = columns = 0;
            created = info.CreationTimeUtc;
        }
        if (offset > 0 && offset == info.Length) return null;
        written = info.LastWriteTimeUtc;
        // Only commit complete UTF-8 lines. A split multibyte character is read again on the next tick.
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            file.Position = offset;
            long end = live ? Math.Min(file.Length, offset + 8 * 1024 * 1024) : file.Length;
            if (!live && end > 128 * 1024 * 1024) throw new IOException("Файл больше 128 МБ. Используйте наблюдение.");
            byte[] buffer = new byte[65536], line = new byte[16384];
            int length = 0;
            while (file.Position < end)
            {
                long start = file.Position;
                int n = file.Read(buffer, 0, (int)Math.Min(end - start, buffer.Length));
                if (n == 0) break;
                for (int i = 0; i < n; ++i)
                {
                    if (buffer[i] == 10)
                    {
                        Add(Encoding.UTF8.GetString(line, 0, length).TrimEnd('\r'));
                        offset = start + i + 1;
                        length = 0;
                    }
                    else
                    {
                        if (length == line.Length) throw new IOException("Строка CSV длиннее 16 КБ.");
                        line[length++] = buffer[i];
                    }
                }
            }
            if (!live && length > 0) { Add(Encoding.UTF8.GetString(line, 0, length).TrimEnd('\r')); offset = end; }
        }
        var result = new List<string>();
        result.Add(String.Format("Кадров {0:N0}   ·   в расчёте {1:N0}   ·   пропущено строк {2:N0}", count, samples.Count, skipped));
        if (samples.Count == 0) result.Add(live ? "Ожидание полных строк…" : "Нет подходящих кадров.");
        var groups = samples.GroupBy(f => f.Name).OrderByDescending(g => g.Count()).ToArray();
        foreach (var group in groups.Take(100))
        {
            var sorted = group.Select(f => f.Ms).OrderBy(v => v).ToArray();
            int n = sorted.Length;
            double median = (sorted[(n - 1) / 2] + sorted[n / 2]) / 2;
            double p99 = sorted[(int)Math.Ceiling(n * .99) - 1];
            double threshold = Math.Max(25, median * 2);
            var spikes = group.Where(f => f.Ms > threshold).OrderByDescending(f => f.Ms).ToArray();
            result.Add(String.Format("{0}    {1:N0} кадров    {2:F1} FPS    p50 {3:F1} мс    p99 {4:F1} мс    скачков {5}",
                group.Key, n, 1000 / sorted.Average(), median, p99, spikes.Length));
            foreach (var f in spikes.Take(10))
                result.Add(String.Format("    Строка {0}    {1:F2} мс", f.Row, f.Ms));
        }
        if (groups.Length > 100) result.Add("Показано 100 процессов с наибольшим количеством кадров.");
        return result.ToArray();
    }
}

class Tool : Orbit
{
    readonly ListBox view = new ListBox { Dock = DockStyle.Fill, BackColor = Surface, ForeColor = Ink, HorizontalScrollbar = true };
    readonly Label status = new Label { Dock = DockStyle.Top, Height = 50, AutoEllipsis = true };
    readonly CheckBox live = new CheckBox { Text = "Следить за записью", AutoSize = true, Anchor = AnchorStyles.Left };
    string path;
    Recording recording;
    bool busy;
    protected override void StartModule()
    {
        Text = "Плавность · CSV PresentMon";
        Size = new Size(920, 540);
        MinimumSize = new Size(620, 400);
        Padding = new Padding(16);
        Controls.Add(view);
        Controls.Add(status);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 62 };
        bar.Controls.Add(ButtonFor("Открыть CSV", SelectLog));
        bar.Controls.Add(ButtonFor("Перечитать", Reload));
        bar.Controls.Add(live);
        Controls.Add(bar);
        status.Text = "Скачок — дольше 25 мс и двух медиан. В расчёте последние 120 000 кадров.";
        live.CheckedChanged += delegate { Reload(); };
        Every(1000, delegate { if (Visible && live.Checked && !busy) RefreshRows(); });
        Open();
    }
    void SelectLog()
    {
        using (var d = new OpenFileDialog { Filter = "PresentMon|*.csv" })
        {
            if (d.ShowDialog() != DialogResult.OK) return;
            path = d.FileName;
            Reload();
        }
    }
    void Reload()
    {
        if (path == null) return;
        recording = new Recording(path);
        view.Items.Clear();
        status.Text = "Чтение " + Path.GetFileName(path) + "…";
        RefreshRows();
    }
    async void RefreshRows()
    {
        if (busy || recording == null) return;
        busy = true;
        var current = recording;
        bool watch = live.Checked;
        try
        {
            var rows = await Task.Run(() => current.Read(watch));
            if (current != recording || IsDisposed) return;
            status.Text = Path.GetFileName(path) + (watch ? "   ·   наблюдение " + DateTime.Now.ToString("HH:mm:ss") : "") +
                "\nСкачок — дольше 25 мс и двух медиан. В расчёте последние 120 000 кадров.";
            if (rows == null) return;
            int scroll = view.TopIndex;
            view.BeginUpdate();
            try
            {
                view.Items.Clear();
                view.Items.AddRange(rows);
                if (scroll >= 0 && scroll < rows.Length) view.TopIndex = scroll;
            }
            finally { view.EndUpdate(); }
        }
        catch (Exception e)
        {
            if (current == recording && !IsDisposed) status.Text = e.Message;
        }
        finally
        {
            busy = false;
            if (current != recording && !IsDisposed) RefreshRows();
        }
    }
}

#if TRACE_TEST
static class TraceTest
{
    static void Check(bool success) { if (!success) throw new Exception("CSV assertion failed"); }
    static void Main()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "ProcessID,Application,FrameTime\n2,\"abc,def\",10\n2,\"abc,def\",10\n2,\"abc,def\",NaN\n2,\"abc,def\",1");
            var log = new Recording(path);
            var first = log.Read(true);
            Check(first.Length == 2 && first[1].Contains("abc,def") && first[1].Contains("2 кадров") && first[0].EndsWith(" 1"));
            File.AppendAllText(path, "00\n");
            var second = log.Read(true);
            Check(second.Length == 3 && second[1].Contains("3 кадров") && second[2].Contains("Строка 5"));
            Check(log.Read(true) == null);
            File.WriteAllText(path, "Application;CPUFrameTime\napp;2,5\n");
            Check(log.Read(true)[1].Contains("400"));
            File.WriteAllText(path, "Application,MsBetweenPresents\ngame,10");
            Check(new Recording(path).Read(false)[1].Contains("game"));
            Check(Recording.Fields("\"a\"\"b\",c", ',')[0] == "a\"b");
            Console.WriteLine("Trace tests passed");
        }
        finally { File.Delete(path); }
    }
}
#endif
