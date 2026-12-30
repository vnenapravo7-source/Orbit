using System;
using System.Windows.Forms;
using System.Drawing;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Text;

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
    readonly string hintPath=Path.Combine(Root,"layout-hints.txt");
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
    readonly string autoPath=Path.Combine(Root,"layout-auto.txt");
    bool autoLayout;
    void LayoutSettings()
    {
        Tab("Раскладка",124);
        ShortcutRow(Keys.L,"Исправить раскладку RU ↔ EN","Выделите текст или поставьте курсор после слова.");
        ShortcutRow(Keys.U,"Отменить автозамену","Сразу после исправления нажмите сочетание. Оно вернёт исходный текст и прежнюю раскладку.");
        var automatic=new MediaCheck("Автоматически исправлять раскладку RU ↔ EN",Line,autoLayout);
        var hints=new MediaCheck("Подсказывать раскладку у курсора",Line,File.Exists(hintPath) && File.ReadAllText(hintPath)=="1");
        automatic.CheckedChanged+=delegate {
            try
            {
                WatchLayout(automatic.Checked);
                Write(autoPath,automatic.Checked?"1":"0");
                autoLayout=automatic.Checked;
                SetHints(hints.Checked);
            }
            catch(Exception e) { WatchLayout(autoLayout); Info(e.Message); }
        };
        hints.CheckedChanged+=delegate {
            try { Write(hintPath,hints.Checked?"1":"0"); SetHints(hints.Checked); }
            catch(Exception e) { Info(e.Message); }
        };
        SetHints(hints.Checked);
        Row(automatic);
        Row(hints);
        Row(Description("Автозамена срабатывает после пробела в поддерживаемых полях Windows, когда исправленное слово распознано уверенно.",46));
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
        var sites=Entry("Домены HTTPS через запятую",332,4096);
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
        var location=Entry("Папка расширения",Line,32767);
        location.ReadOnly=true;
        location.Text=browserFolder;
        location.Width=Line-26;
        Row(new MediaInput(location));
        var openFolder=Choose("Открыть папку",146,delegate {
            if(!File.Exists(Path.Combine(browserFolder,"manifest.json"))) { Info("Сначала подготовьте расширение."); return; }
            Process.Start(browserFolder);
        });
        var copyPath=Choose("Копировать путь",144,delegate {
            Clipboard.SetText(browserFolder);
            Info("Путь к расширению скопирован");
        });
        Row(mode);
        Row(domains);
        Action refresh=null;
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
            refresh();
            if(next.mode==0){Info("Доступ отключён. Закройте открытое окно расширения.");return;}
            Info("На странице chrome://extensions или edge://extensions включите режим разработчика. Загрузите распакованное расширение из этой папки или обновите его.");
            Process.Start(browserFolder);
        },true);
        refresh=delegate{
            domains.Visible=mode.SelectedIndex==2;
            audit.Enabled=forms.Enabled=translate.Enabled=spell.Enabled=draft.Enabled=explain.Enabled=offer.Enabled=mode.SelectedIndex!=0;
            model.Enabled=mode.SelectedIndex!=0 && explain.Checked;
            bool disabling=mode.SelectedIndex==0 && permissions.mode!=0;
            save.Text=disabling ? "Отключить доступ" : "Подготовить расширение";
            save.Enabled=mode.SelectedIndex!=0 || disabling;
        };
        mode.SelectedIndexChanged+=delegate{refresh();};explain.CheckedChanged+=delegate{refresh();};
        Row(save,openFolder,copyPath);
        Row(Description("Выберите доступ и подготовьте расширение. В chrome://extensions или edge://extensions включите режим разработчика и загрузите эту папку как распакованное расширение.",58));
        Row(Description("На открытой странице HTTPS нажмите значок расширения или Alt + Shift + Y.",36));
        Row(audit,forms); Row(translate,spell); Row(draft,explain); Row(offer); Row(model);
        Row(Description("Перевод и пересказ могут потребовать загрузки моделей браузера по запросу. sTools не получает пароли и банковские данные.",45));
        refresh();
    }
    protected override void StartModule()
    {
        Text="sTools · Помощник";
        Size=new Size(678,532);MinimumSize=new Size(675,420);
        status.Dock=DockStyle.Bottom;status.ForeColor=MediaStyle.Accent;
        Controls.Add(surface);Controls.Add(status);Controls.Add(strip);
        Hotkey(Keys.L,()=>Command(Keys.L));
        Hotkey(Keys.U,UndoLayout);
        RegisterTranslation();
        autoLayout=File.Exists(autoPath) && File.ReadAllText(autoPath)=="1";
        string layoutError=null;
        if(autoLayout)
        {
            try { WatchLayout(true); }
            catch(Exception e) { autoLayout=false; layoutError=e.Message; }
        }
        LayoutSettings(); TranslationSettings(); Browser(); Switch(0);
        if(layoutError!=null) Info(layoutError);

    }
    protected override void Open(){Reveal();}
}
