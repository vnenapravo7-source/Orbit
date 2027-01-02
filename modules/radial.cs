using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;

sealed class RadialEntry
{
    public string Name { get; set; }
    public string Kind { get; set; }
    public string Value { get; set; }
    public List<RadialEntry> Children { get; set; }

    public RadialEntry() { Name="Действие";Kind="Клавиши";Value="";Children=new List<RadialEntry>(); }
    public RadialEntry(string name,string kind,string value):this(){Name=name;Kind=kind;Value=value;}
}

sealed class RadialSettings
{
    public int Scale { get; set; }
    public List<RadialEntry> Entries { get; set; }
    public RadialSettings(){Scale=100;Entries=new List<RadialEntry>();}

    internal static RadialSettings Preset(int index)
    {
        var settings=new RadialSettings();
        if(index==0)
        {
            var shots=new RadialEntry("Снимки","sTools","capture");
            shots.Children.Add(new RadialEntry("Область","sTools","capture"));
            shots.Children.Add(new RadialEntry("Окно","sTools","capture-window"));
            shots.Children.Add(new RadialEntry("Монитор","sTools","capture-screen"));
            settings.Entries.AddRange(new[]{shots,new RadialEntry("Звук","sTools","audio"),
                new RadialEntry("Камера","sTools","camera"),new RadialEntry("Таймер","sTools","timer")});
        }
        else
            settings.Entries.AddRange(new[]{new RadialEntry("Копировать","Клавиши","^c"),
                new RadialEntry("Вставить","Клавиши","^v"),new RadialEntry("Отменить","Клавиши","^z"),
                new RadialEntry("Найти","Клавиши","^f"),new RadialEntry("Сохранить","Клавиши","^s")});
        return settings;
    }

    internal static bool Valid(RadialSettings settings)
    {
        return settings!=null && settings.Scale>=65 && settings.Scale<=160 && ValidList(settings.Entries,true);
    }
    static bool ValidList(List<RadialEntry> entries,bool allowChildren)
    {
        return entries!=null && entries.Count<=8 && entries.All(entry=>
            entry!=null && !String.IsNullOrWhiteSpace(entry.Name) && entry.Name.Length<=32 &&
            entry.Value!=null && entry.Value.Length<=1024 &&
            (entry.Kind=="Клавиши" || entry.Kind=="sTools" || entry.Kind=="Открыть файл") &&
            entry.Children!=null && (allowChildren ? ValidList(entry.Children,false) : entry.Children.Count==0));
    }
}

sealed class RadialPopup : Form
{
    readonly IList<RadialEntry> entries;
    readonly Action<RadialEntry> execute;
    readonly Color surface, ink, accent, edge;
    readonly Font label;
    readonly Timer animate=new Timer { Interval=15 };
    readonly Stopwatch animation=Stopwatch.StartNew();
    int branch=-1, rootHover=-1, childHover=-1;

    internal RadialPopup(IList<RadialEntry> entries,Point cursor,int size,Color surface,Color ink,Color accent,Color edge,
        Font font,Action<RadialEntry> execute)
    {
        this.entries=entries;this.execute=execute;this.surface=surface;this.ink=ink;this.accent=accent;this.edge=edge;
        label=new Font(font.FontFamily,Math.Max(9,Math.Min(15,size/36f)),FontStyle.Bold,GraphicsUnit.Pixel);
        FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;StartPosition=FormStartPosition.Manual;
        TopMost=true;DoubleBuffered=true;KeyPreview=true;
        var area=Screen.FromPoint(cursor).WorkingArea;
        size=Math.Min(size,Math.Min(area.Width,area.Height));
        Bounds=new Rectangle(Math.Max(area.Left,Math.Min(area.Right-size,cursor.X-size/2)),
            Math.Max(area.Top,Math.Min(area.Bottom-size,cursor.Y-size/2)),size,size);
        using(var path=new GraphicsPath())
        {
            path.AddEllipse(0,0,size-1,size-1);
            Region=new Region(path);
        }
        animate.Tick+=(s,e)=>{Invalidate();if(animation.ElapsedMilliseconds>=130)animate.Stop();};
        animate.Start();
        Deactivate+=(s,e)=>{if(Visible)Close();};
    }

