using System;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Drawing;
using System.Windows.Automation;
using System.Web.Script.Serialization;
using System.IO;
using System.Linq;
using System.Diagnostics;
class Tool : Orbit
{
    [DllImport("user32.dll")]
    static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")]
    static extern IntPtr GetClipboardOwner();
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    static uint Pid(IntPtr h)
    {
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        return pid;
    }
    sealed class Policy
    {
        public int mode { get; set; }
        public string[] sites { get; set; }
        public bool translate { get; set; }
        public bool forms { get; set; }
        public bool spelling { get; set; }
        public bool draft { get; set; }
    }
    readonly string browserFolder = Path.Combine(Root, "Browser");
    readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = 32768 };
    static string[] Sites(string input)
    {
        var result = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string item in input.Split(new[] { ' ', '\r', '\n', '\t', ',', ';' },StringSplitOptions.RemoveEmptyEntries))
        {
            Uri url;
            string address = item.Contains("://") ? item : "https://" + item;
            if (!Uri.TryCreate(address, UriKind.Absolute, out url) || url.Scheme != "https" ||
                url.HostNameType != UriHostNameType.Dns || url.UserInfo.Length != 0 || url.AbsolutePath != "/" ||
                url.Query.Length != 0 || url.Fragment.Length != 0 || url.Host.Contains("*"))
                throw new FormatException("Укажите домен HTTPS без пути и звёздочек, например example.org");
            result.Add("https://" + url.IdnHost.ToLowerInvariant() + (url.IsDefaultPort ? "" : ":" + url.Port));
        }
        if (result.Count > 64) throw new FormatException("Не более 64 сайтов");
        return result.ToArray();
    }
    static void WriteResource(string folder, string name)
    {
        using (var stream = typeof(Tool).Assembly.GetManifestResourceStream("sTools." + name))
        {
            if (stream == null) throw new IOException("В сборке отсутствует файл расширения " + name);
            using (var target = File.Open(Path.Combine(folder,name), FileMode.Create, FileAccess.Write)) stream.CopyTo(target);
        }
    }
    Control BrowserSettings()
    {
        string path = Path.Combine(browserFolder, "policy.json");
        var policy = new Policy();
        if (File.Exists(path))
        {
            try { policy = serializer.Deserialize<Policy>(File.ReadAllText(path)) ?? policy; }
            catch (Exception ex) { Warn("Не удалось прочитать параметры расширения. " + ex.Message); }
        }
        var box = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0,4,0,10) };
        var mode = new ComboBox { Width = 185, DropDownStyle = ComboBoxStyle.DropDownList };
        mode.Items.AddRange(new[] { "Выключено", "По запросу", "Выбранные сайты" });
        mode.SelectedIndex = policy.mode >= 0 && policy.mode < 3 ? policy.mode : 0;
        var sites = new TextBox { Width = 320, MaxLength = 4096, Text = String.Join(", ",policy.sites ?? new string[0]),
            AccessibleName = "Домены HTTPS через запятую" };
        var translate = new CheckBox { Text = "Перевод RU ↔ EN", AutoSize = true, Checked = policy.translate };
        var forms = new CheckBox { Text = "Проверка полей", AutoSize = true, Checked = policy.forms };
        var spelling = new CheckBox { Text = "Орфография", AutoSize = true, Checked = policy.spelling };
        var draft = new CheckBox { Text = "Ручной черновик", AutoSize = true, Checked = policy.draft };
        var note = new Label { AutoSize = true, Margin = new Padding(4,8,4,8),
            Text = "Расширение Chrome / Edge · работает по кнопке. Указывайте домены через запятую." };
        var apply = ButtonFor("Применить",delegate {
            var next = new Policy { mode = mode.SelectedIndex, sites = mode.SelectedIndex == 2 ? Sites(sites.Text) : new string[0],
                translate = translate.Checked, forms = forms.Checked, spelling = spelling.Checked, draft = draft.Checked };
            if (next.mode == 2 && next.sites.Length == 0) throw new FormatException("Добавьте хотя бы один домен HTTPS.");
            if (next.mode == 0 && !File.Exists(path)) { Warn("Расширение выключено."); return; }
            Directory.CreateDirectory(browserFolder);
            if (next.mode != 0)
                foreach (string name in new[] { "manifest.json", "popup.js", "popup.css", "popup.html" })
                    WriteResource(browserFolder, name);
            File.WriteAllText(path, serializer.Serialize(next), new System.Text.UTF8Encoding(false));
            if (next.mode == 0)
            {
                Warn("Доступ выключен в файлах sTools. Перезагрузите расширение или отключите его на странице расширений браузера.");
                return;
            }
            Process.Start(browserFolder);
            Warn("Откройте chrome://extensions или edge://extensions. Включите режим разработчика и загрузите распакованное расширение из папки " +
                 browserFolder + ". Если оно уже установлено, нажмите «Обновить» на карточке расширения.");
        });
        Action refresh = delegate {
            sites.Visible = mode.SelectedIndex == 2;
            translate.Enabled = forms.Enabled = spelling.Enabled = draft.Enabled = mode.SelectedIndex > 0;
            apply.Text = mode.SelectedIndex == 0 ? "Отключить" : "Подготовить расширение";
        };
        mode.SelectedIndexChanged += delegate { refresh(); };
        box.Controls.AddRange(new Control[]{note,mode,sites,translate,forms,spelling,draft,apply});
        box.SetFlowBreak(note,true);
        box.SetFlowBreak(sites,true);
        refresh();
        return box;
    }
    static string Expand(string template,string text,DateTime now)
    {
        return template.Replace("{дата}",now.ToString("dd.MM.yyyy"))
                       .Replace("{время}",now.ToString("HH:mm")).Replace("{текст}",text);
    }
    static string ReplaceLiteral(string source,string key,string replacement)
    {
        if (String.IsNullOrEmpty(key)) throw new FormatException("Введите сокращение для замены.");
        var result = new System.Text.StringBuilder();
        int at = 0, match;
        while ((match=source.IndexOf(key,at,StringComparison.Ordinal))>=0)
        {
            if (result.Length+match-at+replacement.Length>32000) throw new FormatException("Результат больше 32 000 символов.");
            result.Append(source,at,match-at).Append(replacement);
            at=match+key.Length;
        }
        if (result.Length+source.Length-at>32000) throw new FormatException("Результат больше 32 000 символов.");
        return result.Append(source,at,source.Length-at).ToString();
    }
    Control Templates(TextBox input)
    {
        string path=Path.Combine(Root,"text-templates.json");
        var entries=new System.Collections.Generic.Dictionary<string,string>();
        var json=new JavaScriptSerializer { MaxJsonLength=1024*1024 };
        if (File.Exists(path))
        {
            try
            {
                if (new FileInfo(path).Length>1024*1024) throw new IOException("Размер больше 1 МиБ.");
                var data=json.Deserialize<System.Collections.Generic.Dictionary<string,string>>(File.ReadAllText(path));
                if (data==null || data.Count>100 || data.Any(item=>item.Key.Length>64 || item.Value==null || item.Value.Length>4000))
                    throw new FormatException("Неверный формат шаблонов.");
                entries=data;
            }
            catch(Exception e)
            {
                return new Label { Dock=DockStyle.Top,AutoSize=true,Text="Не удалось загрузить шаблоны. "+e.Message };
            }
        }
        else entries.Add(";ответ","Добрый день!\r\n\r\n{текст}\r\n\r\n{дата}");
        var panel=new FlowLayoutPanel { Dock=DockStyle.Top, AutoSize=true };
        var abbreviation=new ComboBox { Width=180,MaxLength=64,AccessibleName="Сокращение" };
        var template=new TextBox { Multiline=true, Width=390,Height=70, MaxLength=4000,
            ScrollBars=ScrollBars.Vertical,AccessibleName="Шаблон" };
        Action reload=delegate {
            abbreviation.Items.Clear();
            abbreviation.Items.AddRange(entries.Keys.OrderBy(x=>x).ToArray());
        };
        abbreviation.SelectedIndexChanged+=delegate {
            string body;
            if (entries.TryGetValue(abbreviation.Text,out body)) template.Text=body;
        };
        reload();
        if (entries.Count>0) abbreviation.SelectedIndex=0;
        Action<bool> persist=remove=>{
            string key=abbreviation.Text.Trim();
            if (key.Length==0 || key.Length>64) throw new FormatException("Введите сокращение до 64 символов.");
            var next=new System.Collections.Generic.Dictionary<string,string>(entries);
            if (remove)
            {
                if (!next.Remove(key)) throw new FormatException("Выберите сохранённый шаблон.");
                if (MessageBox.Show(this,"Удалить шаблон "+key+"?",Text,MessageBoxButtons.YesNo)!=DialogResult.Yes) return;
            }
            else
            {
                if (template.TextLength==0) throw new FormatException("Введите текст шаблона.");
                next[key]=template.Text;
                if (next.Count>100) throw new FormatException("Можно сохранить до 100 шаблонов.");
            }
            Directory.CreateDirectory(Root);
            string temp=path+"."+Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp,json.Serialize(next));
                if (new FileInfo(temp).Length>1024*1024) throw new IOException("Шаблоны занимают больше 1 МиБ.");
                if (File.Exists(path)) File.Replace(temp,path,null); else File.Move(temp,path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
            entries=next;
            reload();
            if (remove) { abbreviation.Text=""; template.Clear(); }
            else abbreviation.SelectedItem=key;
        };
        panel.Controls.Add(new Label { AutoSize=true, Text="Сокращение и шаблон    ·    {текст} — выделение, {дата}, {время}    ·    Сохраняются только шаблоны" });
        panel.SetFlowBreak(panel.Controls[0],true);
        panel.Controls.Add(abbreviation);
        panel.Controls.Add(template);
        panel.SetFlowBreak(template,true);
        panel.Controls.Add(ButtonFor("Вставить",delegate {
            string value=Expand(template.Text,input.SelectedText,DateTime.Now);
            if (input.TextLength-input.SelectionLength+value.Length>32000) throw new FormatException("Результат больше 32 000 символов.");
            input.SelectedText=value;
            input.Focus();
        }));
        panel.Controls.Add(ButtonFor("Заменить все",delegate {
            input.Text=ReplaceLiteral(input.Text,abbreviation.Text.Trim(),Expand(template.Text,input.SelectedText,DateTime.Now));
            input.Focus();
        }));
        panel.Controls.Add(ButtonFor("Сохранить",()=>persist(false)));
        panel.Controls.Add(ButtonFor("Удалить",()=>persist(true)));
        return panel;
    }
    protected override void StartModule()
    {
        Hotkey(Keys.L, Fix);
        Text = "Раскладка выделения   " + HotkeyLabel(Keys.L);
        Padding = new Padding(12);
        Size = new Size(850, 560);
        MinimumSize = new Size(640, 450);
        var input = new TextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical,
                                  ForeColor = Ink, BackColor = Surface, MaxLength = 32000 };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Bottom };
        actions.Controls.Add(ButtonFor("RU ↔ EN", () => input.Text = Swap(input.Text)));
        actions.Controls.Add(ButtonFor("АБВ", () => input.Text = input.Text.ToUpperInvariant()));
        actions.Controls.Add(ButtonFor("абв", () => input.Text = input.Text.ToLowerInvariant()));
        actions.Controls.Add(ButtonFor("Копировать", delegate {
            if (input.TextLength > 0) Clipboard.SetText(input.Text);
        }));
        actions.Controls.Add(ButtonFor("Пробелы", delegate {
            input.Text = System.Text.RegularExpressions.Regex.Replace(input.Text, @"[ \t]+", " ").Trim();
        }));
        var browser = BrowserSettings();
        var templates = Templates(input);
        templates.Visible = browser.Visible = false;
        actions.Controls.Add(ButtonFor("Шаблоны", delegate { browser.Visible=false; templates.Visible=!templates.Visible; }));
        actions.Controls.Add(ButtonFor("Браузер", delegate { templates.Visible=false; browser.Visible = !browser.Visible; }));
        Controls.Add(input);
        Controls.Add(templates);
        Controls.Add(browser);
        Controls.Add(actions);
        VisibleChanged += delegate { if (!Visible) input.Clear(); };
    }
    protected override void Open()
    {
        Reveal();
    }
    static string Swap(string s)
    {
        string en = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`", ru = "йцукенгшщзхъфывапролджэячсмитьбюё";
        string enShift = "QWERTYUIOP{}ASDFGHJKL:\"ZXCVBNM<>~";
        string ruShift = ru.ToUpperInvariant();
        bool russian = System.Text.RegularExpressions.Regex.IsMatch(s, "[а-яА-ЯёЁ]");
        string from = russian ? ru : en, to = russian ? en : ru;
        string upperFrom = russian ? ruShift : enShift, upperTo = russian ? enShift : ruShift;
        char[] chars = s.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            int shifted = upperFrom.IndexOf(chars[i]);
            if (shifted >= 0)
            {
                chars[i] = upperTo[shifted];
                continue;
            }
            int j = from.IndexOf(chars[i]);
            if (j >= 0)
                chars[i] = to[j];
        }
        return new string(chars);
    }
    static bool SameFocus(AutomationElement original)
    {
        var current = AutomationElement.FocusedElement;
        return current != null && !current.Current.IsPassword && Automation.Compare(original, current);
    }
    bool running, stopping;
    IDataObject saved;
    uint restoreAt;
    bool pending;
    void RestoreClipboard()
    {
        if (!pending) return;
        pending = false;
        var previous = saved;
        saved = null;
        if (restoreAt != GetClipboardSequenceNumber()) return;
        if (previous != null) Clipboard.SetDataObject(previous, true, 3, 25);
        else Clipboard.Clear();
    }
    protected override void StopModule()
    {
        stopping = true;
        try { RestoreClipboard(); }
        catch (ExternalException e) { System.Diagnostics.Trace.TraceError(e.Message); }
    }
    async void Fix()
    {
        if (running)
            return;
        running = true;
        try
        {
            IntPtr h = GetForegroundWindow();
            uint pid = Pid(h);
            for (int i = 0; i < 60 && !HotkeyReleased(Keys.L); i++)
                await Task.Delay(10);
            if (stopping || GetForegroundWindow() != h || !HotkeyReleased(Keys.L))
                return;
            var focused = System.Windows.Automation.AutomationElement.FocusedElement;
            if (focused == null || focused.Current.IsPassword)
                return;
            var old = Clipboard.GetDataObject();
            uint seq = GetClipboardSequenceNumber();
            SendKeys.SendWait("^c");
            for (int i = 0; i < 40 && seq == GetClipboardSequenceNumber(); i++)
                await Task.Delay(10);
            uint ours = GetClipboardSequenceNumber();
            if (seq == ours || pid == 0 || Pid(GetClipboardOwner()) != pid)
                return;
            saved = old;
            restoreAt = ours;
            pending = true;
            try
            {
                if (stopping || !Clipboard.ContainsText()) return;
                string text = Clipboard.GetText();
                if (text.Length == 0 || text.Length > 32000 || h != GetForegroundWindow() ||
                    ours != GetClipboardSequenceNumber())
                    return;
                if (!SameFocus(focused)) return;
                Clipboard.SetText(Swap(text));
                restoreAt = ours = GetClipboardSequenceNumber();
                if (h == GetForegroundWindow() && SameFocus(focused) && ours == GetClipboardSequenceNumber())
                    SendKeys.SendWait("^v");
                await Task.Delay(180);
            }
            finally
            {
                RestoreClipboard();
            }
        }
        catch (Exception error) { if (!stopping) Warn(error.Message); }
        finally
        {
            running = false;
        }
    }
}
