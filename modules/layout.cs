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
    readonly JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = 32768 };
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
    void MountLayout(Control host, bool monitorInput=true)
    {
        status.Dock=DockStyle.Bottom;status.ForeColor=MediaStyle.Accent;
        host.Controls.Add(surface);host.Controls.Add(status);
        if(host==this)host.Controls.Add(strip);
        if(monitorInput && Environment.OSVersion.Platform==PlatformID.Win32NT)
        {
            Hotkey(Keys.L,()=>Command(Keys.L));
            Hotkey(Keys.U,UndoLayout);
            RegisterTranslation();
        }
        autoLayout=File.Exists(autoPath) && File.ReadAllText(autoPath)=="1";
        string layoutError=null;
        if(autoLayout && monitorInput && Environment.OSVersion.Platform==PlatformID.Win32NT)
        {
            try { WatchLayout(true); }
            catch(Exception e) { autoLayout=false; layoutError=e.Message; }
        }
        LayoutSettings(); TranslationSettings(); Switch(0);
        if(layoutError!=null) Info(layoutError);

    }
#if !VOICE
    protected override void StartModule()
    {
        Text="sTools · Раскладка и перевод";
        Size=new Size(678,460);MinimumSize=new Size(675,408);
        MountLayout(this);
    }
    protected override void Open(){Reveal();}
#endif
}
