using System;
using System.IO;
using System.Net;
using System.Windows.Forms;
using System.Text;
using System.Web.Script.Serialization;
using System.Threading.Tasks;
using System.Collections.Generic;
class Tool : Orbit
{
    readonly TextBox token = new TextBox { UseSystemPasswordChar = true, Width = 240 };
    readonly FlowLayoutPanel panel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
                                                           AutoScroll = true, WrapContents = false };
    protected override void StartModule()
    {
        Text = "Умный дом · OAuth Яндекс IoT";
        Padding = new Padding(16);
        Controls.Add(panel);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 68 };
        bar.Controls.Add(token);
        bar.Controls.Add(ButtonFor("Подключить", () => Send("user/info", null)));
        bar.Controls.Add(ButtonFor("Выйти", () =>
                                            {
                                                token.Clear();
                                                panel.Controls.Clear();
                                            }));
        Controls.Add(bar);
        panel.Controls.Add(
            new Label { Text = "Вставьте OAuth-токен Яндекс IoT. Хранится только в памяти.", AutoSize = true });
        Open();
    }
    static Dictionary<string, object> Request(string key, string endpoint, string body)
    {
        var req = (HttpWebRequest)WebRequest.Create("https://api.iot.yandex.net/v1.0/" + endpoint);
        req.AllowAutoRedirect = false;
        req.Timeout = 9000;
        req.ReadWriteTimeout = 9000;
        req.Headers["Authorization"] = "Bearer " + key;
        if (body != null)
        {
            req.Method = "POST";
            req.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(body);
            req.ContentLength = bytes.Length;
            if (bytes.Length != 0)
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
        }
        using (var resp = (HttpWebResponse)req.GetResponse()) using (var stream =
                                                                         new StreamReader(resp.GetResponseStream()))
        {
            return new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(stream.ReadToEnd());
        }
    }
    void Confirm(string name, string id, bool? on)
    {
        if (MessageBox.Show("Выполнить «" + name + "»?", "Умный дом", MessageBoxButtons.YesNo) != DialogResult.Yes)
            return;
        if (on == null)
            Send("scenarios/" + Uri.EscapeDataString(id) + "/actions", "");
        else
            Send("devices/actions", new JavaScriptSerializer().Serialize(new { devices = new[] {
                new { id = id, actions = new[] { new { type = "devices.capabilities.on_off",
                                                       state = new { instance = "on", value = on.Value } } } }
            } }));
    }
    async void Send(string endpoint, string body)
    {
        string key = token.Text.Trim();
        if (key == "")
            return;
        Enabled = false;
        try
        {
            var data = await Task.Run(() => Request(key, endpoint, body));
            if (body != null)
            {
                if (data != null && data.ContainsKey("status") && (string)data["status"] != "ok")
                    throw new IOException("Яндекс не подтвердил действие.");
                data = await Task.Run(() => Request(key, "user/info", null));
            }
            while (panel.Controls.Count > 0)
                panel.Controls[0].Dispose();
            foreach (var group in new[] { "scenarios", "devices" })
            {
                if (data == null || !data.ContainsKey(group))
                    continue;
                foreach (Dictionary<string, object> row in (System.Collections.IEnumerable)data[group])
                {
                    string title = (string)row["name"], id = (string)row["id"];
                    if (group == "scenarios")
                    {
                        panel.Controls.Add(ButtonFor("Сценарий · " + title, () => Confirm(title, id, null)));
                        continue;
                    }
                    if (!row.ContainsKey("capabilities"))
                        continue;
                    foreach (Dictionary<string, object> cap in (System.Collections.IEnumerable)row["capabilities"])
                    {
                        if ((string)cap["type"] != "devices.capabilities.on_off")
                            continue;
                        var strip = new FlowLayoutPanel { Width = 540, Height = 56 };
                        strip.Controls.Add(new Label { Width = 295, Height = 44, Text = title });
                        strip.Controls.Add(ButtonFor("Вкл", () => Confirm(title + " · вкл", id, true)));
                        strip.Controls.Add(ButtonFor("Выкл", () => Confirm(title + " · выкл", id, false)));
                        panel.Controls.Add(strip);
                    }
                }
            }
        }
        catch (Exception e)
        {
            Warn("Проверьте доступ и состояние в Яндексе. Команда не повторялась. " + e.Message);
        }
        finally
        {
            Enabled = true;
        }
    }
}
