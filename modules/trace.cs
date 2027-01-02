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
        internal long Index;
        internal double Offset;
        internal bool Pacing,Trigger,Stall,Spike,Resume;
        internal string Location { get { return (Pacing?"Кадр ":"Строка ")+(Pacing?Index:Row); } }
        internal string Marks { get {
            return String.Join(" · ",new[]{Trigger?"Триггер":null,Stall?"Задержка":null,Spike?"Выброс":null}.Where(x=>x!=null));
        } }
    }
    internal TraceSeries[] Series = {};
    internal double Threshold = 25;
    internal long Count { get { return count; } }
    internal long Skipped { get { return skipped; } }
    internal long Pauses { get; private set; }
    internal bool Pacing { get; private set; }
    readonly Queue<Frame> samples = new Queue<Frame>();
    readonly Dictionary<string,long> pausesByApp=new Dictionary<string,long>();
    readonly string path;
    int ms, pid, app, columns, frameNumber, trigger, stall, spike, delta;
    bool resume;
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
        Pacing=ms<0 && header.Contains("duration_ms") && header.Contains("frame_index");
        if(Pacing)
        {
            ms=Array.IndexOf(header,"duration_ms");
            frameNumber=Array.IndexOf(header,"frame_index");
            trigger=Array.IndexOf(header,"is_trigger_frame");
            stall=Array.IndexOf(header,"is_pacing_stall");
            spike=Array.IndexOf(header,"is_relative_spike");
            delta=Array.IndexOf(header,"offset_from_trigger_ms");
            if(trigger<0 || stall<0 || spike<0 || delta<0)
                throw new IOException("Не хватает столбцов меток в CSV Stuttometer.");
        }
        if (ms < 0) throw new IOException("Откройте CSV PresentMon или экспорт кадров Stuttometer.");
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
                NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !(value >= 0.0001 && value <= 60000))
        {
            ++skipped;
            return;
        }
        string name = Pacing?"Кадры Stuttometer":app >= 0 ? fields[app] : "Процесс";
        if (pid >= 0) name += " · " + fields[pid];
        if (name.Length > 1024) { ++skipped; return; }
        if(String.IsNullOrWhiteSpace(name))name="Приложение";
        name=name.Replace('\t',' ').Replace('\r',' ');
        if(value>=2000)
        {
            long prior;
            if(pausesByApp.TryGetValue(name,out prior) || pausesByApp.Count<100)
                pausesByApp[name]=prior+1;
            ++Pauses;resume=true;return;
        }
        var sample=new Frame { Name=name,Ms=value,Row=row,Pacing=Pacing,Resume=resume };
        if(Pacing && (!Int64.TryParse(fields[frameNumber],NumberStyles.None,CultureInfo.InvariantCulture,out sample.Index) ||
            !Double.TryParse(fields[delta],NumberStyles.Float,CultureInfo.InvariantCulture,out sample.Offset) ||
            !(Math.Abs(sample.Offset)<=1e9) || !Boolean.TryParse(fields[trigger],out sample.Trigger) ||
            !Boolean.TryParse(fields[stall],out sample.Stall) || !Boolean.TryParse(fields[spike],out sample.Spike)))
        {
            ++skipped;
            return;
        }
        ++count;
        resume=false;
        if (samples.Count == Window) samples.Dequeue();
        samples.Enqueue(sample);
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
            Pauses=0;
            pausesByApp.Clear();
            Pacing=resume=false;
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
        Series=groups.Take(100).Select(group=>TraceSeries.Csv(group.Key,group.ToArray(),Threshold)).ToArray();
        foreach(var series in Series)
        {
            pausesByApp.TryGetValue(series.Name,out series.Pauses);
            result.Add(String.Format("{0}    {1:N0} кадров    {2:F1} FPS    p50 {3:F1} мс    скачков {4}",
                series.Name,series.Count,series.Average,series.Median,series.SpikeCount));
            foreach(var incident in series.Incidents.Take(10))
                result.Add(String.Format("    Строка {0}    {1:F2} мс",incident.Row,incident.Ms));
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
    readonly object stopGate=new object();
    internal void Stop()
    {
        lock(stopGate)
        {
            if(process.HasExited)return;
            using(var helper=Process.Start(Command(true)))
            {
                if(!helper.WaitForExit(2600) || helper.ExitCode!=0)
                    if(!process.HasExited)throw new IOException("Сеанс не остановился. Лимит записи составляет 5 минут.");
            }
        }
    }
    public void Dispose()
    {
        if(copy==null && output!=null)output.Dispose();
        process.Dispose();
        binary.Dispose();
    }
}

