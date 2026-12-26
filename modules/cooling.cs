using System;
using System.Windows.Forms;
using System.Management;
using System.Threading.Tasks;
using System.Collections.Generic;
class Tool : Orbit
{
    readonly ListBox list = new ListBox { Dock = DockStyle.Fill, ForeColor = Ink, BackColor = Surface };
    bool busy;
    protected override void StartModule()
    {
        Text = "Охлаждение · только чтение";
        Padding = new Padding(18);
        Controls.Add(list);
        Every(5000, Poll);
        Open();
    }
    protected override void Open()
    {
        Reveal();
        Poll();
    }
    async void Poll()
    {
        if (!Visible || busy)
            return;
        busy = true;
        try
        {
            var rows = await Task.Run(
                () =>
                {
                    var data = new List<string>();
                    foreach (string ns in new[] { "LibreHardwareMonitor", "OpenHardwareMonitor", "WMI" })
                    {
                        try
                        {
                            bool acpi = ns == "WMI";
                            using (
                                var search = new ManagementObjectSearcher(
                                    "root\\" + ns,
                                    acpi
                                        ? "SELECT * FROM MSAcpi_ThermalZoneTemperature"
                                        : "SELECT * FROM Sensor WHERE SensorType='Temperature' OR " +
                                              "SensorType='Fan'")) using (var hits =
                                                                              search
                                                                                  .Get()) foreach (ManagementObject m in
                                                                                                       hits) using (m)
                            {
                                data.Add(
                                    acpi
                                        ? m["InstanceName"] + "   " +
                                              (Convert.ToDouble(m["CurrentTemperature"]) / 10 - 273.15).ToString("F1") +
                                              " °C"
                                        : m["Name"] + "   " + m["Value"] +
                                              ((string)m["SensorType"] == "Fan" ? " RPM" : " °C"));
                            }
                        }
                        catch (ManagementException)
                        {
                            continue;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            continue;
                        }
                    }
                    return data;
                });
            list.Items.Clear();
            foreach (var r in rows)
                list.Items.Add(r);
            if (rows.Count == 0)
                list.Items.Add("Нет датчиков ACPI. Запустите LibreHardwareMonitor с WMI.");
        }
        catch (Exception e)
        {
            list.Items.Clear();
            list.Items.Add(e.Message);
        }
        finally
        {
            busy = false;
        }
    }
}
