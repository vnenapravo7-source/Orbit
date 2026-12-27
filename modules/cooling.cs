using System;
using System.Windows.Forms;
using System.Management;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Web.Script.Serialization;

// Simulation only. No driver, controller handles or hardware writes.
sealed class FanPreview
{
    internal static readonly int[,] Points = { { 30, 45, 80 }, { 35, 60, 90 }, { 45, 75, 100 }, { 35, 60, 90 } };
    public int DelaySeconds = 15, Hysteresis = 3;
    internal int Output { get; private set; }
    double reference;
    long fall = -1;
    public void Reset()
    {
        Output = 0;
        fall = -1;
    }
    public static int Curve(int profile, double temperature)
    {
        double[] x = { 40, 65, 80, 90 };
        if (temperature <= x[0]) return Points[profile, 0];
        for (int i = 1; i < x.Length; ++i)
        {
            if (temperature > x[i]) continue;
            int a = Points[profile, i - 1], b = i == 3 ? 100 : Points[profile, i];
            return (int)Math.Round(a + (b - a) * (temperature - x[i - 1]) / (x[i] - x[i - 1]));
        }
        return 100;
    }
    public int Step(int profile, double temperature, long now)
    {
        int value = Curve(profile, temperature);
        if (temperature >= 90 || value > Output)
        {
            Output = value;
            reference = temperature;
            fall = -1;
        }
        else if (value >= Output || temperature > reference - Hysteresis)
            fall = -1;
        else
        {
            if (fall < 0) fall = now;
            if (now - fall >= DelaySeconds * 1000)
            {
                Output = value;
                reference = temperature;
                fall = -1;
            }
        }
        return Output;
    }
}

