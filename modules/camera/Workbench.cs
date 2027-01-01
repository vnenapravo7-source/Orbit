using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Drawing;
using System.Windows.Forms;
using System.Web.Script.Serialization;

// A single scrolling inspector. Navigation only moves its viewport. Inputs,
// live preview and camera hardware are never reparented on navigation.
sealed class CameraGroup : Panel
{
    internal readonly FlowLayoutPanel Body=new FlowLayoutPanel{Dock=DockStyle.Fill,Padding=Padding.Empty};
    readonly Button caption;
    readonly bool pinned;
    bool expanded;
    internal bool Expanded {get{return expanded;}}
    internal event Action<bool> ExpansionChanged;
    bool arranging;
    internal void RefreshColors()
    {
        BackColor=MintTheme.Enabled?MintTheme.Card:Color.Empty;
        Body.BackColor=MintTheme.Enabled?MintTheme.Well:Color.Empty;
        caption.ForeColor=MediaStyle.Text;
        caption.FlatAppearance.MouseOverBackColor=MintTheme.Enabled?MintTheme.Hover:MediaStyle.Field;
        caption.FlatAppearance.MouseDownBackColor=MediaStyle.Edge;
    }
    internal CameraGroup(string text,string summary,int width,bool pinned=false)
    {
        this.pinned=pinned;
        Margin=new Padding(1,0,1,3);
        Width=width;
        caption=new Button{Dock=DockStyle.Top,Height=pinned?34:55,ForeColor=MediaStyle.Text,
            Padding=new Padding(5,0,29,0),TextAlign=ContentAlignment.MiddleLeft,UseMnemonic=false,
            Cursor=pinned?Cursors.Default:Cursors.Hand,TabStop=!pinned,FlatStyle=FlatStyle.Flat,AccessibleName=text,
            AccessibleDescription=pinned?summary:"Свернуто. "+summary,AccessibleRole=pinned?AccessibleRole.StaticText:AccessibleRole.PushButton};
        AccessibleName=text;
        AccessibleDescription=summary;
        caption.FlatAppearance.BorderSize=0;
        RefreshColors();
        caption.Paint+=delegate(object sender,PaintEventArgs e){
            var g=e.Graphics;
            using(var pen=new Pen(MediaStyle.Edge))g.DrawLine(pen,4,0,caption.Width-10,0);
            int height=caption.Height,left=Math.Max(4,height/10);
            int w=caption.Width-height*2/3-left;
            Color title=SystemInformation.HighContrast?SystemColors.ControlText:
                MintTheme.Enabled && expanded?MediaStyle.Accent:MediaStyle.Text;
            Color hint=SystemInformation.HighContrast?SystemColors.ControlText:MediaStyle.Sub;
            int gap=Math.Max(5,height/9);
            int top=Math.Max(2,(height-caption.Font.Height-Font.Height-gap)/2);
            var titleBounds=expanded?new Rectangle(left,0,w,height):
                new Rectangle(left,top,w,caption.Font.Height);
            MediaStyle.Draw(g,text,caption.Font,titleBounds,title);
            if(pinned)return;
            if(!expanded)
                MediaStyle.Draw(g,summary,Font,new Rectangle(left,titleBounds.Bottom+gap,w,Font.Height),hint);
            float x=caption.Width-height*.36f,y=height*.52f,r=height*.09f;
            float sign=expanded?-1:1;
            var old=g.SmoothingMode;
            g.SmoothingMode=System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using(var pen=new Pen(expanded?MediaStyle.Accent:MediaStyle.Sub,Math.Max(1.5f,r*.35f)))
                g.DrawLines(pen,new[]{new PointF(x-r,y-sign*r*.5f),new PointF(x,y+sign*r*.5f),new PointF(x+r,y-sign*r*.5f)});
            g.SmoothingMode=old;
        };
        Body.Visible=false;
        Height=caption.Height+3;
        caption.Click+=delegate{SetExpanded(!expanded);};
        caption.KeyDown+=delegate(object sender,KeyEventArgs e){
            if(e.KeyCode!=Keys.Left && e.KeyCode!=Keys.Right)return;
            SetExpanded(e.KeyCode==Keys.Right);e.SuppressKeyPress=true;
        };
        Controls.Add(Body);Controls.Add(caption);
        Body.ControlAdded+=(s,e)=>{e.Control.VisibleChanged+=delegate{Measure();};};
        Body.Layout+=delegate{Measure();};
        SizeChanged+=delegate{Measure();};
        VisibleChanged+=delegate{Measure();};
        FontChanged+=delegate{
            if(Disposing || IsDisposed)return;
            var old=emphasis;
            float size=Font.SizeInPoints*1.12f;
            if(old!=null && Math.Abs(old.SizeInPoints-size)<.01f && old.Name==Font.Name)return;
            emphasis=new Font(Font.FontFamily,size,FontStyle.Bold,GraphicsUnit.Point);
            caption.Font=emphasis;
            if(old!=null && !ReferenceEquals(caption.Font,old))old.Dispose();
        };
        if(pinned)SetExpanded(true);
    }
    Font emphasis;
    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if(disposing && emphasis!=null){emphasis.Dispose();emphasis=null;}
    }
    internal void SetExpanded(bool value)
    {
        if(expanded==value || pinned && !value)return;
        expanded=value;
        if(!value && Body.ContainsFocus)caption.Focus();
        Body.Visible=value;
        caption.AccessibleDescription=(value?"Развёрнуто. ":"Свернуто. ")+AccessibleDescription;
        caption.Invalidate();
        Measure();
        if(ExpansionChanged!=null)ExpansionChanged(value);
    }
    internal void Measure()
    {
        if(arranging || !Visible || Body.Width<24 || Disposing || IsDisposed)return;
        arranging=true;
        try
        {
            int height=caption.Height+(expanded?Body.GetPreferredSize(new Size(Body.Width,0)).Height:0)+3;
            if(Height!=height)Height=height;
        }
        finally{arranging=false;}
    }
}