    internal static int Sector(double angle,double start,double span,int count)
    {
        if(count==0)return -1;
        double offset=((angle-start)%360+360)%360;
        return offset<span ? Math.Min(count-1,(int)(offset*count/span)) : -1;
    }
    float Step { get { return 360f/Math.Max(1,entries.Count); } }
    float Start { get { return -90f-Step/2; } }
    float OuterStart { get { return -90f+branch*Step-80f; } }
    PointF Center { get { return new PointF(ClientSize.Width/2f,ClientSize.Height/2f); } }
    float Radius { get { return ClientSize.Width*.5f-3; } }
    void Hover(Point point)
    {
        var center=Center;
        double dx=point.X-center.X, dy=point.Y-center.Y;
        double angle=Math.Atan2(dy,dx)*(180/Math.PI);
        double radius=Math.Sqrt(dx*dx+dy*dy)/Radius;
        int previous=branch;
        rootHover=radius>=.28 && radius<=.72 ? Sector(angle,Start,360,entries.Count) : -1;
        if(rootHover>=0)branch=entries[rootHover].Children.Count>0 ? rootHover : -1;
        if(radius<.28)branch=-1;
        childHover=radius>.72 && radius<=1 && branch>=0
            ? Sector(angle,OuterStart,160,entries[branch].Children.Count) : -1;
        if(previous!=branch){animation.Restart();animate.Start();}
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs paint)
    {
        var g=paint.Graphics;g.Clear(surface);g.SmoothingMode=SmoothingMode.AntiAlias;
        for(int i=0;i<entries.Count;i++)
            PaintEntry(g,entries[i],Start+i*Step,Step,.28f,.72f,i==rootHover || i==branch);
        if(branch>=0)
        {
            var children=entries[branch].Children;
            float outer=.72f+.28f*Math.Min(1,animation.ElapsedMilliseconds/130f);
            float step=160f/children.Count;
            for(int i=0;i<children.Count;i++)
                PaintEntry(g,children[i],OuterStart+i*step,step,.72f,outer,i==childHover);
        }
        string title=childHover>=0 ? entries[branch].Children[childHover].Name :
            rootHover>=0 ? entries[rootHover].Name : "Меню";
        var c=Center;
        int half=(int)(Radius*.23f);
        TextRenderer.DrawText(g,title,label,new Rectangle((int)c.X-half,(int)c.Y-half,2*half,2*half),ink,
            TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.WordBreak|TextFormatFlags.EndEllipsis);
    }

    void PaintEntry(Graphics g,RadialEntry entry,float start,float span,float inner,float outer,bool selected)
    {
        if(outer<=inner)return;
        var c=Center;
        using(var path=new GraphicsPath())
        using(var brush=new SolidBrush(selected ? Color.FromArgb(110,accent) : Color.FromArgb(35,accent)))
        using(var border=new Pen(selected ? accent : edge,1.3f))
        {
            path.AddArc(c.X-outer*Radius,c.Y-outer*Radius,2*outer*Radius,2*outer*Radius,start+1,span-2);
            path.AddArc(c.X-inner*Radius,c.Y-inner*Radius,2*inner*Radius,2*inner*Radius,start+span-1,2-span);
            path.CloseFigure();g.FillPath(brush,path);g.DrawPath(border,path);
        }
        double mid=(start+span/2)*Math.PI/180;
        float r=Radius*(inner+outer)/2;
        int width=Math.Max(30,(int)(Radius*.42));
        TextRenderer.DrawText(g,entry.Name+(entry.Children.Count!=0?" ›":""),label,
            new Rectangle((int)(c.X+Math.Cos(mid)*r)-width/2,(int)(c.Y+Math.Sin(mid)*r)-21,width,42),ink,
            TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.WordBreak|TextFormatFlags.EndEllipsis);
    }
    protected override void OnMouseMove(MouseEventArgs e){base.OnMouseMove(e);Hover(e.Location);}
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if(e.Button==MouseButtons.Right){Close();return;}
        if(e.Button!=MouseButtons.Left)return;
        Hover(e.Location);
        var entry=childHover>=0?entries[branch].Children[childHover]:rootHover>=0?entries[rootHover]:null;
        if(entry==null){Close();return;}
        if(entry.Children.Count>0)return;
        Close();execute(entry);
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key)
    {
        if(key==Keys.Escape){Close();return true;}
        return base.ProcessCmdKey(ref msg,key);
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing){animate.Dispose();label.Dispose();}
        base.Dispose(disposing);
    }
}