class Tool : Orbit
{
    public sealed class Settings
    {
        public int Low = 35, Middle = 60, High = 90, Delay = 15, Hysteresis = 3;
        public string[] Sensors = new string[0];
        public void Validate()
        {
            if (Low < 20 || Middle < Low || High < Middle || High > 100 ||
                Delay < 0 || Delay > 180 || Hysteresis < 0 || Hysteresis > 15 ||
                Sensors == null || Sensors.Length > 256 || Sensors.Any(s => String.IsNullOrEmpty(s) || s.Length > 512))
                throw new InvalidDataException("Проверьте значения кривой. Уровень не должен снижаться при нагреве.");
        }
    }
    sealed class Graph : Panel
    {
        public Graph() { DoubleBuffered = true; ResizeRedraw = true; }
    }
    readonly string config = Path.Combine(Root, "cooling-settings.json");
    readonly Graph chart = new Graph { Dock = DockStyle.Fill, Cursor = Cursors.Hand, AccessibleName = "Кривая скорости" };
    readonly MediaSlider low = new MediaSlider("40 °C",20,100,35,135,"%"),
        mid = new MediaSlider("65 °C",20,100,60,135,"%"), high = new MediaSlider("80 °C",20,100,90,135,"%"),
        band = new MediaSlider("Допуск",0,15,3,155," °C"), delay = new MediaSlider("Спад",0,180,15,150," с"),
        temp = new MediaSlider("Тест",0,120,60,180," °C");
    readonly MediaCheck manual = new MediaCheck("Тест кривой",155);
    readonly MediaChoice profiles = new MediaChoice("Профиль",211,
        "Только датчики", "Тихий", "Сбалансированный", "Усиленный", "Свой профиль");
    readonly Label count = Caption(32), result = Caption(32), curve = Caption(34), empty = Caption(110);
    static Label Caption(int height)
    {
        return new Label { ForeColor=MediaStyle.Sub, Dock=DockStyle.Top, Height=height, AutoEllipsis=true,
            TextAlign=ContentAlignment.MiddleLeft, UseMnemonic=false };
    }
    readonly ListBox list = new ListBox { Dock=DockStyle.Fill, ForeColor=Ink, BackColor=MediaStyle.Field,
        SelectionMode=SelectionMode.MultiSimple, IntegralHeight=false, DrawMode=DrawMode.OwnerDrawFixed,
        ItemHeight=32, BorderStyle=BorderStyle.None, AccessibleName="Датчики температур и оборотов" };
    double? current;
    bool filling,stopped;
    sealed class Sensor
    {
        public string Id, Name;
        public bool Fan;
        public double Value;
        public string Reading { get { return Value.ToString(Fan?"F0":"F1")+(Fan?" об/мин":" °C"); } }
        public override string ToString() { return Name+"   "+Reading; }
    }
    readonly HashSet<string> selected = new HashSet<string>();
    readonly FanPreview preview = new FanPreview();
    readonly FanControlPackage fanControl = new FanControlPackage(Root);
    readonly Stopwatch clock = Stopwatch.StartNew();
    long last = -1;
    bool busy, refreshing;
    MediaButton open;
    protected override void StartModule()
    {
        Text = "Охлаждение";
        Padding = new Padding(18);
        MinimumSize = new Size(776,476);
        Size = new Size(962,586);

        var actions=MediaStyle.Row();
        open=new MediaButton(fanControl.Title,224,OpenControl,true);
        actions.Controls.AddRange(new Control[]{open,new MediaButton("Обновить",124,Poll),
            new MediaButton("Все датчики",154,delegate { selected.Clear(); list.ClearSelected(); Reset(); }),
            new MediaButton("Сохранить профиль",194,delegate { try { Save(); } catch(Exception e) { Warn(e.Message); } })});
        var note=Caption(36);
        note.Text="Здесь можно проверить кривую без изменения оборотов. Для управления откройте FanControl.";
        var layout=new TableLayoutPanel { Dock=DockStyle.Fill,ColumnCount=2,RowCount=1,Margin=Padding.Empty };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,40));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,60));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent,100));
        var sources=new Panel { Dock=DockStyle.Fill, Margin=new Padding(0,0,10,0) };
        empty.Dock=DockStyle.Fill;
        empty.TextAlign=ContentAlignment.MiddleCenter;
        empty.Padding=new Padding(22);
        empty.BackColor=MediaStyle.Field;
        list.DrawItem+=PaintSensor;
        list.FontChanged+=delegate { list.ItemHeight=Math.Max(30,Font.Height*2); };
        sources.Controls.AddRange(new Control[]{list,empty,count});
        var graph=new Panel { Dock=DockStyle.Fill, Margin=Padding.Empty };
        result.ForeColor=Ink;
        graph.Controls.AddRange(new Control[]{chart,result});
        chart.Paint+=DrawChart;
        chart.MouseDown+=StartDrag;
        chart.MouseMove+=DragPoint;
        chart.MouseUp+=delegate { dragging=-1; chart.Capture=false; };
        chart.MouseCaptureChanged+=delegate { if(!chart.Capture)dragging=-1; };
        layout.Controls.Add(sources,0,0);
        layout.Controls.Add(graph,1,0);

        var profileRow=MediaStyle.Row();
        profileRow.Controls.AddRange(new Control[]{profiles,manual,temp});
        var adjustments=new TableLayoutPanel { Dock=DockStyle.Bottom,Height=58,ColumnCount=5,RowCount=1,Margin=Padding.Empty };
        foreach(var control in new[]{low,mid,high,band,delay})
        {
            adjustments.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,20));
            control.Dock=DockStyle.Fill;
            adjustments.Controls.Add(control);
            control.ValueChanged+=delegate(object sender,EventArgs args) { if(!filling) Edit((MediaSlider)sender); };
        }
        curve.Dock=DockStyle.Bottom;
        Controls.AddRange(new Control[]{layout,curve,adjustments,profileRow,note,actions});
        var cfg = new Settings();
        bool saved=File.Exists(config);
        if (saved)
        {
            try
            {
                if (new FileInfo(config).Length > 65536) throw new InvalidDataException("Слишком большой профиль.");
                var parsed = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(config));
                if (parsed == null) throw new InvalidDataException("Нет настроек кривой.");
                parsed.Validate();
                cfg = parsed;
            }
            catch (Exception e) { saved=false; Warn(e.Message); }
        }
        FanPreview.Points[3,0] = cfg.Low; FanPreview.Points[3,1] = cfg.Middle; FanPreview.Points[3,2] = cfg.High;
        selected.UnionWith(cfg.Sensors);
        filling = true;
        band.Value = cfg.Hysteresis; delay.Value = cfg.Delay;
        profiles.SelectedIndex=saved?4:2;
        filling = false;
        profiles.SelectedIndexChanged += delegate { Reset(); };
        manual.CheckedChanged += delegate { Reset(); };
        temp.ValueChanged += delegate { Render(); };
        list.SelectedIndexChanged += delegate {
            if (refreshing) return;
            refreshing=true;
            try
            {
                selected.Clear();
                for(int i=0;i<list.Items.Count;i++)
                {
                    if(!list.GetSelected(i))continue;
                    var s=(Sensor)list.Items[i];
                    if(s.Fan)list.SetSelected(i,false);
                    else selected.Add(s.Id);
                }
            }
            finally { refreshing=false; }
            Reset();
        };
        ShowSensors(new List<Sensor>(), "Поиск датчиков…");
        Reset();
        Every(5000, Poll);
        Every(1000, delegate { if (Visible) Render(); });
        Open();
    }
    async void OpenControl()
    {
        try { await fanControl.Open(this,open); }
        catch(Exception e) { if(!stopped && !IsDisposed)Warn(e.Message); }
    }
    protected override void StopModule()
    {
        stopped=true;
        fanControl.Dispose();
        base.StopModule();
    }
    protected override void Open()
    {
        Reveal();
        Render();
        Poll();
    }
    void PaintSensor(object sender,DrawItemEventArgs e)
    {
        if(e.Index<0 || e.Index>=list.Items.Count)return;
        var source=(Sensor)list.Items[e.Index];
        bool active=(e.State&DrawItemState.Selected)!=0 && !source.Fan;
        var r=e.Bounds;
        using(var fill=new SolidBrush(active?Color.FromArgb(42,Accent):MediaStyle.Field))
            e.Graphics.FillRectangle(fill,r);
        int right=TextRenderer.MeasureText(source.Reading,list.Font).Width+10;
        int offset=Font.Height+7;
        using(var brush=new SolidBrush(active?Accent:source.Fan?MediaStyle.Sub:MediaStyle.Edge))
            e.Graphics.FillEllipse(brush,r.X+8,r.Y+r.Height/2-4,8,8);
        MediaStyle.Draw(e.Graphics,source.Name,Font,new Rectangle(r.X+offset,r.Y,r.Width-offset-right-5,r.Height),Ink);
        MediaStyle.Draw(e.Graphics,source.Reading,Font,new Rectangle(r.Right-right-9,r.Y,right,r.Height),
            active?Accent:MediaStyle.Sub,TextFormatFlags.Right);
        if((e.State&DrawItemState.Focus)!=0)e.DrawFocusRectangle();
    }
    // Updating one point adjusts adjacent values so the curve never goes
    // backwards. Changing hysteresis alone should preserve the active preset.
    void Edit(MediaSlider sender)
    {
        if(sender==band || sender==delay) { Reset(); return; }
        filling=true;
        if(sender==low && mid.Value<low.Value)mid.Value=low.Value;
        if(sender==high && mid.Value>high.Value)mid.Value=high.Value;
        low.Value=Math.Min(low.Value,mid.Value);
        high.Value=Math.Max(high.Value,mid.Value);
        filling=false;
        FanPreview.Points[3,0] = low.Value; FanPreview.Points[3,1] = mid.Value; FanPreview.Points[3,2] = high.Value;
        if(profiles.SelectedIndex!=4)profiles.SelectedIndex=4;
        else Reset();
    }
    void Save()
    {
        var cfg=new Settings { Low=low.Value, Middle=mid.Value, High=high.Value,
            Hysteresis=band.Value, Delay=delay.Value, Sensors=selected.ToArray() };
        cfg.Validate();
        string tempPath=config+"."+Guid.NewGuid().ToString("N")+".new";
        try
        {
            File.WriteAllText(tempPath,new JavaScriptSerializer().Serialize(cfg));
            if(File.Exists(config))File.Replace(tempPath,config,null);else File.Move(tempPath,config);
        }
        finally { if(File.Exists(tempPath))File.Delete(tempPath); }
        Edit(low);
        curve.Text="Свой профиль и выбор датчиков сохранены.";
    }
    int dragging=-1;
    static readonly int[] editTemps={40,65,80};
    float AtTemperature(double t)
    {
        return (float)(48+(chart.ClientSize.Width-84)*(t-20)/80);
    }
    float AtLevel(double level)
    {
        return (float)(15+(100-level)*(chart.ClientSize.Height-53)/100);
    }
    void StartDrag(object sender,MouseEventArgs e)
    {
        if(e.Button!=MouseButtons.Left || profiles.SelectedIndex==0 || chart.Height<100)return;
        for(int i=0;i<editTemps.Length;i++)
            if(Math.Abs(e.X-AtTemperature(editTemps[i]))<=15)
            {
                dragging=i;
                chart.Capture=true;
                DragPoint(sender,e);
                return;
            }
    }
    void DragPoint(object sender,MouseEventArgs e)
    {
        if(dragging<0 || e.Button!=MouseButtons.Left || chart.Height<100)return;
        var slider=new[]{low,mid,high}[dragging];
        slider.Value=(int)Math.Round(100.0*(AtLevel(0)-e.Y)/(AtLevel(0)-AtLevel(100)));
    }
    void DrawChart(object sender, PaintEventArgs e)
    {
        int p = profiles.SelectedIndex - 1;
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int w = chart.ClientSize.Width, h = chart.ClientSize.Height;
        if (w < 180 || h < 90) return;
        Func<double,float> x=AtTemperature;
        Func<double,float> y=AtLevel;
        using (var label = new SolidBrush(Ink))
        using (var grid = new Pen(Color.FromArgb(48,Ink)))
        using (var line = new Pen(Accent,3))
        using (var dot = new SolidBrush(Accent))
        {
            foreach (int value in new[] { 0,50,100 })
            {
                g.DrawLine(grid,x(20),y(value),x(100),y(value));
                g.DrawString(value + "%",Font,label,0,y(value)-10);
            }
            foreach (int t in new[] { 20,40,65,80,100 })
                MediaStyle.Draw(g,t+" °C",Font,new Rectangle((int)x(t)-36,h-31,72,29),MediaStyle.Sub,TextFormatFlags.HorizontalCenter);
            if (p < 0 || low.Value > mid.Value || mid.Value > high.Value) return;
            var pts = new[] { 20,40,65,80,90,100 }.Select(t => new PointF(x(t),y(FanPreview.Curve(p,t)))).ToArray();
            g.DrawLines(line,pts);
            foreach(int t in editTemps)
            {
                float px=x(t),py=y(FanPreview.Curve(p,t));
                g.FillEllipse(dot,px-7,py-7,14,14);
                g.FillEllipse(label,px-3,py-3,6,6);
            }
            if (current.HasValue)
            {
                float px = x(Math.Max(20,Math.Min(100,current.Value)));
                float py = y(preview.Output);
                g.DrawLine(grid,px,y(0),px,y(100));
                g.FillEllipse(label,px-6,py-6,12,12);
            }
        }
    }
    void Reset()
    {
        int p = profiles.SelectedIndex - 1;
        filling = true;
        int source = p < 0 ? 3 : p;
        low.Value = FanPreview.Points[source,0]; mid.Value = FanPreview.Points[source,1]; high.Value = FanPreview.Points[source,2];
        foreach (var field in new[] { low,mid,high,band,delay }) field.Enabled = p >= 0;
        filling = false;
        preview.DelaySeconds = (int)delay.Value;
        preview.Hysteresis = (int)band.Value;
        current = null;
        chart.Invalidate();
        manual.Enabled = p >= 0;
        chart.Cursor=p<0?Cursors.Default:Cursors.Hand;
        CountSources();
        temp.Enabled = manual.Enabled && manual.Checked;
        curve.Text = p < 0 ? "Для предпросмотра кривой выберите профиль." :
            "Можно перетаскивать точки. При 90 °C расчёт всегда даёт 100%.";
        preview.Reset();
        Render();
    }
    void Render()
    {
        if(stopped || IsDisposed)return;
        if(!fanControl.Working && open.Text!=fanControl.Title) open.Text=fanControl.Title;
        int p = profiles.SelectedIndex - 1;
        if (low.Value > mid.Value || mid.Value > high.Value) return;
        long now = clock.ElapsedMilliseconds;
        bool stale = last < 0 || now - last > 12000;
        if (stale && last >= 0)
        {
            last = -1;
            ShowSensors(new List<Sensor>(), "Истекло время ожидания датчиков.");
        }
        if (p < 0)
        {
            result.Text = "Управление в FanControl";
            return;
        }
        var values = list.Items.OfType<Sensor>().Where(s => !s.Fan && (selected.Count == 0 || selected.Contains(s.Id))).ToList();
        if (!manual.Checked && (stale || values.Count == 0 || values.Count < selected.Count))
        {
            preview.Reset();
            current = null;
            chart.Invalidate();
            result.Text = "Для проверки включите тест кривой.";
            return;
        }
        double t = manual.Checked ? (double)temp.Value : values.Max(s => s.Value);
        int prior = preview.Output;
        int level = preview.Step(p, t, now);
        if (current != t || prior != level) { current = t; chart.Invalidate(); }
        result.Text = String.Format("{0} · {1:F1} °C → {2}%",
            manual.Checked ? "Тест" : "Предпросмотр", t, level);
    }
    // All providers are optional. A denied ACPI namespace must not hide
    // healthy sensor readings obtained from another namespace.
    sealed class Sample
    {
        internal readonly List<Sensor> data=new List<Sensor>();
        internal string note="Нет доступных показаний. Проверьте кривую в тесте или откройте FanControl.";
        internal void Query(string provider,string query,Func<ManagementObject,Sensor> parse)
        {
            try
            {
                using(var search=new ManagementObjectSearcher("root\\"+provider,query))
                {
                    search.Options.Timeout=TimeSpan.FromSeconds(2);
                    using(var hits=search.Get())
                    foreach(ManagementObject m in hits)using(m)
                    {
                        if(data.Count>=512)return;
                        var s=parse(m);
                        if(s==null || String.IsNullOrWhiteSpace(s.Id) || s.Id.Length>512 || Double.IsNaN(s.Value) ||
                           (s.Fan ? s.Value<0 || s.Value>100000 : s.Value< -50 || s.Value>150) ||
                           data.Any(item=>item.Id==s.Id))continue;
                        data.Add(s);
                    }
                }
            }
            catch(ManagementException e)
            {
                if(e.ErrorCode==ManagementStatus.AccessDenied)note="Нет доступа к показаниям Windows. Можно включить тест кривой.";
                else if(e.ErrorCode!=ManagementStatus.InvalidClass && e.ErrorCode!=ManagementStatus.InvalidNamespace)
                    note="Датчики Windows недоступны. "+e.Message;
            }
            catch(UnauthorizedAccessException) { note="Нет доступа к показаниям Windows. Можно включить тест кривой."; }
            catch(System.Runtime.InteropServices.COMException e) { note="Не удалось прочитать датчики. "+e.Message; }
        }
    }
    static Sample Read()
    {
        var sample=new Sample();
        foreach(string ns in new[]{"LibreHardwareMonitor","OpenHardwareMonitor"})
            sample.Query(ns,"SELECT * FROM Sensor WHERE SensorType='Temperature' OR SensorType='Fan'",m=>
                m["Value"]==null?null:new Sensor{ Id=ns+":"+m["Identifier"], Name=m["Name"]+" · "+m["Parent"],
                    Fan=(string)m["SensorType"]=="Fan",Value=Convert.ToDouble(m["Value"]) });
        sample.Query("WMI","SELECT InstanceName,CurrentTemperature FROM MSAcpi_ThermalZoneTemperature",m=>
            m["CurrentTemperature"]==null?null:new Sensor{ Id="WMI:"+m["InstanceName"],Name="ACPI · "+m["InstanceName"],
                Value=Convert.ToDouble(m["CurrentTemperature"])/10-273.15 });
        if(!sample.data.Any(s=>s.Id.StartsWith("WMI:",StringComparison.Ordinal)))
            sample.Query("CIMV2","SELECT Name,Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation",m=>
                m["Temperature"]==null?null:new Sensor{ Id="Zone:"+m["Name"],Name="Зона · "+m["Name"],
                    Value=Convert.ToDouble(m["Temperature"])-273.15 });
        sample.Query(@"Microsoft\Windows\Storage","SELECT DeviceId,Temperature FROM MSFT_StorageReliabilityCounter",m=>
            m["Temperature"]==null || Convert.ToInt32(m["Temperature"])<=0 ? null:
                new Sensor { Id="Disk:"+m["DeviceId"],Name="Накопитель "+m["DeviceId"],Value=Convert.ToDouble(m["Temperature"]) });
        sample.data.Sort((left,right)=>left.Fan.CompareTo(right.Fan)!=0?left.Fan.CompareTo(right.Fan):String.Compare(left.Name,right.Name,StringComparison.CurrentCulture));
        return sample;
    }
    void CountSources()
    {
        count.Text="Датчики   ·   "+list.Items.Count+(selected.Count==0?"   /   максимум всех":"   /   выбрано "+selected.Count);
    }
    void ShowSensors(List<Sensor> data,string message)
    {
        refreshing=true;
        list.BeginUpdate();
        try
        {
            int scroll=list.TopIndex;
            list.Items.Clear();
            foreach(Sensor s in data)
            {
                int i=list.Items.Add(s);
                if(!s.Fan && selected.Contains(s.Id))list.SetSelected(i,true);
            }
            empty.Text=message;
            list.Visible=data.Count!=0;
            empty.Visible=!list.Visible;
            if(scroll>=0 && scroll<list.Items.Count)list.TopIndex=scroll;
            CountSources();
        }
        finally { list.EndUpdate(); refreshing=false; }
    }
    async void Poll()
    {
        if(!Visible || busy || stopped)return;
        busy=true;
        long start=clock.ElapsedMilliseconds;
        if(last<0)last=start;
        try
        {
            var sample=await Task.Run((Func<Sample>)Read);
            if(IsDisposed || stopped)return;
            last=start;
            ShowSensors(sample.data,sample.note);
        }
        catch(Exception e)
        {
            if(IsDisposed || stopped)return;
            last=-1;
            ShowSensors(new List<Sensor>(), e is NotImplementedException || e is PlatformNotSupportedException
                ? "Системный интерфейс WMI недоступен. Для проверки включите тест кривой."
                : "Не удалось получить показания. "+e.Message);
        }
        finally { busy=false; }
        Render();
    }
}

