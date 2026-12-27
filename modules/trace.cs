using System.Diagnostics;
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
    internal sealed class Frame
    {
        public string Name;
        public double Ms;
        public long Row;
    }
    internal Frame[] Snapshot = {};
    internal double Threshold = 25;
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
        Snapshot = samples.ToArray();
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
            double threshold = Math.Max(Threshold, median * 2);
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

// One uniquely named trace per user action. No restart/elevation and no process termination.
sealed class LiveCapture : IDisposable
{
    readonly string session = "sTools-" + Guid.NewGuid().ToString("N");
    readonly string executable;
    readonly Process process = new Process();
    readonly FileStream binary;
    readonly StringBuilder messages = new StringBuilder();
    Task copy;
    FileStream output;
    internal string Error;
    internal bool Finished { get { return process.HasExited && copy.IsCompleted; } }
    internal static string Arguments(string name, bool stop)
    {
        return "--session_name " + name + (stop ? " --terminate_existing_session" :
            " --output_stdout --no_console_stats --timed 300 --terminate_after_timed");
    }
    ProcessStartInfo Command(bool stop)
    {
        return new ProcessStartInfo(executable, Arguments(session,stop)) {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(executable),
            RedirectStandardError = !stop, RedirectStandardOutput = !stop
        };
    }
    internal LiveCapture(string exe, string csv)
    {
        executable = exe;
        if (!Path.GetFileName(exe).StartsWith("PresentMon", StringComparison.OrdinalIgnoreCase) ||
            !String.Equals(Path.GetExtension(exe), ".exe", StringComparison.OrdinalIgnoreCase) ||
            exe.StartsWith(@"\\") || new DriveInfo(Path.GetPathRoot(exe)).DriveType == DriveType.Network)
            throw new IOException("Выберите локальный PresentMon*.exe из официального выпуска CLI.");
        binary = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            output = new FileStream(csv, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            process.StartInfo = Command(false);
            process.ErrorDataReceived += (s,e) => {
                if (e.Data != null) lock(messages) if (messages.Length < 500)
                    messages.Append(e.Data.Substring(0, Math.Min(e.Data.Length,500))).Append(' ');
            };
            process.Start();
            copy = Task.Run((Action)Pump);
        }
        catch
        {
            Dispose();
            if (output != null) File.Delete(csv);
            throw;
        }
    }
    void Pump()
    {
        try
        {
            process.BeginErrorReadLine();
            using (var stream = process.StandardOutput.BaseStream)
            {
                byte[] bytes = new byte[65536];
                int n;
                while ((n = stream.Read(bytes,0,bytes.Length)) > 0)
                {
                    if (output.Position + n > 256L*1024*1024) throw new IOException("Достигнут предел CSV 256 МиБ.");
                    output.Write(bytes,0,n);
                    output.Flush();
                }
            }
            process.WaitForExit();
            if (process.ExitCode != 0 || output.Position == 0)
            {
                lock(messages) Error = "PresentMon (" + process.ExitCode + "). Проверьте права ETW и версию CLI. " + messages;
            }
        }
        catch (Exception e)
        {
            Error = e.Message;
            try { Stop(); } catch (Exception ex) { Error += " " + ex.Message; }
        }
        finally { output.Dispose(); }
    }
    internal void Stop()
    {
        if (process.HasExited) return;
        using (var helper = Process.Start(Command(true)))
        {
            if (!helper.WaitForExit(3000) || helper.ExitCode != 0)
                if (!process.HasExited) throw new IOException("Не удалось остановить сеанс. Лимит записи — 5 минут.");
        }
    }
    public void Dispose()
    {
        if (copy == null && output != null) output.Dispose();
        process.Dispose();
        binary.Dispose();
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
    readonly ComboBox process = new ComboBox { Width = 260, DropDownStyle = ComboBoxStyle.DropDownList };
    readonly NumericUpDown threshold = new NumericUpDown { Minimum = 5, Maximum = 500, Value = 25, Width = 80 };
    readonly CheckBox notify = new CheckBox { Text = "Уведомлять", AutoSize = true, Anchor = AnchorStyles.Left };
    readonly NotifyIcon alerts = new NotifyIcon { Text = "sTools · Анализ FPS", Icon = SystemIcons.Information };
    readonly Label point = new Label { Height = 30, Dock = DockStyle.Top, AutoEllipsis = true };
    readonly Panel graph = new Panel { Dock = DockStyle.Top, Height = 144, Cursor = Cursors.Cross };
    Recording.Frame[] frames = {};
    long latest;
    bool updating;
    double limit;
    int hover = -1;
    DateTime nextNotice;
    void DisplayFrames()
    {
        if (updating || recording == null) return;
        string name = process.SelectedItem as string;
        var samples = recording.Snapshot.Where(f => f.Name == name).ToArray();
        frames = samples.Skip(Math.Max(0,samples.Length-600)).ToArray();
        hover = -1;
        graph.Invalidate();
        if (samples.Length == 0) { point.Text = "Нет кадров для графика"; return; }
        var values = samples.Select(f => f.Ms).OrderBy(value=>value).ToArray();
        int n = values.Length;
        limit = Math.Max((double)threshold.Value, values[n/2] + values[(n-1)/2]);
        var low = 1000 / values.Skip(n-Math.Max(1,(int)Math.Ceiling(n*.01))).Average();
        point.Text = String.Format("Последние {0} кадров   ·   средний FPS {1:F1}   ·   1% low {2:F1}   ·   порог {3:F1} мс",
            frames.Length,1000/values.Average(),low,limit);
        var spike = samples.Where(f => f.Row > latest && f.Ms > limit).OrderByDescending(f=>f.Ms).FirstOrDefault();
        if (latest > 0 && live.Checked && notify.Checked && spike != null && DateTime.UtcNow > nextNotice)
        {
            nextNotice = DateTime.UtcNow.AddSeconds(15);
            alerts.Visible = true;
            alerts.ShowBalloonTip(4000,"Скачок времени кадра",
                String.Format("{0} · {1:F1} мс · строка {2}",name,spike.Ms,spike.Row),ToolTipIcon.Warning);
        }
        latest = samples[n-1].Row;
    }
    void DrawGraph(object sender, PaintEventArgs e)
    {
        int count = frames.Length;
        if (count == 0) return;
        float width = graph.ClientSize.Width, height = graph.ClientSize.Height-3;
        double max = Math.Max(limit*1.25,frames.Max(f=>f.Ms));
        float dx = width/count;
        float y = height - (float)(height*limit/max);
        using (var normal = new SolidBrush(Color.SteelBlue))
        using (var hot = new SolidBrush(Accent))
        using (var cursor = new Pen(Ink))
        {
            for (int i = 0; i < count; i++)
            {
                float bar = Math.Max(1,(float)(height*frames[i].Ms/max));
                e.Graphics.FillRectangle(frames[i].Ms > limit ? hot : normal,i*dx,height-bar,Math.Max(1,dx-.35f),bar);
            }
            e.Graphics.DrawLine(cursor,0,y,width,y);
            if (hover >= 0 && hover < count)
                e.Graphics.DrawLine(cursor,(hover+.5f)*dx,0,(hover+.5f)*dx,height);
        }
    }
    void Export()
    {
        if (frames.Length == 0) { Warn("Откройте запись с кадрами."); return; }
        using (var picker = new SaveFileDialog { Filter = "Отчёт JSON|*.json", FileName = "sTools-frames.json" })
        {
            if (picker.ShowDialog(this) != DialogResult.OK) return;
            var payload = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new {
                application = frames[0].Name, thresholdMs = limit,
                frames = frames.Select(f => new { row = f.Row, ms = f.Ms, spike = f.Ms > limit }).ToArray()
            });
            using (var stream = new StreamWriter(File.Open(picker.FileName,FileMode.CreateNew,FileAccess.Write)))
                stream.Write(payload);
        }
    }
    LiveCapture capture;
    Button start, stop, open;
    bool stopping;
    readonly Label state = new Label { Dock = DockStyle.Top, Height = 36, AutoEllipsis = true };
    void StartCapture()
    {
        using (var exe = new OpenFileDialog { Filter = "PresentMon CLI|PresentMon*.exe", Title = "Выберите доверенный PresentMon CLI из официального выпуска" })
        using (var csv = new SaveFileDialog { Filter = "Новый CSV|*.csv", FileName = "Frames-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv" })
        {
            if (exe.ShowDialog(this) != DialogResult.OK || csv.ShowDialog(this) != DialogResult.OK) return;
            if (File.Exists(csv.FileName)) throw new IOException("Укажите новое имя файла CSV.");
            capture = new LiveCapture(exe.FileName,csv.FileName);
            path = csv.FileName;
            state.Text = "Идёт запись всех приложений. До 5 минут или 256 МиБ. CSV сохраняется на диске.";
            start.Enabled = open.Enabled = live.Enabled = false;
            stop.Enabled = true;
            if (live.Checked) Reload(); else live.Checked = true;
        }
    }
    async void StopCapture()
    {
        var current = capture;
        if (current == null || stopping) return;
        stop.Enabled = false;
        stopping = true;
        state.Text = "Остановка сеанса PresentMon…";
        try { await Task.Run((Action)current.Stop); }
        catch (Exception e) { if (!IsDisposed) state.Text = e.Message; }
        finally { stopping = false; if (!IsDisposed) stop.Enabled = true; }
    }
    void Poll()
    {
        if (capture != null && !stopping && capture.Finished)
        {
            state.Text = capture.Error ?? "Запись завершена. Файл CSV сохранён.";
            capture.Dispose();
            capture = null;
            start.Enabled = open.Enabled = live.Enabled = true;
            stop.Enabled = false;
        }
        if ((Visible || capture != null || notify.Checked) && live.Checked && !busy) RefreshRows();
    }
    protected override void StopModule()
    {
        alerts.Dispose();
        if (capture != null && !stopping)
        {
            try { capture.Stop(); }
            catch (Exception e) { Debug.WriteLine(e.Message); }
        }
    }