class Tool : Orbit
{
    readonly string file=Path.Combine(Root,"radial-menu.json");
    readonly TreeView tree=new TreeView { Dock=DockStyle.Fill, HideSelection=false };
    readonly NumericUpDown scale=new NumericUpDown { Minimum=65,Maximum=160,Width=68 };
    readonly TextBox name=new TextBox { MaxLength=32,Width=200 };
    readonly TextBox value=new TextBox { MaxLength=1024,Width=255 };
    readonly Label state=new Label { Dock=DockStyle.Bottom,Height=30 };
    readonly ComboBox kind=new ComboBox { Width=136,DropDownStyle=ComboBoxStyle.DropDownList };
    readonly JavaScriptSerializer json=new JavaScriptSerializer { MaxJsonLength=65536,RecursionLimit=10 };
    RadialSettings settings;
    RadialPopup popup;
    IntPtr target;
    uint targetPid;
    int parent;
    string shortcutError;

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
    static Button Button(string text,Action click)
    {
        var button=new Button { Text=text,AutoSize=true,Height=31 };
        button.Click+=(s,e)=>click();return button;
    }
    void Report(string message) {state.Text=message;}
    static FlowLayoutPanel Row(params Control[] controls)
    {
        var row=new FlowLayoutPanel { Dock=DockStyle.Top,Height=43,WrapContents=false };
        row.Controls.AddRange(controls);return row;
    }
    protected override void StartModule()
    {
        Int32.TryParse(Environment.GetCommandLineArgs().ElementAtOrDefault(1),out parent);
        Text="Радиальное меню";Size=new Size(760,550);MinimumSize=new Size(740,420);
        try {
            if(File.Exists(file) && new FileInfo(file).Length<=65536)settings=json.Deserialize<RadialSettings>(File.ReadAllText(file));
            if(!RadialSettings.Valid(settings))settings=RadialSettings.Preset(0);
        } catch(Exception error){settings=RadialSettings.Preset(0);Report(error.Message);}
        kind.Items.AddRange(new[]{"sTools","Клавиши","Открыть файл"});
        tree.AfterSelect+=(s,e)=>ReadEntry();
        scale.Value=settings.Scale;
        Controls.Add(tree);
        Controls.Add(Row(new Label{Text="Название",AutoSize=true},name,kind,value,Button("Применить",SaveEntry)));
        Controls.Add(Row(Button("Сектор",()=>Add(false)),Button("Поддействие",()=>Add(true)),Button("Удалить",RemoveEntry)));
        Controls.Add(Row(Button("Пресет sTools",()=>Preset(0)),Button("Пресет редактирования",()=>Preset(1)),
            new Label{Text="Размер, %",AutoSize=true},scale,Button("Сохранить размер",SaveSettings),Button("Показать меню",ShowMenu),Button("Хоткей",()=>{Console.WriteLine("keys");Console.Out.Flush();})));
        Controls.Add(state);
        RefreshEntries(null);Hotkey(Keys.R,ShowMenu);
        shortcutError="Вызов · "+HotkeyLabel(Keys.R)+"    Клавиши: ^c = Ctrl+C, {F5} = F5";
        if(String.IsNullOrEmpty(state.Text))Report(shortcutError);
    }
    protected override void Open(){Reveal();}
    RadialEntry Selected { get {return tree.SelectedNode==null?null:tree.SelectedNode.Tag as RadialEntry;} }
    void RefreshEntries(RadialEntry select)
    {
        tree.BeginUpdate();
        tree.Nodes.Clear();
        foreach(var entry in settings.Entries)
        {
            TreeNode node=tree.Nodes.Add(entry.Name);node.Tag=entry;
            if(entry==select)tree.SelectedNode=node;
            foreach(var child in entry.Children)
            {
                var branch=node.Nodes.Add(child.Name);branch.Tag=child;
                if(child==select)tree.SelectedNode=branch;
            }
            node.Expand();
        }
        tree.EndUpdate();
        if(tree.SelectedNode==null && tree.Nodes.Count>0)tree.SelectedNode=tree.Nodes[0];
        ReadEntry();
    }
    void ReadEntry()
    {
        var entry=Selected;
        name.Text=entry==null?"":entry.Name;
        value.Text=entry==null?"":entry.Value;
        kind.SelectedItem=entry==null?"Клавиши":entry.Kind;
    }
    void SaveEntry()
    {
        var entry=Selected;
        if(entry==null || name.Text.Trim().Length==0 || kind.SelectedItem==null)return;
        entry.Name=name.Text.Trim();entry.Kind=(string)kind.SelectedItem;entry.Value=value.Text.Trim();
        SaveSettings();RefreshEntries(entry);
    }
    void SaveSettings()
    {
        settings.Scale=(int)scale.Value;
        try {
            var encoded=json.Serialize(settings);
            string pending=file+".part";
            File.WriteAllText(pending,encoded);
            if(File.Exists(file))File.Replace(pending,file,null);
            else File.Move(pending,file);
            Report(shortcutError);
        } catch(Exception error){Report(error.Message);}
    }
    void Add(bool child)
    {
        var parentNode=tree.SelectedNode;
        if(child && (parentNode==null || parentNode.Parent!=null)){Report("Выберите сектор первого уровня.");return;}
        var group=child?Selected.Children:settings.Entries;
        if(group.Count>=8){Report("До восьми действий на уровень.");return;}
        var entry=new RadialEntry();group.Add(entry);RefreshEntries(entry);SaveSettings();
    }
    void RemoveEntry()
    {
        var entry=Selected;
        if(entry==null)return;
        var node=tree.SelectedNode.Parent;
        var group=node==null?settings.Entries:((RadialEntry)node.Tag).Children;
        group.Remove(entry);RefreshEntries(null);SaveSettings();
    }
    void Preset(int index)
    {
        if(settings.Entries.Count!=0 && MessageBox.Show(this,"Заменить текущие действия выбранным пресетом?",
            Text,MessageBoxButtons.YesNo,MessageBoxIcon.Question)!=DialogResult.Yes)return;
        settings.Entries=RadialSettings.Preset(index).Entries;
        RefreshEntries(null);SaveSettings();
    }
    void ShowMenu()
    {
        if(popup!=null && !popup.IsDisposed){popup.Close();return;}
        if(settings.Entries.Count==0){Reveal();Report("Добавьте действие.");return;}
        target=GetForegroundWindow();GetWindowThreadProcessId(target,out targetPid);
        popup=new RadialPopup(settings.Entries,Cursor.Position,(int)(420*scale.Value/100),Surface,Ink,Accent,
            Color.FromArgb(90,Ink),Font,RunEntry);
        popup.Show();popup.Activate();
    }
    void RunEntry(RadialEntry entry)
    {
        try {
            switch(entry.Kind)
            {
                case "sTools":
                    if(parent<=0)throw new InvalidOperationException("Откройте меню из каталога sTools.");
                    Console.WriteLine(entry.Value);Console.Out.Flush();break;
                case "Клавиши":
                    uint current;
                    if(target==IntPtr.Zero || target==Handle || targetPid==0 ||
                        GetWindowThreadProcessId(target,out current)==0 || current!=targetPid ||
                        !SetForegroundWindow(target) || GetForegroundWindow()!=target)
                        throw new InvalidOperationException("Исходное окно недоступно.");
                    SendKeys.SendWait(entry.Value);break;
                case "Открыть файл":
                    if(!Path.IsPathRooted(entry.Value) ||
                        !(File.Exists(entry.Value)||Directory.Exists(entry.Value)))
                        throw new IOException("Укажите полный путь к существующему файлу, программе или папке.");
                    using(var process=Process.Start(new ProcessStartInfo(entry.Value){UseShellExecute=true})){}
                    break;
            }
        } catch(Exception error){Reveal();Report(error.GetBaseException().Message);}
    }
    protected override void StopModule(){if(popup!=null && !popup.IsDisposed)popup.Close();}
}
