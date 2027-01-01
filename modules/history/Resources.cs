using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

// A point represents one sampled instant. Do not mix the highest CPU reading
// with applications from a different, more recent point in the same interval.
sealed class ResourcePoint
{
    internal sealed class Member
    {
        internal int Id;
        internal long Start,Memory;
        internal double Cpu,Gpu,Io;
        internal string Name;
        internal string[] Describe()
        {
            return new[]{Name,Id.ToString(),Text(Cpu,0),Memory>0?Memory.ToString("N0"):"—",Text(Gpu,2),Text(Io,3)};
        }
        internal object Key(int index)
        {
            switch(index)
            {
                case 0:return Name;
                case 1:return Id;
                case 2:return Cpu;
                case 3:return Memory;
                case 4:return Gpu;
                default:return Io;
            }
        }
    }
    static readonly CultureInfo Inv=CultureInfo.InvariantCulture;
    internal const int MetricCount=6, Temperature=5;
    internal DateTime Time;
    internal double[] Values;
    string raw;
    internal static string Text(double v,int metric)
    {
        if(v<0)return "—";
        if(metric==Temperature)return v.ToString("F1")+" °C";
        return metric<3?v.ToString("F1")+"%":(v>0 && v<.01?"<0,01":v.ToString("F2"))+" МБ/с";
    }
    internal static string Label(int metric)
    {
        switch(metric)
        {
            case 0:return "ЦП";
            case 1:return "ОЗУ";
            case 2:return "Пик GPU";
            case 3:return "Диск";
            case Temperature:return "Термозоны";
            default:return "Сеть";
        }
    }
    static string Number(double value)
    {
        return value<0 || Double.IsNaN(value) || Double.IsInfinity(value) ? "-" : value.ToString("0.##",Inv);
    }
    static bool ReadNumber(string str,bool percent,out double value)
    {
        if(str=="-") { value=-1;return true; }
        return Double.TryParse(str,NumberStyles.AllowDecimalPoint,Inv,out value) &&
            value>=0 && value<=(percent?100:1000000000);
    }
    internal static string Encode(DateTime time,double[] metrics,IEnumerable<Member> processes)
    {
        var row=new StringBuilder(time.ToUniversalTime().ToString("yyyyMMddHHmmss",Inv));
        foreach(double metric in metrics.Take(Temperature))row.Append('\t').Append(Number(metric));
        foreach(var p in processes.Take(11))
        {
            string name=ProcessTransitions.Clean(p.Name);
            if(name.Length==0 || p.Id<=0 || p.Start<=0)continue;
            row.Append('\t').Append(p.Id).Append(',').Append(p.Start).Append(',')
                .Append(Number(p.Cpu)).Append(',').Append(p.Memory).Append(',')
                .Append(Number(p.Gpu)).Append(',').Append(Number(p.Io)).Append(',').Append(name);
        }
        if(metrics.Length==MetricCount && metrics[Temperature]>=0)
            row.Append("\tT=").Append(Number(metrics[Temperature]));
        return row.ToString();
    }
    internal static ResourcePoint Parse(string row)
    {
        if(String.IsNullOrEmpty(row) || row.Length>8192)return null;
        string[] fields=row.Split(new[]{'\t'},7);
        DateTime time;
        if(fields.Length<6 || !DateTime.TryParseExact(fields[0],"yyyyMMddHHmmss",Inv,
            DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out time))return null;
        var values=new double[MetricCount];
        for(int i=0;i<Temperature;++i)
            if(!ReadNumber(fields[i+1],i<3,out values[i]))return null;
        string processes=fields.Length==7?fields[6]:"";
        values[Temperature]=-1;
        int token=processes.LastIndexOf('\t')+1;
        if(processes.IndexOf("T=",token,StringComparison.Ordinal)==token)
        {
            string value=processes.Substring(token+2);
            double degrees;
            if(ReadNumber(value,false,out degrees) && degrees<=125)values[Temperature]=degrees;
            processes=token==0?"":processes.Substring(0,token-1);
        }
        return new ResourcePoint { Time=time,Values=values,raw=processes };
    }
    internal Member[] Processes()
    {
        var result=new List<Member>();
        foreach(string value in raw.Split('\t').Take(11))
        {
            string[] cells=value.Split(new[]{','},7);
            var p=new Member();
            if(cells.Length!=7 || !Int32.TryParse(cells[0],out p.Id) || p.Id<=0 ||
                !Int64.TryParse(cells[1],out p.Start) || p.Start<=0 ||
                !ReadNumber(cells[2],true,out p.Cpu) || !Int64.TryParse(cells[3],out p.Memory) || p.Memory<0 ||
                !ReadNumber(cells[4],true,out p.Gpu) || !ReadNumber(cells[5],false,out p.Io) ||
                String.IsNullOrWhiteSpace(cells[6]) || cells[6].Length>512 || cells[6].Any(Char.IsControl) ||
                result.Any(prior=>prior.Id==p.Id))continue;
            p.Name=cells[6];
            result.Add(p);
        }
        return result.ToArray();
    }
}

