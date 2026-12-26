using System;
using System.IO;
using System.Net;
using System.Windows.Forms;
using System.Text;
using System.Web.Script.Serialization;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Row = System.Collections.Generic.Dictionary<string, object>;

class Tool : Orbit
{
    const string Power = "devices.capabilities.on_off";
    readonly TextBox token = new TextBox { UseSystemPasswordChar = true, Width = 260, ForeColor = Ink, BackColor = Surface };
    readonly TreeView tree = new TreeView { Dock = DockStyle.Fill, HideSelection = false, ForeColor = Ink, BackColor = Surface };
    readonly Label status = new Label { Dock = DockStyle.Top, Height = 56 };
    readonly FlowLayoutPanel commands = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 60 };
    readonly NotifyIcon tray = new NotifyIcon { Text = "sTools · Умный дом", Icon = SystemIcons.Application };
    Button connect, enable, disable, run;
    TreeNode scenarios;
    HttpWebRequest pending;
    int session;
    bool busy;

    protected override void StartModule()
    {
        Text = "Умный дом · Яндекс";
        Padding = new Padding(16);
        MinimumSize = new Size(690, 440);
        Size = new Size(790, 560);
        Controls.Add(tree);
        Controls.Add(status);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 62 };
        token.Anchor = AnchorStyles.Left;
        bar.Controls.Add(token);
        connect = ButtonFor("Подключить", () => Send("user/info", null, null));
        bar.Controls.Add(connect);
        bar.Controls.Add(ButtonFor("Выйти", Logout));
        Controls.Add(bar);
        enable = ButtonFor("Включить", () => Confirm(true));
        disable = ButtonFor("Выключить", () => Confirm(false));
        run = ButtonFor("Запустить сценарий", () => Confirm(null));
        commands.Controls.AddRange(new Control[] { enable, disable, run });
        Controls.Add(commands);
        tree.AfterSelect += delegate { UpdateButtons(); };
        token.TextChanged += delegate { ClearData(); };
        if (Environment.OSVersion.Platform == PlatformID.Win32NT) Hotkey(Keys.H, ChooseScenario);
        tray.DoubleClick += delegate { ChooseScenario(); };
        ClearData();
        Open();
    }
    void ChooseScenario()
    {
        Reveal();
        if (scenarios == null || busy) return;
        tree.SelectedNode = scenarios.FirstNode ?? scenarios;
        tree.Focus();
    }
    void ClearData()
    {
        tray.Visible = false;
        scenarios = null;
        tree.Nodes.Clear();
        connect.Text = "Подключить";
        status.Text = "OAuth-токен Яндекса хранится только в памяти. Чтение — iot:view, управление — iot:control.";
        UpdateButtons();
    }
    void Logout()
    {
        session++;
        if (pending != null) pending.Abort();
        pending = null;
        busy = false;
        token.Clear();
        ClearData();
    }
    protected override void StopModule() { Logout(); tray.Dispose(); }
    static string Field(Row row, string key)
    {
        object value;
        return row != null && row.TryGetValue(key, out value) ? value as string ?? "" : "";
    }
    static Row Nested(Row row, string key)
    {
        object value;
        return row != null && row.TryGetValue(key, out value) ? value as Row : null;
    }
    static IEnumerable<Row> Rows(Row row, string key)
    {
        object value;
        if (row != null && row.TryGetValue(key, out value) && value is System.Collections.IEnumerable)
            foreach (var r in ((System.Collections.IEnumerable)value).OfType<Row>()) yield return r;
    }
    static Row Switch(Row row)
    {
        return Rows(row, "capabilities").FirstOrDefault(c => Field(c, "type") == Power);
    }
    static bool? State(Row cap)
    {
        var state = Nested(cap, "state");
        object value;
        return Field(state, "instance") == "on" && state.TryGetValue("value", out value) && value is bool
            ? (bool?)value : null;
    }
    static bool Available(Row scenario)
    {
        object value;
        return scenario != null && (!scenario.TryGetValue("is_active", out value) || (value is bool && (bool)value));
    }
    static bool Done(Row data, string id)
    {
        return Field(data, "status") == "ok" && (id == null || Rows(data, "devices").Any(d =>
            Field(d, "id") == id && Field(Nested(Nested(Switch(d), "state"), "action_result"), "status") == "DONE"));
    }
    void UpdateButtons()
    {
        var node = tree.SelectedNode;
        var row = node == null ? null : node.Tag as Row;
        var cap = Switch(row);
        bool valid = !busy && Field(row, "id") != "";
        run.Visible = valid && scenarios != null && node.Parent == scenarios && Available(row);
        enable.Visible = valid && cap != null && State(cap) != true;
        disable.Visible = valid && cap != null && State(cap) != false;
        token.Enabled = connect.Enabled = tree.Enabled = !busy;
    }
    void ShowData(Row data)
    {
        tree.BeginUpdate();
        try
        {
            tree.Nodes.Clear();
            var houses = new Dictionary<string, TreeNode>();
            var rooms = new Dictionary<string, TreeNode>();
            foreach (var h in Rows(data, "households"))
                houses[Field(h, "id")] = tree.Nodes.Add(Field(h, "name"));
            foreach (var r in Rows(data, "rooms"))
            {
                TreeNode house;
                var parent = houses.TryGetValue(Field(r, "household_id"), out house) ? house.Nodes : tree.Nodes;
                rooms[Field(r, "id")] = parent.Add(Field(r, "name"));
            }
            foreach (var d in Rows(data, "devices"))
            {
                TreeNode parent;
                var list = rooms.TryGetValue(Field(d, "room"), out parent) ||
                    houses.TryGetValue(Field(d, "household_id"), out parent) ? parent.Nodes : tree.Nodes;
                var cap = Switch(d);
                var state = State(cap);
                string suffix = cap == null ? "" : state == true ? " · включено" : state == false ? " · выключено" : " · состояние неизвестно";
                var node = list.Add(Field(d, "name") + suffix);
                node.Tag = d;
                foreach (var c in Rows(d, "capabilities"))
                {
                    string type = Field(c, "type");
                    if (type != Power && type != "") node.Nodes.Add(type.Replace("devices.capabilities.", ""));
                }
            }
            foreach (var n in houses.Values.Concat(rooms.Values)) n.Expand();
            scenarios = tree.Nodes.Add("Сценарии · Ctrl + Alt + H");
            foreach (var sc in Rows(data, "scenarios"))
                scenarios.Nodes.Add(Field(sc, "name") + (Available(sc) ? "" : " · отключён")).Tag = sc;
            scenarios.Expand();
            tray.Visible = scenarios.Nodes.Count > 0;
            connect.Text = "Обновить";
        }
        finally { tree.EndUpdate(); }
    }
    void Confirm(bool? on)
    {
        var node = tree.SelectedNode;
        if (busy || node == null) return;
        var row = node.Tag as Row;
        string id = Field(row, "id");
        if (id.Length == 0 || id == "." || id == ".." ||
            (on.HasValue ? Switch(row) == null : node.Parent != scenarios || !Available(row))) return;
        string verb = on == null ? "Запустить сценарий" : on.Value ? "Включить" : "Выключить";
        if (MessageBox.Show(this, verb + " «" + node.FullPath + "»?", "Умный дом",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (!on.HasValue)
            Send("scenarios/" + Uri.EscapeDataString(id) + "/actions", "", null);
        else
            Send("devices/actions", new JavaScriptSerializer().Serialize(new { devices = new[] {
                new { id = id, actions = new[] { new { type = Power, state = new { instance = "on", value = on.Value } } } }
            } }), id);
    }
    static Row Read(HttpWebRequest req, string body)
    {
        if (body != null)
        {
            req.Method = "POST";
            req.AllowWriteStreamBuffering = false;
            req.KeepAlive = false;
            req.ContentType = "application/json";
            var bytes = Encoding.UTF8.GetBytes(body);
            req.ContentLength = bytes.Length;
            if (bytes.Length != 0) using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
        }
        using (var response = (HttpWebResponse)req.GetResponse())
        using (var stream = new StreamReader(response.GetResponseStream()))
        {
            if ((int)response.StatusCode / 100 != 2) throw new IOException("Неожиданный ответ Яндекса.");
            var buffer = new char[2097153];
            int n = stream.ReadBlock(buffer, 0, buffer.Length);
            if (n == buffer.Length) throw new IOException("Слишком большой ответ Яндекса.");
            return new JavaScriptSerializer().Deserialize<Row>(new string(buffer, 0, n));
        }
    }
    Task<Row> Request(string key, string endpoint, string body)
    {
        var req = (HttpWebRequest)WebRequest.Create("https://api.iot.yandex.net/v1.0/" + endpoint);
        req.AllowAutoRedirect = false;
        req.Timeout = req.ReadWriteTimeout = 9000;
        req.Headers["Authorization"] = "Bearer " + key;
        pending = req;
        return Task.Run(() => Read(req, body));
    }
    static string ErrorMessage(Exception error, out bool revoked)
    {
        revoked = false;
        var web = error as WebException;
        if (web == null) return "Не удалось обработать ответ Яндекса.";
        using (var response = web.Response as HttpWebResponse)
        {
            if (response == null) return web.Status == WebExceptionStatus.Timeout ? "Время ожидания истекло." : "Нет связи с Яндексом.";
            revoked = response.StatusCode == HttpStatusCode.Unauthorized;
            if (revoked) return "Токен отклонён. Подключитесь снова.";
            if (response.StatusCode == HttpStatusCode.Forbidden) return "Недостаточно прав OAuth.";
            return "Яндекс вернул HTTP " + (int)response.StatusCode + ".";
        }
    }
    async void Send(string endpoint, string body, string id)
    {
        string key = token.Text.Trim();
        if (busy || key == "") return;
        int epoch = session;
        busy = true;
        UpdateButtons();
        status.Text = "Ожидание ответа Яндекса…";
        string notice = "";
        try
        {
            if (body != null)
            {
                try
                {
                    var reply = await Request(key, endpoint, body);
                    notice = Done(reply, id) ? "Команда подтверждена. " : "Команда не подтверждена. ";
                }
                catch (Exception e)
                {
                    bool revoked;
                    notice = ErrorMessage(e, out revoked) + " Команда не повторялась. ";
                    if (epoch != session) return;
                    if (revoked) { Logout(); status.Text = notice; return; }
                }
                if (epoch != session) return;
                status.Text = notice + "Проверка состояния…";
            }
            var data = await Request(key, "user/info", null);
            if (epoch != session) return;
            if (Field(data, "status") != "ok") throw new IOException();
            ShowData(data);
            status.Text = notice + "Данные обновлены в " + DateTime.Now.ToString("HH:mm:ss");
        }
        catch (Exception e)
        {
            bool revoked;
            string message = ErrorMessage(e, out revoked);
            if (epoch != session) return;
            if (revoked) Logout(); else ClearData();
            status.Text = notice + message;
        }
        finally
        {
            if (epoch == session) { pending = null; busy = false; UpdateButtons(); }
        }
    }

#if HOME_TEST
    public static void Main()
    {
        var serializer = new JavaScriptSerializer();
        var data = serializer.Deserialize<Row>(@"{""status"":""ok"",""devices"":[{""id"":""lamp"",""capabilities"":[{""type"":""devices.capabilities.on_off"",""state"":{""instance"":""on"",""value"":false,""action_result"":{""status"":""DONE""}}}]}]}");
        var cap = Switch(Rows(data, "devices").Single());
        if (!Done(data, "lamp") || Done(data, "other") || State(cap) != false || State(null) != null)
            throw new Exception("Invalid response handling");
        Nested(Nested(cap, "state"), "action_result")["status"] = "ERROR";
        if (Done(data, "lamp") || Available(new Row { { "is_active", false } })) throw new Exception("Unsafe action state");
        bool revoked;
        string error = ErrorMessage(new WebException("private", WebExceptionStatus.Timeout), out revoked);
        if (revoked || error.Contains("private")) throw new Exception("Unexpected network error");
        Console.WriteLine("Home response tests passed");
    }
#endif
}
