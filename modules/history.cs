using System;
using System.IO;
using System.Windows.Forms;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Management;
using System.Threading.Tasks;
using System.Net.NetworkInformation;

partial class Tool : MonitorWorkspace
{
    readonly Table<Item> log=new Table<Item>("История событий",
        new[]{"Время","Событие","Приложение","PID","Нагрузка","ОЗУ, МБ"},
        new[]{21,14,30,10,14,11},item=>item.Describe(),
        (a,b)=>a.pid==b.pid && a.start==b.start && a.kind==b.kind && a.time==b.time);
    readonly Search search=new Search("Приложение или PID",228);
    readonly System.Windows.Forms.Timer debounce=new System.Windows.Forms.Timer { Interval=250 };
    readonly string options=Path.Combine(Root,"history.options");
    bool sampling;
    int sampleVersion;
    ManagementEventWatcher starts,stops;
    ProcessTransitions transitions;
    readonly List<string> deviceEvents=new List<string>();
    ActivityBanner activity;
    int order;
    bool ascending;
    bool navigating;
    readonly Label summary = new Label { Dock = DockStyle.Top, Height = 32, AutoEllipsis = true };
    ResourcePane resources;
    DateTime nextResourceScan;
    int resourcePeriod=-1;
    readonly MediaChoice period=new MediaChoice("Интервал",134,"15 минут","1 час","24 часа","7 дней");
    readonly string folder = Path.Combine(Root, "history");
    readonly string disabled = Path.Combine(Root, "history.off");
    readonly int[] minutes = { 15, 60, 1440, 10080 };
    Dictionary<string, long[]> bytes = new Dictionary<string, long[]>();
    static readonly CultureInfo inv = CultureInfo.InvariantCulture;
    Dictionary<int, Entry> previous = new Dictionary<int, Entry>();
    Button toggle;
    bool recording, loading, initialized;
    int filter;
    long filterStart;
    volatile int version;
    DateTime last = DateTime.UtcNow, nextTrim, nextMaintenance;
    long availableLogBytes;
    double peak;
    Task<Dictionary<int,double>> gpuTask;
    DateTime gpuStarted, gpuRetry, earliestGpu;
    IntPtr query, disk, diskRead, diskWrite, cpuClock;
    double[] overlayDetails=new double[7];
    class Entry
    {
        public string name;
        public long start, ram;
        public double elapsed;
        public bool inaccessible;
        public ProcessTotals counters;
        public double cpu=-1,gpu=-1,io=-1;
    }
    class Item
    {
        public int pid;
        public long start;
        public DateTime time;
        public string line, kind, name;
        public bool estimated;
        public bool CanOpen { get { return !estimated && start>0 && kind!="Выход"; } }
        public string Load
        {
            get
            {
                if(load<0)return "—";
                return kind=="Пик" || kind=="Срез" ? "CPU "+load.ToString("F1")+"%" :
                    kind=="GPU" ? "GPU "+load.ToString("F1")+"%" : "—";
            }
        }
        public object Key(int column)
        {
            switch(column)
            {
                case 1:return kind;
                case 2:return name;
                case 3:return pid;
                case 4:return load;
                case 5:return ram;
                default:return time;
            }
        }
        public double cpu, load;
        public long ram;
        public string[] Describe()
        {
            return new[]{time.ToLocalTime().ToString("dd.MM HH:mm:ss"),kind,name,pid.ToString(),
                Load,
                ram<=0?"—":ram.ToString("N0")};
        }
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
        catch (NotImplementedException) { return null; }
        catch (PlatformNotSupportedException) { return null; }
        return result.Count == 0 ? null : result;
    }
    readonly MediaCheck alerts=new MediaCheck("Камера и микрофон",204);
    readonly ToolTip explanations=new ToolTip { InitialDelay=420,AutoPopDelay=10000 };
    readonly Label devices = new Label { Dock = DockStyle.Top, Height = 30, AutoEllipsis = true };