    protected override void StartModule()
    {
        Text = "Анализ FPS · CSV PresentMon";
        Size = new Size(1030, 660);
        MinimumSize = new Size(680, 520);
        Padding = new Padding(16);
        Controls.Add(view);
        Controls.Add(point);
        Controls.Add(graph);
        var settings = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        settings.Controls.Add(process);
        settings.Controls.Add(new Label { Text = "Порог, мс", AutoSize = true, Anchor = AnchorStyles.Left });
        settings.Controls.Add(threshold);
        settings.Controls.Add(notify);
        Controls.Add(settings);
        process.SelectedIndexChanged += delegate { if (!updating) { latest = 0; DisplayFrames(); } };
        threshold.ValueChanged += delegate { Reload(); };
        graph.Paint += DrawGraph;
        graph.MouseMove += (s,e) => {
            if (frames.Length == 0) return;
            hover = Math.Max(0,Math.Min(frames.Length-1,e.X*frames.Length/Math.Max(1,graph.Width)));
            var sample = frames[hover];
            point.Text = String.Format("Строка {0}   ·   {1:F2} мс   ·   {2:F1} FPS   ·   {3}",
                sample.Row,sample.Ms,1000/sample.Ms,sample.Ms > limit ? "скачок" : "в пределах порога");
            graph.Invalidate();
        };
        graph.MouseLeave += delegate { DisplayFrames(); };
        alerts.BalloonTipClicked += delegate { Reveal(); };
        notify.CheckedChanged += delegate { if (!notify.Checked) alerts.Visible = false; };
        Controls.Add(status);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        bar.Controls.Add(open = ButtonFor("Открыть CSV", SelectLog));
        bar.Controls.Add(start = ButtonFor("Запись CLI…", StartCapture));
        bar.Controls.Add(stop = ButtonFor("Стоп", StopCapture));
        stop.Enabled = false;
        bar.Controls.Add(ButtonFor("Перечитать", Reload));
        bar.Controls.Add(ButtonFor("Экспорт JSON",Export));
        bar.Controls.Add(live);
        Controls.Add(state);
        state.Text = "Для записи выберите официальный PresentMon CLI 2.x. В CSV попадут имена процессов.";
        Controls.Add(bar);
        status.Text = "Скачок — дольше 25 мс и двух медиан. В расчёте последние 120 000 кадров.";
        live.CheckedChanged += delegate { Reload(); };
        Every(1000, Poll);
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
        recording = new Recording(path) { Threshold = (double)threshold.Value };
        frames = new Recording.Frame[0];
        latest = 0;
        point.Text = "";
        graph.Invalidate();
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
                "\nСкачок превышает заданный порог и две медианы. В расчёте последние 120 000 кадров.";
            if (rows == null) return;
            string selected = process.SelectedItem as string;
            var names = current.Snapshot.GroupBy(f=>f.Name).OrderByDescending(g=>g.Count()).Take(100).Select(g=>g.Key).ToArray();
            updating = true;
            process.Items.Clear();
            process.Items.AddRange(names);
            process.SelectedIndex = names.Length == 0 ? -1 : Math.Max(0,Array.IndexOf(names,selected));
            updating = false;
            if (selected != process.SelectedItem as string) latest = 0;
            DisplayFrames();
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
        Check(LiveCapture.Arguments("sTools-test",true) == "--session_name sTools-test --terminate_existing_session");
        Check(!LiveCapture.Arguments("sTools-test",false).Contains("existing_session"));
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
