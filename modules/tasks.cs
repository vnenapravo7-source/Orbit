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
using System.Threading.Tasks;

class Tool : MonitorWorkspace
{
    readonly Search search = new Search("Имя, PID, адрес или порт",314);
    TextBox filter { get { return search.Edit; } }
    readonly Table<Row> view=new Table<Row>("Процессы",
        new[]{"Процесс","CPU, %","GPU, %","ОЗУ, МБ","PID","Потоки","Адреса и порты"},
        new[]{22,10,10,11,9,10,28},r=>r.Describe(),(a,b)=>a.id==b.id && a.start==b.start);
    readonly Label status = new Label { Dock = DockStyle.Bottom, Height = 32, AutoEllipsis = true };
    readonly Chart graph = new Chart { Dock = DockStyle.Bottom, Height = 58 };
    readonly Queue<float> samples = new Queue<float>();
    readonly Dictionary<int, List<string>> ports = new Dictionary<int, List<string>>();
    Dictionary<int, Row> rows = new Dictionary<int, Row>();
    DateTime last = DateTime.UtcNow;
    int sort = 1;
    bool readingGpu;
    DateTime gpuRetry, gpuStarted;
    bool ascending, tree;
    Dictionary<int,long> owners;
    bool paused;
    Task pending;
    int tickVersion;
    readonly List<MediaButton> selectedActions=new List<MediaButton>();
    class Row
    {
        internal int id, threads, parent,depth;
        internal string[] Describe()
        {
            return new[]{(depth>0?new string(' ',(depth-1)*3)+"↳ ":"")+name,
                cpu<0?"—":cpu.ToString("F1"),gpu<0?"—":gpu.ToString("F1"),
                memory>0?memory.ToString("N0"):"—",id.ToString(),threads>0?threads.ToString():"—",endpoints};
        }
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
        catch (NotImplementedException) { return null; }
        catch (PlatformNotSupportedException) { return null; }
        return result.Count == 0 ? null : result;
    }
    [DllImport("kernel32.dll",SetLastError=true)] static extern IntPtr OpenProcess(uint rights,bool inherit,int id);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern bool QueryFullProcessImageName(IntPtr process,uint flags,StringBuilder name,ref int length);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool GetProcessTimes(IntPtr process,
        out long created,out long exited,out long kernel,out long user);
    static string ApplicationPath(Row row)
    {
        if(row==null || row.start==0) throw new InvalidOperationException("Выберите доступный процесс.");
        IntPtr process=OpenProcess(0x1000,false,row.id);
        if(process==IntPtr.Zero) throw new Win32Exception();
        try
        {
            long start,exit,kernel,user;
            if(!GetProcessTimes(process,out start,out exit,out kernel,out user) || start!=row.start || exit!=0)
                throw new InvalidOperationException("Процесс уже завершён.");
            var name=new StringBuilder(32768);
            int length=name.Capacity;
            if(!QueryFullProcessImageName(process,0,name,ref length)) throw new Win32Exception();
            return Path.GetFullPath(name.ToString());
        }
        finally { CloseHandle(process); }
    }
    void ShowFolder()
    {
        try { Process.Start(Path.GetDirectoryName(ApplicationPath(Selected()))); }
        catch (Exception e) { Warn(e.Message); }
    }
    MediaButton SelectedAction(string text,int width,Action run)
    {
        var button=Command(text,width,run);
        button.Enabled=false;
        selectedActions.Add(button);
        return button;
    }
    protected override void StartModule()
    {
        restrictions=new LaunchRules(Root);
        Hotkey(Keys.T,Open);
        Text="sTools · Процессы    ·    "+HotkeyLabel(Keys.T);
        Padding=new Padding(17);
        Size=new Size(1110,680);
        MinimumSize=new Size(740,500);
        view.Sort=column=> { ascending=sort==column?!ascending:column==0; sort=column; Render(); };
        view.Tint=(r,col)=>col==1 && r.cpu>=10 || col==2 && r.gpu>=30 ? MediaStyle.Accent :
            col==6 ? MediaStyle.Sub : Ink;
        view.Changed=delegate { foreach(var b in selectedActions) b.Enabled=view.SelectedItem!=null; };
        view.DoubleClick+=delegate { try { Details(); } catch(Exception e) { Warn(e.Message); } };
        KeyPreview=true;
        KeyDown+=(s,e)=> {
            if(e.Control && e.KeyCode==Keys.F) { filter.Focus(); filter.SelectAll(); e.SuppressKeyPress=true; }
            if(e.KeyCode==Keys.F5) { RefreshRows(); e.SuppressKeyPress=true; }
        };
        var top=MediaStyle.Row();
        var actions=MediaStyle.Row();
        var toggle=Command("Дерево",112,delegate {});
        toggle.Click+=delegate { tree=!tree; toggle.Text=tree?"Список":"Дерево"; toggle.Highlighted=tree; Render(); };
        var pause=Command("Пауза",132,delegate {});
        pause.Click+=delegate {
            paused=!paused;
            pause.Text=paused?"Продолжить":"Пауза";
            pause.Highlighted=paused;
            tickVersion++;
            if(!paused) RefreshRows();
        };
        top.Controls.AddRange(new Control[]{search,toggle,pause,Command("Сброс",94,delegate { owners=null; filter.Clear(); Render(); }),
            Command("Ограничения",150,ManageRules),Connect("tasks")});
        actions.Controls.AddRange(new Control[]{
            SelectedAction("Сведения",109,Details),SelectedAction("Папка",86,ShowFolder),
            SelectedAction("История",102,History),Command("Кто открыл файл?",184,FindFile),
            Command("Автозагрузка",147,delegate { Process.Start("ms-settings:startupapps"); }),
            Command("CSV",72,delegate { view.Export(this,"processes"); }),
            SelectedAction("Закрыть окно",153,CloseWindow)});
        graph.Paint+=(s,e)=> {
            var values=samples.ToArray();
            var g=e.Graphics;
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int width=graph.Width,height=graph.Height-3;
            using(var axis=new Pen(Color.FromArgb(48,Ink)))
                for(int i=1;i<=3;i++) g.DrawLine(axis,0,i*height/3,width,i*height/3);
            if(values.Length>1)
                using(var pen=new Pen(Accent,2))
                    g.DrawLines(pen,values.Select((v,i)=>new PointF(i*width/59f,1+height*(1-v/100))).ToArray());
        };
        status.TextAlign=ContentAlignment.MiddleLeft;
        status.ForeColor=MediaStyle.Sub;
        status.Text="Читаю сведения о процессах…";
        Controls.Add(view);
        Controls.Add(graph);
        Controls.Add(status);
        Controls.Add(actions);
        Controls.Add(top);
        filter.TextChanged+=delegate { Render(); };
        Every(2000,delegate { if(Visible && !paused)RefreshRows(); });
        Open();
        if(restrictions.Problem!=null)BeginInvoke((Action)delegate { if(!closing)ManageRules(); });
    }
    protected override void ReceiveProcess(int pid,long started)
    {
        owners=new Dictionary<int,long>{{pid,started}};
        filter.Clear();
        Open();
    }
    protected override void Open()
    {
        Reveal();
        RefreshRows();
    }
    Row Selected() { return view.SelectedItem; }
    void History()
    {
        var row=Selected();
        if(row==null || row.start<=0) { Warn("Выберите процесс с доступным временем запуска."); return; }
        if(!bridge.Notify("history",row.id,row.start)) Warn("Включите модуль «История» в каталоге.");
    }
    sealed class DetailWindow : Orbit
    {
        public DetailWindow(string title,string version,string path,string endpoints)
        {
            Text="sTools · "+title;
            Padding=new Padding(20,0,20,16);
            ClientSize=new Size(650,294);
            FormBorderStyle=FormBorderStyle.FixedToolWindow;
            var summary=new Label{ Text=version,Height=88,Dock=DockStyle.Top,UseMnemonic=false,
                TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true };
            var file=new TextBox { ReadOnly=true,Text=path,Multiline=true,Height=58,Dock=DockStyle.Top,BorderStyle=BorderStyle.None };
            var address=new Label { Text="Адреса и порты",ForeColor=MediaStyle.Sub,Dock=DockStyle.Top,Height=38,
                TextAlign=ContentAlignment.MiddleLeft };
            var ports=new TextBox{ReadOnly=true,Text=String.IsNullOrWhiteSpace(endpoints)?"Активных соединений нет.":endpoints.Replace(", ","\r\n"),
                Dock=DockStyle.Fill,Multiline=true,BorderStyle=BorderStyle.None,
                ScrollBars=endpoints.Length>160?ScrollBars.Vertical:ScrollBars.None};
            Controls.AddRange(new Control[]{ports,address,file,summary});
            ActiveControl=summary;
        }
    }
    void Details()
    {
        var row=Selected();
        if(row==null)return;
        string path="Нет доступа",publisher="Нет данных",product="",since="—";
        try
        {
            path=ApplicationPath(row);
            var app=FileVersionInfo.GetVersionInfo(path);
            if(!String.IsNullOrWhiteSpace(app.CompanyName))publisher=app.CompanyName;
            if(!String.IsNullOrWhiteSpace(app.ProductVersion))product="  ·  "+app.ProductVersion;
            since=DateTime.FromFileTimeUtc(row.start).ToLocalTime().ToString("dd.MM.yyyy  HH:mm:ss");
        }
        catch(Win32Exception error) { path=error.Message; }
        string version="Издатель  ·  "+publisher+product+"\r\nЗапуск  ·  "+since+"   ·   Родитель  "+row.parent+
            "   ·   Потоки  "+row.threads+"\r\nCPU  "+(row.cpu<0?"—":row.cpu.ToString("F1")+"%")+"   ·   ОЗУ  "+
            (row.memory<=0?"—":row.memory+" МБ");
        using(var dialog=new DetailWindow(row.name+"  ·  PID "+row.id,version,path,row.endpoints))dialog.ShowDialog(this);
    }
    LaunchRules restrictions;
    void ManageRules()
    {
        string path=null;
        if(Selected()!=null)
        {
            try { path=ApplicationPath(Selected()); }
            catch(Exception e) { status.Text=e.Message; }
        }
        using(var panel=new RulePanel(restrictions,path,file=>Ask("Ограничить запуск","Запретить запуск этого файла для вашей учётной записи?\r\n"+
            file+"\r\n\r\nПрава останутся изменёнными после закрытия окна. Для снятия откройте «Ограничения» и нажмите "+
            "«Разрешить». До снятия файл нельзя перемещать и обновлять.","Запретить запуск")))panel.ShowDialog(this);
    }
    protected override void StopModule()
    {
        try { if(restrictions!=null)restrictions.Dispose(); }
        finally { base.StopModule(); }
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
        if(!Ask("Закрыть окно","Отправить запрос на закрытие "+row.name+" (PID "+row.id+
            ")? Приложение сможет предложить сохранить изменения. Принудительное завершение отключено.","Запросить закрытие")) return;
        using (var p = Process.GetProcessById(row.id))
        {
            bool critical;
            if (p.StartTime.ToFileTimeUtc() != row.start || p.SessionId != Process.GetCurrentProcess().SessionId ||
                !IsProcessCritical(p.Handle, out critical) || critical || p.HasExited)
                throw new InvalidOperationException("Безопасность закрытия не подтверждена.");
            if (!p.CloseMainWindow()) Warn("Нет доступного окна. Принудительное завершение отключено.");
        }
    }
    sealed class Snapshot
    {
        internal DateTime Time;
        internal Dictionary<int,Row> Rows;
        internal string Warning;
    }
    Snapshot ReadRows()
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
        return new Snapshot { Time=now,Rows=current,Warning=warning };
    }
    async void RefreshRows() { await UpdateRows(); }
    Task UpdateRows()
    {
        if(pending==null || pending.IsCompleted)pending=Measure();
        return pending;
    }
    async Task Measure()
    {
        int version=tickVersion;
        Snapshot snapshot;
        try { snapshot=await Task.Run((Func<Snapshot>)ReadRows); }
        catch(Exception ex) { if(!closing && !IsDisposed)status.Text="Не удалось обновить процессы. "+ex.Message; return; }
        if(closing || IsDisposed || version!=tickVersion) return;
        rows=snapshot.Rows;
        DateTime now=last=snapshot.Time;
        float cpu = (float)Math.Min(100, rows.Values.Sum(x => Math.Max(0, x.cpu)));
        samples.Enqueue(cpu);
        if (samples.Count > 60) samples.Dequeue();
        graph.Invalidate();
        status.Text = "CPU доступных процессов   " + cpu.ToString("F1") + "%   ·   2 мин   ·   " +
            rows.Count + " процессов" + snapshot.Warning;
        Render();
        if (readingGpu && (now - gpuStarted).TotalSeconds > 6)
        {
            foreach (var row in rows.Values) row.gpu = -1;
            status.Text += "   ·   GPU без свежих данных";
        }
        if (!readingGpu && now >= gpuRetry) SampleGpu(rows);
        else if (now < gpuRetry) status.Text += "   ·   GPU недоступен";
    }
    async void SampleGpu(Dictionary<int,Row> sampled)
    {
        readingGpu = true;
        gpuStarted = DateTime.UtcNow;
        try
        {
            var values = await Task.Run(() => ReadGpu());
            if (closing || paused || IsDisposed || !Visible) return;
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
        var ordered = ascending ? rows.Values.OrderBy(r => r.Key(sort)) : rows.Values.OrderByDescending(r => r.Key(sort));
        var filtered = ordered.Where(r => (owners == null || owners.ContainsKey(r.id) && owners[r.id]==r.start) &&
            (r.name + " " + r.id + " " + r.endpoints).IndexOf(filter.Text, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        var ids = new HashSet<int>(filtered.Select(r => r.id));
        var children = filtered.ToLookup(r => tree && ids.Contains(r.parent) && rows[r.parent].start <= r.start ? r.parent : 0);
        var items=new List<Row>();
        Action<Row,int> insert=null;
        insert=(r,depth)=>{
            if(!ids.Remove(r.id))return;
            r.depth=depth;
            items.Add(r);
            if(depth<32)foreach(var child in children[r.id])insert(child,depth+1);
        };
        foreach(var row in children[0])insert(row,0);
        foreach(var row in filtered)insert(row,0);
        view.Replace(items,owners!=null?"Процесс завершён или файл закрыт. Нажмите «Сброс».":"Ничего не найдено.",sort,ascending);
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
                await UpdateRows();
                if(closing || IsDisposed)return;
                owners=new Dictionary<int,long>();
                foreach(var h in holders)
                {
                    long start=((long)h.start.dwHighDateTime<<32)|(uint)h.start.dwLowDateTime;
                    if(rows.ContainsKey(h.pid) && rows[h.pid].start==start && start>0) owners[h.pid]=start;
                }
                filter.Clear();
                Render();
                if (owners.Count == 0) Warn("Restart Manager не обнаружил доступных процессов.");
            }
        }
        catch (Exception e) { Warn(e.Message); }
    }
}
