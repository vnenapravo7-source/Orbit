using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

// Local analysis of frame durations. Original Stuttometer annotations are
// preserved separately. Durations alone cannot identify a causal driver.
sealed class PacingProfile
{
    internal enum Rule { Median, Fixed, Dynamic, Hybrid, Original }
    internal static readonly string[] Names={"Порог и медиана","Заданный порог","Адаптивный","Два порога","Метки Stuttometer"};
    internal Rule Mode;
    internal int Multiplier=20, Delta=4, Alternations=5;
    internal bool Judder;
    internal string Title { get { return Names[(int)Mode]; } }
    internal bool UsesThreshold { get { return Mode==Rule.Median || Mode==Rule.Fixed || Mode==Rule.Hybrid; } }

    sealed class Baseline
    {
        readonly double[] samples=new double[30];
        int position,count,outliers;
        double total;
        internal double Value(double initial) { return count<8?initial:total/count; }
        internal void Reset() { position=count=outliers=0;total=0; }
        internal void Push(double value,bool spike)
        {
            // Isolated outliers must not lift the threshold. A sustained
            // cadence change is allowed to establish a new baseline.
            if(spike)
            {
                if(++outliers<4)return;
                for(int i=0;i<8;i++)samples[i]=value;
                total=8*value;
                count=position=8;
                outliers=0;
                return;
            }
            outliers=0;
            if(count==samples.Length)total-=samples[position]; else count++;
            samples[position]=value;
            total+=value;
            position=(position+1)%samples.Length;
        }
    }

    internal void Analyze(TraceSeries series,double threshold)
    {
        var frames=series.Frames;
        var mean=new Baseline();
        var found=new List<int>();
        var uneven=new HashSet<int>();
        var hits=new HashSet<long>();
        series.Limit=Mode==Rule.Median?Math.Max(2*series.Median,threshold):UsesThreshold?threshold:0;
        int direction=0,changes=0;
        bool priorSpike=false;
        for(int i=0;i<frames.Length;++i)
        {
            var frame=frames[i];
            if(frame.Resume) { mean.Reset();direction=changes=0;priorSpike=false; }
            double baseline=mean.Value(series.Median);
            double dynamicFloor=Math.Max(baseline*Multiplier/10.0,baseline+Delta);
            bool relative=frame.Ms>dynamicFloor;
            bool spike=Mode==Rule.Original ? frame.Trigger || frame.Stall || frame.Spike :
                Mode==Rule.Dynamic ? relative : Mode==Rule.Hybrid ? relative && frame.Ms>threshold : frame.Ms>series.Limit;
            if(spike && hits.Add(frame.Row))found.Add(i);
            if(Judder && Mode!=Rule.Original && i>0 && !frame.Resume && !priorSpike && !spike)
            {
                double d=frame.Ms-frames[i-1].Ms;
                int next=Math.Abs(d)>=Math.Max(1,baseline*.18)?Math.Sign(d):0;
                changes=next!=0 && direction==-next ? changes+1:0;
                direction=next;
                if(changes==Alternations)
                {
                    int slow=d>0?i:i-1;
                    if(hits.Add(frames[slow].Row)) { found.Add(slow);uneven.Add(slow); }
                }
            }
            else direction=changes=0;
            priorSpike=spike;
            mean.Push(frame.Ms,relative);
        }
        series.Marked=hits;
        series.SpikeCount=found.Count;
        series.Judder=uneven.Count;
        series.Incidents=found.OrderByDescending(i=>frames[i].Ms).Take(1500).Select(i=>{
            var f=frames[i];
            return new TraceSeries.Event {
                Row=f.Row, Ms=f.Ms, Category=f.Location, Sample=f,
                Title=uneven.Contains(i)?"Чередование длинных и коротких кадров":
                    Mode==Rule.Original?f.Marks:"Медиана × "+(f.Ms/series.Median).ToString("F1")
            };
        }).ToArray();
        series.Profile=this;
        series.AppliedThreshold=threshold;
    }
}

sealed class PacingDialog : Orbit
{
    readonly MediaChoice method=new MediaChoice("Метод",229);
    readonly MediaSlider multiplier=new MediaSlider("Множитель",12,100,20,245),
        delta=new MediaSlider("Разница",0,50,4,245," мс"),alternations=new MediaSlider("Смены",2,30,5,220);
    readonly MediaCheck judder=new MediaCheck("Искать чередование кадров",267);
    readonly Label note=new Label { Dock=DockStyle.Top,Height=76,TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false };
    internal PacingProfile Settings { get {
        return new PacingProfile { Mode=(PacingProfile.Rule)method.SelectedIndex, Multiplier=multiplier.Value,
            Delta=delta.Value,Judder=judder.Checked,Alternations=alternations.Value };
    } }
    internal PacingDialog(PacingProfile prior,bool source)
    {
        Text="Поиск скачков в CSV";
        FormBorderStyle=FormBorderStyle.FixedToolWindow;
        Padding=new Padding(20,0,20,16);
        ClientSize=new Size(572,322);
        var row=MediaStyle.Row();
        method.Set(PacingProfile.Names.Take(source?5:4),(int)prior.Mode);
        method.SelectedIndexChanged+=delegate { State(); };
        multiplier.Formatter=v=>"× "+(v/10d).ToString("F1");
        multiplier.Value=prior.Multiplier;
        delta.Value=prior.Delta;
        judder.Checked=prior.Judder;
        judder.CheckedChanged+=delegate { State(); };
        alternations.Value=prior.Alternations;
        row.Controls.AddRange(new Control[]{MediaStyle.Label("Метод обнаружения",222),method});
        var thresholds=MediaStyle.Row();
        thresholds.Controls.AddRange(new Control[]{multiplier,delta});
        var tremor=MediaStyle.Row();
        tremor.Controls.AddRange(new Control[]{judder,alternations});
        var buttons=new FlowLayoutPanel { Dock=DockStyle.Bottom,Height=46,FlowDirection=FlowDirection.RightToLeft };
        var ok=new MediaButton("Применить",146,()=>DialogResult=DialogResult.OK,true);
        var cancel=new MediaButton("Отмена",102,()=>DialogResult=DialogResult.Cancel);
        buttons.Controls.AddRange(new Control[]{ok,cancel});
        Controls.AddRange(new Control[]{tremor,thresholds,note,row,buttons});
        CancelButton=cancel;
        State();
    }
    void State()
    {
        var mode=Settings.Mode;
        note.Text=new[]{
            "Длительность кадра должна превысить и заданный порог, и удвоенную медиану по записи.",
            "Событием считается любой кадр длиннее порога в основном окне.",
            "Сравнение с последними 30 кадрами. Для скачка нужно превысить и множитель, и минимальную разницу.",
            "Кадр должен превысить заданный порог и адаптивный предел. Единичные выбросы не увеличивают среднее.",
            "Показаны метки триггера, задержки или относительного скачка, сохранённые в CSV Stuttometer."
        }[(int)mode];
        multiplier.Enabled=delta.Enabled=mode==PacingProfile.Rule.Dynamic || mode==PacingProfile.Rule.Hybrid;
        judder.Enabled=mode!=PacingProfile.Rule.Original;
        alternations.Enabled=judder.Enabled && judder.Checked;
    }
}
