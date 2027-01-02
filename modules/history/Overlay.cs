using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Web.Script.Serialization;
using System.Windows.Forms;

sealed class OverlayPreferences
{
    public int Layout { get; set; }
    public int X { get; set; }
    public int Y { get; set; }
    public int Background { get; set; }
    public int FontSize { get; set; }
    public int Color { get; set; }
    public int Metrics { get; set; }
    public int Screens { get; set; }
    public string Monitor { get; set; }
    public bool Idle { get; set; }
    public OverlayPreferences()
    {
        X=100;Y=3;FontSize=1;Metrics=7;Monitor="";
    }
    internal void Normalize()
    {
        Layout=Math.Max(0,Math.Min(2,Layout));
        X=Math.Max(0,Math.Min(100,X));Y=Math.Max(0,Math.Min(100,Y));
        Background=Math.Max(0,Math.Min(100,Background));
        FontSize=Math.Max(0,Math.Min(2,FontSize));Color=Math.Max(0,Math.Min(4,Color));
        Screens=Math.Max(0,Math.Min(3,Screens));Metrics&=(1<<ResourceOverlay.Labels.Length)-1;
    }
}

sealed class ResourceOverlay : IDisposable
{
    sealed class OverlayWindow : Form
    {
        [StructLayout(LayoutKind.Sequential)]
        struct NativeSize { public int Width,Height; }
        [StructLayout(LayoutKind.Sequential,Pack=1)]
        struct Blend { public byte Operation,Flags,Opacity,Alpha; }
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr resource);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr resource);
        [DllImport("user32.dll",SetLastError=true)]
        static extern bool UpdateLayeredWindow(IntPtr window,IntPtr desktop,ref Point position,ref NativeSize size,
            IntPtr dc,ref Point origin,int color,ref Blend blend,uint flags);
        internal OverlayWindow()
        {
            FormBorderStyle=FormBorderStyle.None;ShowInTaskbar=false;TopMost=true;
            StartPosition=FormStartPosition.Manual;
        }
        protected override bool ShowWithoutActivation { get {return true;} }
        protected override CreateParams CreateParams
        {
            get {
                var value=base.CreateParams;
                value.ExStyle|=0x080800A0; // No activate, layered, tool window, click-through.
                return value;
            }
        }
        internal void Render(Bitmap image,Point position)
        {
            IntPtr dc=CreateCompatibleDC(IntPtr.Zero);
            if(dc==IntPtr.Zero)throw new System.ComponentModel.Win32Exception();
            IntPtr bitmap=IntPtr.Zero,old=IntPtr.Zero;
            try {
                bitmap=image.GetHbitmap(Color.FromArgb(0));
                old=SelectObject(dc,bitmap);
                if(old==IntPtr.Zero || old==new IntPtr(-1))throw new System.ComponentModel.Win32Exception();
                var size=new NativeSize { Width=image.Width,Height=image.Height };
                var origin=Point.Empty;
                var blend=new Blend { Opacity=255,Alpha=1 };
                if(!UpdateLayeredWindow(Handle,IntPtr.Zero,ref position,ref size,dc,ref origin,0,ref blend,2))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                if(!Visible)Show();
            }
            finally {
                if(old!=IntPtr.Zero && old!=new IntPtr(-1))SelectObject(dc,old);
                if(bitmap!=IntPtr.Zero)DeleteObject(bitmap);
                DeleteDC(dc);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct InputTime { public uint Size,Time; }
    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect { public int Left,Top,Right,Bottom; }
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref InputTime info);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window,out NativeRect rect);

    internal static readonly Color[] Colors={Color.White,Color.FromArgb(212,191,255),Color.FromArgb(166,246,191),
        Color.FromArgb(158,228,249),Color.FromArgb(255,218,141)};
    internal static readonly string[] Labels={"CPU","RAM","GPU · пик","Диск","Сеть","Термозоны","Время",
        "Темп. ЦП","Темп. GPU","Загрузка ↓","Отдача ↑","Диск · чтение","Диск · запись","Частота ЦП","Занято RAM","FPS"};
    internal readonly OverlayPreferences Preferences;
    readonly string file;
    readonly Dictionary<string,OverlayWindow> windows=new Dictionary<string,OverlayWindow>();
    readonly Timer update=new Timer { Interval=400 };
    double[] readings=Enumerable.Repeat(-1.0,ResourcePoint.MetricCount).ToArray();
    double[] details=Enumerable.Repeat(-1.0,7).ToArray();
    string lastFrame;
    internal Action<string> Status;
    internal bool Visible {get{return update.Enabled;}}

    internal ResourceOverlay(string file)
    {
        this.file=file;
        if(File.Exists(file) && new FileInfo(file).Length<=4096)
        {
            try {Preferences=new JavaScriptSerializer().Deserialize<OverlayPreferences>(File.ReadAllText(file));}
            catch(ArgumentException error){Console.Error.WriteLine(error.Message);}
            catch(IOException error){Console.Error.WriteLine(error.Message);}
        }
        if(Preferences==null)Preferences=new OverlayPreferences();
        Preferences.Normalize();
        update.Tick+=(s,e)=>Refresh();
    }
    internal void SetReadings(double[] data,double[] more)
    {
        if(data.Length==readings.Length)readings=(double[])data.Clone();
        if(more.Length==details.Length)details=(double[])more.Clone();
    }
    internal void Toggle(bool on)
    {
        if(on){update.Start();Refresh();}
        else {
            update.Stop();lastFrame=null;
            foreach(var window in windows.Values)window.Dispose();
            windows.Clear();
        }
    }
    internal void Save()
    {
        Preferences.Normalize();
        string temp=file+".part";
        File.WriteAllText(temp,new JavaScriptSerializer().Serialize(Preferences));
        if(File.Exists(file))File.Replace(temp,file,null);
        else File.Move(temp,file);
        lastFrame=null;
        if(Visible)Refresh();
    }

    static bool Idle(Screen[] screens)
    {
        var info=new InputTime{Size=(uint)Marshal.SizeOf(typeof(InputTime))};
        if(!GetLastInputInfo(ref info) || unchecked((uint)Environment.TickCount-info.Time)<30000)return false;
        NativeRect rect;
        var front=GetForegroundWindow();
        if(front!=IntPtr.Zero && GetWindowRect(front,out rect))
            return !screens.Any(s=>Rectangle.FromLTRB(rect.Left,rect.Top,rect.Right,rect.Bottom).Contains(s.Bounds));
        return true;
    }
    Screen[] Monitors()
    {
        var screens=Screen.AllScreens;
        switch(Preferences.Screens)
        {
            case 1:return screens;
            case 2:return new[]{Screen.FromPoint(Cursor.Position)};
            case 3:return screens.Where(s=>s.DeviceName==Preferences.Monitor).DefaultIfEmpty(Screen.PrimaryScreen).ToArray();
            default:return new[]{Screen.PrimaryScreen};
        }
    }
    internal static Point Placement(Rectangle area,Size overlay,int x,int y)
    {
        return new Point(area.Left+Math.Max(0,area.Width-overlay.Width)*x/100,
            area.Top+Math.Max(0,area.Height-overlay.Height)*y/100);
    }
    void Refresh()
    {
        try {
            var screens=Monitors();
            bool visible=Preferences.Metrics!=0 && (!Preferences.Idle || !Idle(screens));
            var live=new HashSet<string>(visible?screens.Select(s=>s.DeviceName):Enumerable.Empty<string>());
            foreach(var name in windows.Keys.Where(name=>!live.Contains(name)).ToArray())
            {
                windows[name].Dispose();
                windows.Remove(name);
                lastFrame=null;
            }
            if(!visible){lastFrame=null;return;}
            var values=readings.Take(ResourcePoint.Temperature+1).Select((v,i)=>ResourcePoint.Text(v,i))
                .Concat(new[]{DateTime.Now.ToString("HH:mm"),ResourcePoint.Text(readings[6],6),ResourcePoint.Text(readings[7],7)})
                .Concat(details.Take(4).Select(v=>ResourcePoint.Text(v,4)))
                .Concat(new[]{OverlayValue(details[4]," МГц","F0"),OverlayValue(details[5]," ГБ","F1"),OverlayValue(details[6],"","F0")})
                .ToArray();
            var shown=Enumerable.Range(0,Labels.Length).Where(i=>(Preferences.Metrics&(1<<i))!=0).ToArray();
            string frame=String.Join("|",shown.Select(i=>values[i]))+"|"+
                String.Join("|",screens.Select(s=>s.DeviceName+":"+s.WorkingArea));
            if(frame==lastFrame)return;
            using(var font=new Font(SystemFonts.MessageBoxFont.FontFamily,new[]{12,15,19}[Preferences.FontSize],FontStyle.Regular,GraphicsUnit.Pixel))
            using(var image=Draw(shown,values,font))
            {
                foreach(var screen in screens)
                {
                    OverlayWindow window;
                    if(!windows.TryGetValue(screen.DeviceName,out window))
                        windows.Add(screen.DeviceName,window=new OverlayWindow());
                    var area=Rectangle.Inflate(screen.WorkingArea,-12,-12);
                    window.Render(image,Placement(area,image.Size,Preferences.X,Preferences.Y));
                }
            }
            lastFrame=frame;
            if(Status!=null)Status("Оверлей включён");
        }
        catch(Exception error){
            Toggle(false);
            if(Status!=null)Status("Оверлей остановлен. "+error.GetBaseException().Message);
        }
    }
    static string OverlayValue(double value,string unit,string format)
    {
        return value<0?"—":value.ToString(format)+unit;
    }
    Bitmap Draw(int[] shown,string[] values,Font font)
    {
        var text=shown.Select(index=>Labels[index]+"  "+values[index]).ToArray();
        if(Preferences.Layout==1)text=new[]{String.Join("   ·   ",text)};
        if(Preferences.Layout==2)
        {
            int middle=(text.Length+1)/2;
            text=new[]{String.Join("   ·   ",text.Take(middle)),String.Join("   ·   ",text.Skip(middle))}
                .Where(line=>line.Length!=0).ToArray();
        }
        var image=new Bitmap(text.Max(line=>TextRenderer.MeasureText(line,font).Width)+32,
            (font.Height+5)*text.Length+18,PixelFormat.Format32bppPArgb);
        using(var g=Graphics.FromImage(image))
        using(var background=new SolidBrush(Color.FromArgb(Preferences.Background*235/100,23,20,34)))
        using(var foreground=new SolidBrush(Colors[Preferences.Color]))
        {
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.TextRenderingHint=System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            if(Preferences.Background>0)
            {
                using(var shape=new GraphicsPath())
                {
                    int w=image.Width-1,h=image.Height-1;
                    shape.AddArc(0,0,14,14,180,90);shape.AddArc(w-14,0,14,14,270,90);
                    shape.AddArc(w-14,h-14,14,14,0,90);shape.AddArc(0,h-14,14,14,90,90);
                    shape.CloseFigure();g.FillPath(background,shape);
                }
            }
            for(int i=0;i<text.Length;i++)g.DrawString(text[i],font,foreground,16,9+i*(font.Height+5));
        }
        return image;
    }
    public void Dispose(){Toggle(false);update.Dispose();}
}

