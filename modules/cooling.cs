using System;
using System.Windows.Forms;
using System.Management;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.Linq;

// Simulation only. No driver, controller handles or hardware writes.
sealed class FanPreview
{
    internal static readonly int[,] Points = { { 30, 45, 80 }, { 35, 60, 90 }, { 45, 75, 100 } };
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
        else if (value >= Output || temperature > reference - 3)
            fall = -1;
        else if (fall < 0)
            fall = now;
        else if (now - fall >= 15000)
        {
            Output = value;
            reference = temperature;
            fall = -1;
        }
        return Output;
    }
}

class Tool : Orbit
{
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
        MinimumSize = new Size(640, 430);
        Size = new Size(760, 510);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < 5; i++)
            layout.RowStyles.Add(new RowStyle(i == 1 ? SizeType.Percent : SizeType.AutoSize, 100));
        layout.Controls.Add(new Label { AutoSize = true, Text = "Выберите температуры для расчёта максимума. Без выбора учитываются все.",
            Margin = new Padding(3, 0, 3, 10) });
        layout.Controls.Add(list);
        var options = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
        profiles.Items.AddRange(new[] { "Только датчики", "Тихий", "Сбалансированный", "Усиленный" });
        profiles.SelectedIndex = 0;
        options.Controls.AddRange(new Control[] { profiles, manual, temp,
            ButtonFor("Все датчики", delegate { selected.Clear(); list.ClearSelected(); Reset(); }) });
        layout.Controls.Add(options);
        layout.Controls.Add(curve);
        layout.Controls.Add(result);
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
    void Reset()
    {
        int p = profiles.SelectedIndex - 1;
        manual.Enabled = p >= 0;
        temp.Enabled = manual.Enabled && manual.Checked;
        curve.Text = p < 0 ? "Для предпросмотра кривой выберите профиль." :
            String.Format("40 °C → {0}%      65 °C → {1}%      80 °C → {2}%      90 °C → 100%\nГистерезис 3 °C  ·  задержка снижения 15 с",
                FanPreview.Points[p, 0], FanPreview.Points[p, 1], FanPreview.Points[p, 2]);
        preview.Reset();
        Render();
    }
    void Render()
    {
        int p = profiles.SelectedIndex - 1;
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
            result.Text = "Предпросмотр остановлен · нет актуальных показаний выбранных датчиков.";
            return;
        }
        double t = manual.Checked ? (double)temp.Value : values.Max(s => s.Value);
        int level = preview.Step(p, t, now);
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
        Console.WriteLine("FanPreview tests passed");
    }
}
#endif
