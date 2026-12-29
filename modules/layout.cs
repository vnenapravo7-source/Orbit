using System;
using System.Windows.Forms;
using System.Drawing;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;

partial class Tool : Orbit
{
    sealed class Policy
    {
        public int mode { get; set; }
        public string[] sites { get; set; }
        public bool translate { get; set; }
        public bool forms { get; set; }
        public bool spelling { get; set; }
        public bool audit { get; set; }
        public bool model { get; set; }
        public bool explain { get; set; }
        public bool draft { get; set; }
        public bool offer { get; set; }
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
    readonly string templatePath=Path.Combine(Root,"text-templates.json");
    readonly string hintPath=Path.Combine(Root,"layout-hints.txt");
    readonly JavaScriptSerializer json=new JavaScriptSerializer {MaxJsonLength=1024*1024};
    Dictionary<string,string> entries=new Dictionary<string,string>();
    readonly Label status=MediaStyle.Label("",620,42);
    readonly List<MediaPage> pages=new List<MediaPage>();
    readonly List<MediaButton> tabs=new List<MediaButton>();
    readonly Panel surface=new Panel {Dock=DockStyle.Fill};
    readonly FlowLayoutPanel strip=MediaStyle.Row();
    MediaPage page;
    const int Line=616;
    void Info(string text) {MediaStyle.Status(status,text);}
    void Switch(int index)
    {
        for(int i=0;i<pages.Count;i++) {tabs[i].Highlighted=i==index;pages[i].Visible=i==index;}
        pages[index].BringToFront();
        pages[index].ShowStart(); Info("");
    }
    void Tab(string name,int width)
    {
        int i=pages.Count;
        var tab=new MediaButton(name,width,()=>Switch(i));
        tabs.Add(tab); strip.Controls.Add(tab);
        page=new MediaPage {Visible=false};
        pages.Add(page); surface.Controls.Add(page);
    }
    void Row(params Control[] controls)
    {
        page.Body.Controls.AddRange(controls);
        page.Body.SetFlowBreak(controls.Last(),true);
    }
    static Label Title(string text)
    {
        var label=MediaStyle.Label(text,Line,36);
        label.ForeColor=MediaStyle.Text;
        label.Font=new Font("Segoe UI",11.5f,FontStyle.Bold);
        return label;
    }
    static Label Description(string text,int height=40)
    {
        return MediaStyle.Label(text,Line,height);
    }
    static TextBox Entry(string name,int width,int limit)
    {
        return new TextBox{AccessibleName=name,Width=width,MaxLength=limit};
    }
    MediaButton Choose(string title,int width,Action run,bool primary=false)
    {
        return new MediaButton(title,width,delegate {
            try {run();}
            catch(Exception e) {Info(e.Message);}
        },primary);
    }
    static void Write(string path,string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(temp,content,new UTF8Encoding(false));
            if(new FileInfo(temp).Length>1024*1024) throw new IOException("Файл больше 1 МиБ.");
            if(File.Exists(path))File.Replace(temp,path,null);else File.Move(temp,path);
        }
        finally {if(File.Exists(temp))File.Delete(temp);}
    }
    const string EnableShortcut="Назначьте сочетание клавиш в настройках sTools.";
    void ShortcutRow(Keys key,string title,string hint)
    {
        string label=CompactHotkey(key);
        int width=label.Length>16 ? 240 : 178;
        Row(Choose(label,width,()=>Info(EffectiveKey(key)==Keys.None ? EnableShortcut : hint)),
            MediaStyle.Label(title,602-width));
    }
    void Overview()
    {
        Tab("Действия",116);
        Row(Title("Работает в фоне"));
        Row(Description("Поставьте курсор после слова или выделите фразу в редакторе. Закрытие этого окна оставляет команды доступными.",48));
        ShortcutRow(Keys.L,"Исправить раскладку RU ↔ EN","Выделите ghbdtn и нажмите "+CompactHotkey(Keys.L)+", чтобы получить «привет».");
        ShortcutRow(Keys.R,"Открыть меню рядом с текстом","Если текст не выделен, шаблон вставится в позицию курсора.");
        Row(Description("В меню доступны регистр, пробелы, пояснения и шаблоны. Если выделить приглашение с датой и временем, можно добавить напоминание.",51));
        var hints=new MediaCheck("Подсказывать раскладку у курсора",460,File.Exists(hintPath) && File.ReadAllText(hintPath)=="1");
        SetHints(hints.Checked);
        hints.CheckedChanged+=delegate {
            try {Write(hintPath,hints.Checked?"1":"0"); SetHints(hints.Checked);}
            catch(Exception e){Info(e.Message);}
        };
        Row(hints);
        Row(Description("В обычных полях Windows нажмите подсказку или горячую клавишу, даже сразу после пробела. История ввода не ведётся.",45));
        Row(Choose("Шаблоны",142,()=>Switch(1)),Choose("Доступ к сайтам",176,()=>Switch(2)),Choose("Помощь в Windows",185,()=>Switch(3)));
    }
    void Templates()
    {
        Tab("Шаблоны",122);
        Row(Title("Быстрые ответы"));
        if(File.Exists(templatePath))
        {
            try
            {
                if(new FileInfo(templatePath).Length>1024*1024) throw new IOException("Размер больше 1 МиБ.");
                var data=json.Deserialize<Dictionary<string,string>>(File.ReadAllText(templatePath));
                if(data==null || data.Count>100 || data.Any(item=>String.IsNullOrWhiteSpace(item.Key) ||
                    item.Key.Length>64 || item.Value==null || item.Value.Length>4000))
                    throw new FormatException("Неверный формат шаблонов.");
                entries=data;
            }
            catch(Exception e){Row(Description("Не удалось загрузить шаблоны. "+e.Message));return;}
        }
        else entries.Add(";ответ","Добрый день!\r\n\r\n{текст}\r\n\r\n{дата}");
        var list=new MediaChoice("Выберите шаблон",246);
        var key=Entry("Сокращение",180,64);
        var body=new TextBox{AccessibleName="Текст шаблона",Multiline=true,MaxLength=4000,
            Width=Line-24,Height=118,ScrollBars=ScrollBars.None,Dock=DockStyle.Fill,AcceptsReturn=true};
        var frame=new Panel{Padding=new Padding(12),Width=Line,Height=133,BackColor=MediaStyle.Surface};
        frame.Controls.Add(body);
        frame.Paint+=(s,e)=>{e.Graphics.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            MediaStyle.Pill(e.Graphics,new Rectangle(1,1,frame.Width-3,frame.Height-3),14,body.BackColor,body.Focused?MediaStyle.Accent:MediaStyle.Edge);};
        body.GotFocus+=delegate{frame.Invalidate();};body.LostFocus+=delegate{frame.Invalidate();};
        list.SelectedIndexChanged+=delegate {
            var name=list.SelectedItem as string;
            key.Text=name??""; body.Text=name==null?"":entries[name];
        };
        Action<string> refresh=name=>{
            var keys=entries.Keys.OrderBy(x=>x).ToArray();
            list.Set(keys,Math.Max(0,Array.IndexOf(keys,name)));
        };
        refresh(null);
        Row(list,Choose("Новый",110,delegate{key.Clear();body.Clear();key.Focus();}),
            MediaStyle.Label("Сокращение",105),new MediaInput(key){Width=126});
        Row(Description(EffectiveKey(Keys.R)==Keys.None ? "Для вставки шаблонов назначьте клавиши меню в настройках sTools." : "Вставляйте из меню "+CompactHotkey(Keys.R)+" или напечатайте сокращение и выберите «Раскрыть сокращение».",45));
        Row(frame);
        Row(Description("{текст}   выделение       {дата}   сегодня       {время}   текущее время",33));
        string removeKey=null;
        Action<bool> persist=remove=>{
            string name=key.Text.Trim();
            if(name.Length==0 || name.Length>64) throw new FormatException("Введите сокращение до 64 символов.");
            var next=new Dictionary<string,string>(entries);
            if(remove)
            {
                if(!next.Remove(name)) throw new FormatException("Выберите сохранённый шаблон.");
                if(removeKey!=name){removeKey=name;Info("Чтобы удалить шаблон «"+name+"», нажмите «Удалить» ещё раз.");return;}
            }
            else
            {
                if(body.TextLength==0) throw new FormatException("Введите текст шаблона.");
                next[name]=body.Text;
                if(next.Count>100) throw new FormatException("Можно сохранить до 100 шаблонов.");
            }
            Write(templatePath,json.Serialize(next));
            removeKey=null; entries=next; refresh(name);
            if(entries.Count==0) {key.Clear();body.Clear();}
            Info(remove?"Шаблон удалён.":EffectiveKey(Keys.R)==Keys.None ? "Шаблон сохранён. "+EnableShortcut : "Шаблон доступен по "+CompactHotkey(Keys.R)+".");
        };
        body.TextChanged+=delegate{removeKey=null;};
        key.TextChanged+=delegate{removeKey=null;};
        Row(Choose("Сохранить",152,()=>persist(false),true),
            Choose("Пример",117,()=>Info(Expand(body.Text,"Ваше выделение",DateTime.Now).Replace("\r\n"," ").Trim())),
            Choose("Удалить",121,()=>persist(true)));
    }
    string PolicyFile {get{return Path.Combine(browserFolder,"policy.json");}}
    Policy permissions=new Policy();
    void Browser()
    {
        Tab("Браузер",108);
        if(File.Exists(PolicyFile))
        {
            try {permissions=serializer.Deserialize<Policy>(File.ReadAllText(PolicyFile))??permissions;}
            catch(Exception e){Row(Description("Прежние параметры не прочитаны. "+e.Message));}
        }
        var mode=new MediaChoice("Доступ к страницам",225,"Выключено","По запросу","Выбранные сайты");
        mode.SelectedIndex=permissions.mode>=0 && permissions.mode<3?permissions.mode:0;
        var sites=Entry("Домены HTTPS через запятую",344,4096);
        sites.Text=String.Join(", ",permissions.sites??new string[0]);
        var domains=new MediaInput(sites);
        var audit=new MediaCheck("Предупреждения о подписках",300,permissions.audit);
        var forms=new MediaCheck("Проверка и заполнение форм",300,permissions.forms);
        var translate=new MediaCheck("Перевод чата и ответа",300,permissions.translate);
        var spell=new MediaCheck("Проверка орфографии",300,permissions.spelling);
        var draft=new MediaCheck("Черновики до закрытия браузера",300,permissions.draft);
        var explain=new MediaCheck("Просьбы, тон и отзывы",300,permissions.explain);
        var offer=new MediaCheck("Подхватывать выделение при открытии расширения",Line,permissions.offer);
        var model=new MediaCheck("Использовать модель браузера для краткого пересказа отзывов",Line,permissions.model);
        Row(Title("Расширение для Chrome и Edge"));
        Row(mode,domains);
        Row(Description("Работает по нажатию на значок или Alt + Shift + Y на странице HTTPS. В режиме выбранных сайтов введите домены через запятую.",46));
        Row(audit,forms); Row(translate,spell); Row(draft,explain); Row(offer); Row(model);
        Row(Description("Перевод и пересказ могут потребовать загрузки моделей браузера по запросу. sTools не получает пароли и банковские данные.",45));
        var save=Choose("Подготовить расширение",237,delegate {
            var next=new Policy {mode=mode.SelectedIndex,sites=mode.SelectedIndex==2?Sites(sites.Text):new string[0],
                audit=audit.Checked,forms=forms.Checked,translate=translate.Checked,spelling=spell.Checked,
                draft=draft.Checked,explain=explain.Checked,offer=offer.Checked,model=explain.Checked&&model.Checked};
            if(next.mode==2 && next.sites.Length==0) throw new FormatException("Введите хотя бы один домен HTTPS.");
            if(next.mode!=0)
            {
                Directory.CreateDirectory(browserFolder);
                foreach(var name in new[]{"manifest.json","page.js","language.js","popup.js","popup.html","popup.css"})
                    WriteResource(browserFolder,name);
            }
            Write(PolicyFile,serializer.Serialize(next));permissions=next;
            if(next.mode==0){Info("Доступ отключён. Закройте открытое окно расширения.");return;}
            Info("На странице chrome://extensions или edge://extensions включите режим разработчика. Загрузите распакованное расширение из этой папки или обновите его.");
            Process.Start(browserFolder);
        },true);
        Action refresh=delegate{
            domains.Visible=mode.SelectedIndex==2;
            audit.Enabled=forms.Enabled=translate.Enabled=spell.Enabled=draft.Enabled=explain.Enabled=offer.Enabled=mode.SelectedIndex!=0;
            model.Enabled=mode.SelectedIndex!=0 && explain.Checked;
            save.Text=mode.SelectedIndex==0?"Отключить доступ":"Подготовить расширение";
        };
        mode.SelectedIndexChanged+=delegate{refresh();};explain.CheckedChanged+=delegate{refresh();};
        Row(save,Choose("Как установить",168,()=>Info("На странице chrome://extensions или edge://extensions включите режим разработчика и загрузите папку расширения sTools.")));
        refresh();
    }
    protected override void StartModule()
    {
        Text="sTools · Помощник";
        Size=new Size(678,532);MinimumSize=new Size(675,420);
        status.Dock=DockStyle.Bottom;status.ForeColor=MediaStyle.Accent;
        Controls.Add(surface);Controls.Add(status);Controls.Add(strip);
        Hotkey(Keys.L,()=>Command(Keys.L));
        Hotkey(Keys.R,()=>Command(Keys.R));
        Overview();Templates();Browser();Tools();Meetings();Switch(0);
    }
    protected override void Open(){Reveal();}
}
