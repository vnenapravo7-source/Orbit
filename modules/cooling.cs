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
    readonly Graph chart = new Graph { Height = 158, Dock = DockStyle.Fill };
    static NumericUpDown Number(int min, int max)
    {
        return new NumericUpDown { Minimum = min, Maximum = max, Width = 70, ForeColor = Ink, BackColor = Surface };
    }
    readonly NumericUpDown low = Number(20,100), mid = Number(20,100), high = Number(20,100),
        band = Number(0,15), delay = Number(0,180);
    double? current;
    bool filling;
    sealed class Sensor
    {
        public string Id, Name;
        public bool Fan;
        public double Value;
        public override string ToString()
        {
            return Name + "   " + Value.ToString(Fan ? "F0" : "F1") + (Fan ? " RPM" : " °C");
        }
    }

    readonly ListBox list = new ListBox { Dock = DockStyle.Fill, ForeColor = Ink, BackColor = Surface,
        SelectionMode = SelectionMode.MultiSimple, HorizontalScrollbar = true, IntegralHeight = false };
    readonly ComboBox profiles = new ComboBox { Width = 190, DropDownStyle = ComboBoxStyle.DropDownList,
        ForeColor = Ink, BackColor = Surface };
    readonly CheckBox manual = new CheckBox { Text = "Тест, °C", AutoSize = true, Anchor = AnchorStyles.Left };
    readonly NumericUpDown temp = new NumericUpDown { Minimum = 0, Maximum = 120, Value = 60,
        Width = 76, Enabled = false, BackColor = Surface, ForeColor = Ink };
    readonly Label curve = new Label { AutoSize = true, Margin = new Padding(3, 8, 3, 8) };
    readonly Label result = new Label { AutoSize = true, Margin = new Padding(3, 8, 3, 8) };
    readonly HashSet<string> selected = new HashSet<string>();
    readonly FanPreview preview = new FanPreview();
    readonly Stopwatch clock = Stopwatch.StartNew();
    long last = -1;
    bool busy, refreshing;
    protected override void StartModule()
    {
        Text = "Охлаждение · только чтение";
        Padding = new Padding(18);
        MinimumSize = new Size(770, 585);
        Size = new Size(920, 700);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 7, AutoScroll = true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 7; i++)
            layout.RowStyles.Add(i == 1 ? new RowStyle(SizeType.Percent, 100) : i == 3 ?
                new RowStyle(SizeType.Absolute, 158) : new RowStyle(SizeType.AutoSize));
        list.MinimumSize = new Size(0, 68);
        layout.Controls.Add(new Label { AutoSize = true, Text = "Выберите температуры для расчёта максимума. Без выбора учитываются все.",
            Margin = new Padding(3, 0, 3, 10) });
        layout.Controls.Add(list);
        var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
        profiles.Items.AddRange(new[] { "Только датчики", "Тихий", "Сбалансированный", "Усиленный", "Свой профиль" });
        profiles.SelectedIndex = 0;
        options.Controls.AddRange(new Control[] { profiles, manual, temp,
            ButtonFor("Все датчики", delegate { selected.Clear(); list.ClearSelected(); Reset(); }) });
        layout.Controls.Add(options);
        chart.Paint += DrawChart;
        layout.Controls.Add(chart);
        var fields = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var labels = new[] { "40 °C, %", "65 °C, %", "80 °C, %", "Δ °C", "Спад, с" };
        int index = 0;
        foreach (var box in new[] { low, mid, high, band, delay })
        {
            fields.Controls.Add(new Label { Text = labels[index++], Anchor = AnchorStyles.Left, AutoSize = true });
            fields.Controls.Add(box);
            box.ValueChanged += delegate { if (!filling) Edit(); };
        }
        fields.Controls.Add(ButtonFor("Сохранить", Save));
        layout.Controls.Add(fields);
        layout.Controls.Add(curve);
        layout.Controls.Add(result);
        var cfg = new Settings();
        if (File.Exists(config))
        {
            try
            {
                if (new FileInfo(config).Length > 65536) throw new InvalidDataException("Слишком большой профиль.");
                var parsed = new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(config));
                if (parsed == null) throw new InvalidDataException("Нет настроек кривой.");
                parsed.Validate();
                cfg = parsed;
            }
            catch (Exception e) { Warn(e.Message); }
        }
        FanPreview.Points[3,0] = cfg.Low; FanPreview.Points[3,1] = cfg.Middle; FanPreview.Points[3,2] = cfg.High;
        selected.UnionWith(cfg.Sensors);
        filling = true;
        band.Value = cfg.Hysteresis; delay.Value = cfg.Delay;
        filling = false;
        Controls.Add(layout);
        profiles.SelectedIndexChanged += delegate { Reset(); };
        manual.CheckedChanged += delegate { Reset(); };
        temp.ValueChanged += delegate { Render(); };
        list.SelectedIndexChanged += delegate {
            if (refreshing) return;
            selected.Clear();
            foreach (Sensor s in list.SelectedItems.OfType<Sensor>().Where(s => !s.Fan))
                selected.Add(s.Id);
            Reset();
        };
        ShowSensors(new List<Sensor>(), "Поиск датчиков…");
        Reset();
        Every(5000, Poll);
        Every(1000, delegate { if (Visible) Render(); });
        Open();
    }
    protected override void Open()
    {
        Reveal();
        Render();
        Poll();
    }
    void Edit()
    {
        if (low.Value > mid.Value || mid.Value > high.Value)
        {
            result.Text = "Проценты не должны убывать при нагреве. Исправьте значения.";
            preview.Reset(); current = null; chart.Invalidate();
            return;
        }
        FanPreview.Points[3,0] = (int)low.Value; FanPreview.Points[3,1] = (int)mid.Value;
        FanPreview.Points[3,2] = (int)high.Value;
        if (profiles.SelectedIndex != 4) profiles.SelectedIndex = 4;
        else Reset();
    }
    void Save()
    {
        var cfg = new Settings { Low = (int)low.Value, Middle = (int)mid.Value, High = (int)high.Value,
            Hysteresis = (int)band.Value, Delay = (int)delay.Value, Sensors = selected.ToArray() };
        cfg.Validate();
        string tempPath = config + ".new";
        File.WriteAllText(tempPath, new JavaScriptSerializer().Serialize(cfg));
        if (File.Exists(config)) File.Replace(tempPath,config,null); else File.Move(tempPath,config);
        Edit();
        curve.Text = "Свой профиль и выбор датчиков сохранены. Управление остаётся у системы.";
    }
    void DrawChart(object sender, PaintEventArgs e)
    {
        int p = profiles.SelectedIndex - 1;
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int w = chart.ClientSize.Width, h = chart.ClientSize.Height;
        if (w < 180 || h < 90) return;
        Func<double,float> x = t => (float)(64 + (w - 108) * (t - 20) / 80);
        Func<double,float> y = level => (float)(12 + (100 - level) * (h - 48) / 100);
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
            foreach (int t in new[] { 20,40,65,80,90,100 })
                g.DrawString(t + " °C",Font,label,x(t)-20,h-27);
            if (p < 0 || low.Value > mid.Value || mid.Value > high.Value) return;
            var pts = new[] { 20,40,65,80,90,100 }.Select(t => new PointF(x(t),y(FanPreview.Curve(p,t)))).ToArray();
            g.DrawLines(line,pts);
            foreach (var point in pts) g.FillEllipse(dot,point.X-4,point.Y-4,8,8);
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
        temp.Enabled = manual.Enabled && manual.Checked;
        curve.Text = p < 0 ? "Для предпросмотра кривой выберите профиль." :
            "Точка — расчёт с гистерезисом. При 90 °C сразу 100%. Изменения открывают свой профиль.";
        preview.Reset();
        Render();
    }
    void Render()
    {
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
            result.Text = "Управление вентиляторами остаётся у системы.";
            return;
        }
        var values = list.Items.OfType<Sensor>().Where(s => !s.Fan && (selected.Count == 0 || selected.Contains(s.Id))).ToList();
        if (!manual.Checked && (stale || values.Count == 0 || values.Count < selected.Count))
        {
            preview.Reset();
            current = null;
            chart.Invalidate();
            result.Text = "Предпросмотр остановлен · нет актуальных показаний выбранных датчиков.";
            return;
        }
        double t = manual.Checked ? (double)temp.Value : values.Max(s => s.Value);
        int prior = preview.Output;
        int level = preview.Step(p, t, now);
        if (current != t || prior != level) { current = t; chart.Invalidate(); }
        result.Text = String.Format("{0} · {1:F1} °C → {2}%   ·   Без записи в контроллер",
            manual.Checked ? "Тест" : "Предпросмотр", t, level);
    }
    static List<Sensor> Read()
    {
        var data = new List<Sensor>();
        int denied = 0;
        foreach (string ns in new[] { "LibreHardwareMonitor", "OpenHardwareMonitor", "WMI" })
        {
            try
            {
                bool acpi = ns == "WMI";
                using (var search = new ManagementObjectSearcher("root\\" + ns, acpi
                    ? "SELECT * FROM MSAcpi_ThermalZoneTemperature"
                    : "SELECT * FROM Sensor WHERE SensorType='Temperature' OR SensorType='Fan'"))
                {
                    search.Options.Timeout = TimeSpan.FromSeconds(2);
                    using (var hits = search.Get())
                    foreach (ManagementObject m in hits) using (m)
                    {
                        object raw = m[acpi ? "CurrentTemperature" : "Value"];
                        if (raw == null) continue;
                        bool fan = !acpi && (string)m["SensorType"] == "Fan";
                        double v = Convert.ToDouble(raw);
                        if (acpi) v = v / 10 - 273.15;
                        if (Double.IsNaN(v) || (fan ? v < 0 || v > 100000 : v < -50 || v > 150)) continue;
                        string id = ns + ":" + m[acpi ? "InstanceName" : "Identifier"];
                        string name = acpi ? "ACPI · " + m["InstanceName"] : m["Name"] + " · " + m["Parent"];
                        data.Add(new Sensor { Id = id, Name = name, Fan = fan, Value = v });
                    }
                }
            }
            catch (ManagementException e)
            {
                if (e.ErrorCode == ManagementStatus.AccessDenied) denied++;
                else if (e.ErrorCode != ManagementStatus.InvalidNamespace && e.ErrorCode != ManagementStatus.InvalidClass) throw;
            }
            catch (UnauthorizedAccessException) { denied++; }
        }
        if (data.Count == 0 && denied > 0) throw new UnauthorizedAccessException("Нет доступа к датчикам WMI.");
        return data;
    }
    void ShowSensors(List<Sensor> data, string message)
    {
        refreshing = true;
        list.BeginUpdate();
        try
        {
            int scroll = list.TopIndex;
            list.Items.Clear();
            foreach (Sensor s in data)
            {
                int i = list.Items.Add(s);
                if (selected.Contains(s.Id)) list.SetSelected(i, true);
            }
            if (data.Count == 0) list.Items.Add(message);
            if (scroll >= 0 && scroll < list.Items.Count) list.TopIndex = scroll;
        }
        finally { list.EndUpdate(); refreshing = false; }
    }
    async void Poll()
    {
        if (!Visible || busy) return;
        busy = true;
        long start = clock.ElapsedMilliseconds;
        if (last < 0) last = start;
        try
        {
            var data = await Task.Run((Func<List<Sensor>>)Read);
            if (IsDisposed) return;
            last = start;
            ShowSensors(data, "Нет датчиков. Запустите LibreHardwareMonitor с WMI.");
        }
        catch (Exception e)
        {
            if (IsDisposed) return;
            last = -1;
            ShowSensors(new List<Sensor>(), e is NotImplementedException
                ? "Системный интерфейс WMI недоступен. Для проверки выберите профиль и включите тест."
                : "Ошибка опроса датчиков: " + e.Message);
        }
        finally { busy = false; }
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
