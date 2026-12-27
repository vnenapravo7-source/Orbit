using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Collections.Generic;
using System.Web.Script.Serialization;
using Microsoft.Win32;

partial class Tool : Orbit
{
    delegate bool EnumProc(IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc fn, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr FindWindow(string cls, string name);
    [DllImport("user32.dll")] static extern IntPtr FindWindowEx(IntPtr parent, IntPtr prev, string cls, string title);
    [DllImport("user32.dll")] static extern IntPtr SetParent(IntPtr child, IntPtr parent);
    [DllImport("user32.dll",EntryPoint="GetWindowLongW")] static extern int GetWindowLong(IntPtr child,int field);
    [DllImport("user32.dll",EntryPoint="SetWindowLongW")] static extern int SetWindowLong(IntPtr child,int field,int value);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr child,IntPtr after,int x,int y,int width,int height,int flags);
    [DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr child);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr window, ref Point point);
    [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr w, uint msg, IntPtr a, IntPtr b,
        uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    struct RECT { public int l, t, r, b; }
    static readonly string[] Modes = { "Волны", "Кольца", "Плазма", "Дождь", "Спираль", "Тоннель", "Орбиты", "Интерференция", "Соты", "Пульс", "Северное сияние", "Звёзды", "Ромб", "Шахматы", "Галактика", "Горы", "Песок", "Поток", "Муар", "Океан" };
    static readonly Color[] Colors = { Color.Coral, Color.Turquoise, Color.Goldenrod, Color.Plum, Color.LightGreen, Color.DeepSkyBlue, Color.WhiteSmoke, Color.LightPink };
    public sealed class Scene
    {
        public int Mode, Palette;
        public bool Disabled;
        public int Size = 16, Speed = 100, Fps = 10;
        public string FontName = "Consolas", Glyphs = "   .:-+*#@";
        public bool Battery = true;
        public void Validate()
        {
            if (Mode < 0 || Mode >= Modes.Length || Palette < 0 || Palette >= Colors.Length || Size < 10 || Size > 48 ||
                Speed < 10 || Speed > 300 || Fps < 1 || Fps > 24 ||
                String.IsNullOrWhiteSpace(FontName) || FontName.Length > 60 || FontName.Any(Char.IsControl) ||
                String.IsNullOrWhiteSpace(Glyphs) || Glyphs.Length > 64 || Glyphs.Any(c => Char.IsControl(c) || Char.IsSurrogate(c)))
                throw new InvalidDataException("Проверьте параметры сцены и набор символов.");
        }
    }
    static int Brightness(int mode, int i, double u, double v, double phase, int count)
    {
        double wave;
        switch (mode)
        {
        case 1: wave = 2 * Math.Sin(Math.Sqrt(u*u + v*v) - phase * 2); break;
        case 2: wave = Math.Sin(u + phase) + Math.Cos(v - phase * .8); break;
        case 3: wave = 2 * Math.Sin(v * .65 - phase * (1.2 + Math.Cos(i * 35.17)) + i * 19.3); break;
        case 4: wave = 2 * Math.Sin(Math.Atan2(v,u)*4 + Math.Sqrt(u*u+v*v)*2 - phase*3); break;
        case 5: wave = 2 * Math.Cos(32 / (.6+Math.Sqrt(u*u+v*v)) + phase*3); break;
        case 6: wave = 2 * Math.Sin(Math.Sqrt(u*u+v*v)*3 + Math.Sin(phase+Math.Atan2(v,u)*3)); break;
        case 7: wave = Math.Sin(Math.Sqrt((u+3)*(u+3)+v*v)*2-phase)+Math.Sin(Math.Sqrt((u-3)*(u-3)+v*v)*2-phase); break;
        case 8: wave = Math.Cos(u*2+phase)+Math.Cos(u+phase*.5)*Math.Cos(v*1.73); break;
        case 9: wave = 4*Math.Exp(-3*Math.Abs(v-2*Math.Sin(4*u)*Math.Exp(-Math.Pow(u-5*Math.Sin(phase),2))))-2; break;
        case 10: wave = 4*Math.Exp(-Math.Abs(v+Math.Sin(u+phase)+Math.Cos(u*.4-phase))*.7)-2; break;
        case 11: wave = 4*Math.Pow(Math.Abs(Math.Cos(i*57.41+v*917)*Math.Sin(phase+i*5+v*27)),8)-2; break;
        case 12: wave = 2*Math.Cos(Math.Abs(u)+Math.Abs(v)-phase*2); break;
        case 13: wave = 2*Math.Sin(u+phase)*Math.Cos(v+phase); break;
        case 14: wave = 2*Math.Cos(2*Math.Atan2(v,u)+Math.Log(.02+u*u+v*v)*3-phase); break;
        case 15: wave = v < Math.Cos(u*.75+phase*.3)+Math.Sin(u*2-phase)*.25 ? -2 : Math.Sin(v*3+u+phase)+Math.Cos(u*3); break;
        case 16: wave = Math.Cos(v+u*.3+phase)+Math.Sin(3*v+Math.Cos(u-phase)); break;
        case 17: wave = 2*Math.Cos(u+3*Math.Sin(v+phase)+phase); break;
        case 18: wave = Math.Sin(u*6+v*5)+Math.Cos(u*5+v*6+phase); break;
        case 19: wave = Math.Sin(2*v+phase+Math.Cos(u*.5+phase))+Math.Sin(4*v-phase+Math.Sin(u+phase)); break;
        default: wave = Math.Sin(u * .7 + phase) + Math.Cos(v + Math.Sin(u * .23 + phase * .75) * 2); break;
        }
        return (int)((Math.Max(-2, Math.Min(2, wave)) + 2) * (count - 1) / 4);
    }
#if WALL_TEST
    static void Main(string[] args)
    {
        for (int m=0;m<Modes.Length;m++) {
            new Scene { Mode=m }.Validate();
            var bins=new HashSet<int>();
            for(int i=-100;i<100;i++) {
                int level=Brightness(m,i,i*.13,i*.11,i*.05,64);
                if(level<0 || level>63) throw new Exception();
                bins.Add(level);
            }
            if (bins.Count<2) throw new Exception(Modes[m]);
        }
        try { new Scene { Mode=Modes.Length }.Validate(); throw new Exception(); } catch(InvalidDataException) {}
        foreach(var invalid in new[]{new Scene{FontName="bad\nfont"},new Scene{Glyphs=" "},new Scene{Fps=0},new Scene{Speed=310},new Scene{Size=60}})
            try{invalid.Validate();throw new Exception("Invalid settings");}catch(InvalidDataException){}
        var data=new JavaScriptSerializer();
        var original=new Scene{Mode=9,Palette=6,Size=28,Glyphs="..::"};
        var saved=data.Deserialize<Scene>(data.Serialize(original));saved.Validate();
        if(saved.Mode!=9 || saved.Palette!=6 || saved.Glyphs!="..::")throw new Exception("Scene storage");
        if(args.Length>0)using(var package=new Portable())
        {
            if(!VerifyCatalog(args[0],package))throw new Exception("Catalog verification");
            if(args.Length>1 && VerifyCatalog(args[1],package))throw new Exception("Modified catalog");
        }
        Console.WriteLine("Wallpaper scene tests passed · "+Modes.Length);
    }
#endif
    sealed class Canvas : Form
    {
        readonly Scene scene;
        readonly Font face;
        readonly StringFormat layout = StringFormat.GenericTypographic;
        readonly SolidBrush brush;
        readonly int step;
        public DateTime due;
        public double phase;
        public Canvas(Scene settings)
        {
            scene = settings;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            DoubleBuffered = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(22, 24, 28);
            face = new Font(scene.FontName, scene.Size, FontStyle.Regular, GraphicsUnit.Pixel);
            brush = new SolidBrush(Colors[scene.Palette]);
            step = Math.Max(5, (int)Math.Ceiling(face.Size * .61));
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        public void Draw(Graphics g, Size size)
        {
            g.Clear(BackColor);
            string glyphs = scene.Glyphs;
            int cols = Math.Min(1200, size.Width / step + 1);
            var row = new char[cols];
            for (int y = 0; y < size.Height; y += scene.Size + 3)
            {
                double v = (y - size.Height * .5) * .013;
                for (int i = 0; i < cols; i++)
                {
                    double u = (i * step - size.Width * .5) * .013;
                    row[i] = glyphs[Brightness(scene.Mode, i, u, v, phase, glyphs.Length)];
                }
                g.DrawString(new string(row), face, brush, 0, y, layout);
            }
        }
        protected override void OnPaint(PaintEventArgs e) { Draw(e.Graphics, ClientSize); }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { layout.Dispose(); if (face != null) face.Dispose(); if (brush != null) brush.Dispose(); }
            base.Dispose(disposing);
        }
    }
    readonly string file = Path.Combine(Root, "wall.json");
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = 65536, RecursionLimit = 8 };
    Dictionary<string, Scene> scenes = new Dictionary<string, Scene>();
    readonly Dictionary<string, Canvas> layers = new Dictionary<string, Canvas>();
    sealed class PreviewPanel : Panel
    {
        public PreviewPanel(){DoubleBuffered=ResizeRedraw=true;Dock=DockStyle.Fill;AccessibleName="Предпросмотр сцены";}
    }
    readonly MediaChoice display=new MediaChoice("Монитор",270),
        mode=new MediaChoice("Сцена",282,Modes),
        palette=new MediaChoice("Палитра",282,"Коралл","Бирюза","Янтарь","Сирень","Лайм","Лазурь","Снег","Роза");
    readonly TextBox font=new TextBox{Width=260,MaxLength=60,AccessibleName="Шрифт"},
        symbols=new TextBox{Width=260,MaxLength=64,AccessibleName="Символы"};
    readonly MediaSlider density=new MediaSlider("Размер",10,48,16,280," px"),
        speed=new MediaSlider("Скорость",10,300,100,280," %"),
        fps=new MediaSlider("Частота",1,24,10,280," к/с");
    readonly MediaCheck battery=new MediaCheck("Пауза от батареи",275,true),
        pause=new MediaCheck("Пауза",122);
    readonly PreviewPanel preview=new PreviewPanel();
    readonly Label state=new Label{Dock=DockStyle.Bottom,Height=46,AutoEllipsis=true,
        ForeColor=MediaStyle.Sub,Padding=new Padding(5,0,4,0),TextAlign=ContentAlignment.MiddleLeft};
    readonly Panel local=new Panel{Dock=DockStyle.Fill};
    readonly MediaButton quick=new MediaButton("Лёгкие · 20",152),original=new MediaButton("AsciiLive · 99",165);
    readonly ToolTip hint=new ToolTip();
    readonly bool native=Environment.OSVersion.Platform==PlatformID.Win32NT;
    string[] monitors=new string[0];
    Screen[] screens=new Screen[0];
    string Monitor {get{return display.SelectedIndex<0?"":monitors[display.SelectedIndex];}}
    Canvas sample;
    Scene draft;
    IntPtr shell, worker,below;
    bool updating,offline;
    volatile bool locked, reset;
    DateTime retry,nextPower;
    Rectangle full;
    Timer ticker;
    public Tool()
    {
        Text="sTools · ASCII-обои";
        Size=new Size(918,688);MinimumSize=new Size(702,465);
        var tabs=MediaStyle.Row();
        tabs.Controls.AddRange(new Control[]{quick,original});
        quick.Click+=delegate{ShowPage(false);};
        original.Click+=delegate{ShowPage(true);};
        var top=MediaStyle.Row();
        top.Controls.AddRange(new Control[]{display,pause});
        var tools=new MediaPage{Dock=DockStyle.Right,Width=320,Padding=new Padding(7,0,0,0)};
        var fields=tools.Body.Controls;
        fields.AddRange(new Control[]{
            MediaStyle.Label("Сцена",280,21),mode,MediaStyle.Label("Цвет символов",280,21),palette,
            MediaStyle.Label("Шрифт",280,21),new MediaInput(font),MediaStyle.Label("Символы",280,21),new MediaInput(symbols),
            density,speed,fps,battery
        });
        var commands=MediaStyle.Row();
        commands.Dock=DockStyle.Bottom;
        commands.Padding=new Padding(1,7,0,0);
        commands.Controls.AddRange(new Control[]{
            new MediaButton("Применить",141,()=>Try(()=>Apply(false)),true),
            new MediaButton("Убрать с экрана",166,()=>Try(()=>Apply(true))),
            new MediaButton("Импорт JSON",134,()=>Try(Import)),
            new MediaButton("Экспорт JSON",137,()=>Try(Export))
        });
        var view=new Panel{Dock=DockStyle.Fill,Padding=new Padding(4,8,7,5)};
        view.Controls.Add(preview);
        local.Controls.AddRange(new Control[]{view,tools,top,commands});
        Controls.AddRange(new Control[]{local,catalog,state,tabs});
        ConfigureCatalog();
        ShowPage(false);
        preview.Paint+=(s,e)=>{
            if(sample==null || preview.Width<8 || preview.Height<8)return;
            var g=e.Graphics;
            using(var shape=MediaStyle.Round(new Rectangle(0,0,preview.Width-1,preview.Height-1),18))
            {
                var old=g.Save();g.SetClip(shape);
                sample.Draw(g,preview.ClientSize);
                g.Restore(old);
            }
        };
        display.SelectedIndexChanged+=delegate{if(!updating)Populate(Current(Monitor));};
        mode.SelectedIndexChanged+=Changed;palette.SelectedIndexChanged+=Changed;
        font.TextChanged+=Changed;symbols.TextChanged+=Changed;
        density.ValueChanged+=Changed;speed.ValueChanged+=Changed;fps.ValueChanged+=Changed;
        battery.CheckedChanged+=Changed;
        pause.CheckedChanged+=delegate{Report(pause.Checked?"Все лёгкие сцены приостановлены.":"Воспроизведение возобновлено.");};
        hint.SetToolTip(battery,"Пауза при работе от аккумулятора применяется к выбранному монитору.");
    }
    void ShowPage(bool ascii)
    {
        external=ascii;
        catalog.Visible=ascii;
        local.Visible=!ascii;
        quick.Highlighted=!ascii;original.Highlighted=ascii;
        Report(child!=null?"Работает AsciiLive. Для возврата к лёгким обоям остановите галерею.":
               ascii?"Галерея автора запускается по вашему выбору.":"Предпросмотр · выберите монитор и нажмите «Применить».");
    }
    void Report(string text)
    {
        MediaStyle.Status(state,text);
        hint.SetToolTip(state,text);
    }
    void Try(Action action)
    {
        try{action();}catch(Exception ex){if(!closed)Report(ex.GetBaseException().Message);}
    }
    protected override void StartModule()
    {
        string warning=null;
        if(File.Exists(file))
        {
            try
            {
                var saved=json.Deserialize<Dictionary<string,Scene>>(Read(file));
                if(saved==null || saved.Values.Any(x=>x==null))throw new InvalidDataException("Проверьте сохранённые сцены.");
                foreach(var scene in saved.Values)scene.Validate();
                scenes=saved;
            }
            catch(Exception e){warning=e.Message;}
        }
        if(native)
        {
            SystemEvents.SessionSwitch+=OnSession;
            SystemEvents.DisplaySettingsChanged+=ScreensChanged;
        }
        changing=true;
        remember.Checked=File.Exists(LastMode);
        changing=false;
        ready=File.Exists(Executable);
        RefreshButtons();
        RefreshMonitors();
        ticker=Every(25,Tick);
        if(native && remember.Checked)
        {
            ShowPage(true);
            BeginInvoke((Action)delegate{RunCatalog(true);});
        }
        else Try(Rebuild);
        if(warning!=null)Report(warning);
    }
    static string Read(string path)
    {
        if(new FileInfo(path).Length>65536)throw new InvalidDataException("JSON больше 64 КиБ");
        return File.ReadAllText(path);
    }
    Scene Current(string screen)
    {
        Scene value;
        return scenes.TryGetValue(screen,out value)?value:new Scene{Disabled=true};
    }
    void Populate(Scene value)
    {
        updating=true;
        mode.SelectedIndex=value.Mode;
        palette.SelectedIndex=value.Palette;
        font.Text=value.FontName;
        symbols.Text=value.Glyphs;
        density.Value=value.Size;
        speed.Value=value.Speed;
        fps.Value=value.Fps;
        battery.Checked=value.Battery;
        updating=false;
        Changed(null,EventArgs.Empty);
    }
    Scene Draft()
    {
        var scene=new Scene{Mode=mode.SelectedIndex,Palette=palette.SelectedIndex,FontName=font.Text,
            Glyphs=symbols.Text,Size=density.Value,Speed=speed.Value,Fps=fps.Value,Battery=battery.Checked};
        scene.Validate();
        return scene;
    }
    void Changed(object sender,EventArgs e)
    {
        if(updating)return;
        Try(delegate{
            Scene next=Draft();
            var canvas=new Canvas(next);
            if(sample!=null){canvas.phase=sample.phase;sample.Dispose();}
            sample=canvas;draft=next;preview.Invalidate();
            Report("Предпросмотр · для сохранения нажмите «Применить».");
        });
    }
    void Import()
    {
        using(var picker=new OpenFileDialog{Filter="Сцена sTools|*.json"})
        {
            if(picker.ShowDialog(this)!=DialogResult.OK)return;
            var scene=json.Deserialize<Scene>(Read(picker.FileName));
            if(scene==null)throw new InvalidDataException("Сцена пуста.");
            scene.Validate();Populate(scene);
        }
    }
    void Export()
    {
        using(var picker=new SaveFileDialog{Filter="Сцена sTools|*.json",DefaultExt="json"})
            if(picker.ShowDialog(this)==DialogResult.OK)File.WriteAllText(picker.FileName,json.Serialize(Draft()));
    }
    void Apply(bool disable)
    {
        if(Monitor.Length==0)throw new InvalidOperationException("Сначала выберите монитор.");
        var next=new Dictionary<string,Scene>(scenes);
        var current=disable?Current(Monitor):Draft();
        next[Monitor]=json.Deserialize<Scene>(json.Serialize(current));
        next[Monitor].Disabled=disable;
        string tmp=file+"."+Guid.NewGuid().ToString("N")+".new";
        try
        {
            File.WriteAllText(tmp,json.Serialize(next));
            if(File.Exists(file))File.Replace(tmp,file,null);
            else File.Move(tmp,file);
        }
        finally{if(File.Exists(tmp))File.Delete(tmp);}
        scenes=next;
        Rebuild();
        if(disable || worker!=IntPtr.Zero)Report((disable?"Обои отключены · ":"Сохранено · ")+display.Text);
    }
    protected override void Open(){Reveal();}
    void OnSession(object sender,SessionSwitchEventArgs e)
    {
        if(e.Reason==SessionSwitchReason.SessionLock || e.Reason==SessionSwitchReason.RemoteDisconnect)locked=true;
        if(e.Reason==SessionSwitchReason.SessionUnlock || e.Reason==SessionSwitchReason.RemoteConnect)locked=false;
    }
    void ScreensChanged(object sender,EventArgs e){reset=true;}
    void Release()
    {
        foreach(var layer in layers.Values)layer.Dispose();
        layers.Clear();
        worker=below=IntPtr.Zero;
    }
    void RefreshMonitors()
    {
        screens=Screen.AllScreens.OrderByDescending(s=>s.Primary).ThenBy(s=>s.DeviceName).ToArray();
        var names=screens.Select(s=>s.DeviceName).ToArray();
        bool reload=!monitors.SequenceEqual(names);
        string old=Monitor;
        monitors=names;
        updating=true;
        display.Set(screens.Select((s,i)=>(s.Primary?"Основной":"Монитор "+(i+1))+" · "+s.Bounds.Width+" × "+s.Bounds.Height),
            Math.Max(0,Array.IndexOf(names,old)));
        updating=false;
        if(reload)Populate(Current(Monitor));
    }
    bool Attach(Canvas canvas,Screen screen)
    {
        var pos=screen.Bounds.Location;
        if(!ScreenToClient(worker,ref pos))return false;
        IntPtr handle=canvas.Handle;
        // A wallpaper must remain a child of Explorer. A top-level form
        // would cover desktop icons and could steal keyboard focus.
        const int style=-16,extended=-20,childStyle=0x46000000;
        SetWindowLong(handle,style,(GetWindowLong(handle,style)&0x7fffffff)|childStyle);
        SetWindowLong(handle,extended,(GetWindowLong(handle,extended)&~0x40000)|0x08000080);
        SetParent(handle,worker);
        if(GetParent(handle)!=worker)return false;
        canvas.Bounds=new Rectangle(pos,screen.Bounds.Size);
        canvas.Show();
        return canvas.Handle==handle && GetParent(handle)==worker &&
            SetWindowPos(handle,below,pos.X,pos.Y,screen.Bounds.Width,screen.Bounds.Height,0x70);
    }
    bool AnyApplied {get{return screens.Any(s=>scenes.ContainsKey(s.DeviceName) && !scenes[s.DeviceName].Disabled);}}
    void Rebuild()
    {
        Release();
        reset=false;
        retry=DateTime.UtcNow.AddSeconds(5);
        RefreshMonitors();
        if(!native || !AnyApplied || child!=null || loading!=null)return;
        shell=FindWindow("Progman",null);
        IntPtr result;
        if(shell!=IntPtr.Zero)
        {
            SendMessageTimeout(shell,0x052c,new IntPtr(13),new IntPtr(1),2,200,out result);
            SendMessageTimeout(shell,0x052c,IntPtr.Zero,IntPtr.Zero,2,200,out result);
            // Windows 11 24H2 places icons directly under Progman. Insert
            // below that sibling; a child of WorkerW is no longer visible.
            IntPtr icons=FindWindowEx(shell,IntPtr.Zero,"SHELLDLL_DefView",null);
            if(icons!=IntPtr.Zero && FindWindowEx(shell,IntPtr.Zero,"WorkerW",null)!=IntPtr.Zero)
            {worker=shell;below=icons;}
            else EnumWindows(delegate(IntPtr h,IntPtr ignored){
                if(FindWindowEx(h,IntPtr.Zero,"SHELLDLL_DefView",null)!=IntPtr.Zero)
                    worker=FindWindowEx(IntPtr.Zero,h,"WorkerW",null);
                return worker==IntPtr.Zero;
            },IntPtr.Zero);
            if(worker==IntPtr.Zero && icons!=IntPtr.Zero){worker=shell;below=icons;}
        }
        if(worker==IntPtr.Zero){Report("Ожидание рабочего стола Windows…");return;}
        foreach(var screen in screens)
        {
            var scene=Current(screen.DeviceName);
            if(scene.Disabled)continue;
            var canvas=new Canvas(scene);
            if(!Attach(canvas,screen))
            {
                canvas.Dispose();Release();
                Report("Нет доступа к слою обоев Explorer. Повтор через 5 секунд.");return;
            }
            layers.Add(screen.DeviceName,canvas);
        }
    }
    static void Advance(Canvas canvas,Scene scene,DateTime now,Control target)
    {
        if(now<canvas.due)return;
        double delta=Math.Min(.25,(now-canvas.due).TotalSeconds+1.0/scene.Fps);
        canvas.phase+=delta*scene.Speed*.004;
        canvas.due=now.AddSeconds(1.0/scene.Fps);
        target.Invalidate();
    }
    void Tick()
    {
        var now=DateTime.UtcNow;
        if(child!=null)
        {
            if(now>=checkChild)
            {
                if(child.HasExited)ChildExited();
                checkChild=now.AddMilliseconds(700);
            }
            ticker.Interval=450;return;
        }
        if(locked){ticker.Interval=500;return;}
        if(loading==null && (reset || native && now>=retry && AnyApplied &&
           (!IsWindow(worker) || !IsWindow(shell) || layers.Values.Any(c=>c.IsDisposed || GetParent(c.Handle)!=worker))))
            Try(Rebuild);
        bool show=Visible && !external && sample!=null && WindowState!=FormWindowState.Minimized;
        if(pause.Checked || !show && layers.Count==0){ticker.Interval=350;return;}
        if(native && now>=nextPower)
        {
            nextPower=now.AddMilliseconds(450);
            offline=SystemInformation.PowerStatus.PowerLineStatus==PowerLineStatus.Offline;
            var fg=GetForegroundWindow();RECT r;
            full=fg!=shell && fg!=worker && GetWindowRect(fg,out r)?Rectangle.FromLTRB(r.l,r.t,r.r,r.b):Rectangle.Empty;
        }
        int interval=300;
        if(show && !(draft.Battery && offline))
        {
            Advance(sample,draft,now,preview);
            interval=Math.Min(interval,Math.Max(12,(int)(sample.due-now).TotalMilliseconds));
        }
        foreach(var screen in screens)
        {
            Canvas layer;
            if(!layers.TryGetValue(screen.DeviceName,out layer) || layer.IsDisposed || full.Contains(screen.Bounds))continue;
            var scene=Current(screen.DeviceName);
            if(scene.Battery && offline)continue;
            Advance(layer,scene,now,layer);
            interval=Math.Min(interval,Math.Max(12,(int)(layer.due-now).TotalMilliseconds));
        }
        ticker.Interval=interval;
    }
    protected override void StopModule(){Shutdown();}
    void Shutdown()
    {
        if(closed)return;
        closed=true;
        if(native)
        {
            SystemEvents.SessionSwitch-=OnSession;
            SystemEvents.DisplaySettingsChanged-=ScreensChanged;
        }
        if(ticker!=null)ticker.Dispose();
        if(loading!=null)loading.Dispose();
        hint.Dispose();Release();
        if(sample!=null)sample.Dispose();
        StopCatalog();
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing)Shutdown();
        base.Dispose(disposing);
    }
}
