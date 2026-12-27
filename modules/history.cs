using System;
using System.IO;
using System.Windows.Forms;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.IO.MemoryMappedFiles;
using System.Threading.Tasks;
using System.Net.NetworkInformation;

class Tool : Orbit
{
    readonly ListBox log = new ListBox { Dock = DockStyle.Fill, BackColor = Surface, ForeColor = Ink, HorizontalScrollbar = true };
    readonly Label summary = new Label { Dock = DockStyle.Top, Height = 32, AutoEllipsis = true };
    readonly Label metrics = new Label { Dock = DockStyle.Top, Height = 32, AutoEllipsis = true };
    readonly Panel graph = new Panel { Dock = DockStyle.Top, Height = 90 };
    readonly ComboBox period = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    readonly string folder = Path.Combine(Root, "history");
    readonly string disabled = Path.Combine(Root, "history.off");
    readonly int[] minutes = { 15, 60, 1440, 10080 };
    readonly Queue<PointF> chart = new Queue<PointF>();
    readonly Dictionary<string, long> bytes = new Dictionary<string, long>();
    static readonly CultureInfo inv = CultureInfo.InvariantCulture;
    Dictionary<int, Entry> previous = new Dictionary<int, Entry>();
    MemoryMappedFile link;
    Button toggle;
    bool recording, loading, initialized;
    int filter;
    long filterStart;
    volatile int version;
    DateTime last = DateTime.UtcNow, nextTrim;
    double peak;
    Task<Dictionary<int,double>> gpuTask;
    DateTime gpuStarted, gpuRetry;
    string gpuText = "—";
    IntPtr query, disk;
    class Entry
    {
        public string name;
        public long start, ram;
        public double elapsed;
    }
    class Item
    {
        public int pid;
        public long start;
        public DateTime time;
        public string line, kind, name;
        public double cpu, load;
        public override string ToString() { return line; }
    }
    // WMI maps localized PDH names to one invariant performance class.
    static void AddEngine(Dictionary<int, double> result, string name, double value)
    {
        int id;
        if (String.IsNullOrEmpty(name) || !name.StartsWith("pid_", StringComparison.OrdinalIgnoreCase) ||
            !(value >= 0 && value <= 100) || Double.IsNaN(value)) return;
        int end = name.IndexOf('_', 4);
        if (end < 5 || !Int32.TryParse(name.Substring(4, end - 4), out id) || id <= 0) return;
        double previous;
        if (!result.TryGetValue(id, out previous) || value > previous) result[id] = value;
    }
    static Dictionary<int, double> ReadGpu()
    {
        var result = new Dictionary<int, double>();
        try
        {
            using (var search = new System.Management.ManagementObjectSearcher(
                "SELECT Name,UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine"))
            {
                search.Options.ReturnImmediately = true;
                search.Options.Rewindable = false;
                search.Options.Timeout = TimeSpan.FromSeconds(2);
                using (var engines = search.Get())
                    foreach (System.Management.ManagementBaseObject engine in engines)
                        using (engine)
                            if (engine["UtilizationPercentage"] != null)
                                AddEngine(result, engine["Name"] as string, Convert.ToDouble(engine["UtilizationPercentage"]));
            }
        }
        catch (System.Management.ManagementException) { return null; }
        catch (COMException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (TimeoutException) { return null; }
        return result.Count == 0 ? null : result;
    }
    readonly CheckBox alerts = new CheckBox { AutoSize = true, Text = "Микрофон и камера · уведомлять", Margin = new Padding(6,12,6,0) };
    readonly Label devices = new Label { Dock = DockStyle.Top, Height = 30, AutoEllipsis = true };
    readonly NotifyIcon icon = new NotifyIcon { Icon = SystemIcons.Information, Text = "sTools · Доступ к устройствам" };
    CameraActivity camera;
    HashSet<int> micUsers = new HashSet<int>(), cameraUsers = new HashSet<int>();
    string micState, cameraState;
    int alertVersion;
    DateTime cameraDeadline;
    bool polling;
    void DisplayDevices()
    {
        devices.Text = !alerts.Checked ? "Уведомления об использовании устройств выключены" :
            "Вход аудио · " + micState + "     Камера · " + cameraState;
    }
    void StopAlerts()
    {
        alertVersion++;
        if (camera != null) { camera.Dispose(); camera = null; }
        icon.Visible = false;
        micUsers.Clear();
        cameraUsers.Clear();
    }
    void ChangeAlerts()
    {
        StopAlerts();
        if (alerts.Checked)
        {
            icon.Visible = true;
            micState = "проверка…";
            cameraState = "ожидание отчёта";
            cameraDeadline = DateTime.UtcNow.AddSeconds(12);
            int version = alertVersion;
            camera = new CameraActivity();
            camera.Changed = users => {
                if (!IsDisposed && IsHandleCreated)
                    BeginInvoke((Action)delegate {
                        if (version == alertVersion && !IsDisposed) Report(true, users);
                    });
            };
            try { camera.Start(); }
            catch (Exception ex)
            {
                camera.Dispose();
                camera = null;
                cameraState = "монитор недоступен (" + ex.HResult.ToString("X8") + ")";
            }
            PollAudio();
        }
        DisplayDevices();
    }
    async void PollAudio()
    {
        if (!alerts.Checked) return;
        if (cameraState == "ожидание отчёта" && DateTime.UtcNow >= cameraDeadline)
        {
            cameraState = "нет отчёта от системы";
            DisplayDevices();
        }
        if (polling) return;
        int version = alertVersion;
        polling = true;
        try
        {
            var users = await Task.Run(() => AudioActivity.Current());
            if (!IsDisposed && version == alertVersion) Report(false, users);
        }
        catch (Exception ex)
        {
            if (!IsDisposed && version == alertVersion)
            {
                micState = "монитор недоступен (" + ex.HResult.ToString("X8") + ")";
                DisplayDevices();
            }
        }
        finally { polling = false; }
    }
    static string Source(int pid)
    {
        if (pid <= 0) return "неизвестный источник";
        try
        {
            using (var process = Process.GetProcessById(pid)) return process.ProcessName + " (PID " + pid + ")";
        }
        catch (ArgumentException) { return "неизвестный источник, PID " + pid; }
        catch (InvalidOperationException) { return "неизвестный источник, PID " + pid; }
        catch (System.ComponentModel.Win32Exception) { return "неизвестный источник, PID " + pid; }
    }
    void Report(bool video, HashSet<int> users)
    {
        string state = "нет данных";
        if (users != null)
        {
            var before = video ? cameraUsers : micUsers;
            var fresh = users.Except(before).Select(Source).ToArray();
            if (fresh.Length > 0)
                icon.ShowBalloonTip(4500, video ? "Камера · активный поток" : "Микрофон · активный вход аудио",
                    String.Join(", ",fresh), ToolTipIcon.Info);
            if (video) cameraUsers = users;
            else micUsers = users;
            state = users.Count == 0 ? "нет активных потоков" : String.Join(", ",users.Select(Source));
        }
        if (video) cameraState = state;
        else micState = state;
        DisplayDevices();
    }
    readonly CheckBox launches = new CheckBox { Text = "Уведомлять о запуске и выходе", AutoSize = true,
        Margin = new Padding(6,12,6,0) };
    readonly NotifyIcon events = new NotifyIcon { Text = "sTools · процессы", Icon = SystemIcons.Information };
    readonly Panel timeline = new Panel { Dock = DockStyle.Top, Height = 74, Cursor = Cursors.Cross };
    readonly Label caption = new Label { Dock = DockStyle.Top, Height = 24, AutoEllipsis = true };
    readonly ComboBox kind = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 130 };
    readonly string[] kinds = { "", "Запуск", "Выход", "Пик", "GPU" };
    const int Buckets = 144;
    Item[] peaks = new Item[Buckets];
    DateTime rangeStart, rangeEnd;
    int selectedBin = -1;
    static int Bin(DateTime point, DateTime first, DateTime end)
    {
        if (point < first || point > end || end <= first) return -1;
        return Math.Min(Buckets-1,(int)((point-first).TotalSeconds / (end-first).TotalSeconds * Buckets));
    }
    void PaintTimeline(object sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        int w = timeline.ClientSize.Width, h = timeline.ClientSize.Height;
        using (var fill = new SolidBrush(Accent))
        using (var hover = new SolidBrush(Color.FromArgb(65, Accent)))
        using (var axis = new Pen(Color.FromArgb(55, Ink)))
        {
            for (int i=1;i<=4;i++) g.DrawLine(axis,0,(h-1)*i/4,w,(h-1)*i/4);
            for (int i=0;i<Buckets;i++)
            {
                float x = w*i/(float)Buckets, width = w/(float)Buckets;
                if (i == selectedBin) g.FillRectangle(hover,x,0,width,h);
                var item = peaks[i];
                if (item == null) continue;
                float height = Math.Max(3, (float)Math.Min(100,item.load)*(h-2)/100);
                g.FillRectangle(item.kind == "GPU" ? Brushes.SteelBlue : fill,x,h-height,Math.Max(1,width-1),height);
            }
        }
    }
    void TimelineCaption(int i)
    {
        if (i < 0 || rangeEnd <= rangeStart)
            caption.Text = "Лента за интервал   ·   оранжевый — ЦП и события, синий — GPU   ·   выберите участок";
        else
        {
            DateTime point = rangeStart.AddTicks((rangeEnd-rangeStart).Ticks*i/Buckets);
            caption.Text = peaks[i] == null ? point.ToLocalTime().ToString("dd.MM HH:mm:ss") + "   ·   нет записей" :
                peaks[i].line;
        }
    }
    void NotifyProcesses(List<string> records)
    {
        if (!launches.Checked) return;
        var activity = records.Select(Parse).Where(x => x != null && (x.kind == "Запуск" || x.kind == "Выход") &&
            (filter == 0 || x.pid == filter && (filterStart == 0 || x.start == filterStart))).Select(x => x.kind + " · " + x.name + " (" + x.pid + ")").ToArray();
        if (activity.Length == 0) return;
        string text = String.Join("\n",activity.Take(4));
        if (activity.Length > 4) text += "\nЕщё событий · " + (activity.Length-4);
        events.ShowBalloonTip(4500,"sTools · процессы",text,ToolTipIcon.Info);
    }
    protected override void StartModule()
    {
        Hotkey(Keys.I, Open);
        Text = "История приложений   ·   " + HotkeyLabel(Keys.I);
        Size = new Size(1100, 765);
        MinimumSize = new Size(750, 590);
        Padding = new Padding(12);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        period.Items.AddRange(new[] { "15 минут", "1 час", "24 часа", "7 дней" });
        period.SelectedIndex = 0;
        period.SelectedIndexChanged += delegate { selectedBin = -1; LoadHistory(); };
        kind.Items.AddRange(new[] { "Все события", "Запуски", "Завершения", "Пики ЦП", "Пики GPU" });
        kind.SelectedIndex = 0;
        kind.SelectedIndexChanged += delegate { selectedBin = -1; LoadHistory(); };
        buttons.Controls.Add(kind);
        buttons.Controls.Add(period);
        buttons.Controls.Add(ButtonFor("Сброс", delegate {
            selectedBin = -1; filter = 0; filterStart = 0;
            if (kind.SelectedIndex == 0) LoadHistory(); else kind.SelectedIndex = 0;
        }));
        buttons.Controls.Add(ButtonFor("Только этот PID", delegate {
            var item = log.SelectedItem as Item;
            if (item == null) { Warn("Выберите запись."); return; }
            filter = item.pid; filterStart = item.start; selectedBin = -1; LoadHistory();
        }));
        buttons.Controls.Add(ButtonFor("К процессу", GoToProcess));
        toggle = ButtonFor("", Toggle);
        buttons.Controls.Add(toggle);
        buttons.Controls.Add(ButtonFor("Очистить", ClearHistory));
        buttons.Controls.Add(alerts);
        buttons.Controls.Add(launches);
        launches.CheckedChanged += delegate { events.Visible = launches.Checked && recording; };
        events.BalloonTipClicked += delegate { Open(); };
        timeline.Paint += PaintTimeline;
        timeline.MouseMove += (s,e) => TimelineCaption(Math.Max(0,Math.Min(Buckets-1,e.X*Buckets/Math.Max(1,timeline.Width))));
        timeline.MouseLeave += delegate { TimelineCaption(selectedBin); };
        timeline.MouseDown += (s,e) => {
            if (loading) return;
            int bin = Math.Max(0,Math.Min(Buckets-1,e.X*Buckets/Math.Max(1,timeline.Width)));
            selectedBin = e.Button == MouseButtons.Right || selectedBin == bin ? -1 : bin;
            LoadHistory();
        };
        TimelineCaption(-1);
        alerts.CheckedChanged += delegate { ChangeAlerts(); };
        DisplayDevices();
        Controls.Add(log);
        Controls.Add(summary);
        Controls.Add(timeline);
        Controls.Add(caption);
        Controls.Add(graph);
        Controls.Add(metrics);
        Controls.Add(devices);
        Controls.Add(buttons);
        graph.Paint += (s, e) => {
            var points = chart.ToArray();
            if (points.Length < 2) return;
            using (var cpu = new Pen(Accent, 2))
            using (var memory = new Pen(Color.SteelBlue, 2))
            {
                e.Graphics.DrawLines(cpu, points.Select((p, i) => new PointF(graph.Width * i / 119f,
                    (graph.Height - 2) * (1 - p.X / 100))).ToArray());
                e.Graphics.DrawLines(memory, points.Select((p, i) => new PointF(graph.Width * i / 119f,
                    (graph.Height - 2) * (1 - p.Y / 100))).ToArray());
            }
        };
        link = MemoryMappedFile.CreateOrOpen(IpcPrefix + "history-selection", 16);
        Directory.CreateDirectory(folder);
        recording = !File.Exists(disabled);
        UpdateMode();
        Sample();
        Every(3000, Sample);
        Every(3000, PollAudio);
        Open();
    }
    protected override void Open()
    {
        if (link != null)
            using (var map = link.CreateViewAccessor())
            {
                filter = map.ReadInt32(0);
                filterStart = map.ReadInt64(8);
                map.Write(8,0L);
                selectedBin = -1;
                map.Write(0, 0);
            }
        Reveal();
        LoadHistory();
    }
    protected override void StopModule()
    {
        version++;
        StopAlerts();
        events.Dispose();
        icon.Dispose();
        if (link != null) link.Dispose();
        if (query != IntPtr.Zero) PdhCloseQuery(query);
    }
    void Toggle()
    {
        if (recording) File.WriteAllText(disabled, "off");
        else File.Delete(disabled);
        recording = !recording;
        UpdateMode();
        Sample();
        LoadHistory();
    }
    void UpdateMode()
    {
        gpuTask = null;
        gpuRetry = DateTime.MinValue;
        gpuText = "—";
        previous.Clear();
        chart.Clear();
        bytes.Clear();
        initialized = false;
        graph.Invalidate();
        launches.Enabled = recording;
        events.Visible = recording && launches.Checked;
        toggle.Text = recording ? "Отключить запись" : "Включить запись";
        metrics.Text = recording ? "Сбор показаний…" : "Запись выключена";
        if (!recording && query != IntPtr.Zero)
        {
            PdhCloseQuery(query);
            disk = query = IntPtr.Zero;
        }
        if (recording && PdhOpenQueryW(null, IntPtr.Zero, out query) == 0 &&
            PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Bytes/sec", IntPtr.Zero, out disk) != 0)
            disk = IntPtr.Zero;
    }
    void ClearHistory()
    {
        if (MessageBox.Show("Удалить локальную историю приложений?", "sTools", MessageBoxButtons.YesNo,
            MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        version++;
        loading = false;
        foreach (var file in Files()) file.Delete();
        File.Delete(Path.Combine(Root, "activity.log"));
        log.Items.Clear();
        chart.Clear();
        graph.Invalidate();
        peak = 0;
        selectedBin = -1;
        Array.Clear(peaks,0,peaks.Length);
        timeline.Invalidate();
        summary.Text = "История очищена";
    }
    void GoToProcess()
    {
        var item = log.SelectedItem as Item;
        if (item == null) { Warn("Выберите запись."); return; }
        using (var process = Process.GetProcessById(item.pid))
        {
            if (process.StartTime.ToFileTimeUtc() != item.start)
                throw new InvalidOperationException("Исходный процесс уже завершён.");
            try
            {
                using (var signal = System.Threading.EventWaitHandle.OpenExisting(IpcPrefix + "tasks"))
                using (var map = MemoryMappedFile.OpenExisting(IpcPrefix + "tasks-selection"))
                using (var data = map.CreateViewAccessor()) { data.Write(0, item.pid); signal.Set(); }
            }
            catch (System.Threading.WaitHandleCannotBeOpenedException) { Warn("Включите модуль «Процессы»."); }
        }
    }
    IEnumerable<FileInfo> Files()
    {
        return new DirectoryInfo(folder).EnumerateFiles("??????????.tsv").Where(f =>
            f.Name.Length == 14 && f.Name.Take(10).All(Char.IsDigit)).OrderBy(f => f.Name);
    }
    void Trim(DateTime now, int added)
    {
        var files = Files().ToArray();
        long total = files.Sum(f => f.Length) + added;
        foreach (var file in files)
        {
            if (file.LastWriteTimeUtc >= now.AddDays(-7) && total <= 250L * 1024 * 1024) break;
            total -= file.Length;
            file.Delete();
        }
    }
    static Item Parse(string record)
    {
        string[] fields = record.Split('\t');
        int pid; long start; DateTime time; double cpu;
        if (fields.Length != 7 || !DateTime.TryParseExact(fields[0], "yyyyMMddHHmmss", inv,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time) ||
            !Int32.TryParse(fields[2], out pid) || !Int64.TryParse(fields[3], out start) ||
            !Double.TryParse(fields[5], NumberStyles.Float, inv, out cpu)) return null;
        return new Item { pid = pid, start = start, time = time, kind = fields[1], name = fields[4], load = cpu, cpu = fields[1] == "Пик" ? cpu : 0,
            line = time.ToLocalTime().ToString("dd.MM HH:mm:ss") + "    " + fields[1] + "    " + fields[4] +
                "    PID " + pid + (fields[1] == "Пик" ? "    CPU " + fields[5] + "%    " + fields[6] + " МБ" :
                fields[1] == "GPU" ? "    " + fields[5] + "%" : "") };
    }
    async void LoadHistory()
    {
        int token = ++version, pid = filter;
        long processStart = filterStart;
        int bin = selectedBin;
        string eventType = kinds[kind.SelectedIndex];
        DateTime until = bin < 0 ? DateTime.UtcNow : rangeEnd;
        DateTime from = bin < 0 ? until.AddMinutes(-minutes[period.SelectedIndex]) : rangeStart;
        loading = true;
        summary.Text = "Читаю журнал…";
        try
        {
            var results = await Task.Run(() => {
                var recent = new Queue<Item>();
                Item leader = null;
                var bins = new Item[Buckets];
                foreach (var file in Files().Where(f => f.LastWriteTimeUtc >= from))
                using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (token != version) return null;
                        var item = Parse(line);
                        if (item == null || item.time < from || (pid != 0 && (item.pid != pid || processStart != 0 && processStart != item.start))) continue;
                        if (eventType.Length > 0 && eventType != item.kind) continue;
                        int index = Bin(item.time,from,until);
                        if (index < 0) continue;
                        if (bins[index] == null || item.load >= bins[index].load) bins[index] = item;
                        if (bin >= 0 && bin != index) continue;
                        if (item.cpu > 0 && (leader == null || leader.cpu < item.cpu)) leader = item;
                        recent.Enqueue(item);
                        if (recent.Count > 1500) recent.Dequeue();
                    }
                }
                return new { recent, leader, bins };
            });
            if (token != version || results == null) return;
            peaks = results.bins;
            rangeStart = from;
            rangeEnd = until;
            timeline.Invalidate();
            TimelineCaption(selectedBin);
            log.BeginUpdate();
            log.Items.Clear();
            log.Items.AddRange(results.recent.Reverse().Cast<object>().ToArray());
            log.EndUpdate();
            peak = results.leader == null ? 0 : results.leader.cpu;
            ShowPeak(results.leader);
        }
        catch (Exception error) { if (token == version) summary.Text = error.Message; }
        finally { if (token == version) loading = false; }
    }
    void ShowPeak(Item leader)
    {
        summary.Text = (filter == 0 ? "" : "PID " + filter + "   ·   ") +
                       (leader == null ? "Показано записей · " + log.Items.Count : "Максимум   " + leader.line);
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Memory
    {
        public uint length, load;
        public ulong total, free, page, freePage, space, freeSpace, extended;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Counter { public int status; public double value; }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref Memory data);
    [DllImport("pdh.dll")] static extern int PdhOpenQueryW(string source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern int PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern int PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern int PdhGetFormattedCounterValue(IntPtr counter, int flags, IntPtr type, out Counter value);
    [DllImport("pdh.dll")] static extern int PdhCloseQuery(IntPtr query);
    void Metrics(double cpu, double seconds)
    {
        var memory = new Memory { length = (uint)Marshal.SizeOf(typeof(Memory)) };
        bool known = GlobalMemoryStatusEx(ref memory);
        Counter value;
        string io = "—", network = "—";
        if (disk != IntPtr.Zero && PdhCollectQueryData(query) == 0 &&
            PdhGetFormattedCounterValue(disk, 512, IntPtr.Zero, out value) == 0 && value.status <= 1)
            io = (value.value / 1048576).ToString("F1");
        try
        {
            long delta = 0;
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                var stats = adapter.GetIPStatistics();
                long total = stats.BytesReceived + stats.BytesSent, old;
                if (bytes.TryGetValue(adapter.Id, out old)) delta += Math.Max(0, total - old);
                bytes[adapter.Id] = total;
            }
            if (initialized) network = (delta / seconds / 1048576).ToString("F1");
        }
        catch (NetworkInformationException) { network = "нет данных"; }
        catch (NotImplementedException) { network = "недоступно"; }
        catch (NotSupportedException) { network = "недоступно"; }
        metrics.Text = "6 мин    CPU " + cpu.ToString("F1") + "%   ·   ОЗУ " + (known ? memory.load + "%" : "—") +
            "   ·   GPU " + gpuText + "   ·   Диск " + io + " МБ/с   ·   Сеть " + network + " МБ/с";
        chart.Enqueue(new PointF((float)cpu, memory.load));
        if (chart.Count > 120) chart.Dequeue();
        graph.Invalidate();
    }
    void Sample()
    {
        if (!recording) return;
        var now = DateTime.UtcNow;
        double seconds = Math.Max(0.001, (now - last).TotalSeconds);
        var current = new Dictionary<int, Entry>();
        var records = new List<string>();
        double max = 0, cpu = 0;
        int winner = 0;
        Action<string,int,Entry,double> add = (kind, id, entry, load) => records.Add(String.Join("\t",
            now.ToString("yyyyMMddHHmmss", inv), kind, id.ToString(), entry.start.ToString(), entry.name,
            load.ToString("F1", inv), entry.ram.ToString()));
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.Id == 0) continue;
                    var item = new Entry { start = p.StartTime.ToFileTimeUtc(), name = p.ProcessName.Replace('\t', ' '),
                        elapsed = p.TotalProcessorTime.TotalSeconds, ram = p.WorkingSet64 >> 20 };
                    current[p.Id] = item;
                    Entry before;
                    if (previous.TryGetValue(p.Id, out before) && before.start == item.start)
                    {
                        double usage = Math.Max(0, item.elapsed - before.elapsed) * 100 / seconds / Environment.ProcessorCount;
                        cpu += usage;
                        if (usage > max) { winner = p.Id; max = usage; }
                    }
                    else if (initialized)
                    {
                        add("Запуск", p.Id, item, 0);
                        if (item.start >= last.ToFileTimeUtc())
                        {
                            double usage = item.elapsed * 100 / seconds / Environment.ProcessorCount;
                            cpu += usage;
                            if (usage > max) { winner = p.Id; max = usage; }
                        }
                    }
                }
                catch (System.ComponentModel.Win32Exception) { continue; }
                catch (InvalidOperationException) { continue; }
            }
        foreach (var old in previous)
            if (!current.ContainsKey(old.Key) || current[old.Key].start != old.Value.start)
                add("Выход", old.Key, old.Value, 0);
        if (winner != 0) add("Пик", winner, current[winner], max);
        if (gpuTask != null && (now - gpuStarted).TotalSeconds > 7)
            gpuText = "нет свежих данных";
        if (gpuTask != null && gpuTask.IsCompleted)
        {
            var task = gpuTask;
            gpuTask = null;
            var engines = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
            gpuText = "недоступен";
            if (engines == null)
            {
                gpuRetry = now.AddSeconds(30);
                if (task.IsFaulted) summary.Text = task.Exception.GetBaseException().Message;
            }
            else if ((now - gpuStarted).TotalSeconds <= 7)
            {
                var leader = engines.Where(x => current.ContainsKey(x.Key) &&
                    current[x.Key].start <= gpuStarted.ToFileTimeUtc()).OrderByDescending(x => x.Value).FirstOrDefault();
                if (leader.Key != 0)
                {
                    gpuText = leader.Value.ToString("F1") + "% · PID " + leader.Key;
                    if (leader.Value > 0)
                    {
                        var entry = current[leader.Key];
                        records.Add(String.Join("\t", gpuStarted.ToString("yyyyMMddHHmmss", inv), "GPU",
                            leader.Key.ToString(), entry.start.ToString(), entry.name, leader.Value.ToString("F1", inv),
                            entry.ram.ToString()));
                    }
                }
            }
        }
        if (gpuTask == null && now >= gpuRetry)
        {
            gpuStarted = now;
            gpuTask = Task.Run(() => ReadGpu());
        }
        Metrics(Math.Min(100, cpu), seconds);
        previous = current;
        last = now;
        initialized = true;
        if (records.Count == 0)
        {
            if (selectedBin < 0 && Visible && !loading && now >= nextTrim) { nextTrim = now.AddMinutes(1); LoadHistory(); }
            return;
        }
        string payload = String.Join(Environment.NewLine, records) + Environment.NewLine;
        Trim(now, System.Text.Encoding.UTF8.GetByteCount(payload));
        File.AppendAllText(Path.Combine(folder, now.ToString("yyyyMMddHH", inv) + ".tsv"), payload);
        NotifyProcesses(records);
        if (selectedBin >= 0) return;
        if (!Visible || loading) return;
        if (now >= nextTrim)
        {
            nextTrim = now.AddMinutes(1);
            LoadHistory();
            return;
        }
        foreach (var record in records)
        {
            var item = Parse(record);
            if (item == null || (filter != 0 && (filter != item.pid || filterStart != 0 && filterStart != item.start))) continue;
            if (kind.SelectedIndex > 0 && item.kind != kinds[kind.SelectedIndex]) continue;
            log.Items.Insert(0, item);
            if (log.Items.Count > 1500) log.Items.RemoveAt(1500);
            if (item.cpu > peak) { peak = item.cpu; ShowPeak(item); }
        }
    }
}