partial class Tool
{
    readonly MediaPage rail=new MediaPage();
    const int ColorSection=0,BackgroundSection=1,GestureSection=2,OutputSection=3,
        DeviceSection=4,FrameSection=5;
    readonly int[] navigation={FrameSection,BackgroundSection,OutputSection,ColorSection,DeviceSection,GestureSection};
    readonly string[] headings={"Коррекция изображения","Фон","Жесты","Передача видео","Устройство",
        "Кадр и автокадрирование"};
    readonly string[] summaries={"Свет, цвет, детализация и шум","Размытие, глубина и маски",
        "Действия и время удержания","Виртуальная камера и Студия","Фокус и настройки драйвера",
        "Автокадрирование, зум, стабилизация"};
    readonly Label insight=new Label{Dock=DockStyle.Bottom,Height=34,ForeColor=MediaStyle.Sub,Padding=new Padding(5,0,3,0),
        TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true};
    readonly FlowLayoutPanel profileForm=MediaStyle.Row();
    readonly MediaChoice profiles=new MediaChoice("Мои пресеты",224);
    readonly TextBox viewName=new TextBox{MaxLength=36,Width=203,AccessibleName="Имя пресета"};
    readonly List<NamedView> views=new List<NamedView>();
    MediaButton saveView,deleteView,replaceView;
    bool selectingView,jumping,viewsReadOnly;
    string ProfileFile {get{return Path.Combine(Path.GetDirectoryName(SettingsFile),"camera-presets.json");}}
    sealed class NamedView
    {
        public string Name;
        public Settings Values;
        public override string ToString(){return Name;}
    }
    static Label SettingsHeading(string text)
    {
        var heading=MediaStyle.Label(text,FieldWidth-8,23);
        heading.Margin=new Padding(5,9,2,2);
        return heading;
    }
    void CreateWorkbench(Panel settings)
    {
        foreach(int i in navigation)
        {
            bool pinned=i==FrameSection || i==BackgroundSection || i==OutputSection;
            pages[i]=new CameraGroup(headings[i],summaries[i],FieldWidth+13,pinned);
            rail.Body.Controls.Add(pages[i]);
            var section=pages[i];
            section.ExpansionChanged+=delegate(bool open){
                // The sensor and software corrections can expose the same controls.
                // Keep both headings reachable without showing duplicate sliders.
                if(open && i==ColorSection)pages[DeviceSection].SetExpanded(false);
                if(open && i==DeviceSection)pages[ColorSection].SetExpanded(false);
                if(open && i==OutputSection && !changing)InspectComponent();
                Reflow();
                if(open && !jumping && section.Bottom+rail.Body.Top>rail.Height)rail.ScrollToChild(section);
            };
            section.Body.ControlAdded+=(s,e)=>{
                var control=e.Control;
                control.Enter+=delegate{
                    if(!control.IsHandleCreated || !rail.IsHandleCreated || MouseButtons!=MouseButtons.None)return;
                    var pt=rail.PointToClient(control.PointToScreen(Point.Empty));
                    if(pt.Y<0 || pt.Y+control.Height>rail.Height)rail.ScrollToChild(control);
                };
            };
        }
        var outputFormat=MediaStyle.Row();
        outputFormat.Controls.AddRange(new Control[]{targetMode,qualityMode});
        settings.Controls.AddRange(new Control[]{rail,outputFormat});
        rail.VisibleChanged+=delegate{if(rail.Visible)Reflow();};
        Shown+=delegate{Reflow();};
        saveView=Button("Сохранить пресет",170,EditView);
        profileForm.Visible=false;
        profileForm.Controls.AddRange(new Control[]{MediaStyle.Label("Имя пресета",107),new MediaInput(viewName),
            Button("Сохранить",122,()=>SaveView(false),true),
            replaceView=Button("Заменить",116,()=>SaveView(true)),
            deleteView=Button("Удалить",116,RemoveView),
            Button("Отмена",102,()=>profileForm.Visible=false)});
        viewName.KeyDown+=(s,e)=>{
            if(e.KeyCode==Keys.Enter || e.KeyCode==Keys.Escape)
            {
                e.SuppressKeyPress=true;
                if(e.KeyCode==Keys.Escape)profileForm.Visible=false;
                else SaveView(false);
            }
        };
        EventHandler recall=delegate{
            if(selectingView || initial || profiles.SelectedIndex<1)return;
            var view=views[profiles.SelectedIndex-1];
            try{ApplyView(view);}
            catch(Exception e){State("Пресет не загружен. "+e.GetBaseException().Message);}
        };
        profiles.SelectedIndexChanged+=recall;
        profiles.SelectionRepeated+=recall;
    }
    void Reflow()
    {
        if(rail.IsDisposed || !rail.Visible)return;
        foreach(var page in pages)if(page!=null)page.Measure();
        rail.Body.PerformLayout();
    }
    void Jump(int index)
    {
        if(index<0 || index>=pages.Length || pages[index]==null)return;
        jumping=true;
        try
        {
            pages[index].SetExpanded(true);
            Reflow();
            rail.ScrollToChild(pages[index]);
        }
        finally{jumping=false;}
    }
    static JavaScriptSerializer ViewJson()
    {
        return new JavaScriptSerializer{MaxJsonLength=2*1024*1024,RecursionLimit=14};
    }
    static bool ValidName(string name)
    {
        return !String.IsNullOrWhiteSpace(name) && name.Length<=36 && !name.Any(Char.IsControl);
    }
    void LoadViews()
    {
        try
        {
            if(File.Exists(ProfileFile))
            {
                var f=new FileInfo(ProfileFile);
                if(f.Length>2097152 || (f.Attributes&FileAttributes.ReparsePoint)!=0)
                    throw new InvalidDataException("Проверьте размер и путь camera-presets.json.");
                var entries=ViewJson().Deserialize<List<NamedView>>(File.ReadAllText(ProfileFile));
                if(entries==null || entries.Count>48 || entries.Any(x=>x==null || !ValidName(x.Name) || x.Values==null) ||
                    entries.Select(x=>x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=entries.Count)
                    throw new InvalidDataException("Проверьте camera-presets.json.");
                views.AddRange(entries);
            }
        }
        catch(Exception ex)
        {
            viewsReadOnly=true;
            State("Не удалось прочитать пресеты. Файл сохранён без изменений. "+ex.Message);
        }
        UpdateViews(0);
    }
    void UpdateViews(int selected)
    {
        selectingView=true;
        try
        {
            profiles.Set(new object[]{"Мои пресеты"}.Concat(views.Cast<object>()),selected);
            profiles.Enabled=views.Count>0;
            saveView.Enabled=!viewsReadOnly;
        }
        finally{selectingView=false;}
    }
    void EditView()
    {
        profileForm.Visible=!profileForm.Visible;
        if(!profileForm.Visible)return;
        bool edit=profiles.SelectedIndex>0;
        deleteView.Text="Удалить";
        replaceView.Visible=deleteView.Visible=edit;
        viewName.Text=edit?profiles.SelectedItem.ToString():"";
        viewName.Focus();viewName.SelectAll();
        State("Пресет запоминает изображение, эффекты, фон и датчик. Приоритет и выход общие для всех пресетов.");
    }
    void Commit(List<NamedView> next,int selected)
    {
        if(viewsReadOnly)throw new IOException("Проверьте файл пресетов перед изменениями.");
        string tmp=ProfileFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            string body=ViewJson().Serialize(next);
            if(System.Text.Encoding.UTF8.GetByteCount(body)>2097152)throw new IOException("Слишком много сохранённых настроек.");
            File.WriteAllText(tmp,body);
            if(File.Exists(ProfileFile))File.Replace(tmp,ProfileFile,null);else File.Move(tmp,ProfileFile);
            views.Clear();views.AddRange(next);
            UpdateViews(selected);
            profileForm.Visible=false;
        }
        finally{if(File.Exists(tmp))File.Delete(tmp);}
    }
    void SaveView(bool replace)
    {
        try
        {
            string name=viewName.Text.Trim();
            if(!ValidName(name))throw new IOException("Укажите имя пресета от 1 до 36 символов.");
            int index=replace?profiles.SelectedIndex-1:views.Count;
            if(index<0 || index>=48)throw new IOException("Доступно до 48 пресетов.");
            if(views.Where((v,i)=>i!=index).Any(x=>String.Equals(x.Name,name,StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Такое имя уже занято. Переименуйте копию или нажмите «Заменить».");
            Save();
            var json=ViewJson();
            var c=json.Deserialize<Settings>(json.Serialize(config));
            c.Controls=new Dictionary<string,HardwareValue>();
            foreach(var setting in hardware)
                c.Controls[HardwareId(setting)]=new HardwareValue{Auto=setting.Auto,Value=setting.Current};
            if(hardware.Count==0)
            {
                string start=(DeviceId??devices.SelectedItem as string)+" / ";
                foreach(var item in config.Controls)
                    if(item.Key.StartsWith(start,StringComparison.Ordinal))c.Controls[item.Key]=item.Value;
            }
            // Never save microphone selection or a grant to start sharing.
            c.Shush=c.Horns=c.KeepTray=c.ShareStudio=false;
            c.Cover=c.Palm=c.Victory=c.Fist=false;
            c.Photos=c.Photo>=0 && c.Photo<c.Photos.Count?new List<string>{c.Photos[c.Photo]}:new List<string>();
            c.Photo=0;
            var next=views.ToList();
            var entry=new NamedView{Name=name,Values=c};
            if(replace)next[index]=entry;else next.Add(entry);
            Commit(next,index+1);
            State("Сохранён пресет «"+name+"».");
        }
        catch(Exception ex){State(ex.Message);}
    }
    void RemoveView()
    {
        int i=profiles.SelectedIndex-1;
        if(i<0 || i>=views.Count)return;
        if(deleteView.Text!="Удалить?"){deleteView.Text="Удалить?";return;}
        var next=views.ToList();
        string name=next[i].Name;
        next.RemoveAt(i);Commit(next,0);
        State("Пресет «"+name+"» удалён. Текущие параметры оставлены.");
    }
    void ApplyView(NamedView entry)
    {
        Save();
        var old=config;
        var json=ViewJson();
        var c=json.Deserialize<Settings>(json.Serialize(entry.Values));
        bool live=broadcast!=null || SharingVideo;
        string path=c.Photos==null?null:c.Photos.FirstOrDefault();
        c.Photos=old.Photos;
        c.Photo=String.IsNullOrEmpty(path)?-1:old.Photos.FindIndex(x=>String.Equals(x,path,StringComparison.OrdinalIgnoreCase));
        bool missing=c.Mode==(int)Backdrop.Picture && (c.Photo<0 || !File.Exists(path));
        bool locked=live && old.Mode!=0 && old.Mode!=c.Mode;
        if(locked || missing){c.Mode=old.Mode;c.Photo=old.Photo;}
        c.DeviceId=old.DeviceId;c.Device=old.Device;
        c.Cover=old.Cover;c.Shush=old.Shush;c.Horns=old.Horns;c.Palm=old.Palm;
        c.Victory=old.Victory;c.Fist=old.Fist;
        c.CopyDelays(old);
        c.ShareStudio=old.ShareStudio;c.KeepTray=old.KeepTray;
        // A look must never change the user's requested delivery format.
        c.QualityFirst=old.QualityFirst;
        c.TargetHeight=old.TargetHeight;c.OutputSelected=old.OutputSelected;
        bool reconnect=session!=null && (old.Rate!=c.Rate || old.Resolution!=c.Resolution);
        if(reconnect){c.Rate=old.Rate;c.Resolution=old.Resolution;}
        var device=c.Controls;
        c.Controls=old.Controls;
        string prefix=(DeviceId??devices.SelectedItem as string)+" / ";
        if(device!=null)
            foreach(var item in device)
                if(item.Value!=null && item.Key.StartsWith(prefix,StringComparison.Ordinal))c.Controls[item.Key]=item.Value;
        initial=applying=syncQuality=true;
        try
        {
            config=c;LoadValues(c);
            if(session!=null && device!=null)
                foreach(var p in hardware)
                {
                    HardwareValue value;
                    if(!device.TryGetValue(HardwareId(p),out value) || value==null ||
                        value.Value<p.Min || value.Value>p.Max || !(value.Auto?p.SupportsAuto:p.SupportsManual))continue;
                    ApplyHardware(p,value.Value,value.Auto,false);
                }
        }
        finally{initial=applying=syncQuality=false;}
        profileForm.Visible=false;
        Changed(true);Save();
        State("Пресет «"+entry.Name+"». "+(reconnect?"Для смены формата отключите камеру и выберите пресет ещё раз.":
            locked?"Во время передачи сохранён текущий фон.":missing?"Файл фона отсутствует. Сохранён текущий фон.":
            (requested&~AvailableEffects())!=0?"Для некоторых эффектов нужны файлы. Откройте эффекты.":"Настройки применены."));
    }
}