#if HISTORY_COMBINED
sealed class FrameAnalysis : Orbit
#else
class Tool : Orbit
#endif
{
    readonly Stuttometer full=new Stuttometer(Root);
    Stuttometer.Host host;
    readonly MediaChoice process=new MediaChoice("Приложение",196);
    readonly MediaSlider threshold=new MediaSlider("Порог",5,500,25,148," мс");
    readonly MediaCheck notify=new MediaCheck("Сигналы",126);
    readonly MediaCheck live=new MediaCheck("Следить",120);
    readonly MediaCheck anonymous=new MediaCheck("Без имён",130,true);
    readonly Label state=Caption(32),status=Caption(32),point=Caption(30),empty=Caption(80);
    readonly Label reportName=MediaStyle.Label("",450);
    readonly Panel main=new Panel{Dock=DockStyle.Fill};
    readonly Panel intro=new Panel{Dock=DockStyle.Fill};
    readonly TraceStats stats=new TraceStats();
    readonly TraceChart graph=new TraceChart();
    readonly TraceScroll view=new TraceScroll();
    readonly NotifyIcon alerts=new NotifyIcon{ Text="sTools · Анализ FPS",Icon=SystemIcons.Information };
    readonly ToolTip hint=new ToolTip { InitialDelay=350,AutoPopDelay=10000 };
    readonly Timer debounce=new Timer { Interval=190 };
    MediaButton original,start,stop,open,export,reset,details,summary,method;
    PacingProfile tuning;
    string path,caption;
    TraceSeries[] options=new TraceSeries[0];
    TraceSeries selected;
    Recording recording;
    LiveCapture capture;
    DateTime nextNotice;
    long latest;
    int request;
    bool closed,stopping,busy,filling;
#if HISTORY_COMBINED
    DateTime liveFpsAt;
    string liveFpsProcess;
    long liveFpsRow;
    double liveFps=-1;
    internal double LiveFps
    {
        get {return capture!=null && !capture.Finished && (DateTime.UtcNow-liveFpsAt).TotalSeconds<=3 ? liveFps : -1;}
    }

    void UpdateLiveFps()
    {
        if(capture==null || selected==null || selected.IsBundle || selected.Frames.Length==0)return;
        var frames=selected.Frames;
        long row=frames[frames.Length-1].Row;
        if(liveFpsProcess==selected.Name && liveFpsRow==row)return;
        liveFpsProcess=selected.Name;liveFpsRow=row;
        double mean=frames.Skip(Math.Max(0,frames.Length-60)).Average(frame=>frame.Ms);
        liveFps=mean>0?1000/mean:-1;
        liveFpsAt=DateTime.UtcNow;
    }

    internal FrameAnalysis()
    {
        TopLevel=false;
        FormBorderStyle=FormBorderStyle.None;
        Dock=DockStyle.Fill;
        StartModule();
        Disposed+=delegate { if(!closed)StopModule(); };
    }
#endif
    static Label Caption(int height)
    {
        return new Label { ForeColor=MediaStyle.Sub,Dock=DockStyle.Top,Height=height,TextAlign=ContentAlignment.MiddleLeft,
            UseMnemonic=false,AutoEllipsis=true };
    }
    MediaButton Button(string text,int width,Action run,bool primary=false)
    {
        return new MediaButton(text,width,delegate {
            try { run(); } catch(Exception e) { Warn(e.Message); }
        },primary);
    }
    void Note(string message)
    {
        if(closed)return;
        state.Text=message;
        hint.SetToolTip(state,message);
    }
    void ControlsForSource()
    {
        bool csv=recording!=null;
        bool bundle=selected!=null && selected.IsBundle;
        process.Visible=live.Visible=notify.Visible=!bundle;
        reportName.Visible=bundle;
        if(bundle)
        {
            reportName.Text=selected+"   ·   "+selected.Count.ToString("N0")+" кадров";
            hint.SetToolTip(reportName,selected.Name);
        }
        process.Enabled=options.Length>1;
        start.Enabled=open.Enabled=capture==null;
        stop.Enabled=capture!=null && !stopping;
        export.Enabled=anonymous.Enabled=summary.Enabled=selected!=null;
        method.Visible=!bundle;
        method.Enabled=csv && selected!=null;
        live.Enabled=csv && capture==null;
        threshold.Visible=csv && selected!=null && selected.Profile!=null && selected.Profile.UsesThreshold;
        notify.Enabled=csv && live.Checked;
        if(!notify.Enabled || !notify.Checked)alerts.Visible=false;
        details.Enabled=view.SelectedItem!=null;
    }
    protected override void StartModule()
    {
        var args=Environment.GetCommandLineArgs();
        if(args.Length>2 && args[2]==Stuttometer.Mode)
        {
            host=new Stuttometer.Host(args);
            Every(240,delegate { if(host.Complete())Application.ExitThread(); });
            return;
        }
        Text="Анализ FPS";
        Size=new Size(992,678);
        MinimumSize=new Size(798,520);
        Padding=new Padding(16);
        KeyPreview=true;
        KeyDown+=(s,e)=> {
            if(e.Control && e.KeyCode==Keys.O && open.Enabled){open.PerformClick();e.SuppressKeyPress=true;}
            if(e.Control && e.KeyCode==Keys.S && export.Enabled){export.PerformClick();e.SuppressKeyPress=true;}
            if(e.KeyCode==Keys.Escape && graph.IsZoomed){graph.ResetRange();e.SuppressKeyPress=true;}
        };
        AllowDrop=true;
        DragEnter+=(s,e)=>e.Effect=capture==null && e.Data.GetDataPresent(DataFormats.FileDrop)?DragDropEffects.Copy:DragDropEffects.None;
        DragDrop+=(s,e)=> {
            var files=e.Data.GetData(DataFormats.FileDrop) as string[];
            if(files!=null && files.Length==1 && capture==null)ReadFile(files[0]);
            else Note("Перетащите один CSV, JSON или JSONL.");
        };
        var bar=MediaStyle.Row();
        original=Button(full.Title,202,StartFull,true);
        open=Button("Открыть файл",135,SelectLog);
        start=Button("Запись CSV",118,StartCapture);
        stop=Button("Стоп",70,StopCapture);
        summary=Button("Сводка",103,ShowSummary);
        export=Button("JSON",73,Export);
#if HISTORY_COMBINED
        bar.Controls.AddRange(new Control[]{open,start,stop,summary,export});
#else
        bar.Controls.AddRange(new Control[]{original,open,start,stop,summary,export});
#endif
        hint.SetToolTip(original,"Официальный инструмент ETW для поиска причин рывков и звуковых сбоев");
        hint.SetToolTip(open,"Открыть файл PresentMon или Stuttometer  ·  Ctrl + O");
        hint.SetToolTip(start,"Выбрать локальный PresentMon CLI 2.x для записи CSV");
        hint.SetToolTip(export,"Сохранить сводку без необработанных событий  ·  Ctrl + S");
        hint.SetToolTip(anonymous,"При экспорте убрать имя, PID и тексты из отчёта. Времена кадров останутся.");
        hint.SetToolTip(threshold,"Порог зависит от метода поиска. Двойной щелчок вернёт 25 мс.");
        hint.SetToolTip(summary,"Сводка с графиком, экспортом PNG и копированием текста");
        hint.SetToolTip(live,"Обновлять CSV по мере записи файла");
        hint.SetToolTip(notify,"Показывать уведомления при скачках, пока открыт обновляемый CSV");
        process.SelectedIndexChanged+=delegate { if(!filling){latest=0;Display();} };
        debounce.Tick+=delegate {
            debounce.Stop();
            if(selected!=null && !selected.IsBundle && !closed){ latest=0;Display(); }
        };
        threshold.ValueChanged+=delegate { debounce.Stop(); debounce.Start(); };
        alerts.BalloonTipClicked+=delegate { Reveal(); };
        notify.CheckedChanged+=delegate { ControlsForSource(); };
        live.CheckedChanged+=delegate {
            if(filling)return;
            ControlsForSource();
            if(recording!=null)Reload();
        };

        var optionsRow=MediaStyle.Row();
        optionsRow.WrapContents=false;
        optionsRow.Controls.AddRange(new Control[]{reportName,process,threshold,live,anonymous});
        optionsRow.SizeChanged+=delegate {
            int spare=optionsRow.Width-optionsRow.Padding.Horizontal-process.Margin.Horizontal-4;
            foreach(var item in new Control[]{threshold,live,notify,anonymous})spare-=item.Width+item.Margin.Horizontal;
            process.Width=Math.Max(150,Math.Min(380,spare));
        };
        var workspace=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=1,RowCount=2,Margin=Padding.Empty };
        workspace.RowStyles.Add(new RowStyle(SizeType.Percent,51));
        workspace.RowStyles.Add(new RowStyle(SizeType.Percent,49));
        workspace.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        var top=new Panel{Dock=DockStyle.Fill,Margin=Padding.Empty};
        var bottom=new Panel{Dock=DockStyle.Fill,Margin=Padding.Empty};
        graph.Describe=message=>point.Text=message??caption;
        graph.Inspect=InspectRow;
        graph.Zoomed=delegate { reset.Enabled=graph.IsZoomed; };
        point.Dock=DockStyle.Bottom;
        point.ForeColor=Ink;
        top.Controls.AddRange(new Control[]{graph,point});
        var commands=new Panel { Dock=DockStyle.Top,Height=42 };
        details=Button("Сведения",115,Inspect);
        reset=Button("Весь график",137,graph.ResetRange);
        method=Button("Метод",95,Settings);
        var right=MediaStyle.Row();
        right.Dock=DockStyle.Right;
        right.AutoSize=false;right.WrapContents=false;right.Width=376;
        right.Controls.AddRange(new Control[]{method,reset,details});
        status.Dock=DockStyle.Fill;
        commands.Controls.AddRange(new Control[]{status,right});
        empty.Dock=DockStyle.Fill;
        empty.TextAlign=ContentAlignment.MiddleCenter;
        empty.BackColor=MediaStyle.Field;
        view.PaintRow=PaintEvent;
        view.Changed=delegate { details.Enabled=view.SelectedItem!=null; };
        view.DoubleClick+=delegate { if(details.Enabled)details.PerformClick(); };
        view.KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Enter && details.Enabled){details.PerformClick();e.SuppressKeyPress=true;}};
        bottom.Controls.AddRange(new Control[]{view,empty,commands});
        workspace.Controls.Add(top,0,0);
        workspace.Controls.Add(bottom,0,1);
        main.Controls.AddRange(new Control[]{workspace,stats,optionsRow});
        main.Visible=false;
        Welcome();
        Controls.AddRange(new Control[]{main,intro,state,bar});
        ControlsForSource();
        Note("Для трассировки нужен доступ администратора. Готовые отчёты открываются локально.");
        Every(1000,Poll);
    }
    void Welcome()
    {
        var table=new TableLayoutPanel { ColumnCount=1,RowCount=3,Dock=DockStyle.Fill,Padding=new Padding(0,6,0,2) };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        foreach(var item in new[]{
            new[]{"Поиск причины рывков","В Stuttometer выберите игру. Ctrl + F11 запускает и останавливает трассировку. "+
                "В инспекторе доступны причины, драйверы и график проблемного кадра."},
            new[]{"Разбор записи","Перетащите CSV из PresentMon или CSV, JSON и JSONL из Stuttometer. "+
                "Откройте сводку, чтобы сохранить карточку PNG или скопировать текст."},
            new[]{"Наблюдение за FPS","Для собственного CSV выберите PresentMon CLI 2.x. Включите «Следить» для обновления графика "+
                "и уведомлений о длинных кадрах."}})
        {
            table.RowStyles.Add(new RowStyle(SizeType.Percent,100f/3));
            var card=new Panel { Dock=DockStyle.Fill,Padding=new Padding(18,9,18,8),BackColor=MediaStyle.Field,
                Margin=new Padding(2,5,2,5) };
            var title=Caption(34);
            title.ForeColor=MediaStyle.Accent; title.Text=item[0];
            var content=Caption(58);
            content.Text=item[1];content.Dock=DockStyle.Fill;content.TextAlign=ContentAlignment.TopLeft;
            card.Controls.AddRange(new Control[]{content,title});
            table.Controls.Add(card);
        }
        intro.Controls.Add(table);
    }
    protected override void Open()
    {
        if(host==null && !closed)StartFull();
    }
    async void StartFull()
    {
        try
        {
            await full.Open(this,original);
            if(!closed && full.Running)Hide();
        }
        catch(Exception e)
        {
            if(!closed)MessageBox.Show(e.GetBaseException().Message,"Stuttometer",MessageBoxButtons.OK,MessageBoxIcon.Error);
        }
    }
    void PaintEvent(int index,Graphics graphics,Rectangle r,bool active)
    {
        if(selected==null || index<0 || index>=selected.Incidents.Length)return;
        var item=selected.Incidents[index];
        if(active)using(var fill=new SolidBrush(Color.FromArgb(42,Accent)))graphics.FillRectangle(fill,r);
        int a=r.Width*21/100,b=r.Width*15/100,c=r.Width*12/100;
        MediaStyle.Draw(graphics,item.Category,Font,new Rectangle(11,r.Top,a-15,r.Height),MediaStyle.Sub);
        MediaStyle.Draw(graphics,item.Ms.ToString("F2")+" мс",Font,new Rectangle(a,r.Top,b-6,r.Height),Accent);
        MediaStyle.Draw(graphics,item.Title,Font,new Rectangle(a+b,r.Top,r.Width-a-b-c-8,r.Height),Ink);
        if(item.Confidence>0)MediaStyle.Draw(graphics,item.Confidence.ToString("P0"),Font,
            new Rectangle(r.Right-c,r.Top,c-12,r.Height),MediaStyle.Sub,TextFormatFlags.Right);
    }
    void InspectRow(long row)
    {
        if(selected==null)return;
        int i=Array.FindIndex(selected.Incidents,item=>item.Row==row);
        if(i<0 && !selected.IsBundle)
        {
            var sample=selected.Frames.FirstOrDefault(x=>x.Row==row);
            if(sample==null)return;
            var entry=new TraceSeries.Event { Row=row,Ms=sample.Ms,Sample=sample,Category=sample.Location,Title="Кадр" };
            using(var dialog=new Detail(selected,entry,anonymous.Checked))dialog.ShowDialog(this);
            return;
        }
        if(i<0){point.Text="Для этого интервала нет отдельного события. Выберите строку в списке.";return;}
        view.SelectedIndex=i;
        Inspect();
    }
    sealed class Detail : Orbit
    {
        internal Detail(TraceSeries series,TraceSeries.Event item,bool anonymous)
        {
            Text=series.IsBundle?"Событие "+item.Row+"   ·   "+item.Category:"Время кадра   ·   "+item.Category;
            Padding=new Padding(18,0,18,18);
            Size=new Size(708,494);
            MinimumSize=new Size(558,344);
            var body=new TraceScroll(series.Description(item));
            var heading=new Panel { Dock=DockStyle.Top,Height=42 };
            var name=Caption(42);
            name.Dock=DockStyle.Fill;
            name.Text=series.ToString()+"   ·   "+(item.Title.Length>24?item.Title.Substring(0,23)+"…":item.Title);
            name.ForeColor=Ink;
            var card=new MediaButton("Карточка",124,delegate {
                using(var dialog=new TraceSummary(series,item,anonymous))dialog.ShowDialog(this);
            }) { Dock=DockStyle.Right };
            heading.Controls.AddRange(new Control[]{name,card});
            Controls.Add(body);
            var sample=item.Frames;
            if(!series.IsBundle)
            {
                int index=Array.FindIndex(series.Frames,f=>f.Row==item.Row);
                sample=series.Frames.Skip(Math.Max(0,index-60)).Take(121).ToArray();
            }
            if(sample!=null && sample.Length!=0)
            {
                var chart=new TraceChart { Height=148,Dock=DockStyle.Top };
                var note=Caption(30);
                chart.Describe=text=>note.Text=text??"Время кадров вокруг события";
                chart.Fill(series.IsBundle?null:series,sample,series.Limit);
                Controls.Add(note);Controls.Add(chart);
            }
            Controls.Add(heading);
            Shown+=delegate { body.Focus(); };
            KeyPreview=true;KeyDown+=(s,e)=>{if(e.KeyCode==Keys.Escape)Close();};
        }
    }
    void Inspect()
    {
        var item=view.SelectedItem;
        if(item==null || selected==null)return;
        using(var dialog=new Detail(selected,item,anonymous.Checked))dialog.ShowDialog(this);
    }
    void ShowSummary()
    {
        if(selected==null)return;
        using(var dialog=new TraceSummary(selected,null,anonymous.Checked))dialog.ShowDialog(this);
    }
    void Settings()
    {
        if(selected==null || selected.IsBundle)return;
        using(var form=new PacingDialog(selected.Profile,selected.NativeCsv))
        {
            if(form.ShowDialog(this)!=DialogResult.OK)return;
            tuning=form.Settings;
            latest=0;
            Display();
        }
    }
    void Display()
    {
        int position=process.SelectedIndex;
        selected=position>=0 && position<options.Length?options[position]:null;
        bool active=selected!=null;
        main.Visible=active;
        intro.Visible=!active;
        if(!active)
        {
            stats.Data=null;
            graph.Fill(null,new Recording.Frame[0],0);
            view.Set(new TraceSeries.Event[0]);
            ControlsForSource();
            return;
        }
        if(!selected.IsBundle)
        {
            var profile=tuning??selected.Profile;
            if(profile.Mode==PacingProfile.Rule.Original && !selected.NativeCsv)profile=selected.Profile;
            if(profile!=selected.Profile || selected.AppliedThreshold!=threshold.Value)profile.Analyze(selected,threshold.Value);
        }
        stats.Data=selected;
#if HISTORY_COMBINED
        UpdateLiveFps();
#endif
        string interval=selected.IsBundle?"События Stuttometer":selected.Count.ToString("N0")+" кадров   ·   "+selected.Profile.Title+
            (selected.Limit>0?"   "+selected.Limit.ToString("F1")+" мс":"");
        caption=interval+"   ·   Выделите интервал мышью. ПКМ сбрасывает выбор.";
        graph.Fill(selected,selected.Frames,selected.Limit);
        hint.SetToolTip(process,selected.Name);
        status.Text=selected.IsBundle?"События   ·   "+selected.SpikeCount+"   ·   гипотезы Stuttometer":
            "События   ·   "+selected.Incidents.Length+" из "+selected.SpikeCount;
        view.Set(selected.Incidents);
        empty.Text=selected.IsBundle?"В этом отчёте нет отдельных событий.":"Для этого метода событий не найдено.";
        view.Visible=selected.Incidents.Length>0;
        empty.Visible=selected.Incidents.Length==0;
        ControlsForSource();
        WarnSpike();
    }
    void WarnSpike()
    {
        if(selected==null || selected.IsBundle || selected.Count==0)return;
        var spike=selected.Incidents.FirstOrDefault(e=>e.Row>latest);
        if(latest>0 && live.Checked && notify.Checked && spike!=null && DateTime.UtcNow>nextNotice)
        {
            nextNotice=DateTime.UtcNow.AddSeconds(15);
            alerts.Visible=true;
            alerts.ShowBalloonTip(4000,"Длинный кадр",selected+"   ·   "+spike.Ms.ToString("F1")+" мс   ·   строка "+spike.Row,ToolTipIcon.Warning);
        }
        latest=selected.Frames[selected.Frames.Length-1].Row;
    }
    void Bind(TraceSeries[] next)
    {
        string prior=selected==null?"":selected.Name;
        int i=Math.Max(0,Array.FindIndex(next,data=>data.Name==prior));
        bool rebuild=next.Length!=options.Length || !next.Select(v=>v.Name).SequenceEqual(options.Select(v=>v.Name));
        options=next;
        filling=true;
        try { if(rebuild)process.Set(next.Select(v=>v.ToString()),i); }
        finally { filling=false; }
        if(next.Length==0 || next[i].Name!=prior)latest=0;
        Display();
    }
    void StartCapture()
    {
        using(var exe=new OpenFileDialog{Filter="PresentMon CLI|PresentMon*.exe",Title="Выберите доверенный PresentMon CLI 2.x",RestoreDirectory=true})
        using(var csv=new SaveFileDialog { Filter="Новый CSV|*.csv",Title="Запись всех приложений, включая имена. До 5 минут или 256 МиБ",
            FileName="Frames-"+DateTime.Now.ToString("yyyyMMdd-HHmmss")+".csv",RestoreDirectory=true })
        {
            if(exe.ShowDialog(this)!=DialogResult.OK || csv.ShowDialog(this)!=DialogResult.OK)return;
            if(File.Exists(csv.FileName))throw new IOException("Укажите новое имя файла CSV.");
            capture=new LiveCapture(exe.FileName,csv.FileName);
            tuning=null;
            path=csv.FileName;
            filling=true; live.Checked=true; filling=false;
            Reload();
            Note("Запись всех приложений. До 5 минут или 256 МиБ. CSV сохраняется на диске.");
        }
    }
    Task stopTask;
    async void StopCapture()
    {
        var current=capture;
        if(current==null || stopping)return;
        stopping=true;ControlsForSource();
        Note("Остановка сеанса PresentMon…");
        try { stopTask=Task.Run((Action)current.Stop); await stopTask; }
        catch(Exception e) { if(!closed)Note(e.Message); }
        finally { stopping=false; if(!closed)ControlsForSource(); }
    }
    void Poll()
    {
        if(closed)return;
        string message;
        int code;
        if(full.Collect(out message,out code))
        {
            Note(message);original.Text=full.Title;
            if(code!=0)
            {
                Reveal();
                MessageBox.Show(message,"Stuttometer",MessageBoxButtons.OK,MessageBoxIcon.Error);
            }
        }
        if(capture!=null && !stopping && capture.Finished)
        {
            Note(capture.Error??"Запись завершена. Файл CSV сохранён.");
            capture.Dispose();capture=null;
            ControlsForSource();
        }
        if((Visible || capture!=null || notify.Checked) && live.Checked && !busy && recording!=null && !graph.IsZoomed)RefreshRows();
    }
    protected override void StopModule()
    {
        closed=true;
        debounce.Dispose();alerts.Dispose();hint.Dispose();
        try
        {
            if(host!=null)host.Dispose();
            full.Dispose();
        }
        finally
        {
            if(capture!=null)
            {
                try
                {
                    if(stopping && stopTask!=null)stopTask.Wait(2850);
                    else if(!capture.Finished)capture.Stop();
                    var until=DateTime.UtcNow.AddMilliseconds(600);
                    while(!capture.Finished && DateTime.UtcNow<until)System.Threading.Thread.Sleep(25);
                }
                catch(Exception e) { Console.Error.WriteLine(e.Message); }
                finally{if(capture.Finished)capture.Dispose();}
            }
        }
    }
    void SelectLog()
    {
        using(var d=new OpenFileDialog { Filter="PresentMon и Stuttometer|*.csv;*.json;*.jsonl;*.ndjson|CSV|*.csv|JSON и JSONL|*.json;*.jsonl;*.ndjson",RestoreDirectory=true })
            if(d.ShowDialog(this)==DialogResult.OK)ReadFile(d.FileName);
    }
    void ReadFile(string file)
    {
        try
        {
            if(!new[]{".csv",".json",".jsonl",".ndjson"}.Contains(Path.GetExtension(file),StringComparer.OrdinalIgnoreCase))
                throw new IOException("Откройте CSV PresentMon или CSV, JSON, JSONL из Stuttometer.");
            tuning=null;
            path=file;
            filling=true;
            live.Checked=false;
            filling=false;
            Reload();
        }
        catch(Exception e){Note(e.Message);}
    }
    void Reload()
    {
        if(path==null)return;
        request++;
        recording=String.Equals(Path.GetExtension(path),".csv",StringComparison.OrdinalIgnoreCase)?new Recording(path):null;
        latest=0;
        Bind(new TraceSeries[0]);
        Note("Чтение "+Path.GetFileName(path)+"…");
        RefreshRows();
    }
    async void RefreshRows()
    {
        if(closed || busy || path==null)return;
        int token=request;
        busy=true;
        try
        {
            var current=recording;
            var file=path;
            bool watch=live.Checked;
            TraceSeries[] data;
            if(current==null)
            {
                var bundle=await Task.Run(()=>StutterBundle.Read(file));
                data=new[]{bundle};
            }
            else
            {
                current.Threshold=threshold.Value;
                var rows=await Task.Run(()=>current.Read(watch));
                if(rows==null)return;
                data=current.Series;
            }
            if(closed || token!=request)return;
            if(current!=null)
            {
                if(data.Length==0)
                {
                    Bind(data);
                    Note(watch?"Жду полные строки CSV…":"Нет кадров. Проверьте столбцы времени кадра и кодировку UTF-8.");
                    return;
                }
                Note((capture!=null?"Идёт запись   ·   ":watch?"Наблюдение   ·   ":"")+Path.GetFileName(file)+
                    "   ·   кадров "+current.Count.ToString("N0")+"   ·   пауз "+current.Pauses.ToString("N0")+
                    "   ·   неверных строк "+current.Skipped.ToString("N0"));
            }
            else Note(Path.GetFileName(file)+"   ·   Stuttometer   ·   "+(data[0].Average>0?
                "выберите событие для просмотра причин и контекста кадра.":"в отчёте нет общей сводки FPS."));
            Bind(data);
        }
        catch(Exception e)
        {
            if(!closed && token==request)Note(e is ArgumentException?"Не удалось прочитать отчёт. Проверьте формат JSON и кодировку UTF-8.":e.Message);
        }
        finally { busy=false;if(!closed && token!=request)RefreshRows(); }
    }
    async void Export()
    {
        var data=selected;
        if(data==null)return;
        using(var picker=new SaveFileDialog { Filter="Сводка JSON|*.json",FileName="sTools-frames.json",RestoreDirectory=true })
        {
            try
            {
                if(picker.ShowDialog(this)!=DialogResult.OK)return;
                var file=picker.FileName;
                if(String.Equals(file,path,StringComparison.OrdinalIgnoreCase))throw new IOException("Выберите отдельный файл для сводки.");
                bool redact=anonymous.Checked;
                await Task.Run(delegate {
                    string json=data.Report(redact);
                    string temp=file+"."+Guid.NewGuid().ToString("N")+".new";
                    try
                    {
                        File.WriteAllText(temp,json,new UTF8Encoding(false));
                        if(File.Exists(file))File.Replace(temp,file,null);else File.Move(temp,file);
                    }
                    finally { if(File.Exists(temp))File.Delete(temp); }
                });
                Note("Сводка сохранена   ·   "+Path.GetFileName(file));
            }
            catch(Exception e) { if(!closed)Warn(e.Message); }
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