#if COOLING_TEST
static class CoolingTest
{
    static void Check(bool success)
    {
        if (!success) throw new Exception("FanPreview assertion failed");
    }
    public static void Main()
    {
        for (int p = 0; p < 3; p++)
        {
            for (int t = -50; t <= 150; t++)
            {
                int value = FanPreview.Curve(p, t);
                Check(value >= 30 && value <= 100 && value >= FanPreview.Curve(p, t - 1));
                if (t >= 90) Check(value == 100);
            }
        }
        var preview = new FanPreview();
        Check(preview.Step(1, 65, 0) == 60);
        Check(preview.Step(1, 63, 18000) == 60);
        Check(preview.Step(1, 40, 20000) == 60);
        Check(preview.Step(1, 40, 34999) == 60);
        Check(preview.Step(1, 40, 35000) == 35);
        Check(preview.Step(1, 90, 35001) == 100);
        Check(preview.Step(1, 50, 35002) == 100);
        preview.Reset();
        Check(preview.Step(1, 40, 35003) == 35);
        preview.DelaySeconds = 0;
        preview.Hysteresis = 5;
        Check(preview.Step(3, 70, 40000) == 70);
        Check(preview.Step(3, 67, 40001) == 70);
        Check(preview.Step(3, 65, 40002) == 60);
        bool rejected = false;
        try { new Tool.Settings { Low = 80, Middle = 50 }.Validate(); }
        catch (InvalidDataException) { rejected = true; }
        Check(rejected);
        Console.WriteLine("FanPreview tests passed");
    }
}
#endif