// Only enumerate active capture sessions. Never open an audio client or read samples.
static class AudioActivity
{
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices { void EnumAudioEndpoints(int flow, uint mask, out ICollection devices); }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICollection { void GetCount(out int n); void Item(int index, out IDevice device); }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr args, [MarshalAs(UnmanagedType.IUnknown)] out object manager);
    }
    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IManager
    {
        void GetAudioSessionControl();
        void GetSimpleAudioVolume();
        void GetSessionEnumerator(out ISessions sessions);
    }
    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISessions { void GetCount(out int n); void GetSession(int i, out IControl session); }
    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IControl { void GetState(out int state); }
    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IControl2
    {
        void GetState(); void GetDisplayName(); void SetDisplayName(); void GetIconPath(); void SetIconPath();
        void GetGroupingParam(); void SetGroupingParam(); void Register(); void Unregister();
        void GetSessionIdentifier(); void GetSessionInstanceIdentifier();
        [PreserveSig] int GetProcessId(out int pid);
    }
    static void Release(object value)
    {
        if (value != null) Marshal.ReleaseComObject(value);
    }
    internal static HashSet<int> Current()
    {
        var devices = (IDevices)Activator.CreateInstance(Type.GetTypeFromCLSID(
            new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), true));
        ICollection sources = null;
        var active = new HashSet<int>();
        try
        {
            devices.EnumAudioEndpoints(1,1,out sources);
            int count;
            sources.GetCount(out count);
            if (count == 0) return null;
            for (int i = 0; i < count; i++)
            {
                IDevice source = null;
                object manager = null;
                ISessions sessions = null;
                try
                {
                    sources.Item(i, out source);
                    Guid iid = typeof(IManager).GUID;
                    source.Activate(ref iid, 23, IntPtr.Zero, out manager);
                    ((IManager)manager).GetSessionEnumerator(out sessions);
                    int n;
                    sessions.GetCount(out n);
                    for (int j = 0; j < n; j++)
                    {
                        IControl session;
                        sessions.GetSession(j, out session);
                        try
                        {
                            int state, pid;
                            session.GetState(out state);
                            if (state != 1) continue;
                            // Shared and unattributed sessions must not be assigned to one app.
                            active.Add(((IControl2)session).GetProcessId(out pid) == 0 && pid > 0 ? pid : 0);
                        }
                        finally { Release(session); }
                    }
                }
                finally { Release(sessions); Release(manager); Release(source); }
            }
            return active;
        }
        finally { Release(sources); Release(devices); }
    }
}