    CameraActivity camera;
    readonly Dictionary<int,Entry> micUsers=new Dictionary<int,Entry>(), cameraUsers=new Dictionary<int,Entry>();
    string micState, cameraState;
    int alertVersion;
    DateTime cameraDeadline;
    bool polling;
    void DisplayDevices()
    {
        devices.Visible=alerts.Checked;
        devices.Text=alerts.Checked ? "Вход аудио · " + micState + "     Камера · " + cameraState : "";
    }
    void StopAlerts()
    {
        alertVersion++;
        if (camera != null) { camera.Dispose(); camera = null; }
        if(activity!=null)activity.Dismiss();
        micUsers.Clear();
        cameraUsers.Clear();
    }
    void ChangeAlerts()
    {
        StopAlerts();
        if (alerts.Checked)
        {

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
    static Entry Session(int pid)
    {
        if(pid>0)
        {
            try
            {
                using(var p=Process.GetProcessById(pid))
                    return new Entry { name=ProcessTransitions.Clean(p.ProcessName),start=p.StartTime.ToFileTimeUtc() };
            }
            catch(ArgumentException) {}
            catch(InvalidOperationException) {}
            catch(System.ComponentModel.Win32Exception) {}
        }
        return new Entry { name="Неизвестный источник" };
    }
    void Report(bool video,HashSet<int> users)
    {
        string state="нет данных";
        if(users!=null)
        {
            var current=video?cameraUsers:micUsers;
            var messages=new List<string>();
            string source=video?"Камера":"Микрофон";
            DateTime now=DateTime.UtcNow;
            Action<int,Entry,bool> changed=(id,session,on)=>{
                if(on)messages.Add(source+"   ·   "+session.name+(id>0?"   ·   "+id:""));
                if(id>0 && recording && deviceEvents.Count<256)
                    deviceEvents.Add(String.Join("\t",now.ToString("yyyyMMddHHmmss",inv),source+(on?" +":" −"),
                        id.ToString(),session.start.ToString(),session.name,"0","0"));
            };
            foreach(var pair in current.ToArray())
                if(!users.Contains(pair.Key)) { changed(pair.Key,pair.Value,false); current.Remove(pair.Key); }
            foreach(int id in users)
            {
                Entry old,next=Session(id);
                if(current.TryGetValue(id,out old))
                {
                    if(next.start==0 || next.start==old.start)continue;
                    if(old.start!=0)changed(id,old,false);
                }
                current[id]=next;
                changed(id,next,true);
            }
            if(messages.Count>0 && launchAlerts && (video?noticeRules.Camera:noticeRules.Microphone))
                activity.Offer(messages);
            state=users.Count==0?"нет активных потоков":String.Join(", ",current.Select(p=>p.Value.name+
                (p.Key>0?" ("+p.Key+")":"")));
        }
        if(video)cameraState=state;
        else micState=state;
        DisplayDevices();
    }
    readonly Chart timeline=new Chart { Dock=DockStyle.Top,Height=74,Cursor=Cursors.Cross };
    readonly Label caption = new Label { Dock = DockStyle.Top, Height = 24, AutoEllipsis = true };
    readonly MediaChoice kind=new MediaChoice("События",171,"Все события","Запуски","Завершения","Пики ЦП","Пики GPU",
        "Камера","Микрофон","Срезы","Активность");
    static readonly string[] kinds={ "", "Запуск", "Выход", "Пик", "GPU", "Камера", "Микрофон", "Срез", "Активность" };
    static bool OfKind(Item item,string kind)
    {
        if(kind=="Активность")return item.kind!="Пик" && item.kind!="GPU" && item.kind!="Срез";
        return kind=="" || item.kind==kind || item.kind.StartsWith(kind+" ",StringComparison.Ordinal);
    }
    const int Buckets = 144;
    Item[] peaks = new Item[Buckets];
    RunCounts runs=new RunCounts(Buckets);
    DateTime rangeStart, rangeEnd, visibleUntil;
    int selectedBin=-1,lastBin=-1,hoverBin=-1,anchorBin=-1;
    int BinAt(int x) { return Math.Max(0,Math.Min(Buckets-1,x*Buckets/Math.Max(1,timeline.Width))); }
    void Unselect() { selectedBin=lastBin=anchorBin=-1; timeline.Invalidate(); }
    static int Bin(DateTime point, DateTime first, DateTime end)
    {
        if (point < first || point > end || end <= first) return -1;
        return Math.Min(Buckets-1,(int)((point-first).TotalSeconds / (end-first).TotalSeconds * Buckets));
    }
    static int VisibleBin(DateTime point,DateTime first,DateTime end,DateTime latest)
    {
        if(point>end && point<=latest && end>first)return Buckets-1;
        return Bin(point,first,end);
    }
    void NextRun(int direction)
    {
        if(loading || anchorBin>=0 || runs.Peak==0)return;
        int start=direction<0?(selectedBin>=0?selectedBin:Buckets):lastBin;
        int next=runs.Next(start,direction);
        if(next<0)return;
        selectedBin=lastBin=next;
        log.ToStart();
        LoadHistory();
    }
    void PaintTimeline(object sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        int w = timeline.ClientSize.Width, h = timeline.ClientSize.Height;
        int top=runs.Peak==0?h:peaks.Any(p=>p!=null && p.load>0)?h/2:0;
        Color started=MediaStyle.Dark?Color.Turquoise:Color.Teal;
        Color ended=MediaStyle.Dark?Color.LightSalmon:Color.Firebrick;
        using (var fill = new SolidBrush(Accent))
        using (var hover = new SolidBrush(Color.FromArgb(65, Accent)))
        using (var axis = new Pen(Color.FromArgb(55, Ink)))
        {
            if(top>0)for (int i=1;i<=4;i++) g.DrawLine(axis,0,(top-1)*i/4,w,(top-1)*i/4);
            for (int i=0;i<Buckets;i++)
            {
                float x = w*i/(float)Buckets, width = w/(float)Buckets;
                if ((i>=selectedBin && i<=lastBin) || i==hoverBin) g.FillRectangle(hover,x,0,width,h);
                var item = peaks[i];
                if (item == null || item.kind=="Запуск" || item.kind=="Выход") continue;
                int baseline=top>0?top:h;
                float height = Math.Max(3, (float)Math.Min(100,item.load)*(baseline-2)/100);
                g.FillRectangle(item.kind == "GPU" ? Brushes.SteelBlue : fill,x,baseline-height,Math.Max(1,width-1),height);
            }
            runs.Draw(g,top,w,h-top,started,ended,axis.Color);
        }
    }
    void TimelineCaption(int i)
    {
        if(i<0 && selectedBin>=0 && rangeEnd>rangeStart)
        {
            long length=(rangeEnd-rangeStart).Ticks;
            DateTime stop=lastBin==Buckets-1?visibleUntil:rangeStart.AddTicks(length*(lastBin+1)/Buckets);
            caption.Text="Интервал   "+rangeStart.AddTicks(length*selectedBin/Buckets).ToLocalTime().ToString("dd.MM HH:mm:ss")+
                "  —  "+stop.ToLocalTime().ToString("dd.MM HH:mm:ss")+
                "   ·   "+(runs.Peak==0?"правый клик сбрасывает выбор":runs.Summary(selectedBin,lastBin));
        }
        else if(i<0 || rangeEnd<=rangeStart)
            caption.Text=runs.Peak>0?runs.Summary(0,Buckets-1)+"     ·     Alt + ← / → к событиям     ·     ПКМ сбрасывает выбор":
                "";
        else
        {
            DateTime point = rangeStart.AddTicks((rangeEnd-rangeStart).Ticks*i/Buckets);
            string when=point.ToLocalTime().ToString("dd.MM HH:mm:ss");
            if(runs.Total(i,i,true)+runs.Total(i,i,false)>0)
                caption.Text=when+"    "+runs.Summary(i,i)+(peaks[i]==null?"":"    ·    "+peaks[i].name+
                    (peaks[i].Load=="—"?"":"   "+peaks[i].Load));
            else caption.Text=peaks[i]==null?when+"   ·   нет записей":peaks[i].line;
        }
        timeline.AccessibleDescription=caption.Text;
    }
    readonly SignatureCache signatures=new SignatureCache();
    readonly Queue<Item> pendingNotices=new Queue<Item>();
    int noticeVersion;
    bool verifyingNotices;

    void ResetNotices()
    {
        noticeVersion++;
        pendingNotices.Clear();
    }

    void NotifyProcesses(List<string> records)
    {
        if(!launchAlerts || !recording || !ActivityBanner.Allowed())return;
        foreach(var item in records.Select(Parse).Where(x=>x!=null && noticeRules.Accept(x.kind,x.name)))
        {
            if(pendingNotices.Count>=9)pendingNotices.Dequeue();
            pendingNotices.Enqueue(item);
        }
        if(pendingNotices.Count>0 && !verifyingNotices)PublishNotices();
    }

    async void PublishNotices()
    {
        verifyingNotices=true;
        try
        {
            while(!closing && recording && launchAlerts && pendingNotices.Count>0)
            {
                int versionAtRequest=noticeVersion;
                var items=new List<Item>(3);
                while(items.Count<3 && pendingNotices.Count>0)items.Add(pendingNotices.Dequeue());
                var status=await Task.Run(()=>items.Select(item=>{
                    if(item.kind!="Запуск")return (SignatureStatus?)null;
                    if(item.estimated || item.start<=0)return SignatureStatus.Unknown;
                    var path=ProcessTotals.ExecutablePath(item.pid,item.start);
                    return path==null?SignatureStatus.Unknown:signatures.Check(path);
                }).ToArray());
                if(closing || IsDisposed || versionAtRequest!=noticeVersion || !recording || !launchAlerts)
                    continue;
                var accepted=items.Select((item,index)=>new {Item=item,Signature=status[index]})
                    .Where(entry=>noticeRules.AcceptSignature(entry.Signature))
                    .Select(entry=>new ActivityBanner.Notice(
                        entry.Item.name,entry.Item.kind=="Запуск",
                        entry.Item.start>0?(Action)(()=>FocusRun(entry.Item)):Activity,entry.Signature,
                        ()=>MuteLaunch(entry.Item.name), "PID "+entry.Item.pid)).ToArray();
                if(accepted.Length>0)activity.OfferProcesses(accepted);
            }
        }
        catch(Exception e)
        {
            pendingNotices.Clear();
            if(!closing)Console.Error.WriteLine("Оповещения о запуске: "+e.Message);
        }
        finally { verifyingNotices=false; }
    }

    void Activity()
    {
        if(closing || IsDisposed)return;
        navigating=true;
        try
        {
            filter=0;
            filterStart=0;
            Unselect();
            order=0;
            ascending=false;
            log.ToStart();
            search.Edit.Clear();
            debounce.Stop();
            kind.SelectedIndex=kinds.Length-1;
        }
        finally { navigating=false; }
#if HISTORY_COMBINED
        OpenHistoryTab();
#else
        Open();
#endif
    }
    void SaveOptions()
    {
        try
        {
            string temp=options+"."+Guid.NewGuid().ToString("N")+".part";
            try
            {
                File.WriteAllText(temp,(alerts.Checked?"1":"0")+(launchAlerts?"1":"0")+period.SelectedIndex);
                if(File.Exists(options)) File.Replace(temp,options,null); else File.Move(temp,options);
            }
            finally { if(File.Exists(temp))File.Delete(temp); }
        }
        catch(Exception e) { summary.Text="Параметры не сохранены. "+e.Message; }
    }
    void StopWatching()
    {
        transitions=null;
        ResetNotices();
        foreach(var watcher in new[]{starts,stops})
        {
            if(watcher==null)continue;
            try { watcher.Dispose(); }
            catch(Exception e) { Console.Error.WriteLine("Остановка наблюдения. "+e.Message); }
        }
        starts=stops=null;
    }
    void WatchProcesses()
    {
        StopWatching();
        if(activity!=null)activity.Dismiss();
        if(!recording || closing)return;
        try
        {
            // Callbacks enqueue bounded metadata only. The UI drains it once per
            // sample rather than scheduling one UI invocation for each process.
            var source=new ProcessTransitions();
            var first=starts=new ManagementEventWatcher("SELECT * FROM Win32_ProcessStartTrace");
            stops=new ManagementEventWatcher("SELECT * FROM Win32_ProcessStopTrace");
            EventArrivedEventHandler callback=(sender,args)=>{
                try
                {
                    var item=args.NewEvent;
                    DateTime stamp=DateTime.FromFileTimeUtc(Convert.ToInt64(item["TIME_CREATED"]));
                    source.Post(stamp,Convert.ToInt32(item["ProcessID"]),Convert.ToString(item["ProcessName"]),sender==first);
                }
                catch(Exception e) { if(!closing)Console.Error.WriteLine(e.Message); }
            };
            starts.EventArrived+=callback;
            stops.EventArrived+=callback;
            starts.Start();
            stops.Start();
            transitions=source;
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine("Уведомления по опросу. "+ex.Message);
            StopWatching();
        }
    }
#if HISTORY_COMBINED
    readonly Panel historyPage=new Panel { Dock=DockStyle.Fill };
    TasksWorkspace tasksPage;
    MediaButton historyTab,tasksTab;
    MediaButton servicesTab,startupTab,framesTab;
    Control servicesPage,startupPage,framesPage;
    bool processesSelected;

    internal bool ProcessesSelected { get { return processesSelected; } }

    void SelectWorkspace(bool processes)
    {
        processesSelected=processes;
        historyTab.Highlighted=!processes;
        tasksTab.Highlighted=processes;
        if(overlayTab!=null)overlayTab.Highlighted=false;
        if(overlayPage!=null)overlayPage.Visible=false;
        if(servicesPage!=null)servicesPage.Hide();
        if(startupPage!=null)startupPage.Hide();
        if(framesPage!=null)framesPage.Hide();
        servicesTab.Highlighted=startupTab.Highlighted=framesTab.Highlighted=false;
        historyPage.Visible=!processes;
        tasksPage.Visible=processes;
        Open();
    }

    void OpenHistoryTab() { SelectWorkspace(false); }
    void OpenTasksTab() { SelectWorkspace(true); }
    void OpenSystemPage(bool startup)
    {
        processesSelected=false;
        historyPage.Hide();
        tasksPage.Hide();
        overlayPage.Hide();
        historyTab.Highlighted=tasksTab.Highlighted=overlayTab.Highlighted=framesTab.Highlighted=false;
        if(framesPage!=null)framesPage.Hide();
        startupTab.Highlighted=startup;
        servicesTab.Highlighted=!startup;
        if(startup)
        {
            if(servicesPage!=null)servicesPage.Hide();
            if(startupPage==null)
            {
                startupPage=TasksWorkspace.StartupPage();
                Controls.Add(startupPage);Controls.SetChildIndex(startupPage,0);
            }
            startupPage.Show();
        }
        else
        {
            if(startupPage!=null)startupPage.Hide();
            if(servicesPage==null)
            {
                servicesPage=TasksWorkspace.ServicesPage();
                Controls.Add(servicesPage);Controls.SetChildIndex(servicesPage,0);
            }
            servicesPage.Show();
        }
    }
    void OpenFramePage()
    {
        processesSelected=false;
        historyPage.Hide();
        tasksPage.Hide();
        overlayPage.Hide();
        if(startupPage!=null)startupPage.Hide();
        if(servicesPage!=null)servicesPage.Hide();
        historyTab.Highlighted=tasksTab.Highlighted=overlayTab.Highlighted=startupTab.Highlighted=servicesTab.Highlighted=false;
        framesTab.Highlighted=true;
        if(framesPage==null)
        {
            framesPage=new FrameAnalysis();
            Controls.Add(framesPage);Controls.SetChildIndex(framesPage,0);
        }
        framesPage.Show();
    }
#endif
    bool HistoryVisible
    {
        get {
#if HISTORY_COMBINED
            return Visible && historyPage.Visible;
#else
            return Visible;
#endif
        }
    }

    protected override void StartModule()
    {
        activity=new ActivityBanner(Activity);
#if HISTORY_COMBINED
        Hotkey(Keys.I,OpenHistoryTab);
        Hotkey(Keys.T,OpenTasksTab);
        Hotkey(Keys.O,OpenOverlayTab);
        Text="sTools · Диспетчер задач";
#else
        Hotkey(Keys.I,Open);
        Text="sTools · История приложений    ·    "+HotkeyLabel(Keys.I);
#endif
        Size=new Size(1110,730);
        MinimumSize=new Size(750,570);
        Padding=new Padding(17);
        if(File.Exists(options))
        {
            string preferences=new FileInfo(options).Length==3?File.ReadAllText(options):"";
            if(preferences.Length==3 && (preferences[0]=='1' || preferences[0]=='0') &&
                (preferences[1]=='1' || preferences[1]=='0') && preferences[2]>='0' && preferences[2]<='3')
            {
                period.SelectedIndex=preferences[2]-'0';
                alerts.Checked=true;
                launchAlerts=preferences[1]=='1';
            }
        }
        alerts.Checked=true;
        try { noticeRules=LaunchFilter.Read(filterFile); activity.DisplayName=noticeRules.Monitor; }
        catch(Exception e)
        {
            launchAlerts=false;
            Shown+=delegate { Warn(e.Message+" Оповещения выключены."); };
        }
        var buttons=MediaStyle.Row();
        period.SelectedIndexChanged+=delegate { SaveOptions(); Unselect(); LoadHistory(); };
        kind.SelectedIndexChanged+=delegate { if(navigating)return; log.ToStart(); Unselect(); LoadHistory(); };
        search.Edit.TextChanged+=delegate {
            if(navigating)return;
            filter=0;filterStart=0;
            debounce.Stop();debounce.Start();
        };
        debounce.Tick+=delegate { debounce.Stop(); log.ToStart(); Unselect(); LoadHistory(); };
        var reset=Command("Сброс",91,delegate {
            Unselect(); filter=0; filterStart=0; search.Edit.Clear(); debounce.Stop(); log.ToStart(); order=0; ascending=false;
            if(kind.SelectedIndex==0)LoadHistory(); else kind.SelectedIndex=0;
        });
        var context=new ContextMenuStrip();
        var details=context.Items.Add("Сведения",null,(s,e)=>Details());
        var only=context.Items.Add("Только этот PID",null,(s,e)=>FocusRun(log.SelectedItem));
        var jump=context.Items.Add("К запущенному процессу",null,(s,e)=>GoToProcess());
        log.Disposed+=delegate {context.Dispose();};
        log.RowMenu=(item,location)=>{
            details.Enabled=true;only.Enabled=item.start>0;jump.Enabled=item.CanOpen;
            context.Show(log,location);
        };
        log.Sort=col=>{ ascending=order==col?!ascending:col==1 || col==2; order=col; Render(log.Snapshot()); };
        log.Tint=(item,col)=>col!=1 ? Ink : item.kind=="Пик"?MediaStyle.Accent:
            item.kind=="GPU"?Color.SteelBlue:item.kind=="Запуск" || item.kind.EndsWith("+")?
                (MediaStyle.Dark?Color.Turquoise:Color.Teal):MediaStyle.Sub;
        log.DoubleClick+=delegate { if(log.SelectedItem!=null)Details(); };
        toggle=Command("Запись",176,Toggle);
        notices=Command("Оповещения",135,ConfigureLaunches);
        Connect("history");
        buttons.Controls.AddRange(new Control[]{search,kind,period,reset});
        var journal=MediaStyle.Row();
        var saveCsv=Command("↓",36,()=>log.Export(this,"history"));
        saveCsv.AccessibleName="Скачать CSV";
        var clear=Command("×",36,ClearHistory);
        clear.AccessibleName="Очистить историю";
        explanations.SetToolTip(saveCsv,"Скачать CSV");
        explanations.SetToolTip(clear,"Очистить историю");
        journal.Controls.AddRange(new Control[]{toggle,notices,saveCsv,clear});
        explanations.SetToolTip(notices,"Выбрать события для уведомлений и исключить отдельные приложения.");
        alerts.CheckedChanged+=delegate { SaveOptions(); ChangeAlerts(); };

        timeline.Paint+=PaintTimeline;
        timeline.AccessibleName="История запусков и завершений";
        timeline.MouseMove+=(s,e)=>{
            int bin=BinAt(e.X);
            if(bin==hoverBin)return;
            hoverBin=bin;
            if(anchorBin>=0)
            {
                selectedBin=Math.Min(anchorBin,bin);
                lastBin=Math.Max(anchorBin,bin);
            }
            timeline.Invalidate();
            TimelineCaption(bin);
        };
        timeline.MouseLeave+=delegate { hoverBin=-1; timeline.Invalidate(); TimelineCaption(-1); };
        timeline.MouseDown+=(s,e)=>{
            if(loading || rangeEnd<=rangeStart)return;
            if(e.Button==MouseButtons.Right) { Unselect(); LoadHistory(); return; }
            if(e.Button!=MouseButtons.Left)return;
            anchorBin=selectedBin=lastBin=BinAt(e.X);
            timeline.Invalidate();
        };
        timeline.MouseUp+=(s,e)=>{
            if(anchorBin<0 || e.Button!=MouseButtons.Left)return;
            selectedBin=Math.Min(anchorBin,BinAt(e.X));
            lastBin=Math.Max(anchorBin,BinAt(e.X));
            anchorBin=-1;
            log.ToStart();
            resources.Reset();
            LoadHistory();
        };
        TimelineCaption(-1);
        foreach(var label in new[]{summary,caption,devices})
        {
            label.TextAlign=ContentAlignment.MiddleLeft;
            label.Padding=new Padding(4,0,4,0);
            label.ForeColor=MediaStyle.Sub;
            label.UseMnemonic=false;
        }
        var body=new Panel { Dock=DockStyle.Fill };
        summary.Dock=DockStyle.Bottom;
        timeline.Dock=DockStyle.Bottom;
        caption.Dock=DockStyle.Bottom;
        resources=new ResourcePane(
            member=>{resources.Reset();ReceiveProcess(member.Id,member.Start);},
            member=>Jump(new Item { pid=member.Id,start=member.Start,name=member.Name }));
        resources.SnapshotChanged+=snapshot=>{
            log.Visible=!snapshot;
            summary.Visible=!snapshot;
            resources.TableView.Visible=snapshot;
        };
        resources.TableView.Visible=false;
        body.Controls.AddRange(new Control[]{resources.TableView,log,summary,caption,timeline,resources});
        EventHandler resize=delegate {
            int em=body.Font.Height;
            timeline.Height=Math.Max(2*em,Math.Min(5*em,body.Height/9));
            resources.Height=Math.Max(6*em,Math.Min(13*em,body.Height/3));
        };
        body.SizeChanged+=resize;
        body.FontChanged+=resize;
#if HISTORY_COMBINED
        historyPage.Controls.AddRange(new Control[]{body,devices,buttons,journal});
        tasksPage=new TasksWorkspace(ReceiveProcess) { Visible=false };
        var tabs=MediaStyle.Row();
        historyTab=Command("История",148,OpenHistoryTab);
        tasksTab=Command("Процессы",148,OpenTasksTab);
        historyTab.Highlighted=true;
        explanations.SetToolTip(historyTab,HotkeyLabel(Keys.I));
        explanations.SetToolTip(tasksTab,HotkeyLabel(Keys.T));
        overlayTab=Command("Оверлей",148,OpenOverlayTab);
        startupTab=Command("Автозагрузка",145,()=>OpenSystemPage(true));
        servicesTab=Command("Службы",105,()=>OpenSystemPage(false));
        framesTab=Command("FPS",79,OpenFramePage);
        overlayPage=OverlaySettings();
        tabs.Controls.AddRange(new Control[]{historyTab,tasksTab,servicesTab,startupTab,framesTab,overlayTab});
        Controls.AddRange(new Control[]{historyPage,tasksPage,overlayPage,tabs});
#else
        Controls.AddRange(new Control[]{body,devices,buttons,journal});
#endif
        KeyPreview=true;
        KeyDown+=(s,e)=> {
#if HISTORY_COMBINED
            if(processesSelected) { tasksPage.MonitorKey(e); return; }
#endif
            if(e.Control && e.KeyCode==Keys.F) { search.Edit.Focus(); search.Edit.SelectAll(); e.SuppressKeyPress=true; }
            if(e.Alt && (e.KeyCode==Keys.Left || e.KeyCode==Keys.Right))
            {
                NextRun(e.KeyCode==Keys.Left?-1:1);
                e.SuppressKeyPress=true;
            }
            if(e.KeyCode==Keys.Escape && selectedBin>=0) { Unselect(); LoadHistory(); e.SuppressKeyPress=true; }
        };
        Directory.CreateDirectory(folder);
        recording=true;
        ChangeAlerts();
        UpdateMode();
        Sample();
        Every(3000,Sample);
        Every(3000,PollAudio);
    }
    protected override void ReceiveProcess(int pid,long started)
    {
        navigating=true;
        try { search.Edit.Clear(); } finally { navigating=false; }
        filter=pid;
        filterStart=started;
        debounce.Stop();
        Unselect();
        log.ToStart();
        navigating=true;
        try { kind.SelectedIndex=0; } finally { navigating=false; }
#if HISTORY_COMBINED
        OpenHistoryTab();
#else
        Open();
#endif
    }
    protected override void Open()
    {
        Reveal();
#if HISTORY_COMBINED
        if(processesSelected) { tasksPage.ActivateView(); return; }
        if((overlayPage!=null && overlayPage.Visible) || (servicesPage!=null && servicesPage.Visible) ||
            (startupPage!=null && startupPage.Visible) || (framesPage!=null && framesPage.Visible))return;
#endif
        LoadHistory();
    }
    protected override void StopModule()
    {
#if HISTORY_COMBINED
        if(tasksPage!=null)tasksPage.StopEmbedded();
        if(framesPage!=null)framesPage.Dispose();
        if(overlay!=null){overlay.Dispose();overlay=null;}
#endif
        base.StopModule();
        version++; sampleVersion++;
        debounce.Dispose();
        explanations.Dispose();
        WatchProcesses();
        StopAlerts();
        if(activity!=null)activity.Dispose();
        if(query!=IntPtr.Zero) PdhCloseQuery(query);
    }
    void Toggle()
    {
        if (recording) File.WriteAllText(disabled, "off");
        else File.Delete(disabled);
        recording = !recording;
        if(!recording)ReportCardReading(-1);
        UpdateMode();
        Sample();
        LoadHistory();
    }
    void UpdateMode()
    {
        gpuTask = null;
        gpuRetry = DateTime.MinValue;
        previous.Clear();
        nextFrame=DateTime.MinValue;
        deviceEvents.Clear();
        bytes.Clear();
        initialized = false;
        NoticeCaption();
        sampleVersion++;
        WatchProcesses();
        toggle.Text = recording ? "Отключить запись" : "Включить запись";
        if(!recording)resources.Live(null);
        if (!recording && query != IntPtr.Zero)
        {
            PdhCloseQuery(query);
            disk = diskRead = diskWrite = cpuClock = query = IntPtr.Zero;
        }
        if (recording && query==IntPtr.Zero && PdhOpenQueryW(null, IntPtr.Zero, out query)==0)
        {
            PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Bytes/sec",IntPtr.Zero,out disk);
            PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Read Bytes/sec",IntPtr.Zero,out diskRead);
            PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Write Bytes/sec",IntPtr.Zero,out diskWrite);
            PdhAddEnglishCounterW(query, @"\Processor Information(_Total)\Processor Frequency",IntPtr.Zero,out cpuClock);
        }
    }
    void ClearHistory()
    {
        if(!Ask("Очистить историю","Удалить сохранённую историю за все интервалы? Это действие нельзя отменить.","Удалить историю"))return;
        sampleVersion++;
        version++;
        loading = false;
        earliestGpu=DateTime.UtcNow;
        previous.Clear();
        initialized=false;
        bytes.Clear();
        deviceEvents.Clear();
        WatchProcesses();
        foreach (var file in Files().Concat(Files("perf"))) file.Delete();
        nextMaintenance=DateTime.MinValue;
        nextFrame=DateTime.MinValue;
        File.Delete(Path.Combine(Root, "activity.log"));
        log.Replace(new Item[0],"История очищена");
        resources.SetSeries(null);
        nextResourceScan=DateTime.MinValue;
        peak = 0;
        Unselect();
        Array.Clear(peaks,0,peaks.Length);
        runs=new RunCounts(Buckets);
        TimelineCaption(-1);
        timeline.Invalidate();
        summary.Text = "История очищена";
    }
    void FocusRun(Item item)
    {
        if(item==null || item.start<=0)return;
        ReceiveProcess(item.pid,item.start);
    }
    void Details()
    {
        var item=log.SelectedItem;
        if(item==null)return;
        using(var dialog=new StoryWindow(item,Files().Concat(Files("perf")).ToArray(),DateTime.UtcNow.AddMinutes(-minutes[period.SelectedIndex])))
        {
            var action=dialog.ShowDialog(this);
            if(action==DialogResult.OK)FocusRun(item);
            else if(action==DialogResult.Yes)Jump(item);
            else if(action==DialogResult.Retry)
            {
                filter=0;
                filterStart=0;
                Unselect();
                search.Edit.Text=item.name;
                debounce.Stop();
                log.ToStart();
                if(kind.SelectedIndex==0)LoadHistory(); else kind.SelectedIndex=0;
            }
        }
    }
    sealed class StoryWindow : Orbit
    {
        readonly Item selected;
        readonly Label summary=new Label { Dock=DockStyle.Top,Height=75,UseMnemonic=false,
            TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true };
        readonly Table<Item> list=new Table<Item>("События запуска",new[]{"Время","Событие","Нагрузка","ОЗУ, МБ"},
            new[]{31,28,24,17},item=>{
                var values=item.Describe();
                return new[]{values[0],values[1],values[4],values[5]};
            },(a,b)=>a.time==b.time && a.kind==b.kind);
        readonly FileInfo[] files;
        readonly DateTime from;
        readonly MediaButton jump;
        volatile bool cancelled;
        public StoryWindow(Item chosen,FileInfo[] paths,DateTime first)
        {
            selected=chosen;
            files=paths;
            from=first;
            Text=chosen.name+"   ·   PID "+chosen.pid;
            FormBorderStyle=FormBorderStyle.FixedToolWindow;
            Padding=new Padding(18,0,18,16);
            ClientSize=new Size(676,424);
            summary.Text=chosen.line+"\r\nЧитаю события выбранного запуска…";
            var actions=MediaStyle.Row();
            actions.Dock=DockStyle.Bottom;
            jump=new MediaButton("К процессу",142,()=>DialogResult=DialogResult.Yes);
            jump.Enabled=false;
            var filter=new MediaButton("Этот запуск",154,()=>DialogResult=DialogResult.OK,true) { Enabled=chosen.start>0 };
            var search=new MediaButton("Все запуски",144,()=>DialogResult=DialogResult.Retry);
            var done=new MediaButton("Закрыть",125,()=>DialogResult=DialogResult.Cancel);
            actions.Controls.AddRange(new Control[]{filter,search,jump,done});
            Controls.AddRange(new Control[]{list,summary,actions});
            CancelButton=done;
            FormClosing+=delegate { cancelled=true; };
            Shown+=delegate { Read(); };
        }
        async void Read()
        {
            try
            {
                var history=await Task.Run(delegate {
                    var recent=new Queue<Item>();
                    DateTime? finished=null;
                    int count=0;
                    double cpu=-1,gpu=-1;
                    long ram=0;
                    if(selected.start>0)
                    foreach(var item in Entries(files,from,selected.pid,selected.start,()=>cancelled))
                    {
                        if(cancelled)return null;
                        if(item.estimated!=selected.estimated || !String.Equals(item.name,selected.name,StringComparison.OrdinalIgnoreCase))continue;
                        count++;
                        if(item.kind=="Пик" || item.kind=="Срез")cpu=Math.Max(cpu,item.load);
                        if(item.kind=="GPU")gpu=Math.Max(gpu,item.load);
                        ram=Math.Max(ram,item.ram);
                        if(item.kind=="Выход")finished=item.time;
                        recent.Enqueue(item);
                        if(recent.Count>1500)recent.Dequeue();
                    }
                    if(recent.Count==0) { count=1; recent.Enqueue(selected); }
                    bool live=false;
                    if(selected.CanOpen && finished==null)
                    {
                        try { using(var p=Process.GetProcessById(selected.pid))live=p.StartTime.ToFileTimeUtc()==selected.start; }
                        catch(InvalidOperationException) {}
                        catch(ArgumentException) {}
                        catch(System.ComponentModel.Win32Exception) {}
                    }
                    return new { recent,finished,live,cpu,gpu,ram,count };
                });
                if(cancelled || IsDisposed || history==null)return;
                jump.Enabled=history.live;
                string started=selected.start>0 && selected.start<=DateTime.UtcNow.ToFileTimeUtc()?
                    DateTime.FromFileTimeUtc(selected.start).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"):"неизвестен";
                string state=history.finished.HasValue?
                    "Завершён   "+history.finished.Value.ToLocalTime().ToString("dd.MM HH:mm:ss"):
                    history.live?"Сейчас работает":"Недоступен";
                summary.Text="Запуск   "+started+"     ·     "+state+(selected.estimated?"     ·     WMI":"")+
                    "\r\nСобытий   "+history.count+"     ·     Пики за период    CPU "+Percent(history.cpu)+"    GPU "+Percent(history.gpu)+
                    "    ОЗУ "+(history.ram>0?history.ram+" МБ":"—");
                list.Replace(history.recent.Reverse().OrderByDescending(x=>x.time),"Нет событий.");
            }
            catch(Exception e) { if(!cancelled && !IsDisposed)summary.Text="Ошибка журнала. "+e.Message; }
        }
        static string Percent(double value) { return value<0?"—":value.ToString("F1")+"%"; }
    }
    void GoToProcess() { Jump(log.SelectedItem); }
    void Jump(Item item)
    {
        if(item==null || !item.CanOpen) { Warn("Программа уже завершена или время запуска неизвестно."); return; }
        try
        {
            using(var process=Process.GetProcessById(item.pid))
            {
                if(process.StartTime.ToFileTimeUtc()!=item.start)throw new InvalidOperationException("Исходный процесс уже завершён.");
#if HISTORY_COMBINED
                OpenTasksTab();
                tasksPage.FocusProcess(item.pid,item.start);
#else
                if(!bridge.Notify("tasks",item.pid,item.start))Warn("Включите модуль «Процессы» в каталоге.");
#endif
            }
        }
        catch(ArgumentException) { Warn("Программа уже завершена. Нажмите «Сведения» для просмотра её истории."); }
    }
    IEnumerable<FileInfo> Files(string extension="tsv")
    {
        return new DirectoryInfo(folder).EnumerateFiles("??????????."+extension).Where(f =>
            f.Name.Length==11+extension.Length && f.Name.Take(10).All(Char.IsDigit) &&
            (f.Attributes&FileAttributes.ReparsePoint)==0).OrderBy(f => f.Name);
    }
    void Trim(DateTime now, int added)
    {
        // Avoid enumerating up to 336 hourly files on every sample.
        if(now<nextMaintenance && availableLogBytes>=added) { availableLogBytes-=added;return; }
        var files = Files().Concat(Files("perf")).OrderBy(f=>f.Name).ToArray();
        long total = files.Sum(f => f.Length) + added;
        foreach (var file in files)
        {
            if (file.LastWriteTimeUtc >= now.AddDays(-7) && total <= 250L * 1024 * 1024) break;
            total -= file.Length;
            file.Delete();
        }
        availableLogBytes=250L*1024*1024-total;
        nextMaintenance=now.AddMinutes(1);
    }
    // In a focused run view, merge recorded leaders and regular process
    // events one hour at a time. A peak in the event file supersedes the
    // matching sample. Do not mix another use of this PID into the run.
    static IEnumerable<Item> Entries(IEnumerable<FileInfo> files,DateTime from,int pid,long started,Func<bool> cancel)
    {
        bool focused=pid>0 && started>0;
        string key="\t"+pid+"\t"+started+"\t",member="\t"+pid+","+started+",";
        foreach(var hour in files.Where(f=>f.Exists && f.LastWriteTimeUtc>=from)
            .GroupBy(f=>Path.GetFileNameWithoutExtension(f.Name)).OrderBy(g=>g.Key))
        {
            var samples=new Dictionary<DateTime,Item>();
            var events=new List<Item>();
            foreach(var file in hour)
            {
                bool performance=file.Extension.Equals(".perf",StringComparison.OrdinalIgnoreCase);
                if(performance && !focused)continue;
                using(var stream=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                using(var reader=new StreamReader(stream))
                {
                    string line;
                    while((line=reader.ReadLine())!=null)
                    {
                        if(cancel())yield break;
                        if(performance)
                        {
                            if(!line.Contains(member))continue;
                            var snapshot=ResourcePoint.Parse(line);
                            if(snapshot==null || snapshot.Time<from)continue;
                            var found=snapshot.Processes().FirstOrDefault(p=>p.Id==pid && p.Start==started);
                            if(found==null)continue;
                            var sample=new Item { name=found.Name,pid=pid,start=started,ram=found.Memory,
                                kind="Срез",time=snapshot.Time,cpu=Math.Max(0,found.Cpu),load=found.Cpu };
                            Describe(sample);
                            samples[sample.time]=sample;
                            continue;
                        }
                        if(focused && !line.Contains(key))continue;
                        var item=Parse(line);
                        if(item==null || item.time<from || pid!=0 && (item.pid!=pid || started!=0 && started!=item.start))continue;
                        if(focused)events.Add(item);else yield return item;
                    }
                }
            }
            if(!focused)continue;
            foreach(var item in events)
                if(item.kind=="Пик" || item.kind=="Срез")samples.Remove(item.time);
            foreach(var item in events.Concat(samples.Values).OrderBy(row=>row.time))yield return item;
        }
    }

    static Item Parse(string record)
    {
        string[] fields = record.Split('\t');
        int pid; long start,ram; DateTime time; double cpu;
        bool estimated=fields.Length==8 && fields[7]=="WMI" && (fields[1]=="Запуск" || fields[1]=="Выход");
        if (fields.Length!=7 && !estimated || !DateTime.TryParseExact(fields[0], "yyyyMMddHHmmss", inv,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out time) ||
            !Int32.TryParse(fields[2], out pid) || !Int64.TryParse(fields[3], out start) ||
            !Double.TryParse(fields[5], NumberStyles.Float, inv, out cpu) || Double.IsNaN(cpu) || Double.IsInfinity(cpu) ||
            !long.TryParse(fields[6],out ram) || pid<=0 || start<0 || ram<0 || cpu<0 || cpu>100 ||
            fields[4].Length>512 || String.IsNullOrWhiteSpace(fields[4]) || fields[4].Any(Char.IsControl) ||
            fields[1]!="Запуск" && fields[1]!="Выход" && fields[1]!="Пик" && fields[1]!="GPU" && fields[1]!="Срез" &&
            fields[1]!="Камера +" && fields[1]!="Камера −" && fields[1]!="Микрофон +" && fields[1]!="Микрофон −")return null;
        var item=new Item { ram=ram,pid=pid,start=start,time=time,kind=fields[1],name=fields[4],load=cpu,
            cpu=fields[1]=="Пик" || fields[1]=="Срез"?cpu:0,estimated=estimated };
        Describe(item);
        return item;
    }
    static void Describe(Item item)
    {
        item.line=item.time.ToLocalTime().ToString("dd.MM HH:mm:ss")+"    "+item.kind+"    "+item.name+
            "    PID "+item.pid+(item.Load=="—"?"":"    "+item.Load)+(item.ram>0?"    "+item.ram+" МБ":"");
    }
    void Render(IEnumerable<Item> items)
    {
        var sorted=ascending?items.OrderBy(row=>row.Key(order)):items.OrderByDescending(row=>row.Key(order));
        log.Replace(sorted.ThenByDescending(row=>row.time),"Нет событий за выбранный период.",order,ascending);
    }
    async void LoadHistory()
    {
        int token = ++version, pid = filter;
        long processStart = filterStart;
        int bin=selectedBin,endBin=lastBin;
        string searchText=search.Edit.Text.Trim();
        string eventType = kinds[kind.SelectedIndex];
        DateTime until = bin < 0 ? DateTime.UtcNow : rangeEnd;
        DateTime from = bin < 0 ? until.AddMinutes(-minutes[period.SelectedIndex]) : rangeStart;
        DateTime latest=bin<0?until:visibleUntil;
        int requestedPeriod=period.SelectedIndex;
        bool scanResources=bin<0 && (resourcePeriod!=requestedPeriod || until>=nextResourceScan);
        resources.Search(searchText);
        loading = true;
        summary.Text = "Читаю журнал…";
        try
        {
            var results = await Task.Run(() => {
                var recent = new Queue<Item>();
                Item leader = null;
                var bins = new Item[Buckets];
                var totals = new RunCounts(Buckets);
                var files=Files();
                if(pid>0 && processStart>0)files=files.Concat(Files("perf"));
                DateTime first=from;
                if(bin>=0)
                {
                    // Counts and peaks already describe the whole graph. Only
                    // fetch the selected hours for the table and detail view.
                    long ticks=(until-from).Ticks;
                    first=from.AddTicks(ticks*bin/Buckets);
                    DateTime stop=endBin==Buckets-1?latest:from.AddTicks(ticks*(endBin+1)/Buckets);
                    files=files.Where(f=>RunCounts.IncludesHour(Path.GetFileNameWithoutExtension(f.Name),first,stop));
                }
                foreach(var item in Entries(files,first,pid,processStart,()=>token!=version))
                {
                    if(token!=version)return null;
                    if(!OfKind(item,eventType) || !Matches(item,searchText))continue;
                    int index=VisibleBin(item.time,from,until,latest);
                    if(index<0)continue;
                    totals.Add(index,item.kind);
                    if(bins[index]==null || item.load>=bins[index].load)bins[index]=item;
                    if(bin>=0 && (index<bin || index>endBin))continue;
                    if(item.cpu>0 && (leader==null || leader.cpu<item.cpu))leader=item;
                    recent.Enqueue(item);
                    if(recent.Count>1500)recent.Dequeue();
                }
                var series=scanResources?ResourceSeries.Scan(Files("perf").ToArray(),from,until,()=>token!=version):null;
                return new { recent, leader, bins, totals, series };
            });
            if (token != version || results == null) return;
            if (bin < 0)
            {
                peaks = results.bins;
                runs = results.totals;
                rangeStart = from;
                rangeEnd = visibleUntil = until;
                nextTrim = until.AddSeconds(Math.Min(60, (until-from).TotalSeconds/Buckets));
            }
            if(results.series!=null)
            {
                resourcePeriod=requestedPeriod;
                nextResourceScan=until.AddSeconds(requestedPeriod==0?6:60);
                resources.SetSeries(results.series);
            }
            timeline.Invalidate();
            TimelineCaption(-1);
            Render(results.recent.Reverse());
            peak = results.leader == null ? 0 : results.leader.cpu;
            ShowPeak(results.leader);
        }
        catch (Exception error) { if (token == version) summary.Text = error.Message; }
        finally { if (token == version) loading = false; }
    }
    static bool Matches(Item item,string text)
    {
        return text.Length==0 || item.name.IndexOf(text,StringComparison.OrdinalIgnoreCase)>=0 ||
            item.pid.ToString().Contains(text);
    }
    void ShowPeak(Item leader)
    {
        summary.Text = (filter == 0 ? "" : "PID " + filter + "   ·   ") +
                       (leader == null ? "Показано записей · " + log.Count : "Максимум   " + leader.line);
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
    Task<double[]> thermalRead;
    DateTime nextThermalRead,thermalStarted,thermalTime;
    double[] thermal={-1,-1,-1};

    double[] ReadThermalSnapshot(DateTime now)
    {
        if(thermalRead!=null && thermalRead.IsCompleted)
        {
            var finished=thermalRead;
            thermalRead=null;
            try {thermal=finished.GetAwaiter().GetResult();}
            catch(Exception e)
            {
                thermal=new[]{-1.0,-1.0,-1.0};
                Console.Error.WriteLine("Термозоны Windows: "+e.Message);
            }
            thermalTime=thermalStarted;
        }
        if(thermalRead==null && now>=nextThermalRead)
        {
            thermalStarted=now;
            nextThermalRead=now.AddSeconds(15);
            thermalRead=Task.Run(()=>ReadTemperatures());
        }
        return (now-thermalTime).TotalSeconds<=30 && now>=thermalTime ? thermal : new[]{-1.0,-1.0,-1.0};
    }

    static double ReadThermalZones()
    {
        try
        {
            using(var query=new System.Management.ManagementObjectSearcher(@"root\WMI",
                "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
            {
                query.Options.Timeout=TimeSpan.FromSeconds(2);
                query.Options.Rewindable=false;
                double peak=-1;
                using(var zones=query.Get())
                foreach(System.Management.ManagementBaseObject zone in zones)
                    using(zone)
                        if(zone["CurrentTemperature"] is UInt32)
                        {
                            double celsius=(UInt32)zone["CurrentTemperature"]/10.0-273.15;
                            if(celsius>=0 && celsius<=125)peak=Math.Max(peak,celsius);
                        }
                return peak;
            }
        }
        catch(System.Management.ManagementException){return -1;}
        catch(COMException){return -1;}
        catch(UnauthorizedAccessException){return -1;}
        catch(NotImplementedException){return -1;}
        catch(PlatformNotSupportedException){return -1;}
        catch(TimeoutException){return -1;}
    }

    static double[] ReadTemperatures()
    {
        double[] temperatures={ReadThermalZones(),-1,-1};
        foreach(string provider in new[]{"LibreHardwareMonitor","OpenHardwareMonitor"})
        {
            try
            {
                using(var query=new ManagementObjectSearcher(@"root\"+provider,
                    "SELECT Identifier,Value FROM Sensor WHERE SensorType='Temperature'"))
                {
                    query.Options.Timeout=TimeSpan.FromSeconds(2);
                    query.Options.Rewindable=false;
                    using(var sensors=query.Get())
                    foreach(ManagementBaseObject sensor in sensors)using(sensor)
                    {
                        string id=Convert.ToString(sensor["Identifier"]);
                        double value;
                        if(sensor["Value"]==null || !Double.TryParse(Convert.ToString(sensor["Value"]),out value) ||
                            value<0 || value>125 || Double.IsNaN(value))continue;
                        if(id.StartsWith("/intelcpu/") || id.StartsWith("/amdcpu/"))
                            temperatures[1]=Math.Max(temperatures[1],value);
                        else if(id.StartsWith("/gpu-nvidia/") || id.StartsWith("/gpu-amd/") || id.StartsWith("/gpu-intel/"))
                            temperatures[2]=Math.Max(temperatures[2],value);
                    }
                }
            }
            catch(ManagementException){}
            catch(COMException){}
            catch(UnauthorizedAccessException){}
            catch(NotSupportedException){}
            catch(NotImplementedException){}
            catch(TimeoutException){}
        }
        return temperatures;
    }
    static double CounterReading(IntPtr counter,double divisor)
    {
        Counter value;
        return counter!=IntPtr.Zero && PdhGetFormattedCounterValue(counter,512,IntPtr.Zero,out value)==0 &&
            value.status>=0 && value.status<=1 && value.value>=0 && !Double.IsInfinity(value.value)
            ? value.value/divisor : -1;
    }
    double[] Metrics(double cpu, double seconds,double gpu,double[] temperature)
    {
        var memory = new Memory { length = (uint)Marshal.SizeOf(typeof(Memory)) };
        bool known = GlobalMemoryStatusEx(ref memory);
        const double mb=1048576;
        bool counters=query!=IntPtr.Zero && PdhCollectQueryData(query)==0;
        double ioRate=counters?CounterReading(disk,mb):-1;
        double receive=-1,send=-1;
        try
        {
            var next=new Dictionary<string,long[]>();
            long down=0,up=0;
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().Where(n =>
                n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback))
            {
                var stats = adapter.GetIPStatistics();
                long[] old;
                if(bytes.TryGetValue(adapter.Id,out old))
                {
                    down+=Math.Max(0,stats.BytesReceived-old[0]);
                    up+=Math.Max(0,stats.BytesSent-old[1]);
                }
                next[adapter.Id]=new[]{stats.BytesReceived,stats.BytesSent};
            }
            bytes=next;
            if(initialized && seconds<=12){receive=down/seconds/mb;send=up/seconds/mb;}
        }
        catch(NetworkInformationException){bytes.Clear();}
        catch(NotImplementedException){bytes.Clear();}
        catch(NotSupportedException){bytes.Clear();}
        overlayDetails[0]=receive;overlayDetails[1]=send;
        overlayDetails[2]=counters?CounterReading(diskRead,mb):-1;
        overlayDetails[3]=counters?CounterReading(diskWrite,mb):-1;
        overlayDetails[4]=counters?CounterReading(cpuClock,1):-1;
        overlayDetails[5]=known && memory.total>=memory.free?(memory.total-memory.free)/1073741824.0:-1;
#if HISTORY_COMBINED
        var frames=framesPage as FrameAnalysis;
        overlayDetails[6]=frames==null?-1:frames.LiveFps;
#endif
        return new[]{initialized && seconds<=12?cpu:-1,known?(double)memory.load:-1,gpu,ioRate,
            receive<0 || send<0 ? -1 : receive+send,temperature[0],temperature[1],temperature[2]};
    }
    void Sample()
    {
        if(sampling || !recording || closing)return;
        BeginSample();
    }
    async void BeginSample()
    {
        sampling=true;
        try { await Measure(); }
        catch(Exception e) { if(!closing && !IsDisposed) summary.Text="История. "+e.Message; }
        finally { sampling=false; }
    }
    async Task Measure()
    {
        int epoch=sampleVersion;
        int detail=HistoryVisible?filter:0;
        long detailStart=filterStart;
        var events=transitions;
        bool ready=initialized;
        var beforeSample=new Dictionary<int,Entry>(previous);
        var now = DateTime.UtcNow;
        double seconds = Math.Max(0.001, (now - last).TotalSeconds);
        var current = new Dictionary<int, Entry>();
        var listed = new HashSet<int>();
        var unavailable = new Dictionary<int, Entry>();
        var records = new List<string>();
        double max=0,cpu=0,detailUsage=-1;
        int winner = 0;
        Action<string,int,Entry,double> add = (kind, id, entry, load) => records.Add(String.Join("\t",
            now.ToString("yyyyMMddHHmmss", inv), kind, id.ToString(), entry.start.ToString(), entry.name,
            load.ToString("F1", inv), entry.ram.ToString()));
        await Task.Run(delegate {
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    try
                    {
                        if (p.Id == 0) continue;
                        listed.Add(p.Id);
                        ProcessTotals counters;
                        if(!ProcessTotals.Query(p.Id,out counters))continue;
                        var item = new Entry { start=counters.Started, name=ProcessTransitions.Clean(p.ProcessName),
                            elapsed=counters.Milliseconds/1000, ram=p.WorkingSet64 >> 20, counters=counters };
                        current[p.Id] = item;
                        Entry before;
                        if (beforeSample.TryGetValue(p.Id, out before) && before.start == item.start)
                        {
                            if(before.inaccessible || seconds>12)continue;
                            if(before.counters.HasIo && counters.HasIo)
                            {
                                double read=ProcessTotals.Rate(before.counters.Read,counters.Read,seconds);
                                double write=ProcessTotals.Rate(before.counters.Write,counters.Write,seconds);
                                if(read>=0 && write>=0)item.io=read+write;
                            }
                            double usage = Math.Max(0, item.elapsed - before.elapsed) * 100 / seconds / Environment.ProcessorCount;
                            usage=Math.Min(100,usage);
                            item.cpu=usage;
                            cpu += usage;
                            if(p.Id==detail && item.start==detailStart)detailUsage=usage;
                            if (usage > max) { winner = p.Id; max = usage; }
                        }
                        else if (ready)
                        {
                            add("Запуск", p.Id, item, 0);
                            if (seconds<=12 && item.start >= last.ToFileTimeUtc())
                            {
                                double usage = Math.Min(100,item.elapsed * 100 / seconds / Environment.ProcessorCount);
                                item.cpu=usage;
                                cpu += usage;
                                if (usage > max) { winner = p.Id; max = usage; }
                            }
                        }
                    }
                    catch (System.ComponentModel.Win32Exception) { continue; }
                    catch (InvalidOperationException) { continue; }
                }
            foreach (var old in beforeSample)
            {
                Entry seen;
                bool measured=current.TryGetValue(old.Key,out seen);
                if (ProcessTransitions.Ended(old.Value.start,measured?seen.start:0,listed.Contains(old.Key)))
                    add("Выход", old.Key, old.Value, 0);
                else if(!measured)
                    unavailable.Add(old.Key,new Entry { start=old.Value.start,name=old.Value.name,inaccessible=true });
            }
            if(winner!=0)add("Пик",winner,current[winner],max);
            if(detailUsage>=0 && detail!=winner)add("Срез",detail,current[detail],detailUsage);
        });
        if(epoch!=sampleVersion || closing || !recording || IsDisposed)return;
        double gpuPeak=-1;
        if (gpuTask != null && (now - gpuStarted).TotalSeconds > 7)
        if (gpuTask != null && gpuTask.IsCompleted)
        {
            var task = gpuTask;
            gpuTask = null;
            var engines = task.Status == TaskStatus.RanToCompletion ? task.Result : null;
            if (engines == null)
            {
                gpuRetry = now.AddSeconds(30);
                if (task.IsFaulted) summary.Text = task.Exception.GetBaseException().Message;
            }
            else if (gpuStarted>=earliestGpu && (now - gpuStarted).TotalSeconds <= 7)
            {
                foreach(var engine in engines)
                {
                    Entry running;
                    if(current.TryGetValue(engine.Key,out running) && running.start<=gpuStarted.ToFileTimeUtc())
                        running.gpu=engine.Value;
                }
                var leader = engines.Where(x => current.ContainsKey(x.Key) &&
                    current[x.Key].start <= gpuStarted.ToFileTimeUtc()).OrderByDescending(x => x.Value).FirstOrDefault();
                if (leader.Key != 0)
                {
                    gpuPeak=leader.Value;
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
        if(events!=null && events==transitions)
            records.AddRange(events.Drain(DateTime.UtcNow,(pid,name)=>{
                Entry row;
                return current.TryGetValue(pid,out row) && String.Equals(row.name,name,StringComparison.OrdinalIgnoreCase) ||
                    beforeSample.TryGetValue(pid,out row) && String.Equals(row.name,name,StringComparison.OrdinalIgnoreCase);
            }));
        records.AddRange(deviceEvents);
        deviceEvents.Clear();
        double[] readings=Metrics(Math.Min(100, cpu),seconds,gpuPeak,ReadThermalSnapshot(now));
        ReportCardReading((int)Math.Round(readings[0]));
        resources.Live(readings);
#if HISTORY_COMBINED
        if(overlay!=null)overlay.SetReadings(readings,overlayDetails);
#endif
        string frame=null;
        if(now>=nextFrame)
        {
            frame=EncodeFrame(now,readings,current)+Environment.NewLine;
            nextFrame=now.AddSeconds(5);
        }
        // A missing counter is not an exit. Preserve only the last identity
        // for the next comparison, never a CPU/RAM/GPU reading for this tick.
        foreach(var pair in unavailable)current.Add(pair.Key,pair.Value);
        previous = current;
        last = now;
        initialized = true;
        if (records.Count == 0 && frame==null)
        {
            if (selectedBin < 0 && HistoryVisible && !loading && now >= nextTrim) LoadHistory();
            return;
        }
        string payload=records.Count==0?"":String.Join(Environment.NewLine,records)+Environment.NewLine;
        Trim(now, System.Text.Encoding.UTF8.GetByteCount(payload)+System.Text.Encoding.UTF8.GetByteCount(frame??""));
        string prefix=Path.Combine(folder,now.ToString("yyyyMMddHH",inv));
        if(payload.Length>0)AppendLog(prefix+".tsv",payload);
        if(frame!=null)AppendLog(prefix+".perf",frame);
        NotifyProcesses(records);
        if (selectedBin >= 0) return;
        if (!HistoryVisible || loading) return;
        if (now >= nextTrim)
        {
            LoadHistory();
            return;
        }
        // Keep the existing columns at fixed timestamps between rebuilds.
        // Extending only the right edge avoids selecting the neighbouring
        // event when a fresh sample arrives between hover and click.
        if(rangeEnd>rangeStart && now>visibleUntil)visibleUntil=now;
        var added=new List<Item>();
        foreach (var record in records)
        {
            var item = Parse(record);
            if (item == null || (filter != 0 && (filter != item.pid || filterStart != 0 && filterStart != item.start))) continue;
            if(!OfKind(item,kinds[kind.SelectedIndex]))continue;
            if(!Matches(item,search.Edit.Text.Trim()))continue;
            added.Add(item);
            if(rangeEnd>rangeStart)
            {
                int bin=VisibleBin(item.time,rangeStart,rangeEnd,visibleUntil);
                runs.Add(bin,item.kind);
                if(bin>=0 && (peaks[bin]==null || item.load>=peaks[bin].load))peaks[bin]=item;
                timeline.Invalidate();
            }
            if (item.cpu > peak) { peak = item.cpu; ShowPeak(item); }
        }
        if(added.Count==0)return;
        TimelineCaption(hoverBin);
        if(order==0 && !ascending && added.All(item=>item.time>=now.AddSeconds(-1)))
            foreach(var item in added.OrderBy(row=>row.time))log.Insert(item,1500);
        else Render(added.Concat(log.Snapshot()).OrderByDescending(row=>row.time).Take(1500));
        if(peak<=0)ShowPeak(null);
    }
    static void AppendLog(string path,string data)
    {
        if(File.Exists(path) && (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new InvalidDataException("Проверьте расположение журнала.");
        File.AppendAllText(path,data);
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

// WMI can report a start and a stop between two three-second snapshots.
// Reconcile only such pairs. Normal observations remain authoritative, and
// launch/exit notifications still work when Windows denies WMI access.
sealed class ProcessTransitions
{
    internal sealed class Signal
    {
        internal readonly DateTime Time;
        internal readonly int Id;
        internal readonly string Name;
        internal readonly bool Started;
        internal Signal(DateTime time,int id,string name,bool started)
        {
            Time=time;
            Id=id;
            Name=Clean(name);
            Started=started;
        }
    }
    const int Capacity=2048;
    readonly Queue<Signal> received=new Queue<Signal>();
    readonly Queue<Signal> deferred=new Queue<Signal>();
    internal static bool Ended(long prior,long measured,bool listed)
    {
        return !listed || measured>0 && prior!=measured;
    }
    internal static string Clean(string name)
    {
        if(String.IsNullOrWhiteSpace(name))return "";
        string text=new string(name.Take(512).Select(c=>Char.IsControl(c)?' ':c).ToArray()).Trim();
        if(text.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))text=text.Substring(0,text.Length-4);
        return text.Trim();
    }
    internal void Post(DateTime time,int pid,string name,bool started)
    {
        if(pid<=0)return;
        var item=new Signal(time,pid,name,started);
        if(item.Name.Length==0)return;
        lock(received)
        {
            if(received.Count==Capacity)received.Dequeue();
            received.Enqueue(item);
        }
    }
    internal List<string> Drain(DateTime now,Func<int,string,bool> observed)
    {
        Signal[] changes;
        lock(received) { changes=received.ToArray(); received.Clear(); }
        var records=new List<string>();
        DateTime limit=now.AddSeconds(-30);
        // StartTrace and StopTrace are delivered on independent callbacks.
        // Reorder by event time across polls. Retain at most one bounded
        // batch of unmatched signals, including a stop arriving first.
        var pending=new Dictionary<int,Signal>();
        var unmatched=new List<Signal>();
        var ordered=deferred.Concat(changes).OrderBy(s=>s.Time).ThenByDescending(s=>s.Started).ToArray();
        deferred.Clear();
        foreach(var item in ordered)
        {
            if(item.Time<limit || item.Time>now.AddSeconds(3) || observed(item.Id,item.Name))continue;
            if(item.Started)
            {
                pending[item.Id]=item;
                continue;
            }
            Signal start;
            if(!pending.TryGetValue(item.Id,out start))
            {
                unmatched.Add(item);
                continue;
            }
            pending.Remove(item.Id);
            if(!String.Equals(start.Name,item.Name,StringComparison.OrdinalIgnoreCase) || start.Time>item.Time)continue;
            // A WMI timestamp is an event time, not a process creation handle.
            // Mark it as an estimated identity, never use it to target a live process.
            long identity=start.Time.ToFileTimeUtc();
            foreach(var s in new[]{start,item})
                records.Add(String.Join("\t",s.Time.ToString("yyyyMMddHHmmss",CultureInfo.InvariantCulture),
                    s.Started?"Запуск":"Выход",s.Id.ToString(),identity.ToString(),start.Name,"0","0","WMI"));
        }
        foreach(var signal in unmatched.Concat(pending.Values).OrderBy(s=>s.Time))
        {
            if(deferred.Count==Capacity)deferred.Dequeue();
            deferred.Enqueue(signal);
        }
        return records;
    }
}

sealed class ActivityBanner : Form
{
    internal sealed class Notice
    {
        internal readonly string Text;
        internal readonly bool? Start;
        internal readonly Action Open;
        internal readonly string Details;
        internal readonly Action Mute;
        internal readonly SignatureStatus? Signature;
        internal Notice(string text,bool? start,Action open,SignatureStatus? signature=null,Action mute=null,string details="")
        {
            Details=details;Text=text; Start=start; Open=open; Signature=signature;Mute=mute;
        }
        internal string Badge
        {
            get {
                switch(Signature)
                {
                    case SignatureStatus.Trusted: return "Проверена";
                    case SignatureStatus.Unsigned: return "Без подписи";
                    case SignatureStatus.Untrusted: return "Недоверенная";
                    case SignatureStatus.Unknown: return "Не проверена";
                    default: return "";
                }
            }
        }
    }
    readonly Timer expiry=new Timer { Interval=5500 };
    readonly ToolTip actionHelp=new ToolTip{InitialDelay=380};
    readonly Action activate;
    readonly Stopwatch shown=new Stopwatch();
    readonly List<Notice> lines=new List<Notice>();
    Font noticeFont;
    internal string DisplayName="";
    Notice pressed;
    bool pressedMute;
    bool hoverMute;
    int hover=-1;
    int total,em;
    int RowHeight { get { return em*3; } }
    Rectangle close;
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    internal static bool Allowed()
    {
        // Respect presentation mode, full-screen games and Windows quiet time.
        int state;
        try { return SHQueryUserNotificationState(out state)!=0 || state==5; }
        catch(EntryPointNotFoundException) { return true; }
    }
    internal ActivityBanner(Action show)
    {
        activate=show;
        FormBorderStyle=FormBorderStyle.None;
        TopMost=true;
        ShowInTaskbar=false;
        StartPosition=FormStartPosition.Manual;
        Text=AccessibleName="sTools · События";
        AccessibleRole=AccessibleRole.Alert;
        AutoScaleMode=AutoScaleMode.None;
        BackColor=MediaStyle.Surface;
        ForeColor=MediaStyle.Text;
        DoubleBuffered=true;
        Cursor=Cursors.Hand;
        expiry.Tick+=delegate { Dismiss(); };
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get { var p=base.CreateParams; p.ExStyle|=0x08000080; return p; } // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
    }
    protected override void WndProc(ref Message m)
    {
        if(m.Msg==0x21) { m.Result=(IntPtr)3; return; }
        base.WndProc(ref m);
    }
    internal void Dismiss()
    {
        expiry.Stop();
        shown.Reset();
        Hide();
        total=0;
        hover=-1;
        if(hoverMute){hoverMute=false;actionHelp.SetToolTip(this,"");}
        pressed=null;
        pressedMute=false;
        lines.Clear();
    }
    internal void Offer(IEnumerable<string> messages)
    {
        OfferProcesses(messages.Select(text=>new Notice(text,null,activate)));
    }
    internal void OfferProcesses(IEnumerable<Notice> messages)
    {
        if(!Allowed()) { if(Visible)Dismiss(); return; }
        Present(messages);
    }
    void Present(IEnumerable<Notice> messages)
    {
        foreach(var value in messages)
        {
            if(lines.Count==3)lines.RemoveAt(0);
            lines.Add(value);
            total++;
        }
        if(total==0)return;
        var area=(Screen.AllScreens.FirstOrDefault(screen=>String.Equals(screen.DeviceName,DisplayName,StringComparison.OrdinalIgnoreCase)) ??
            Screen.PrimaryScreen).WorkingArea;
        if(em==0)
        {
            using(var g=CreateGraphics()) noticeFont=AppTypeface.Create((int)Math.Round(14f*g.DpiX/96f));
            Font=noticeFont;
            em=Math.Max(13,Font.Height);
        }
        int width=Math.Min(29*em,area.Width-2*em);
        int height=4*em+lines.Count*RowHeight;
        var bounds=new Rectangle(area.Right-width-em,area.Bottom-height-em,width,height);
        if(Bounds!=bounds)
        {
            Bounds=bounds;
            if(Visible)MediaStyle.ShapeWindow(this,em);
            close=new Rectangle(width-2*em,0,2*em,2*em);
        }
        AccessibleDescription=String.Join(". ",lines.Select(item=>item.Text+
            (item.Signature.HasValue?" · Подпись "+item.Badge:"")));
        if(!Visible) { Show(); MediaStyle.ShapeWindow(this,em); shown.Restart(); }
        // A newly arrived message should be readable, but even a sustained
        // burst must not pin the banner to the desktop indefinitely.
        if(shown.ElapsedMilliseconds<10000)
        {
            expiry.Stop();
            expiry.Interval=(int)Math.Max(100,Math.Min(5500,10000-shown.ElapsedMilliseconds));
            expiry.Start();
        }
        Invalidate();
    }
    int RowAt(Point p)
    {
        if(em<=0 || p.X<0 || p.X>=Width || p.Y<2*em)return -1;
        for(int i=0;i<lines.Count;i++)if(p.Y<2*em+(i+1)*RowHeight)return i;
        return -1;
    }
    Rectangle MuteBounds(int row)
    {
        return new Rectangle(Width-5*em/2,2*em+row*RowHeight+em*3/4,3*em/2,3*em/2);
    }
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int next=RowAt(e.Location);
        if(next!=hover) { hover=next; Invalidate(); }
        bool mute=next>=0 && lines[next].Mute!=null && MuteBounds(next).Contains(e.Location);
        if(mute!=hoverMute)
        {
            hoverMute=mute;
            actionHelp.SetToolTip(this,mute?"Отключить оповещения этого приложения":"");
        }
    }
    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        hover=-1;hoverMute=false;actionHelp.SetToolTip(this,"");Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        var g=e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        MediaStyle.Pill(g,new Rectangle(0,0,Width-1,Height-1),em,MediaStyle.Surface,MediaStyle.Edge);
        var title=total==1?"Процессы и история":"Процессы и история  ·  "+total;
        MediaStyle.Draw(g,title,Font,new Rectangle(em,0,Width-3*em,2*em),MediaStyle.Sub);
        int x=close.Left+em,y=em,r=em/4;
        using(var line=new Pen(MediaStyle.Sub,Math.Max(1f,em/10f)))
        {
            g.DrawLine(line,x-r,y-r,x+r,y+r);
            g.DrawLine(line,x-r,y+r,x+r,y-r);
        }
        for(int i=0;i<lines.Count;i++)
        {
            var item=lines[i];
            int top=2*em+i*RowHeight;
            Color color=!item.Start.HasValue?MediaStyle.Sub:item.Start.Value?
                (MediaStyle.Dark?Color.Turquoise:Color.Teal):(MediaStyle.Dark?Color.LightSalmon:Color.Firebrick);
            var row=new Rectangle(em/2,top,Width-em,RowHeight-em/3);
            if(i==hover)MediaStyle.Pill(g,row,em/3,MediaStyle.Field,MediaStyle.Field);
            if(i>0)
                using(var divider=new Pen(MediaStyle.Edge))g.DrawLine(divider,em,top-2,Width-em,top-2);
            var icon=new Rectangle(em,top+em/3,em*2,em*2);
            MediaStyle.Pill(g,icon,em/2,Color.FromArgb(40,color),Color.FromArgb(40,color));
            int iconX=icon.Left+icon.Width/2,iconY=icon.Top+icon.Height/2,mark=Math.Max(3,em/4);
            using(var fill=new SolidBrush(color))
            {
                if(!item.Start.HasValue)g.FillEllipse(fill,iconX-mark,iconY-mark,2*mark,2*mark);
                else if(item.Start.Value)g.FillPolygon(fill,new[]{
                    new Point(iconX-mark,iconY-mark),new Point(iconX+mark,iconY),new Point(iconX-mark,iconY+mark)});
                else g.FillRectangle(fill,iconX-mark,iconY-mark,2*mark,2*mark);
            }
            int end=Width-em;
            if(item.Mute!=null)
            {
                var button=MuteBounds(i);
                MediaStyle.Pill(g,button,em/3,MediaStyle.Field,MediaStyle.Edge);
                int cx=button.Left+button.Width/2,cy=button.Top+button.Height/2,radius=Math.Max(4,em/4);
                using(var glyph=new Pen(MediaStyle.Sub,Math.Max(1f,em/12f)))
                {
                    g.DrawPolygon(glyph,new[]{new Point(cx-radius,cy-2),new Point(cx-1,cy-2),
                        new Point(cx+2,cy-radius),new Point(cx+2,cy+radius),
                        new Point(cx-1,cy+2),new Point(cx-radius,cy+2)});
                    g.DrawLine(glyph,cx-radius,cy+radius,cx+radius,cy-radius);
                }
                end=button.Left;
            }
            int textInset=em*7/2;
            int rowEnd=end;
            if(item.Signature.HasValue && Width>=16*em)
            {
                string text=item.Badge;
                int badgeWidth=TextRenderer.MeasureText(g,text,Font).Width+em;
                var badge=new Rectangle(end-badgeWidth-em/3,top+em/6,badgeWidth,em*13/10);
                Color shade=item.Signature==SignatureStatus.Trusted?color:
                    item.Signature==SignatureStatus.Untrusted?(MediaStyle.Dark?Color.LightSalmon:Color.Firebrick):
                    item.Signature==SignatureStatus.Unsigned?(MediaStyle.Dark?Color.Khaki:Color.SaddleBrown):
                    MediaStyle.Sub;
                MediaStyle.Pill(g,badge,em/2,Color.FromArgb(25,shade),Color.FromArgb(120,shade));
                MediaStyle.Draw(g,text,Font,Rectangle.Inflate(badge,-em/3,0),shade,TextFormatFlags.HorizontalCenter);
                end=badge.Left-em/2;
            }
            MediaStyle.Draw(g,item.Text,Font,new Rectangle(textInset,top,Math.Max(0,end-textInset),item.Start.HasValue?em*3/2:row.Height),ForeColor);
            if(item.Start.HasValue)
            {
                string description=item.Start.Value?"Приложение запущено":"Приложение завершено";
                if(item.Details.Length!=0)description+="  ·  "+item.Details;
                MediaStyle.Draw(g,description,Font,
                    new Rectangle(textInset,top+em*3/2,Math.Max(0,rowEnd-textInset),em),MediaStyle.Sub);
            }
        }
        using(var line=new Pen(MediaStyle.Edge))g.DrawLine(line,0,Height-2*em,Width,Height-2*em);
        int arrowLeft=em;
        int arrowY=Height-em;
        int arrowSize=Math.Max(3,em/5);
        using(var line=new Pen(MediaStyle.Accent,Math.Max(1f,em/10f)))
        {
            g.DrawLine(line,arrowLeft,arrowY-arrowSize,arrowLeft+arrowSize,arrowY);
            g.DrawLine(line,arrowLeft+arrowSize,arrowY,arrowLeft,arrowY+arrowSize);
        }
        MediaStyle.Draw(g,"Подробнее",Font,new Rectangle(em*2,Height-2*em,Width-3*em,2*em),MediaStyle.Accent);
    }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        int index=RowAt(e.Location);
        pressed=index<0?null:lines[index];
        pressedMute=pressed!=null && pressed.Mute!=null && MuteBounds(index).Contains(e.Location);
    }
    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int index=RowAt(e.Location);
        var target=index<0?null:lines[index];
        bool same=Object.ReferenceEquals(target,pressed);
        bool mute=target!=null && target.Mute!=null && MuteBounds(index).Contains(e.Location);
        var open=target==null?activate:mute?target.Mute:target.Open;
        same&=mute==pressedMute;
        Dismiss();
        if(same && e.Button==MouseButtons.Left && ClientRectangle.Contains(e.Location) && !close.Contains(e.Location))
            open();
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing){expiry.Dispose();actionHelp.Dispose();}
        base.Dispose(disposing);
        if(disposing && noticeFont!=null)noticeFont.Dispose();
    }
}
