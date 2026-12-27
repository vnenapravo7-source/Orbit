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
    Button connect, enable, disable, run, favorite, adjust;
    readonly ContextMenuStrip quick = new ContextMenuStrip();
    readonly HashSet<string> favorites = new HashSet<string>();
    readonly string favoritesPath = Path.Combine(Root, "home-favorites.txt");
    readonly Dictionary<string,TreeNode> targets = new Dictionary<string,TreeNode>();
    readonly CheckBox automatic = new CheckBox { Text = "Каждые 30 с", Checked = true, AutoSize = true, Anchor = AnchorStyles.Left };
    bool connected, confirming;
    const string RangeType = "devices.capabilities.range", ColorType = "devices.capabilities.color_setting",
        ModeType = "devices.capabilities.mode";
    TreeNode scenarios;
    HttpWebRequest pending;
    int session;
    bool busy;

    protected override void StartModule()
    {
        Text = "Умный дом · Яндекс";
        Padding = new Padding(16);
        MinimumSize = new Size(750, 460);
        Size = new Size(790, 560);
        Controls.Add(tree);
        Controls.Add(status);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 62 };
        token.Anchor = AnchorStyles.Left;
        bar.Controls.Add(token);
        connect = ButtonFor("Подключить", () => Send("user/info", null, null));
        bar.Controls.Add(connect);
        bar.Controls.Add(ButtonFor("Выйти", Logout));
        bar.Controls.Add(automatic);
        Controls.Add(bar);
        enable = ButtonFor("Включить", () => Confirm(true));
        disable = ButtonFor("Выключить", () => Confirm(false));
        run = ButtonFor("Запустить сценарий", () => Confirm(null));
        favorite = ButtonFor("В избранное", ToggleFavorite);
        adjust = ButtonFor("Настроить", Adjust);
        commands.Controls.AddRange(new Control[] { enable, disable, run, adjust, favorite });
        Controls.Add(commands);
        tree.AfterSelect += delegate { UpdateButtons(); };
        token.TextChanged += delegate { connected = false; ClearData(); };
        if (File.Exists(favoritesPath) && new FileInfo(favoritesPath).Length <= 65536)
            favorites.UnionWith(File.ReadAllLines(favoritesPath).Where(f => f.Length == 64 && f.All(Uri.IsHexDigit)));
        tray.ContextMenuStrip = quick;
        Every(30000, delegate {
            if (connected && automatic.Checked && !busy && !confirming && !quick.Visible)
                Send("user/info", null, null);
        });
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
        ClearQuick();
        targets.Clear();
        scenarios = null;
        tree.Nodes.Clear();
        connect.Text = "Подключить";
        status.Text = "OAuth-токен Яндекса хранится только в памяти. Чтение — iot:view, управление — iot:control.";
        UpdateButtons();
    }
    void Logout()
    {
        session++;
        connected = false;
        if (pending != null) pending.Abort();
        pending = null;
        busy = false;
        token.Clear();
        ClearData();
    }
    protected override void StopModule() { Logout(); tray.Dispose(); quick.Dispose(); }
    void ClearQuick()
    {
        while (quick.Items.Count > 0) quick.Items[0].Dispose();
    }
    static string FavoriteKey(string key)
    {
        using (var sha = System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key))).Replace("-", "");
    }
    void RefreshQuick()
    {
        ClearQuick();
        foreach (var pair in targets)
        {
            if (!favorites.Contains(FavoriteKey(pair.Key))) continue;
            var target = pair.Value;
            quick.Items.Add(target.FullPath.Replace("&","&&"), null, delegate {
                if (busy || target.TreeView != tree) return;
                Reveal();
                tree.SelectedNode = target;
                target.EnsureVisible();
                tree.Focus();
            });
        }
        quick.Items.Add("Сценарии", null, delegate { ChooseScenario(); });
    }
    void ToggleFavorite()
    {
        var node = tree.SelectedNode;
        if (node == null || !targets.ContainsKey(node.Name)) return;
        string hash = FavoriteKey(node.Name);
        var next = new HashSet<string>(favorites);
        if (!next.Remove(hash)) next.Add(hash);
        File.WriteAllLines(favoritesPath, next);
        favorites.Clear();
        favorites.UnionWith(next);
        RefreshQuick();
        UpdateButtons();
    }
    void AddTarget(TreeNode node, string kind, Row data)
    {
        node.Tag = data;
        node.Name = kind + "/" + Field(data, "id");
        targets[node.Name] = node;
    }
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
    static bool Done(Row data, string id, string type = Power, string instance = "on", bool group = false)
    {
        if (Field(data, "status") != "ok") return false;
        if (id == null) return true;
        var devices = Rows(data, "devices").ToList();
        return devices.Count > 0 && devices.All(d => (group || Field(d,"id") == id) &&
            Rows(d,"capabilities").Any(c => Field(c,"type") == type && Field(Nested(c,"state"),"instance") == instance &&
            Field(Nested(Nested(c,"state"),"action_result"),"status") == "DONE"));
    }
    sealed class Adjustment
    {
        public string Type, Instance, Name;
        public decimal Min, Max, Step;
        public string[] Choices;
        public override string ToString() { return Name; }
    }
    static decimal Number(Row row, string key, decimal fallback)
    {
        object value;
        if (row == null || !row.TryGetValue(key,out value) || !(value is int || value is decimal || value is double || value is long)) return fallback;
        return Convert.ToDecimal(value);
    }
    static IEnumerable<Adjustment> AvailableSettings(Row row)
    {
        foreach (var cap in Rows(row,"capabilities"))
        {
            string type = Field(cap,"type");
            var spec = Nested(cap,"parameters");
            string instance = Field(spec,"instance");
            if (type == RangeType && (instance == "brightness" || instance == "temperature"))
            {
                var range = Nested(spec,"range");
                bool light = instance == "brightness";
                decimal min = Number(range,"min",light ? 0 : 1), max = Number(range,"max",light ? 100 : 0);
                decimal step = Number(range,"precision",1);
                if (min >= 0 && max <= 100 && max > min && step > 0 && step <= max - min)
                    yield return new Adjustment { Type = type, Instance = instance, Name = light ? "Яркость, %" : "Температура, °C",
                        Min = min, Max = max, Step = step };
            }
            if (type == ModeType && new[] { "thermostat","fan_speed","swing" }.Contains(instance))
            {
                var choices = Rows(spec,"modes").Select(m => Field(m,"value")).Where(x => x.Length > 0 && x.Length <= 40).Distinct().ToArray();
                if (choices.Length > 0) yield return new Adjustment { Type = type, Instance = instance, Choices = choices,
                    Name = instance == "fan_speed" ? "Скорость вентилятора" : instance == "swing" ? "Направление" : "Режим климата" };
            }
            if (type == ColorType)
            {
                if (Field(spec,"color_model") == "rgb")
                    yield return new Adjustment { Type = type, Instance = "rgb", Name = "Цвет освещения" };
                var range = Nested(spec,"temperature_k");
                decimal min = Number(range,"min",0), max = Number(range,"max",0);
                if (min >= 1000 && min < max && max <= 25000)
                    yield return new Adjustment { Type = type, Instance = "temperature_k", Name = "Температура света, К", Min = min, Max = max, Step = 1 };
            }
        }
    }
    void Adjust()
    {
        var node = tree.SelectedNode;
        if (node == null || busy) return;
        Row row = node.Tag as Row;
        var choices = AvailableSettings(row).ToArray();
        if (choices.Length == 0) return;
        confirming = true;
        try
        {
            using (var form = new Form { Text = node.Text, Font = Font, ForeColor = Ink, BackColor = Surface,
                StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
                ClientSize = new Size(420,215), MaximizeBox = false, MinimizeBox = false, ShowInTaskbar = false })
            {
                var option = new ComboBox { Left = 18, Top = 18, Width = 380, DropDownStyle = ComboBoxStyle.DropDownList };
                var modes = new ComboBox { Left = 18, Top = 72, Width = 380, DropDownStyle = ComboBoxStyle.DropDownList };
                var number = new NumericUpDown { Left = 18, Top = 72, Width = 185 };
                var color = ButtonFor("Выбрать цвет…", delegate {});
                color.Location = new Point(18,65);
                var swatch = new Panel { Left = 238, Top = 70, Width = 64, Height = 34, BackColor = Color.White };
                color.Click += delegate {
                    using (var dlg = new ColorDialog { Color = swatch.BackColor, FullOpen = true })
                        if (dlg.ShowDialog(form) == DialogResult.OK) swatch.BackColor = dlg.Color;
                };
                var apply = ButtonFor("Продолжить", delegate { form.DialogResult = DialogResult.OK; });
                var cancel = ButtonFor("Отмена", delegate { form.DialogResult = DialogResult.Cancel; });
                apply.Location = new Point(18,145);
                cancel.Location = new Point(233,145);
                form.CancelButton = cancel;
                form.Controls.AddRange(new Control[] { option, modes, number, color, swatch, apply, cancel });
                option.Items.AddRange(choices);
                option.SelectedIndexChanged += delegate {
                    var setting = (Adjustment)option.SelectedItem;
                    var state = Rows(row,"capabilities").Where(c => Field(c,"type") == setting.Type)
                        .Select(c => Nested(c,"state")).FirstOrDefault(st => Field(st,"instance") == setting.Instance);
                    color.Visible = swatch.Visible = setting.Instance == "rgb";
                    modes.Visible = setting.Choices != null;
                    number.Visible = setting.Step > 0;
                    if (setting.Choices != null)
                    {
                        modes.Items.Clear();
                        modes.Items.AddRange(setting.Choices);
                        modes.SelectedIndex = Math.Max(0,Array.IndexOf(setting.Choices,Field(state,"value")));
                    }
                    else if (setting.Step > 0)
                    {
                        number.Minimum = setting.Min;
                        number.Maximum = setting.Max;
                        number.Increment = setting.Step;
                        number.DecimalPlaces = setting.Step < 1 ? 2 : 0;
                        number.Value = Math.Max(setting.Min,Math.Min(setting.Max,Number(state,"value",setting.Min)));
                    }
                    else swatch.BackColor = Color.FromArgb(unchecked((int)0xff000000) | ((int)Number(state,"value",16777215) & 0xffffff));
                };
                option.SelectedIndex = 0;
                if (form.ShowDialog(this) != DialogResult.OK || node.TreeView != tree) return;
                var selected = (Adjustment)option.SelectedItem;
                object value = selected.Choices != null ? modes.SelectedItem :
                    selected.Instance == "rgb" ? (object)(swatch.BackColor.ToArgb() & 0xffffff) : number.Value;
                if (selected.Step > 0 && (number.Value - selected.Min) % selected.Step != 0)
                    throw new InvalidDataException("Допустимый шаг значения — " + selected.Step);
                string label = selected.Instance == "rgb" ? "#" + ((int)value).ToString("X6") : value.ToString();
                if (MessageBox.Show(this,node.FullPath + "\n" + selected.Name + " → " + label + "?", "Умный дом",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes)
                    Perform(node, selected.Type, selected.Instance, value);
            }
        }
        finally { confirming = false; }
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
        favorite.Visible = valid && targets.ContainsKey(node.Name);
        if (valid) favorite.Text = favorites.Contains(FavoriteKey(node.Name)) ? "Убрать из избранного" : "В избранное";
        adjust.Visible = valid && AvailableSettings(row).Any();
        token.Enabled = connect.Enabled = tree.Enabled = !busy;
    }
    void ShowData(Row data)
    {
        string old = tree.SelectedNode == null ? "" : tree.SelectedNode.Name;
        tree.BeginUpdate();
        try
        {
            tree.Nodes.Clear();
            targets.Clear();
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
            foreach (string kind in new[] { "devices", "groups" })
            foreach (var d in Rows(data, kind))
            {
                TreeNode parent;
                var list = rooms.TryGetValue(Field(d, "room"), out parent) ||
                    houses.TryGetValue(Field(d, "household_id"), out parent) ? parent.Nodes : tree.Nodes;
                var cap = Switch(d);
                var state = State(cap);
                string suffix = cap == null ? "" : state == true ? " · включено" : state == false ? " · выключено" : " · состояние неизвестно";
                var node = list.Add((kind == "groups" ? "Группа · " : "") + Field(d, "name") + suffix);
                AddTarget(node,kind,d);
                foreach (var c in AvailableSettings(d)) node.Nodes.Add(c.Name);
            }
            foreach (var n in houses.Values.Concat(rooms.Values)) n.Expand();
            scenarios = tree.Nodes.Add("Сценарии · " + HotkeyLabel(Keys.H));
            foreach (var sc in Rows(data, "scenarios"))
                AddTarget(scenarios.Nodes.Add(Field(sc, "name") + (Available(sc) ? "" : " · отключён")), "scenarios", sc);
            scenarios.Expand();
            TreeNode restore;
            if (targets.TryGetValue(old,out restore)) tree.SelectedNode = restore;
            RefreshQuick();
            tray.Visible = targets.Count > 0;
            connected = true;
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
        confirming = true;
        try {
        if (MessageBox.Show(this, verb + " «" + node.FullPath + "»?", "Умный дом",
            MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        if (!on.HasValue)
            Send("scenarios/" + Uri.EscapeDataString(id) + "/actions", "", null);
        else Perform(node, Power, "on", on.Value);
        }
        finally { confirming = false; }
    }
    void Perform(TreeNode node, string type, string instance, object value)
    {
        string id = Field(node.Tag as Row,"id");
        if (id == "" || id == "." || id == ".." || node.TreeView != tree) return;
        var actions = new[] { new { type = type, state = new { instance = instance, value = value } } };
        bool group = node.Name.StartsWith("groups/",StringComparison.Ordinal);
        object payload = group ? (object)new { actions = actions } : new { devices = new[] { new { id = id, actions = actions } } };
        Send(group ? "groups/" + Uri.EscapeDataString(id) + "/actions" : "devices/actions",
            new JavaScriptSerializer().Serialize(payload),id,type,instance,group);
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
    async void Send(string endpoint, string body, string id, string type = Power, string instance = "on", bool group = false)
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
                    notice = Done(reply, id, type, instance, group) ? "Команда подтверждена. " : "Команда не подтверждена. ";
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
        var device = serializer.Deserialize<Row>(@"{""capabilities"":[{""type"":""devices.capabilities.range"",""parameters"":{""instance"":""brightness"",""range"":{""min"":1,""max"":100}}},{""type"":""devices.capabilities.mode"",""parameters"":{""instance"":""thermostat"",""modes"":[{""value"":""cool""}]}},{""type"":""devices.capabilities.range"",""parameters"":{""instance"":""unsupported""}}]}");
        var settings = AvailableSettings(device).ToArray();
        if (settings.Length != 2 || settings[0].Min != 1 || settings[1].Choices.Single() != "cool")
            throw new Exception("Unavailable capabilities exposed");
        if (Done(data, "group", Power, "on", true)) throw new Exception("Partial failure ignored");
        Console.WriteLine("Home response tests passed");
    }
#endif
}
