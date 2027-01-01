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

#if HISTORY_COMBINED
sealed partial class TasksWorkspace : MonitorWorkspace
#else
partial class Tool : MonitorWorkspace
#endif
{
#if HISTORY_COMBINED
    readonly Action<int,long> openHistory;
    bool explainedRestrictions;

    internal TasksWorkspace(Action<int,long> showHistory)
    {
        openHistory=showHistory;
        TopLevel=false;
        FormBorderStyle=FormBorderStyle.None;
        Dock=DockStyle.Fill;
        Padding=Padding.Empty;
        Font=null;
        StartModule();
    }

    internal void FocusProcess(int pid,long started) { ReceiveProcess(pid,started); }
    internal void StopEmbedded() { StopModule(); }
#endif

    readonly Search search = new Search("Имя, PID, адрес, порт",220);
    readonly MediaChoice layout=new MediaChoice("Вид списка",155,"Список","Дерево","Приложения");
    readonly HashSet<string> expanded=new HashSet<string>(StringComparer.Ordinal);
    readonly MediaChoice scope=new MediaChoice("Фильтр процессов",162,"Все процессы","С окнами","С сетью","ЦП от 1%","С GPU","Ввод-вывод");
    TextBox filter { get { return search.Edit; } }
    readonly Table<Row> view=new Table<Row>("Процессы",
        new[]{"Процесс","ЦП %","GPU %","ОЗУ МБ","PID","Потоки","МБ/с","Адреса и порты"},
        new[]{20,9,10,12,9,11,10,19},r=>r.Describe(),Row.Match);
    readonly Label status = new Label { Dock = DockStyle.Bottom, Height = 32, AutoEllipsis = true };
    readonly Chart graph = new Chart { Dock = DockStyle.Bottom, Height = 58 };
    readonly Queue<float> samples = new Queue<float>();
    readonly Dictionary<int, List<string>> ports = new Dictionary<int, List<string>>();
    readonly Dictionary<int, int> omitted = new Dictionary<int, int>();
    Dictionary<int, Row> rows = new Dictionary<int, Row>();
    DateTime last = DateTime.UtcNow;
    int sort = 1;
    bool readingGpu;
    DateTime gpuRetry, gpuStarted;
    bool ascending,lookingForFile;
    Dictionary<int,long> owners;
    readonly Label ownerHint = new Label { Dock=DockStyle.Top, Height=31, AutoEllipsis=true, UseMnemonic=false,
        TextAlign=ContentAlignment.MiddleLeft,Visible=false };
    string selectedFile;
    int ownerVersion,ownPid,ownSession;
    MediaButton files,closeWindow;
    bool paused;
    Task pending;
    int tickVersion;
    readonly List<MediaButton> selectedActions=new List<MediaButton>();
    class Row
    {
        internal int id, threads, parent,depth;
        internal bool hasIo,window;
        internal string key;
        internal Row[] members;
        internal bool expanded;
        internal bool Group { get { return members!=null; } }
        internal static bool Match(Row a,Row b)
        {
            return a.Group || b.Group ? a.Group && b.Group && a.key==b.key : a.id==b.id && a.start==b.start;
        }
        internal ProcessTotals io;
        internal double read=-1,write=-1;
        internal Queue<Sample> samples;
        internal Sample recent;
        internal double TotalIo { get { return read<0 || write<0?-1:read+write; } }
        internal string[] Describe()
        {
            return new[]{Group?(expanded?"− ":"+ ")+members.Length+"  "+name:(depth>0?new string(' ',(depth-1)*3)+"↳ ":"")+name,
                cpu<0?"—":cpu.ToString("F1"),gpu<0?"—":gpu.ToString("F1"),
                memory>0?memory.ToString("N0"):"—",Group?"—":id.ToString(),threads>0?threads.ToString():"—",
                TotalIo<0?"—":TotalIo>0 && TotalIo<.01?"<0,01":TotalIo.ToString("F2"),endpoints};
        }
        internal string name, endpoints, networkNote;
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
            case 6: return TotalIo;
            default: return endpoints;
            }
        }
    }
    delegate bool WindowVisitor(IntPtr hwnd,IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumWindows(WindowVisitor visitor,IntPtr data);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hwnd,uint command);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    static HashSet<int> WindowOwners()
    {
        var visible=new HashSet<int>();
        // List top-level windows once per sample. No captions or window
        // content are collected, including for the "С окнами" view.
        EnumWindows((hwnd,cookie)=>{
            uint pid;
            if(IsWindowVisible(hwnd) && GetWindow(hwnd,4)==IntPtr.Zero &&
                GetWindowThreadProcessId(hwnd,out pid)!=0 && pid>0 && pid<=Int32.MaxValue)
                visible.Add((int)pid);
            return true;
        },IntPtr.Zero);
        return visible;
    }
    static double Rate(ulong previous,ulong now,double seconds)
    {
        return ProcessTotals.Rate(previous,now,seconds);
    }
    static bool ReadUsage(Row row,Row previous)
    {
        if(!ProcessTotals.Query(row.id,out row.io,previous==null?new ProcessTotals():previous.io))return false;
        row.key=row.io.Image;
        row.start=row.io.Started;
        row.elapsed=row.io.Milliseconds;
        row.hasIo=row.io.HasIo;
        return true;
    }
    static bool Include(int mode,Row row)
    {
        switch(mode)
        {
            case 1:return row.window;
            case 2:return !String.IsNullOrEmpty(row.endpoints);
            case 3:return row.cpu>=1;
            case 4:return row.gpu>0;
            case 5:return row.TotalIo>0;
            default:return true;
        }
    }
    sealed class Sample
    {
        internal readonly DateTime time;
        internal readonly double cpu,memory,read,write;
        internal double gpu;
        internal Sample(DateTime now,Row row)
        {
            time=now;
            cpu=row.cpu;
            gpu=row.gpu;
            memory=row.memory>0?row.memory:-1;
            read=row.read;
            write=row.write;
        }
        internal double Value(int channel)
        {
            switch(channel)
            {
                case 0:return cpu;
                case 1:return gpu;
                case 2:return memory;
                case 3:return read;
                default:return write;
            }
        }
        internal static string Format(double value,int mode)
        {
            if(value<0)return "—";
            if(mode<=1)return value.ToString("F1")+"%";
            if(mode==2)return value.ToString("N0")+" МБ";
            if(value>0 && value<1)return (value*1024).ToString("F1")+" КБ/с";
            return value.ToString("F1")+" МБ/с";
        }
    }
    static bool Same(Row current,Row previous)
    {
        return previous!=null && current.id==previous.id && current.start>0 && current.start==previous.start;
    }
    static void Delta(Row current,Row previous,double seconds,int processors)
    {
        if(!Same(current,previous) || seconds<=0 || processors<=0 || seconds>12)return;
        if(current.elapsed>=previous.elapsed && previous.elapsed>=0)
            current.cpu=Math.Min(100,(current.elapsed-previous.elapsed)/(10*seconds*processors));
        if(!current.hasIo || !previous.hasIo)return;
        current.read=Rate(previous.io.Read,current.io.Read,seconds);
        current.write=Rate(previous.io.Write,current.io.Write,seconds);
    }
    static void Remember(Row row,Row previous,DateTime now)
    {
        row.samples=Same(row,previous)?previous.samples:null;
        if(row.samples==null)row.samples=new Queue<Sample>();
        var recent=row.samples;
        while(recent.Count>0 && (recent.Count>=61 || now<recent.Peek().time || (now-recent.Peek().time).TotalSeconds>120))
            recent.Dequeue();
        row.recent=new Sample(now,row);
        recent.Enqueue(row.recent);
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
        using(var current=Process.GetCurrentProcess()) { ownPid=current.Id; ownSession=current.SessionId; }
        restrictions=new LaunchRules(Root);
#if !HISTORY_COMBINED
        Hotkey(Keys.T,Open);
        Text="sTools · Процессы    ·    "+HotkeyLabel(Keys.T);
        Padding=new Padding(17);
        Size=new Size(1110,680);
        MinimumSize=new Size(740,500);
#endif
        view.Sort=column=> { ascending=sort==column?!ascending:column==0; sort=column; Render(); };
        var details=Command("Сведения",117,Details);
        details.Enabled=false;
        view.Tint=(r,col)=>r.Group && col==0 || col==1 && r.cpu>=10 || col==2 && r.gpu>=30 ? MediaStyle.Accent :
            col==7 ? MediaStyle.Sub : Ink;
        view.Changed=delegate {
            var row=view.SelectedItem;
            details.Enabled=row!=null;
            details.Text=row!=null && row.Group?(row.expanded?"Свернуть":"Раскрыть"):"Сведения";
            foreach(var b in selectedActions)b.Enabled=Actionable(row,b==closeWindow,ownPid);
        };
        view.DoubleClick+=delegate { try { Details(); } catch(Exception e) { Warn(e.Message); } };
#if !HISTORY_COMBINED
        KeyPreview=true;
        KeyDown+=(s,e)=> MonitorKey(e);
#endif
#if !HISTORY_COMBINED
        Connect("tasks");
#endif
        var top=MediaStyle.Row();
        layout.SelectedIndexChanged+=delegate { view.ToStart();Render(); };
        var pause=Command("Пауза",122,delegate {});
        pause.Click+=delegate {
            paused=!paused;
            pause.Text=paused?"Продолжить":"Пауза";
            pause.Highlighted=paused;
            tickVersion++;
            if(!paused) RefreshRows();
        };
        scope.SelectedIndexChanged+=delegate { view.ToStart(); Render(); };
        files=Command("Кто открыл файл?",182,delegate {
            if(selectedFile!=null)FindOwners(selectedFile); else FindFile();
        });
        closeWindow=SelectedAction("Закрыть окно",152,CloseWindow);
        top.Controls.AddRange(new Control[]{search,scope,layout,pause,
            Command("Сброс",87,delegate { SetOwners(null,null,""); scope.SelectedIndex=0; filter.Clear(); view.ToStart(); Render(); }),
            Command("CSV",70,delegate { view.Export(WorkspaceOwner,"processes"); }),
            details,SelectedAction("Папка",86,ShowFolder),
            SelectedAction("История",98,History),files,
            Command("Службы",102,ShowServices),
            Command("Автозагрузка",147,ShowStartupPrograms),
            Command("Ограничить сеть",146,ShowOutbound),
            Command("Ограничения",148,ManageRules),
            SelectedAction("Приоритет и ЦП",141,ProcessControls),closeWindow,
            SelectedAction("Завершить",111,TerminateSelected)});
        AllowDrop=true;
        DragEnter+=(s,e)=>{e.Effect=DropFile(e.Data)==null?DragDropEffects.None:DragDropEffects.Copy;};
        DragDrop+=(s,e)=>{string file=DropFile(e.Data);if(file!=null)FindOwners(file);};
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
        ownerHint.ForeColor=MediaStyle.Sub;
        Controls.Add(ownerHint);
        Controls.Add(top);
        filter.TextChanged+=delegate { view.ToStart(); Render(); };
        Every(2000,delegate { if(Visible && !paused && (!ContainsFocus || (ModifierKeys&Keys.Control)==0))RefreshRows(); });
#if !HISTORY_COMBINED
        Open();
        if(restrictions.Problem!=null)BeginInvoke((Action)delegate { if(!closing)ManageRules(); });
#endif
    }

    internal void MonitorKey(KeyEventArgs e)
    {
        if(e.Control && e.KeyCode==Keys.F)
        {
            filter.Focus();
            filter.SelectAll();
            e.SuppressKeyPress=true;
        }
        else if(e.KeyCode==Keys.F5)
        {
            if(selectedFile!=null)FindOwners(selectedFile); else RefreshRows();
            e.SuppressKeyPress=true;
        }
    }
    protected override void ReceiveProcess(int pid,long started)
    {
        SetOwners(new Dictionary<int,long>{{pid,started}},null,"PID "+pid+"   ·   выбран один запуск. «Сброс» покажет все процессы.");
        scope.SelectedIndex=0;
        filter.Clear();
        view.ToStart();
        Render();
        Open();
    }
    void SetOwners(Dictionary<int,long> targets,string file,string hint)
    {
        ownerVersion++;
        owners=targets;
        selectedFile=file;
        ownerHint.Text=hint;
        ownerHint.Visible=targets!=null;
        files.Text=file==null?"Кто открыл файл?":"Проверить ещё";
    }
    static string OwnerTitle(string path,DateTime sampled)
    {
        var name=new System.Globalization.StringInfo(Path.GetFileName(path));
        int length=name.LengthInTextElements;
        string title=length<=24?name.String:name.SubstringByTextElements(0,14)+"…"+name.SubstringByTextElements(length-9);
        return "Снимок "+sampled.ToString("HH:mm:ss")+"   ·   "+title+"   ·   F5 обновить   ·   «Сброс» для всех";
    }
