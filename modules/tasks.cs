using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.IO;
using System.Windows.Forms;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Net;
using System.IO.MemoryMappedFiles;
using System.Threading.Tasks;

class Tool : Orbit
{
    readonly TextBox filter = new TextBox { Dock = DockStyle.Top, BackColor = Surface, ForeColor = Ink };
    readonly ListView view = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true,
        HideSelection = false, MultiSelect = false, BackColor = Surface, ForeColor = Ink, BorderStyle = BorderStyle.None };
    readonly Label status = new Label { Dock = DockStyle.Bottom, Height = 32, AutoEllipsis = true };
    readonly Panel graph = new Panel { Dock = DockStyle.Bottom, Height = 48 };
    readonly Queue<float> samples = new Queue<float>();
    readonly Dictionary<int, List<string>> ports = new Dictionary<int, List<string>>();
    Dictionary<int, Row> rows = new Dictionary<int, Row>();
    DateTime last = DateTime.UtcNow;
    int sort = 1;
    bool readingGpu;
    DateTime gpuRetry, gpuStarted;
    bool ascending, tree;
    HashSet<int> owners;
    MemoryMappedFile link;
    class Row
    {
        internal int id, threads, parent;
        internal string name, endpoints;
        internal double elapsed, cpu = -1, gpu = -1;
        internal long start, memory;
        internal object Key(int col)
        {
            switch (col)
            {
            case 0: return name;
            case 1: return cpu;
            case 2: return gpu;
            case 3: return memory;
            case 4: return id;
            case 5: return threads;
            default: return endpoints;
            }
        }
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
    readonly string ruleFile = Path.Combine(Root,"panel-blocked.txt");
    readonly ContextMenuStrip rules = new ContextMenuStrip();
    static string ApplicationPath(Row row)
    {
        if (row == null) throw new InvalidOperationException("Выберите процесс.");
        using (var app = Process.GetProcessById(row.id))
        {
            if (row.start == 0 || app.StartTime.ToFileTimeUtc() != row.start)
                throw new InvalidOperationException("Не удалось проверить время запуска.");
            return Path.GetFullPath(app.MainModule.FileName);
        }
    }
    void ChangeRule(string path, bool block)
    {
        string action = block ? "Запретить" : "Разрешить";
        if (MessageBox.Show(this, action + " запуск через панель sTools?\r\n" + path +
            "\r\nПроводник, другие приложения и работающие процессы это правило не затронет.",
            "Правило панели", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
            MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var entries = new HashSet<string>(File.Exists(ruleFile) ? File.ReadAllLines(ruleFile) : new string[0],
            StringComparer.OrdinalIgnoreCase);
        if (block) entries.Add(path); else entries.Remove(path);
        string temporary = ruleFile + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllLines(temporary,entries);
            if (File.Exists(ruleFile)) File.Replace(temporary,ruleFile,null);
            else File.Move(temporary,ruleFile);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        status.Text = (block ? "Запуск с панели запрещён · " : "Запуск с панели разрешён · ") + path;
    }
    void RuleMenu()
    {
        foreach (var old in rules.Items.Cast<ToolStripItem>().ToArray()) old.Dispose();
        var row = Selected();
        if (row != null)
        {
            rules.Items.Add("Запретить запуск с панели · " + row.name, null, delegate {
                try { ChangeRule(ApplicationPath(row),true); }
                catch (Exception e) { Warn(e.Message); }
            });
            rules.Items.Add("Открыть папку",null,delegate {
                try { Process.Start(Path.GetDirectoryName(ApplicationPath(row))); }
                catch (Exception e) { Warn(e.Message); }
            });
        }
        rules.Items.Add("Добавить программу…",null,delegate {
            try
            {
                using (var picker = new OpenFileDialog { Filter = "Программы|*.exe" })
                    if (picker.ShowDialog(this) == DialogResult.OK) ChangeRule(picker.FileName,true);
            }
            catch (Exception e) { Warn(e.Message); }
        });
        rules.Items.Add(new ToolStripSeparator());
        var paths = File.Exists(ruleFile) ? File.ReadAllLines(ruleFile) : new string[0];
        if (paths.Length == 0) rules.Items.Add(new ToolStripMenuItem("Запретов нет") { Enabled = false });
        foreach (var file in paths)
            rules.Items.Add("Разрешить · " + file,null,delegate {
                try { ChangeRule(file,false); }
                catch (Exception e) { Warn(e.Message); }
            });
        rules.Show(Cursor.Position);
    }
    protected override void StartModule()
    {
        Hotkey(Keys.T,Open);
        Text = "Процессы · поиск по имени, PID, адресу или порту   ·   " + HotkeyLabel(Keys.T);
        Padding = new Padding(12);
        Size = new Size(1200, 690);
        MinimumSize = new Size(680, 380);
        foreach (var c in new[] { "Процесс", "CPU, %", "GPU, %", "ОЗУ, МБ", "PID", "Потоки", "Адреса и порты" })
            view.Columns.Add(c, c == "Процесс" ? 280 : c == "Адреса и порты" ? 360 : 96);
        view.ColumnClick += (s, e) => { ascending = sort == e.Column ? !ascending : e.Column == 0; sort = e.Column; Render(); };
        view.DoubleClick += delegate {
            try { Details(); } catch (Exception ex) { Warn(ex.Message); }
        };
        bool paused = false;
        var pause = ButtonFor("Пауза", delegate {});
        pause.Click += delegate {
            paused = !paused;
            pause.Text = paused ? "Продолжить" : "Пауза";
            if (!paused) RefreshRows();
        };
        KeyPreview = true;
        KeyDown += (s,e) => {
            if (e.Control && e.KeyCode == Keys.F) { filter.Focus(); filter.SelectAll(); e.SuppressKeyPress = true; }
            if (e.KeyCode == Keys.F5) { RefreshRows(); e.SuppressKeyPress = true; }
        };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true };
        var toggle = ButtonFor("Дерево", delegate {});
        toggle.Click += delegate { tree = !tree; toggle.Text = tree ? "Список" : "Дерево"; Render(); };
        bar.Controls.Add(toggle);
        bar.Controls.Add(pause);
        bar.Controls.Add(ButtonFor("Правила панели",RuleMenu));
        bar.Controls.Add(ButtonFor("Сведения", Details));
        bar.Controls.Add(ButtonFor("Кто открыл файл?", FindFile));
        bar.Controls.Add(ButtonFor("Сброс", delegate { owners = null; filter.Clear(); Render(); }));
        bar.Controls.Add(ButtonFor("Автозагрузка", delegate { Process.Start("ms-settings:startupapps"); }));
        bar.Controls.Add(ButtonFor("История", History));
        bar.Controls.Add(ButtonFor("Закрыть окно", CloseWindow));
        graph.Paint += (s, e) => {
            var values = samples.ToArray();
            if (values.Length > 1)
                using (var pen = new Pen(Accent, 2))
                    e.Graphics.DrawLines(pen, values.Select((v, i) => new PointF(i * graph.Width / 60f,
                        (graph.Height - 2) * (1 - v / 100))).ToArray());
        };
        Controls.Add(view);
        Controls.Add(graph);
        Controls.Add(status);
        Controls.Add(filter);
        Controls.Add(bar);
        filter.TextChanged += delegate { Render(); };
        link = MemoryMappedFile.CreateOrOpen(IpcPrefix + "tasks-selection", 16);
        Every(2000, delegate { if (Visible && !paused && !rules.Visible) RefreshRows(); });
        Open();
    }
    protected override void StopModule() { rules.Dispose(); if (link != null) link.Dispose(); }
    protected override void Open()
    {
        if (link != null)
            using (var selection = link.CreateViewAccessor())
            {
                int pid = selection.ReadInt32(0);
                if (pid > 0) { selection.Write(0, 0); owners = new HashSet<int> { pid }; filter.Clear(); }
            }
        Reveal();
        RefreshRows();
    }
    Row Selected()
    {
        return view.SelectedItems.Count == 0 ? null : (Row)view.SelectedItems[0].Tag;
    }
    void History()
    {
        var row = Selected();
        if (row == null) { Warn("Выберите процесс."); return; }
        try
        {
            using (var signal = System.Threading.EventWaitHandle.OpenExisting(IpcPrefix + "history"))
            using (var map = MemoryMappedFile.OpenExisting(IpcPrefix + "history-selection"))
            using (var data = map.CreateViewAccessor())
            {
                data.Write(0, row.id);
                data.Write(8, row.start);
                signal.Set();
            }
        }
        catch (System.Threading.WaitHandleCannotBeOpenedException) { Warn("Модуль истории выключен."); }
        catch (System.IO.FileNotFoundException) { Warn("Модуль истории недоступен."); }
    }
    void Details()
    {
        var row = Selected();
        if (row == null) { Warn("Выберите процесс."); return; }
        string path = "Нет доступа", publisher = "Нет данных";
        try
        {
            using (var process = Process.GetProcessById(row.id))
            {
                if (row.start == 0 || process.StartTime.ToFileTimeUtc() != row.start)
                    throw new InvalidOperationException("Не удалось проверить время запуска.");
                path = process.MainModule.FileName;
                publisher = FileVersionInfo.GetVersionInfo(path).CompanyName ?? publisher;
            }
        }
        catch (Win32Exception error) { path = error.Message; }
        Warn(row.name + "   PID " + row.id + "   PPID " + row.parent + "\r\n" + path +
             "\r\nКомпания из свойств файла · " + publisher + "\r\n" + row.endpoints);
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessCritical(IntPtr handle, out bool critical);
    void CloseWindow()
    {
        var row = Selected();
        if (row == null || row.start == 0 || row.id <= 4 || row.id == Process.GetCurrentProcess().Id ||
            new[] { "explorer", "winlogon", "csrss", "dwm", "lsass", "services", "smss", "wininit", "sihost",
                    "shellExperienceHost", "startMenuExperienceHost" }.Contains(row.name, StringComparer.OrdinalIgnoreCase))
        { Warn("Выберите обычное приложение с доступным временем запуска."); return; }
        if (MessageBox.Show("Запросить закрытие " + row.name + " (PID " + row.id + ")?", "sTools",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        using (var p = Process.GetProcessById(row.id))
        {
            bool critical;
            if (p.StartTime.ToFileTimeUtc() != row.start || p.SessionId != Process.GetCurrentProcess().SessionId ||
                !IsProcessCritical(p.Handle, out critical) || critical || p.HasExited)
                throw new InvalidOperationException("Безопасность закрытия не подтверждена.");
            if (!p.CloseMainWindow()) Warn("Нет доступного окна. Принудительное завершение отключено.");
        }
    }
    void RefreshRows()
    {
        DateTime now = DateTime.UtcNow;
        double delta = Math.Max((now - last).TotalMilliseconds, 1) * Environment.ProcessorCount;
        var current = new Dictionary<int, Row>();
        string warning = "";
        ports.Clear();
        try { foreach (int family in new[] { 2, 23 }) { ReadPorts(family, true); ReadPorts(family, false); } }
        catch (Win32Exception e) { warning = "   Сеть · " + e.Message; }
        var parents = Parents();
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.Id == 0) continue;
                    var row = new Row { id = p.Id, name = p.ProcessName, memory = p.WorkingSet64 >> 20,
                        threads = p.Threads.Count, endpoints = ports.ContainsKey(p.Id) ? String.Join(", ", ports[p.Id]) : "" };
                    current[p.Id] = row;
                    parents.TryGetValue(p.Id, out row.parent);
                    row.start = p.StartTime.ToFileTimeUtc();
                    row.elapsed = p.TotalProcessorTime.TotalMilliseconds;
                    Row old;
                    if (rows.TryGetValue(p.Id, out old) && old.start == row.start && old.elapsed >= 0)
                        row.cpu = Math.Max(0, row.elapsed - old.elapsed) * 100 / delta;
                }
                catch (Win32Exception) { if (current.ContainsKey(p.Id)) { current[p.Id].elapsed = -1; current[p.Id].cpu = -2; } }
                catch (InvalidOperationException) { current.Remove(p.Id); }
            }
        foreach (var row in current.Values)
        {
            Row previous;
            if (rows.TryGetValue(row.id, out previous) && previous.start == row.start) row.gpu = previous.gpu;
        }
        rows = current;
        last = now;
        float cpu = (float)Math.Min(100, rows.Values.Sum(x => Math.Max(0, x.cpu)));
        samples.Enqueue(cpu);
        if (samples.Count > 60) samples.Dequeue();
        graph.Invalidate();
        status.Text = "CPU доступных процессов   " + cpu.ToString("F1") + "%   ·   2 мин   ·   " +
            rows.Count + " процессов" + warning;
        Render();
        if (readingGpu && (now - gpuStarted).TotalSeconds > 6)
        {
            foreach (var row in rows.Values) row.gpu = -1;
            status.Text += "   ·   GPU без свежих данных";
        }
        if (!readingGpu && now >= gpuRetry) SampleGpu(current);
        else if (now < gpuRetry) status.Text += "   ·   GPU недоступен";
    }
    async void SampleGpu(Dictionary<int,Row> sampled)
    {
        readingGpu = true;
        gpuStarted = DateTime.UtcNow;
        try
        {
            var values = await Task.Run(() => ReadGpu());
            if (IsDisposed || !Visible) return;
            if ((DateTime.UtcNow - gpuStarted).TotalSeconds > 6) values = null;
            if (values == null)
            {
                gpuRetry = DateTime.UtcNow.AddSeconds(30);
                status.Text += "   ·   GPU недоступен";
            }
            foreach (var row in rows.Values)
            {
                Row source;
                double usage;
                row.gpu = values != null && sampled.TryGetValue(row.id, out source) && source.start == row.start &&
                    row.start != 0 && values.TryGetValue(row.id, out usage) ? usage : -1;
            }
            Render();
        }
        catch (Exception ex) { if (!IsDisposed) status.Text = "GPU · " + ex.Message; }
        finally { readingGpu = false; }
    }
    void Render()
    {
        var selected = Selected();
        var ordered = ascending ? rows.Values.OrderBy(r => r.Key(sort)) : rows.Values.OrderByDescending(r => r.Key(sort));
        var filtered = ordered.Where(r => (owners == null || owners.Contains(r.id)) &&
            (r.name + " " + r.id + " " + r.endpoints).IndexOf(filter.Text, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        var ids = new HashSet<int>(filtered.Select(r => r.id));
        var children = filtered.ToLookup(r => tree && ids.Contains(r.parent) && rows[r.parent].start <= r.start ? r.parent : 0);
        view.BeginUpdate();
        int top = view.TopItem == null ? 0 : view.TopItem.Index;
        view.Items.Clear();
        Action<Row, int> insert = null;
        insert = (r, depth) => {
            if (!ids.Remove(r.id)) return;
            var item = new ListViewItem(new[] { new string(' ', depth * 3) + r.name,
                r.cpu == -2 ? "Нет доступа" : r.cpu < 0 ? "—" : r.cpu.ToString("F1"),
                r.gpu < 0 ? "—" : r.gpu.ToString("F1"), r.memory.ToString(), r.id.ToString(), r.threads.ToString(), r.endpoints }) { Tag = r };
            view.Items.Add(item);
            if (r.cpu >= 10 || r.gpu >= 30)
            {
                item.UseItemStyleForSubItems = false;
                if (r.cpu >= 10) item.SubItems[1].ForeColor = Accent;
                if (r.gpu >= 30) item.SubItems[2].ForeColor = Accent;
            }
            if (selected != null && selected.id == r.id && selected.start == r.start) item.Selected = true;
            if (depth < 32) foreach (var child in children[r.id]) insert(child, depth + 1);
        };
        foreach (var row in children[0]) insert(row, 0);
        foreach (var row in filtered) insert(row, 0);
        view.EndUpdate();
        if (top < view.Items.Count) view.TopItem = view.Items[top];
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Entry
    {
        public uint size, usage, id;
        public UIntPtr heap;
        public int module, threads, parent, priority, flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string name;
    }
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll")] static extern bool Process32FirstW(IntPtr handle, ref Entry entry);
    [DllImport("kernel32.dll")] static extern bool Process32NextW(IntPtr handle, ref Entry entry);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    static Dictionary<int, int> Parents()
    {
        var result = new Dictionary<int, int>();
        var handle = CreateToolhelp32Snapshot(2, 0);
        if (handle == new IntPtr(-1)) return result;
        try
        {
            var entry = new Entry { size = (uint)Marshal.SizeOf(typeof(Entry)) };
            if (Process32FirstW(handle, ref entry))
                do { result[(int)entry.id] = entry.parent; } while (Process32NextW(handle, ref entry));
        }
        finally { CloseHandle(handle); }
        return result;
    }
    [DllImport("iphlpapi.dll")] static extern int GetExtendedTcpTable(byte[] data, ref int size, bool sort, int af, int kind, int reserved);
    [DllImport("iphlpapi.dll")] static extern int GetExtendedUdpTable(byte[] data, ref int size, bool sort, int af, int kind, int reserved);
    static string Endpoint(byte[] data, int offset, bool ipv6)
    {
        int length = ipv6 ? 16 : 4;
        var address = new byte[length];
        Buffer.BlockCopy(data, offset, address, 0, length);
        int port = offset + (ipv6 ? 20 : 4);
        return (ipv6 ? "[" + new IPAddress(address) + "]" : new IPAddress(address).ToString()) + ":" +
               (data[port] * 256 + data[port + 1]);
    }
    void ReadPorts(int family, bool tcp)
    {
        int size = 0;
        byte[] buffer = null;
        bool v6 = family == 23;
        int stride = tcp ? (v6 ? 56 : 24) : (v6 ? 28 : 12);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int code = tcp ? GetExtendedTcpTable(buffer, ref size, false, family, 5, 0)
                           : GetExtendedUdpTable(buffer, ref size, false, family, 1, 0);
            if (code == 122) { buffer = new byte[size]; continue; }
            if (code != 0) throw new Win32Exception(code);
            int count = BitConverter.ToInt32(buffer, 0);
            for (int i = 0, offset = 4; i < count; i++, offset += stride)
            {
                int pid = BitConverter.ToInt32(buffer, offset + stride - 4);
                int local = offset + (tcp && !v6 ? 4 : 0);
                string value = (tcp ? "TCP " : "UDP ") + Endpoint(buffer, local, v6);
                if (tcp && BitConverter.ToInt32(buffer, offset + (v6 ? 48 : 0)) != 2)
                    value += " → " + Endpoint(buffer, local + (v6 ? 24 : 8), v6);
                if (!ports.ContainsKey(pid)) ports[pid] = new List<string>();
                ports[pid].Add(value);
            }
            return;
        }
        throw new Win32Exception(122);
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Holder
    {
        public int pid;
        public System.Runtime.InteropServices.ComTypes.FILETIME start;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string app;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string service;
        public int type, status, session, restartable;
    }
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmRegisterResources(uint session, int count, string[] paths, int appCount, IntPtr apps, int services, IntPtr names);
    [DllImport("rstrtmgr.dll")]
    static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] Holder[] apps, out uint reasons);
    [DllImport("rstrtmgr.dll")] static extern int RmEndSession(uint session);
    static Holder[] Holders(string path)
    {
        uint session;
        int code = RmStartSession(out session, 0, new StringBuilder(33));
        if (code != 0) throw new Win32Exception(code);
        try
        {
            code = RmRegisterResources(session, 1, new[] { path }, 0, IntPtr.Zero, 0, IntPtr.Zero);
            if (code != 0) throw new Win32Exception(code);
            uint count = 0, needed, reasons;
            Holder[] holders = null;
            for (int i = 0; i < 4; i++)
            {
                code = RmGetList(session, out needed, ref count, holders, out reasons);
                if (code == 0) return holders == null ? new Holder[0] : holders.Take((int)count).ToArray();
                if (code != 234) break;
                count = needed;
                holders = new Holder[count];
            }
            throw new Win32Exception(code);
        }
        finally { RmEndSession(session); }
    }
    async void FindFile()
    {
        try
        {
            using (var picker = new OpenFileDialog { Title = "Найти открывшие файл приложения" })
            {
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                string path = picker.FileName;
                var holders = await Task.Run(() => Holders(path));
                RefreshRows();
                owners = new HashSet<int>(holders.Where(h => rows.ContainsKey(h.pid) &&
                    rows[h.pid].start == ((long)h.start.dwHighDateTime << 32 | (uint)h.start.dwLowDateTime)).Select(h => h.pid));
                filter.Clear();
                Render();
                if (owners.Count == 0) Warn("Restart Manager не обнаружил доступных процессов.");
            }
        }
        catch (Exception e) { Warn(e.Message); }
    }
}