[ComImport, Guid("683F7A5E-4A19-43CD-B1A9-DBF4AB3F7777"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ICameraReports
{
    void GetCount(out int count);
    void GetActivityReport(int index, out ICameraReport report);
}
[ComImport, Guid("3E8C4BE1-A8C2-4528-90DE-2851BDE5FEAD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ICameraReport
{
    void GetFriendlyName(); void GetSymbolicLink();
    void GetProcessCount(out int count);
    void GetProcessActivity(int index, out ICameraProcess process);
}
[ComImport, Guid("39DC7F4A-B141-4719-813C-A7F46162A2B8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ICameraProcess
{
    [PreserveSig] int GetProcessId(out int pid);
    void GetStreamingState(out int state);
}
[ComVisible(true), Guid("DE5072EE-DBE3-46DC-8A87-B6F631194751"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IActivityCallback
{
    [PreserveSig] int OnActivitiesReport(ICameraReports reports);
}
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class CameraActivity : IActivityCallback, IDisposable
{
    [ComImport, Guid("D0CEF145-B3F4-4340-A2E5-7A5080CA05CB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMonitor { void Start(); [PreserveSig] int Stop(); }
    [DllImport("mfplat.dll")] static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfsensorgroup.dll")]
    static extern int MFCreateSensorActivityMonitor(IActivityCallback callback, out IMonitor monitor);
    IMonitor monitor;
    internal Action<HashSet<int>> Changed;
    bool started;
    internal void Start()
    {
        Marshal.ThrowExceptionForHR(MFStartup(131184, 1));
        started = true;
        Marshal.ThrowExceptionForHR(MFCreateSensorActivityMonitor(this, out monitor));
        monitor.Start();
    }
    public int OnActivitiesReport(ICameraReports reports)
    {
        var publish = Changed;
        if (publish == null) return 0;
        try
        {
            int n;
            reports.GetCount(out n);
            var active = new HashSet<int>();
            for (int i = 0; i < n; i++)
            {
                ICameraReport report;
                reports.GetActivityReport(i, out report);
                try
                {
                    int count;
                    report.GetProcessCount(out count);
                    for (int j = 0; j < count; j++)
                    {
                        ICameraProcess process;
                        report.GetProcessActivity(j, out process);
                        try
                        {
                            int state, pid;
                            process.GetStreamingState(out state);
                            if (state != 0) active.Add(process.GetProcessId(out pid) == 0 && pid > 0 ? pid : 0);
                        }
                        finally { Marshal.ReleaseComObject(process); }
                    }
                }
                finally { Marshal.ReleaseComObject(report); }
            }
            publish(active);
            return 0;
        }
        catch (COMException ex)
        {
            try { publish(null); }
            catch (InvalidOperationException) { return ex.ErrorCode; }
            return ex.ErrorCode;
        }
        catch (InvalidOperationException ex) { return ex.HResult; }
    }
    public void Dispose()
    {
        Changed = null;
        if (monitor != null)
        {
            int hr = monitor.Stop();
            if (hr < 0) Trace.TraceWarning("Camera monitor stop HRESULT " + hr);
            Marshal.ReleaseComObject(monitor);
            monitor = null;
        }
        if (started)
        {
            int hr = MFShutdown();
            if (hr < 0) Trace.TraceWarning("MFShutdown HRESULT " + hr);
            started = false;
        }
    }
}