sealed class ResourceSeries
{
    internal const int Buckets=150;
    internal readonly DateTime From,Until;
    readonly ResourcePoint[,] points=new ResourcePoint[ResourcePoint.MetricCount,Buckets];
    internal ResourceSeries(DateTime from,DateTime until) { From=from;Until=until; }
    internal void Add(ResourcePoint sample)
    {
        if(sample==null || Until<=From || sample.Time<From || sample.Time>Until)return;
        int column=Math.Min(Buckets-1,(int)((sample.Time-From).TotalSeconds*Buckets/(Until-From).TotalSeconds));
        for(int i=0;i<Math.Min(sample.Values.Length,ResourcePoint.MetricCount);++i)
        {
            if(sample.Values[i]<0)continue;
            var old=points[i,column];
            if(old==null || old.Values[i]<sample.Values[i] ||
                old.Values[i]==sample.Values[i] && old.Time<sample.Time)points[i,column]=sample;
        }
    }
    internal ResourcePoint Get(int metric,int column)
    {
        return column<0 || column>=Buckets ? null : points[metric,column];
    }
    internal int Find(int metric,int start,int step)
    {
        if(step!=1 && step!=-1)return -1;
        for(int i=start;i>=0 && i<Buckets;i+=step)
            if(points[metric,i]!=null)return i;
        return -1;
    }
    internal int Nearest(int metric,int index)
    {
        if(index<0 || index>=Buckets || Until<=From)return -1;
        if(points[metric,index]!=null)return index;
        int left=Find(metric,index-1,-1),right=Find(metric,index+1,1);
        int nearest=left<0?right:right<0 || index-left<=right-index?left:right;
        if(nearest<0)return -1;
        return Math.Abs(nearest-index)*(Until-From).TotalSeconds/Buckets<=9 ? nearest:-1;
    }
    internal DateTime Bound(int i)
    {
        return From.AddTicks((Until-From).Ticks*Math.Max(0,Math.Min(Buckets,i))/Buckets);
    }
    internal static ResourceSeries Scan(FileInfo[] files,DateTime from,DateTime until,Func<bool> cancel)
    {
        var series=new ResourceSeries(from,until);
        foreach(var file in files)
        {
            if(file.LastWriteTimeUtc<from || file.Length>250L*1024*1024)continue;
            try
            {
                using(var stream=new FileStream(file.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                using(var reader=new StreamReader(stream))
                {
                    string row;
                    while((row=reader.ReadLine())!=null)
                    {
                        if(cancel())return null;
                        series.Add(ResourcePoint.Parse(row));
                    }
                }
            }
            catch(FileNotFoundException) { /* An older hour may have expired while scanning. */ }
        }
        return series;
    }
}

partial class Tool
{
    DateTime nextFrame;
    static string EncodeFrame(DateTime now,double[] metrics,Dictionary<int,Entry> data)
    {
        // Keep only leaders. Raw samples are never continuous monitoring of
        // every executable. A single process can lead several metrics.
        var picks=data.Where(p=>p.Value.cpu>0).OrderByDescending(p=>p.Value.cpu).Take(4)
            .Concat(data.Where(p=>p.Value.ram>0).OrderByDescending(p=>p.Value.ram).Take(3))
            .Concat(data.Where(p=>p.Value.gpu>0).OrderByDescending(p=>p.Value.gpu).Take(2))
            .Concat(data.Where(p=>p.Value.io>0).OrderByDescending(p=>p.Value.io).Take(2))
            .GroupBy(p=>p.Key).Select(group=>group.First()).Select(p=>new ResourcePoint.Member {
                Id=p.Key, Start=p.Value.start, Name=p.Value.name, Memory=p.Value.ram,
                Cpu=p.Value.cpu, Gpu=p.Value.gpu, Io=p.Value.io
            });
        return ResourcePoint.Encode(now,metrics,picks);
    }
    void Resources()
    {
        using(var form=new ResourceWindow(()=>Files("perf").ToArray(),period.SelectedIndex))
        {
            var answer=form.ShowDialog(this);
            var member=form.Selected;
            if(member==null)return;
            if(answer==DialogResult.OK)
            {
                Jump(new Item { pid=member.Id, start=member.Start, name=member.Name });
            }
            else if(answer==DialogResult.Retry)
            {
                period.SelectedIndex=form.Range;
                ReceiveProcess(member.Id,member.Start);
            }
        }
    }

    sealed class ResourceWindow : Orbit
    {
        const int Buckets=ResourceSeries.Buckets;
        readonly Table<ResourcePoint.Member> rows=new Table<ResourcePoint.Member>("Лидеры на выбранный момент",
            new[]{"Программа","PID","ЦП","ОЗУ, МБ","GPU","Ввод-вывод"},new[]{32,10,12,14,12,20},
            x=>x.Describe(),(a,b)=>a.Id==b.Id && a.Start==b.Start);
        readonly Chart curve=new Chart { Dock=DockStyle.Top, Height=178, Cursor=Cursors.Cross, AccessibleName="История нагрузки" };
        readonly MediaChoice period=new MediaChoice("Интервал",131,"15 минут","1 час","24 часа","7 дней");
        readonly MediaChoice metric=new MediaChoice("Показатель",147,"ЦП","ОЗУ","Пик GPU","Диск","Сеть","Термозоны");
        readonly int[] span={15,60,1440,10080};
        readonly Func<FileInfo[]> files;
        readonly Label readout=Caption(32), totals=Caption(32), hint=Caption(36);
        readonly MediaButton go,events;
        volatile int revision;
        ResourceSeries data;
        int selected=-1,hover=-1,drag=-1,order=2;
        bool ascending;
        internal ResourcePoint.Member Selected { get { return rows.SelectedItem; } }
        internal int Range { get { return period.SelectedIndex; } }

        static Label Caption(int height)
        {
            return new Label { Height=height,Dock=DockStyle.Top,TextAlign=ContentAlignment.MiddleLeft,
                AutoEllipsis=true,UseMnemonic=false,ForeColor=MediaStyle.Sub };
        }
        internal ResourceWindow(Func<FileInfo[]> source,int range)
        {
            Text="sTools · Нагрузка в истории";
            Size=new Size(927,585);
            MinimumSize=new Size(756,473);
            Padding=new Padding(17);
            files=source;
            period.SelectedIndex=range;
            var top=MediaStyle.Row();
            go=new MediaButton("К процессу",126,()=>DialogResult=DialogResult.OK) { Enabled=false };
            events=new MediaButton("События",109,()=>DialogResult=DialogResult.Retry) { Enabled=false };
            top.Controls.AddRange(new Control[]{period,metric,new MediaButton("Весь период",134,ResetRange),events,go});
            totals.ForeColor=Ink;
            hint.Text="Щелчок выбирает момент. Протяните, чтобы приблизить. ПКМ возвращает весь период.";
            rows.Changed=delegate { go.Enabled=events.Enabled=Selected!=null; };
            rows.Sort=col=>{ ascending=order==col?!ascending:col==0;order=col;RenderRows(); };
            rows.DoubleClick+=delegate { if(Selected!=null)DialogResult=DialogResult.Retry; };
            rows.Tint=(p,c)=>c==order?MediaStyle.Accent:Ink;
            period.SelectedIndexChanged+=delegate { ResetRange(); };
            metric.SelectedIndexChanged+=delegate {
                order=new[]{2,3,4,5,2,2}[metric.SelectedIndex];
                ascending=false;
                hint.Text=metric.SelectedIndex>=3 ?
                    "Диск и сеть показаны для всего ПК. В таблице — общий ввод-вывод процессов." :
                    "Щелчок выбирает момент. Протяните, чтобы приблизить. ПКМ возвращает весь период.";
                if(data!=null && selected>=0)
                {
                    int column=data.Nearest(metric.SelectedIndex,selected);
                    if(column>=0) { selected=column;hover=-1;RenderRows();return; }
                }
                PickLast();
            };
            curve.Paint+=Draw;
            curve.MouseDown+=(s,e)=> {
                if(e.Button==MouseButtons.Right) { ResetRange();return; }
                if(data!=null && e.Button==MouseButtons.Left) { drag=At(e.X);curve.Capture=true; }
            };
            curve.MouseMove+=(s,e)=> {
                int next=At(e.X);
                if(next!=hover) { hover=next;Describe();curve.Invalidate(); }
            };
            curve.MouseLeave+=delegate { if(drag<0) { hover=-1;Describe();curve.Invalidate(); } };
            curve.MouseCaptureChanged+=delegate { if(!curve.Capture)drag=-1; };
            curve.MouseUp+=(s,e)=> {
                if(drag<0 || data==null || e.Button!=MouseButtons.Left)return;
                int a=drag,b=At(e.X);
                drag=-1;curve.Capture=false;
                var from=data.Bound(Math.Min(a,b));
                var until=data.Bound(Math.Max(a,b)+1);
                if(Math.Abs(a-b)>=2 && (until-from).TotalSeconds>=25) LoadRange(from,until);
                else { selected=data.Nearest(metric.SelectedIndex,b);hover=-1;RenderRows(); }
            };
            var body=new Panel { Dock=DockStyle.Fill };
            body.Controls.AddRange(new Control[]{rows,totals,curve,readout,hint});
            body.Resize+=delegate { curve.Height=Math.Max(4*Font.Height,Math.Min(11*Font.Height,body.Height/3)); };
            Controls.AddRange(new Control[]{body,top});
            KeyPreview=true;
            KeyDown+=(s,e)=>{
                if(e.KeyCode==Keys.Escape) { DialogResult=DialogResult.Cancel; return; }
                if((e.KeyCode==Keys.Left || e.KeyCode==Keys.Right) && data!=null && e.Modifiers==Keys.None)
                {
                    int step=e.KeyCode==Keys.Left?-1:1;
                    int col=data.Find(metric.SelectedIndex,selected+step,step);
                    if(col>=0){selected=col;hover=-1;RenderRows();}
                    e.SuppressKeyPress=true;
                }
            };
            Shown+=delegate { ResetRange(); };
            FormClosed+=delegate { revision++; };
        }

        int At(int x)
        {
            return Math.Max(0,Math.Min(Buckets-1,x*Buckets/Math.Max(1,curve.Width)));
        }
        void ResetRange()
        {
            DateTime until=DateTime.UtcNow;
            LoadRange(until.AddMinutes(-span[Range]),until);
        }
        async void LoadRange(DateTime from,DateTime until)
        {
            int epoch=++revision;
            data=null;
            selected=hover=drag=-1;
            curve.Invalidate();
            rows.Replace(new ResourcePoint.Member[0],"Читаю замеры…");
            totals.Text=readout.Text="";
            try
            {
                var ready=await Task.Run(()=>ResourceSeries.Scan(files(),from,until,()=>epoch!=revision));
                if(IsDisposed || revision!=epoch || ready==null)return;
                data=ready;
                PickLast();
            }
            catch(Exception e)
            {
                if(revision==epoch && !IsDisposed)rows.Replace(new ResourcePoint.Member[0],"Не удалось прочитать замеры. "+e.Message);
            }
        }
        void PickLast()
        {
            if(data==null)return;
            selected=data.Find(metric.SelectedIndex,Buckets-1,-1);
            hover=drag=-1;
            RenderRows();
        }
        void Describe()
        {
            if(data==null)return;
            int column=hover<0?selected:hover;
            int mode=metric.SelectedIndex;
            var point=data.Get(mode,column);
            string range=data.From.ToLocalTime().ToString("dd.MM HH:mm:ss")+" — "+data.Until.ToLocalTime().ToString("dd.MM HH:mm:ss");
            string label=point==null?"нет замера":point.Time.ToLocalTime().ToString("dd.MM HH:mm:ss")+"   ·   "+
                ResourcePoint.Label(mode)+" "+ResourcePoint.Text(point.Values[mode],mode);
            readout.Text=range+"      "+label;
        }
        void RenderRows()
        {
            if(data==null)return;
            Describe();
            curve.Invalidate();
            var point=data.Get(metric.SelectedIndex,selected);
            if(point==null)
            {
                rows.Replace(new ResourcePoint.Member[0],"За этот интервал нет замеров. Проверьте запись и выбранный показатель.");
                totals.Text="";
                return;
            }
            totals.Text=point.Time.ToLocalTime().ToString("HH:mm:ss")+"  ·  "+
                String.Join("  ·  ",point.Values.Select((v,i)=>ResourcePoint.Label(i)+" "+ResourcePoint.Text(v,i)));
            var list=point.Processes();
            rows.Replace(ascending?list.OrderBy(x=>x.Key(order)):list.OrderByDescending(x=>x.Key(order)),
                "Нет сведений о программах для этого замера.",order,ascending);
        }
        void Draw(object sender,PaintEventArgs e)
        {
            var g=e.Graphics;
            int width=curve.Width,height=curve.Height-3;
            if(data==null || height<2 || width<Buckets)return;
            int mode=metric.SelectedIndex;
            double top=mode<3?100:Math.Max(.01,Enumerable.Range(0,Buckets)
                .Select(i=>data.Get(mode,i)).Where(p=>p!=null).Select(p=>p.Values[mode]).DefaultIfEmpty().Max());
            float step=width/(float)Buckets;
            using(var axis=new Pen(Color.FromArgb(42,Ink)))
            using(var fill=new SolidBrush(Accent))
            using(var selectedFill=new SolidBrush(MediaStyle.Dark?Color.Turquoise:Color.Teal))
            using(var focus=new SolidBrush(Color.FromArgb(65,Accent)))
            {
                for(int i=1;i<=4;i++)g.DrawLine(axis,0,height*i/4,width,height*i/4);
                for(int i=0;i<Buckets;++i)
                {
                    float x=step*i;
                    if(i==hover || i==selected || drag>=0 && i>=Math.Min(hover,drag) && i<=Math.Max(hover,drag))
                        g.FillRectangle(focus,x,0,step,height);
                    var sample=data.Get(mode,i);
                    if(sample==null)continue;
                    float h=Math.Max(2,(float)(sample.Values[mode]/top*(height-1)));
                    g.FillRectangle(i==selected?selectedFill:fill,x,height-h,Math.Max(1,step-1),h);
                }
            }
        }
    }
}
