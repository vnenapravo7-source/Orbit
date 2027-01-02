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
        internal string Name,Trend;
        internal string[] Describe()
        {
            return new[]{Name,Id.ToString(),Text(Cpu,0),Memory>0?Memory.ToString("N0"):"—",Text(Gpu,2),Text(Io,3),Trend??"—"};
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
    internal const int MetricCount=8, Temperature=5;
    internal DateTime Time;
    internal double[] Values;
    string raw;
    internal static string Text(double v,int metric)
    {
        if(v<0)return "—";
        if(metric>=Temperature)return v.ToString("F1")+" °C";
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
            case 6:return "Темп. ЦП";
            case 7:return "Темп. GPU";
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
        var thermal=metrics.Skip(Temperature).Take(MetricCount-Temperature).ToArray();
        if(thermal.Any(value=>value>=0))
            row.Append("\tT=").Append(String.Join(",",thermal.Select(Number)));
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
        for(int i=Temperature;i<values.Length;i++)values[i]=-1;
        int token=processes.LastIndexOf('\t')+1;
        if(processes.IndexOf("T=",token,StringComparison.Ordinal)==token)
        {
            string[] temperatures=processes.Substring(token+2).Split(',');
            for(int i=0;i<Math.Min(temperatures.Length,MetricCount-Temperature);i++)
            {
                double degrees;
                if(ReadNumber(temperatures[i],false,out degrees) && degrees<=125)values[Temperature+i]=degrees;
            }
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
    sealed class ResourcePane : Panel
    {
        const int Buckets=ResourceSeries.Buckets;
        readonly Table<ResourcePoint.Member> rows=new Table<ResourcePoint.Member>("Процессы на выбранный момент",
            new[]{"Программа","PID","ЦП","ОЗУ, МБ","GPU","Ввод-вывод","Тренд ЦП"},new[]{25,8,10,12,10,16,19},
            x=>x.Describe(),(a,b)=>a.Id==b.Id && a.Start==b.Start);
        static readonly Color[] Colors={ Color.DeepSkyBlue,Color.MediumPurple,Color.HotPink,
            Color.Goldenrod,Color.MediumSeaGreen,Color.Coral,Color.IndianRed,Color.Orange };
        readonly Chart curve=new Chart { Dock=DockStyle.Fill, Cursor=Cursors.Cross, AccessibleName="История нагрузки" };
        readonly MediaButton[] metrics=new MediaButton[ResourcePoint.MetricCount];
        readonly Label readout=new Label { Dock=DockStyle.Bottom,Height=27,TextAlign=ContentAlignment.MiddleLeft,
            ForeColor=MediaStyle.Sub,AutoEllipsis=true };
        ResourceSeries data;
        double[] live;
        int metric,selected=-1,hover=-1,order=2;
        bool ascending;
        string search="";
        internal Control TableView { get { return rows; } }
        internal event Action<bool> SnapshotChanged;

        internal ResourcePane(Action<ResourcePoint.Member> onFocus,Action<ResourcePoint.Member> onJump)
        {
            AutoSize=false;
            BackColor=MediaStyle.Field;
            Dock=DockStyle.Top;
            Padding=new Padding(8,3,8,2);
            var menu=new ContextMenuStrip();
            menu.Items.Add("История этого процесса",null,(s,e)=>onFocus(rows.SelectedItem));
            menu.Items.Add("К запущенному процессу",null,(s,e)=>onJump(rows.SelectedItem));
            rows.Disposed+=(s,e)=>menu.Dispose();
            rows.RowMenu=(item,location)=>menu.Show(rows,location);
            rows.Sort=col=>{ if(col==6)col=2;ascending=order==col?!ascending:col==0;order=col;RenderRows(); };
            rows.DoubleClick+=(s,e)=>{ if(rows.SelectedItem!=null)onFocus(rows.SelectedItem); };
            rows.Tint=(p,c)=>c==order?MediaStyle.Accent:Ink;
            var top=new TableLayoutPanel { Dock=DockStyle.Top,Height=37,ColumnCount=metrics.Length,RowCount=1 };
            for(int i=0;i<metrics.Length;i++)
            {
                int lane=i;
                metrics[i]=new MediaButton(ResourcePoint.Label(i),82,()=>SelectMetric(lane),i==0)
                    { Dock=DockStyle.Fill, Margin=new Padding(2,1,2,2) };
                top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100f/metrics.Length));
                top.Controls.Add(metrics[i],i,0);
            }
            curve.Paint+=Draw;
            curve.MouseMove+=(s,e)=>{
                int next=data==null?-1:data.Nearest(metric,At(e.X));
                if(next==hover)return;
                hover=next;
                RenderRows();
            };
            curve.MouseLeave+=(s,e)=>{ if(hover>=0){hover=-1;RenderRows();} };
            curve.MouseDown+=(s,e)=>{
                if(e.Button==MouseButtons.Right){Reset();return;}
                if(data==null || e.Button!=MouseButtons.Left)return;
                selected=data.Nearest(metric,At(e.X));
                RenderRows();
            };
            Controls.AddRange(new Control[]{curve,readout,top});
        }

        void SelectMetric(int lane)
        {
            metric=lane;
            order=new[]{2,3,4,5,2,2}[metric];
            ascending=false;
            hover=-1;
            if(data!=null)selected=data.Nearest(metric,selected);
            RefreshLabels();
            RenderRows();
        }
        internal void Live(double[] values)
        {
            live=values;
            if(selected<0 && hover<0)RefreshLabels();
        }
        internal void SetSeries(ResourceSeries value)
        {
            var old=data==null?null:data.Get(metric,selected);
            DateTime? pin=old==null?(DateTime?)null:old.Time;
            data=value;
            hover=selected=-1;
            if(pin.HasValue && data!=null && data.Until>data.From && pin.Value>=data.From && pin.Value<=data.Until)
                selected=data.Nearest(metric,Math.Min(Buckets-1,(int)((pin.Value-data.From).Ticks*Buckets/(data.Until-data.From).Ticks)));
            RenderRows();
        }
        internal void Search(string value)
        {
            search=value;
            if(hover>=0 || selected>=0)RenderRows();
        }
        internal void Reset()
        {
            selected=hover=-1;
            RenderRows();
        }
        void RefreshLabels()
        {
            int column=hover<0?selected:hover;
            var point=data==null?null:data.Get(metric,column);
            double[] values=point==null?live:point.Values;
            for(int i=0;i<metrics.Length;i++)
            {
                metrics[i].Highlighted=metric==i;
                metrics[i].Text=ResourcePoint.Label(i)+"  "+ResourcePoint.Text(values==null?-1:values[i],i);
            }
            readout.Text=point==null ? "" : point.Time.ToLocalTime().ToString("dd.MM HH:mm:ss")+
                (selected<0 ? "" : "   ·   ПКМ возвращает к текущим показаниям");
        }
        int At(int x)
        {
            return Math.Max(0,Math.Min(Buckets-1,x*Buckets/Math.Max(1,curve.Width)));
        }
        void RenderRows()
        {
            RefreshLabels();
            curve.Invalidate();
            var point=data==null?null:data.Get(metric,hover<0?selected:hover);
            if(point!=null)
            {
                var list=point.Processes().Where(p=>p.Name.IndexOf(search,StringComparison.OrdinalIgnoreCase)>=0 ||
                    p.Id.ToString().Contains(search)).ToArray();
                int column=hover<0?selected:hover;
                var snapshots=Enumerable.Range(Math.Max(0,column-11),Math.Min(12,column+1))
                    .Select(i=>data.Get(0,i)).Select(sample=>sample==null
                        ? new ResourcePoint.Member[0] : sample.Processes()).ToArray();
                foreach(var member in list)
                {
                    var values=snapshots.Select(set=>set.FirstOrDefault(x=>x.Id==member.Id && x.Start==member.Start))
                        .Select(x=>x==null?-1:x.Cpu).ToArray();
                    double high=Math.Max(1,values.DefaultIfEmpty(-1).Max());
                    const string blocks="▁▂▃▄▅▆▇█";
                    member.Trend=new string(values.Select(value=>value<0?'·':blocks[(int)Math.Round(value/high*7)]).ToArray());
                }
                rows.Replace(ascending?list.OrderBy(x=>x.Key(order)):list.OrderByDescending(x=>x.Key(order)),
                    "Нет сведений о программах для этого замера.",order,ascending);
            }
            if(SnapshotChanged!=null)SnapshotChanged(point!=null);
        }
        void Draw(object sender,PaintEventArgs e)
        {
            var g=e.Graphics;
            int width=curve.Width,height=curve.Height-3;
            if(data==null || height<2 || width<Buckets)return;
            int mode=metric;
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            double top=mode<3?100:Math.Max(.01,Enumerable.Range(0,Buckets)
                .Select(i=>data.Get(mode,i)).Where(p=>p!=null).Select(p=>p.Values[mode]).DefaultIfEmpty().Max());
            float step=width/(float)Buckets;
            using(var axis=new Pen(Color.FromArgb(42,Ink)))
            using(var line=new Pen(Colors[mode],1.6f))
            using(var fill=new SolidBrush(Color.FromArgb(40,Colors[mode])))
            using(var focus=new SolidBrush(Color.FromArgb(75,Colors[mode])))
            {
                for(int i=1;i<=4;i++)g.DrawLine(axis,0,height*i/4,width,height*i/4);
                PointF? previous=null;
                for(int i=0;i<Buckets;++i)
                {
                    float x=step*i;
                    if(i==hover || i==selected)g.FillRectangle(focus,x,0,Math.Max(2,step),height);
                    var sample=data.Get(mode,i);
                    if(sample==null)
                    {
                        previous=null;
                        continue;
                    }
                    float y=height-1-(float)(sample.Values[mode]/top*(height-1));
                    g.FillRectangle(fill,x,y,step,height-y);
                    if(previous.HasValue)
                    {
                        var p=previous.Value;
                        g.DrawLine(line,p.X,p.Y,x,p.Y);
                        g.DrawLine(line,x,p.Y,x,y);
                    }
                    g.DrawLine(line,x,y,x+step,y);
                    previous=new PointF(x+step,y);
                }
            }
        }
    }
}