#if HISTORY_COMBINED
    internal void ActivateView()
    {
        if(!Visible || closing)return;
        if(!paused) RefreshRows();
        if(!explainedRestrictions && restrictions.Problem!=null)
        {
            explainedRestrictions=true;
            BeginInvoke((Action)delegate { if(Visible && !closing)ManageRules(); });
        }
    }
#endif
    protected override void Open()
    {
#if HISTORY_COMBINED
        ActivateView();
#else
        Reveal();
        RefreshRows();
#endif
    }
    Row Selected() { var row=view.SelectedItem;return row==null || row.Group?null:row; }
    void History() { HistoryFor(Selected()); }
    void HistoryFor(Row row)
    {
        if(row==null || row.start<=0) { Warn("Выберите процесс с доступным временем запуска."); return; }
#if HISTORY_COMBINED
        openHistory(row.id,row.start);
#else
        if(!bridge.Notify("history",row.id,row.start)) Warn("Включите модуль «История» в каталоге.");
#endif
    }
    sealed class DetailWindow : Orbit
    {
        readonly Func<Row> refresh;
        readonly Label summary=Caption(78);
        readonly Label reading=Caption(44);
        readonly TextBox ports=new TextBox { ReadOnly=true,Dock=DockStyle.Fill,Multiline=true,BorderStyle=BorderStyle.None,
            ScrollBars=ScrollBars.Vertical,AccessibleName="Порты и соединения" };
        readonly MediaChoice mode=new MediaChoice("Показатель",165,"ЦП","GPU","ОЗУ","Чтение","Запись");
        readonly MediaChoice inspection=new MediaChoice("Сведения о процессе",154,"Соединения","Модули","Потоки");
        readonly Chart plot=new Chart { Height=96,Dock=DockStyle.Top,Cursor=Cursors.Cross,AccessibleName="График последних двух минут" };
        readonly Timer timer=new Timer { Interval=900 };
        readonly string version;
        Sample[] chart=new Sample[0];
        int cursor=-1;
        Row latest;
        static Label Caption(int height)
        {
            return new Label { Height=height,Dock=DockStyle.Top,UseMnemonic=false,
                TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true };
        }
        public DetailWindow(Row row,Func<Row> update,string description,string path,bool parent)
        {
            refresh=update;
            version=description;
            Text="sTools · "+row.name+"   ·   PID "+row.id;
            Padding=new Padding(18,0,18,16);
            MinimumSize=new Size(658,530);
            Size=new Size(730,610);
            var file=new TextBox { ReadOnly=true,Text=path,Multiline=true,Height=48,Dock=DockStyle.Top,
                BorderStyle=BorderStyle.None,AccessibleName="Файл программы" };
            var title=MediaStyle.Row();
            title.Controls.Add(inspection);
            inspection.SelectedIndexChanged+=delegate { Inspect(); };
            inspection.SelectionRepeated+=delegate { Inspect(); };
            var tools=MediaStyle.Row();
            tools.Controls.AddRange(new Control[]{mode,
                new MediaButton("Родитель",139,()=>DialogResult=DialogResult.Yes) { Enabled=parent },
                new MediaButton("История",118,()=>DialogResult=DialogResult.OK) { Enabled=row.start>0 },
                new MediaButton("Закрыть",119,()=>DialogResult=DialogResult.Cancel)});
            plot.MouseMove+=(sender,e)=>{
                cursor=Math.Max(0,Math.Min(plot.Width-1,e.X));
                DrawReading();
                plot.Invalidate();
            };
            plot.MouseLeave+=delegate { cursor=-1; DrawReading(); plot.Invalidate(); };
            mode.SelectedIndexChanged+=delegate { DrawReading(); plot.Invalidate(); };
            plot.Paint+=PaintSamples;
            Controls.AddRange(new Control[]{ports,title,plot,reading,tools,file,summary});
            ActiveControl=mode;
            KeyPreview=true;
            KeyDown+=(s,e)=>{ if(e.KeyCode==Keys.Escape) { e.SuppressKeyPress=true; Close(); } };
            Set(row);
            timer.Tick+=delegate {
                var current=refresh();
                if(current==null)
                {
                    timer.Stop();
                    summary.Text=version+"\r\nПроцесс завершён или стал недоступен. Показан последний замер.";
                    return;
                }
                Set(current);
            };
            timer.Start();
        }
        void Set(Row row)
        {
            latest=row;
            summary.Text=version+"\r\nЦП  "+Sample.Format(row.cpu,0)+"    ·    GPU  "+Sample.Format(row.gpu,1)+
                "    ·    ОЗУ  "+Sample.Format(row.memory>0?row.memory:-1,2)+"    ·    Потоки  "+(row.threads>0?row.threads.ToString():"—");
            if(inspection.SelectedIndex==0)Connections();
            chart=row.samples==null?new Sample[0]:row.samples.ToArray();
            DrawReading();
            plot.Invalidate();
        }
        void Connections()
        {
            if(latest==null)return;
            var row=latest;
            string addresses=String.IsNullOrWhiteSpace(row.endpoints)?"":row.endpoints.Replace(", ","\r\n");
            if(!String.IsNullOrWhiteSpace(row.networkNote))addresses=row.networkNote.Trim()+"\r\n"+addresses;
            if(addresses.Length==0)addresses="Нет доступных соединений.";
            if(ports.Text!=addresses)ports.Text=addresses;
        }
        async void Inspect()
        {
            int kind=inspection.SelectedIndex;
            ports.AccessibleName=inspection.SelectedItem.ToString();
            if(kind==0){Connections();return;}
            var row=latest;
            if(row==null)return;
            inspection.Enabled=false;
            ports.Text="Читаю сведения о процессе…";
            string result;
            try {result=await Task.Run(()=>LoadedItems(row.id,row.start,kind==1));}
            catch(Exception e) {result=e.GetBaseException().Message;}
            if(!IsDisposed){ports.Text=result;inspection.Enabled=true;}
        }
        int Selected()
        {
            if(cursor<0 || chart.Length==0)return chart.Length-1;
            DateTime end=chart[chart.Length-1].time;
            long target=end.AddSeconds(-120.0*(1-cursor/(double)Math.Max(1,plot.Width-1))).Ticks;
            int index=0;
            for(int i=1;i<chart.Length;i++)
                if(Math.Abs(target-chart[i].time.Ticks)<Math.Abs(target-chart[index].time.Ticks))index=i;
            return index;
        }
        void DrawReading()
        {
            int index=Selected(),channel=mode.SelectedIndex;
            if(index<0)return;
            var point=chart[index];
            double peak=chart.Max(x=>x.Value(channel));
            reading.Text=point.time.ToLocalTime().ToString("HH:mm:ss")+"   ·   "+mode.SelectedItem+"   "+
                Sample.Format(point.Value(channel),channel)+"     ·     Максимум за 2 мин   "+Sample.Format(peak,channel);
            if(channel>=3)reading.Text+="     ·     Весь ввод-вывод";
        }
        void PaintSamples(object sender,PaintEventArgs e)
        {
            if(chart.Length==0)return;
            int modeIndex=mode.SelectedIndex,w=plot.Width-8,h=plot.Height-12;
            if(w<30 || h<15)return;
            double top=modeIndex<2?100:Math.Max(.01,chart.Max(x=>x.Value(modeIndex)));
            int selected=Selected();
            var g=e.Graphics;
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            Color color=modeIndex==0?Accent:modeIndex<3?Color.SteelBlue:MediaStyle.Dark?Color.Turquoise:Color.Teal;
            using(var axis=new Pen(Color.FromArgb(48,Ink)))
            using(var stroke=new Pen(color,2))
            using(var marker=new SolidBrush(color))
            {
                for(int i=0;i<5;i++)g.DrawLine(axis,0,6+i*h/4,plot.Width,6+i*h/4);
                DateTime end=chart[chart.Length-1].time;
                PointF? before=null;
                for(int i=0;i<chart.Length;i++)
                {
                    var item=chart[i];
                    float x=4+(float)(w*(1-(end-item.time).TotalSeconds/120));
                    if(i==selected)g.DrawLine(axis,x,0,x,plot.Height);
                    double value=item.Value(modeIndex);
                    if(value<0) { before=null; continue; }
                    var point=new PointF(x,6+(float)(h*(1-value/top)));
                    if(before.HasValue && (item.time-chart[i-1].time).TotalSeconds<=8)
                        g.DrawLine(stroke,before.Value,point);
                    if(!before.HasValue || i==selected)g.FillEllipse(marker,x-3,point.Y-3,6,6);
                    before=point;
                }
            }
        }
        protected override void Dispose(bool disposing)
        {
            if(disposing)timer.Dispose();
            base.Dispose(disposing);
        }
    }
    IWin32Window WorkspaceOwner { get {return TopLevel ? this : TopLevelControl ?? this;} }
    void Details()
    {
        var selection=view.SelectedItem;
        if(selection!=null && selection.Group)
        {
            if(!expanded.Remove(selection.key))expanded.Add(selection.key);
            Render();
            return;
        }
        var row=Selected();
        if(row==null)return;
        string path="Нет доступа",publisher="Нет данных",product="",since="—";
        try
        {
            path=ApplicationPath(row);
            since=DateTime.FromFileTimeUtc(row.start).ToLocalTime().ToString("dd.MM.yyyy  HH:mm:ss");
            // Reading version resources from a network drive can suspend the UI.
            if(!path.StartsWith(@"\\",StringComparison.Ordinal) && new DriveInfo(Path.GetPathRoot(path)).DriveType==DriveType.Fixed)
            {
                var app=FileVersionInfo.GetVersionInfo(path);
                if(!String.IsNullOrWhiteSpace(app.CompanyName))publisher=app.CompanyName;
                if(!String.IsNullOrWhiteSpace(app.ProductVersion))product="  ·  "+app.ProductVersion;
            }
        }
        catch(Win32Exception error) { path=error.Message; }
        catch(InvalidOperationException error) { path=error.Message; }
        catch(IOException error) { path=error.Message; }
        catch(UnauthorizedAccessException error) { path=error.Message; }
        Row parent;
        if(!rows.TryGetValue(row.parent,out parent) || parent.start<=0 || parent.start>row.start || parent.id==row.id)parent=null;
        string version="Издатель  ·  "+publisher+product+"\r\nЗапуск  ·  "+since+"   ·   Родитель  "+
            (parent==null?(row.parent>0?"PID "+row.parent:"—"):parent.name+" ("+parent.id+")");
        Func<Row> refresh=()=>{
            Row current;
            return rows.TryGetValue(row.id,out current) && Same(row,current)?current:null;
        };
        using(var dialog=new DetailWindow(row,refresh,version,path,parent!=null))
        {
            var action=dialog.ShowDialog(WorkspaceOwner);
            if(action==DialogResult.OK)HistoryFor(row);
            else if(action==DialogResult.Yes && parent!=null)ReceiveProcess(parent.id,parent.start);
        }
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
            "«Разрешить». До снятия файл нельзя перемещать и обновлять.","Запретить запуск")))panel.ShowDialog(WorkspaceOwner);
    }
    protected override void StopModule()
    {
        try { if(restrictions!=null)restrictions.Dispose(); }
        finally { try {ClearOutbound();} finally {base.StopModule();} }
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsProcessCritical(IntPtr handle, out bool critical);
    static readonly HashSet<string> systemWindows=new HashSet<string>(new[] {
        "explorer", "winlogon", "csrss", "dwm", "lsass", "services", "smss", "wininit", "sihost",
        "shellExperienceHost", "startMenuExperienceHost" },StringComparer.OrdinalIgnoreCase);
    static bool Actionable(Row row,bool close,int ownPid)
    {
        if(row==null || row.Group || row.start<=0 || row.id<=0)return false;
        return !close || row.window && row.id>4 && row.id!=ownPid && !systemWindows.Contains(row.name);
    }
    void CloseWindow()
    {
        var row = Selected();
        if (!Actionable(row,true,ownPid))
        { Warn("Выберите обычное приложение с доступным временем запуска."); return; }
        if(!Ask("Закрыть окно","Отправить запрос на закрытие "+row.name+" (PID "+row.id+
            ")? Приложение сможет предложить сохранить изменения. Принудительное завершение отключено.","Запросить закрытие")) return;
        using (var p = Process.GetProcessById(row.id))
        {
            bool critical;
            if (p.StartTime.ToFileTimeUtc() != row.start || p.SessionId != ownSession ||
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
        double delta=(now-last).TotalSeconds;
        var current = new Dictionary<int, Row>();
        ports.Clear();
        omitted.Clear();
        string warning=PortTables(ReadPorts);
        var parents=Parents();
        var visible=WindowOwners();
        long sampledAt=now.ToFileTimeUtc();
        foreach (var p in Process.GetProcesses())
            using (p)
            {
                try
                {
                    if (p.Id == 0) continue;
                    var row=new Row { id=p.Id,name=p.ProcessName,window=visible.Contains(p.Id),
                        endpoints=PortText(p.Id),networkNote=warning };
                    current[p.Id]=row;
                    parents.TryGetValue(p.Id,out row.parent);
                    Row prior;
                    rows.TryGetValue(row.id,out prior);
                    if(!ReadUsage(row,prior))row.elapsed=-1;
                    if(row.start>sampledAt)
                    {
                        // This PID was created after the networking/window
                        // snapshots. Do not copy its predecessor's data.
                        row.endpoints="";
                        row.networkNote="Адреса появятся после следующего замера.";
                        row.parent=0;
                        row.window=false;
                    }
                    row.memory=p.WorkingSet64>>20;
                    row.threads=p.Threads.Count;
                }
                catch(Win32Exception) { if(current.ContainsKey(p.Id) && current[p.Id].start==0)current[p.Id].elapsed=-1; }
                catch(InvalidOperationException) { current.Remove(p.Id); }
            }
        foreach(var row in current.Values)
        {
            Row previous;
            if(rows.TryGetValue(row.id,out previous))Delta(row,previous,delta,Environment.ProcessorCount);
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
        foreach(var row in snapshot.Rows.Values)
        {
            Row previous;
            rows.TryGetValue(row.id,out previous);
            if(Same(row,previous) && (snapshot.Time-gpuStarted).TotalSeconds<=6)row.gpu=previous.gpu;
            Remember(row,previous,snapshot.Time);
        }
        rows=snapshot.Rows;
        DateTime now=last=snapshot.Time;
        float cpu = (float)Math.Min(100, rows.Values.Sum(x => Math.Max(0, x.cpu)));
        bool available=rows.Values.Any(x=>x.cpu>=0);
        if(!available)samples.Clear(); else samples.Enqueue(cpu);
        if (samples.Count > 60) samples.Dequeue();
        graph.Invalidate();
        status.Text="ЦП  "+(available?cpu.ToString("F1")+"%":"—")+"   ·   2 мин   ·   Процессов  "+rows.Count+
            "   ·   МБ/с — ввод и вывод"+snapshot.Warning;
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
                row.recent.gpu=row.gpu;
            }
            Render();
        }
        catch (Exception ex) { if (!IsDisposed) status.Text = "GPU · " + ex.Message; }
        finally { readingGpu = false; }
    }
    // Group by the image obtained from a verified live process handle. Never
    // merge unknown images or different applications sharing an EXE name.
    static Row[] Grouped(Row[] filtered,HashSet<string> expanded,int order,bool ascending)
    {
        var combined=new List<Row>();
        foreach(var item in filtered)item.depth=0;
        foreach(var group in filtered.GroupBy(r=>r.key,StringComparer.Ordinal))
        {
            var children=group.ToArray();
            if(String.IsNullOrEmpty(group.Key) || children.Length==1) { combined.AddRange(children);continue; }
            int network=children.Count(r=>!String.IsNullOrEmpty(r.endpoints));
            combined.Add(new Row {
                name=children[0].name, members=children,key=group.Key,expanded=expanded.Contains(group.Key),
                cpu=children.Any(x=>x.cpu>=0)?Math.Min(100,children.Sum(x=>Math.Max(0,x.cpu))):-1,
                gpu=children.Max(x=>x.gpu), memory=children.Sum(x=>x.memory), threads=children.Sum(x=>x.threads),
                read=children.Any(x=>x.read>=0)?children.Sum(x=>Math.Max(0,x.read)):-1,
                write=children.Any(x=>x.write>=0)?children.Sum(x=>Math.Max(0,x.write)):-1,
                endpoints=network>0?"С сетью   "+network:""
            });
        }
        var output=new List<Row>();
        var sorted=ascending?combined.OrderBy(r=>r.Key(order)):combined.OrderByDescending(r=>r.Key(order));
        foreach(var row in sorted)
        {
            output.Add(row);
            if(!row.Group || !row.expanded)continue;
            foreach(var item in row.members){item.depth=1;output.Add(item);}
        }
        return output.ToArray();
    }

    void Render()
    {
        var ordered = ascending ? rows.Values.OrderBy(r => r.Key(sort)) : rows.Values.OrderByDescending(r => r.Key(sort));
        var filtered=ordered.Where(r=>Include(scope.SelectedIndex,r) && (owners == null || owners.ContainsKey(r.id) && owners[r.id]==r.start) &&
            (r.name + " " + r.id + " " + r.endpoints).IndexOf(filter.Text, StringComparison.OrdinalIgnoreCase) >= 0).ToArray();
        string empty=selectedFile!=null?"В выборке нет доступных процессов. F5 проверит файл ещё раз.":
            owners!=null?"Выбранный процесс сейчас недоступен. Нажмите «Сброс».":"Ничего не найдено.";
        if(layout.SelectedIndex==2)
        {
            expanded.IntersectWith(rows.Values.Select(row=>row.key));
            view.Replace(Grouped(filtered,expanded,sort,ascending),empty,sort,ascending);
            return;
        }
        bool tree=layout.SelectedIndex==1;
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
        view.Replace(items,empty,sort,ascending);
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
        return (ipv6 ? "[" + new IPAddress(address,BitConverter.ToUInt32(data,offset+16)) + "]" : new IPAddress(address).ToString()) + ":" +
               (data[port] * 256 + data[port + 1]);
    }
    static string PortTables(Action<int,bool> query)
    {
        var failed=new List<string>();
        foreach (int family in new[]{2,23})
        foreach(bool tcp in new[]{true,false})
        {
            try { query(family,tcp); }
            catch(Win32Exception e)
            {
                failed.Add((tcp?"TCP":"UDP")+(family==2?"/IPv4":"/IPv6")+" ("+e.NativeErrorCode+")");
            }
        }
        return failed.Count==0?"":"   ·   Нет данных "+String.Join(", ",failed);
    }
    void AddPort(int pid,string text)
    {
        if(pid<=0)return;
        List<string> byProcess;
        if(!ports.TryGetValue(pid,out byProcess))ports[pid]=byProcess=new List<string>();
        if(byProcess.Count<512)byProcess.Add(text);
        else
        {
            int count;
            omitted.TryGetValue(pid,out count);
            omitted[pid]=count+1;
        }
    }
    string PortText(int pid)
    {
        List<string> values;
        if(!ports.TryGetValue(pid,out values))return "";
        int extra;
        return String.Join(", ",values)+(omitted.TryGetValue(pid,out extra)?", ещё "+extra:"");
    }
    static void ParsePorts(byte[] buffer,int size,bool tcp,bool v6,Action<int,string> add)
    {
        int stride=tcp ? (v6 ? 56 : 24) : (v6 ? 28 : 12);
        if(buffer==null || size<4 || size>buffer.Length)throw new Win32Exception(13);
        int count=BitConverter.ToInt32(buffer,0);
        if(count<0 || count>(size-4)/stride)throw new Win32Exception(13);
        for(int i=0,offset=4;i<count;i++,offset+=stride)
        {
            int pid=BitConverter.ToInt32(buffer,offset+stride-4);
            int local=offset+(tcp&&!v6?4:0);
            string value=(tcp?"TCP ":"UDP ")+Endpoint(buffer,local,v6);
            if(tcp && BitConverter.ToInt32(buffer,offset+(v6?48:0))!=2)
                value+=" → "+Endpoint(buffer,local+(v6?24:8),v6);
            add(pid,value);
        }
    }
    void ReadPorts(int family, bool tcp)
    {
        int size = 0;
        byte[] buffer = null;
        bool v6 = family == 23;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            int code = tcp ? GetExtendedTcpTable(buffer, ref size, false, family, 5, 0)
                           : GetExtendedUdpTable(buffer, ref size, false, family, 1, 0);
            if(code==122)
            {
                if(size<4 || size>16*1024*1024)throw new Win32Exception(122);
                buffer=new byte[size];
                continue;
            }
            if (code != 0) throw new Win32Exception(code);
            ParsePorts(buffer,size,tcp,v6,AddPort);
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
                if(needed==0 || needed>32768)throw new Win32Exception(122);
                count = needed;
                holders = new Holder[count];
            }
            throw new Win32Exception(code);
        }
        finally { RmEndSession(session); }
    }
    static string DropFile(IDataObject data)
    {
        if(data==null || !data.GetDataPresent(DataFormats.FileDrop,false))return null;
        var files=data.GetData(DataFormats.FileDrop,false) as string[];
        if(files==null || files.Length!=1 || String.IsNullOrEmpty(files[0]) ||
            files[0].Length<4 || !Char.IsLetter(files[0][0]) || files[0][1]!=':' || files[0][2]!='\\')return null;
        return files[0];
    }
    void FindFile()
    {
        using(var picker=new OpenFileDialog { Title="Найти открывшие файл приложения",RestoreDirectory=true })
            if(picker.ShowDialog(WorkspaceOwner)==DialogResult.OK)FindOwners(picker.FileName);
    }
    async void FindOwners(string path)
    {
        if(lookingForFile)return;
        lookingForFile=true;
        files.Enabled=false;
        int request=++ownerVersion;
        try
        {
            var holders=await Task.Run(delegate {
                if(path.StartsWith(@"\\",StringComparison.Ordinal) || !Path.IsPathRooted(path) ||
                    new DriveInfo(Path.GetPathRoot(path)).DriveType==DriveType.Network || !File.Exists(path))
                    throw new IOException("Выберите один локальный файл.");
                return Holders(path);
            });
            if(closing || IsDisposed || request!=ownerVersion)return;
            var sampled=DateTime.Now;
            await UpdateRows();
            if(closing || IsDisposed || request!=ownerVersion)return;
            var targets=new Dictionary<int,long>();
            foreach(var h in holders)
            {
                long start=((long)h.start.dwHighDateTime<<32)|(uint)h.start.dwLowDateTime;
                if(rows.ContainsKey(h.pid) && rows[h.pid].start==start && start>0)targets[h.pid]=start;
            }
            SetOwners(targets,path,OwnerTitle(path,sampled));
            scope.SelectedIndex=0;
            filter.Clear();
            view.ToStart();
            Render();
        }
        catch(Exception e) { if(!closing && !IsDisposed && request==ownerVersion)Warn(e.Message); }
        finally { lookingForFile=false; if(!closing && !IsDisposed)files.Enabled=true; }
    }
}