partial class Tool
{
#if HISTORY_COMBINED
    ResourceOverlay overlay;
    Panel overlayPage;
    MediaButton overlayTab;
    void OpenOverlayTab()
    {
        processesSelected=false;
        historyTab.Highlighted=tasksTab.Highlighted=false;
        startupTab.Highlighted=servicesTab.Highlighted=framesTab.Highlighted=false;
        if(startupPage!=null)startupPage.Hide();
        if(servicesPage!=null)servicesPage.Hide();
        if(framesPage!=null)framesPage.Hide();
        overlayTab.Highlighted=true;
        tasksPage.Visible=historyPage.Visible=false;overlayPage.Visible=true;
        Reveal();
    }

    Panel OverlaySettings()
    {
        overlay=new ResourceOverlay(Path.Combine(Root,"metrics-overlay.json"));
        var pane=new Panel { Dock=DockStyle.Fill,AutoScroll=true,Visible=false };
        var stack=new FlowLayoutPanel { Dock=DockStyle.Top,AutoSize=true,FlowDirection=FlowDirection.TopDown,WrapContents=false,Padding=new Padding(8) };
        var config=overlay.Preferences;
        var note=new Label { AutoSize=true,Text="Оверлей выключен" };
        Action save=()=> {
            try {overlay.Save();}
            catch(UnauthorizedAccessException error){note.Text=error.Message;}
            catch(IOException error){note.Text=error.Message;}
        };
        var enabled=new MediaCheck("Показывать показатели поверх окон",292);
        overlay.Status=message=>{note.Text=message;if(!overlay.Visible && enabled.Checked)enabled.Checked=false;};
        enabled.CheckedChanged+=(s,e)=>{overlay.Toggle(enabled.Checked);if(!enabled.Checked)note.Text="Оверлей выключен";};
        var idle=new MediaCheck("Скрывать после 30 секунд без действий",312,config.Idle);
        idle.CheckedChanged+=(s,e)=>{config.Idle=idle.Checked;save();};

        var layout=new MediaChoice("Раскладка",166,"Столбец","Одна строка","Две строки");
        layout.SelectedIndex=config.Layout;
        layout.SelectedIndexChanged+=(s,e)=>{config.Layout=layout.SelectedIndex;save();};
        var scope=new MediaChoice("Мониторы",207,"Основной монитор","Все мониторы","За указателем","Выбранный монитор");
        scope.SelectedIndex=config.Screens;
        var names=Screen.AllScreens.Select(s=>s.DeviceName).ToArray();
        var monitor=new MediaChoice("Выбранный монитор",155,names);
        monitor.SelectedIndex=Math.Max(0,Array.IndexOf(names,config.Monitor));
        monitor.Enabled=config.Screens==3;
        scope.SelectedIndexChanged+=(s,e)=>{config.Screens=scope.SelectedIndex;monitor.Enabled=config.Screens==3;
            if(config.Screens==3)config.Monitor=(monitor.SelectedItem as string)??"";save();};
        monitor.SelectedIndexChanged+=(s,e)=>{config.Monitor=monitor.SelectedItem as string;save();};

        var style=MediaStyle.Row();
        style.Controls.AddRange(new Control[]{layout,scope,monitor});
        var anchors=MediaStyle.Row();
        for(int i=0;i<6;i++)
        {
            int index=i;
            string[] labels={"Сверху слева","Сверху по центру","Сверху справа","Снизу слева","Снизу по центру","Снизу справа"};
            anchors.Controls.Add(Command(labels[i],112,()=>{
                config.X=index%3*50;config.Y=index<3?0:100;
                horizontal.Value=config.X;vertical.Value=config.Y;save();
            }));
        }
        var coordinates=MediaStyle.Row();
        horizontal=new MediaSlider("Горизонталь",0,100,config.X,208,"%");
        vertical=new MediaSlider("Вертикаль",0,100,config.Y,208,"%");
        var background=new MediaSlider("Фон",0,100,config.Background,208,"%");
        horizontal.ValueChanged+=delegate{config.X=horizontal.Value;save();};
        vertical.ValueChanged+=delegate{config.Y=vertical.Value;save();};
        background.ValueChanged+=delegate{config.Background=background.Value;save();};
        coordinates.Controls.AddRange(new Control[]{horizontal,vertical,background});
        var textStyle=MediaStyle.Row();
        var font=new MediaChoice("Размер текста",180,"Малый","Обычный","Крупный");
        font.SelectedIndex=config.FontSize;
        font.SelectedIndexChanged+=(s,e)=>{config.FontSize=font.SelectedIndex;save();};
        var color=new MediaChoice("Цвет текста",175,"Белый","Сиреневый","Зелёный","Голубой","Золотой");
        color.SelectedIndex=config.Color;
        color.SelectedIndexChanged+=(s,e)=>{config.Color=color.SelectedIndex;save();};
        textStyle.Controls.AddRange(new Control[]{font,color});
        var channels=MediaStyle.Row();
        for(int i=0;i<ResourceOverlay.Labels.Length;i++)
        {
            int bit=1<<i;
            var metric=new MediaCheck(ResourceOverlay.Labels[i],104,(config.Metrics&bit)!=0);
            metric.CheckedChanged+=(s,e)=>{config.Metrics=metric.Checked?config.Metrics|bit:config.Metrics&~bit;save();};
            channels.Controls.Add(metric);
        }
        stack.Controls.AddRange(new Control[]{enabled,style,anchors,coordinates,textStyle,idle,channels,note});
        pane.Controls.Add(stack);
        return pane;
    }
    MediaSlider horizontal,vertical;
#endif
}
