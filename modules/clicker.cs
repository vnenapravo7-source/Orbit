using System;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.IO;
using System.Web.Script.Serialization;

sealed class ClickPlan
{
    public readonly int Rate, Limit, Seconds;
    readonly int interval, pairGap;
    public int Sent { get; private set; }
    long next, releaseAt;
    public bool ReleaseDue(long ms) { return Sent>0 && ms>=releaseAt; }
    public static bool AcceptTarget(bool lockWindow, IntPtr tool, IntPtr selected, IntPtr active,
                                    IntPtr hit, IntPtr owner, IntPtr hitOwner)
    {
        if (hit==IntPtr.Zero || active==IntPtr.Zero || hit==tool || active==tool || hitOwner==tool) return false;
        // A popup created by the target (e.g. a context menu) has its own
        // root, but remains in the same foreground window's owner chain.
        return !lockWindow || (selected!=IntPtr.Zero && owner==selected && hitOwner==selected);
    }
    public ClickPlan(int rate, int limit, int seconds, bool doubleClick=false, int systemDoubleClickMs=500)
    {
        if (rate < 1 || rate > 40 || limit < 0 || limit > 1000000 || seconds < 0 || seconds > 3600)
            throw new ArgumentOutOfRangeException();
        Rate = rate;
        Limit = limit;
        Seconds = seconds;
        interval=(1000+Rate-1)/Rate;
        // A pair takes two ordinary intervals, including the pause until
        // the next pair. Limits and speed always count individual presses.
        pairGap=doubleClick ? Math.Min(interval,Math.Max(25,Math.Min(70,systemDoubleClickMs/2))) : interval;
    }
    public bool Done(long ms)
    {
        return Limit > 0 && Sent >= Limit || Seconds > 0 && ms >= Seconds * 1000;
    }
    public bool Due(long ms)
    {
        return ms >= next && !Done(ms);
    }
    public void Count(long ms)
    {
        if (!Due(ms))
            throw new InvalidOperationException();
        Sent++;
        // Some programs sample button state once per frame. A DOWN and UP
        // delivered in the same SendInput call never become visible there.
        int gap=(Sent&1)!=0 ? pairGap : 2*interval-pairGap;
        releaseAt=ms+Math.Min(40,Math.Max(10,gap/3));
        next+=gap;
        if(next<=releaseAt) next=ms+gap;
    }
    public void Released(long ms)
    {
        // The timer may have been held up by a repaint. Do not send UP
        // and the next DOWN in the same tick when recovering from a stall.
        next=Math.Max(next,ms+5);
    }
}
class Tool : Orbit
{
    [StructLayout(LayoutKind.Sequential)]
    struct Mouse
    {
        public int x, y;
        public uint data, flags, time;
        public UIntPtr extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Input
    {
        public uint type;
        public Mouse mouse;
    }
    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint count, Input[] list, int size);
    [DllImport("user32.dll")]
    static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]
    static extern IntPtr GetAncestor(IntPtr h, int flags);
    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr window,ref Point point);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr window,ref Point point);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window,int command);
    [DllImport("user32.dll",EntryPoint="GetDpiForWindow")] static extern uint TargetDpi(IntPtr window);

    internal static Point ScalePoint(Point point,uint from,uint to)
    {
        double factor=(double)(to==0 ? 96 : to)/(from==0 ? 96 : from);
        return new Point((int)Math.Round(factor*point.X),(int)Math.Round(factor*point.Y));
    }

    static IntPtr RootOwner(IntPtr window)
    {
        if(window==IntPtr.Zero) return IntPtr.Zero;
        IntPtr parent=GetAncestor(window,3);
        // Modal dialogs disable their parent. Never follow the cursor into
        // a confirmation prompt while the original window is blocked.
        return parent!=IntPtr.Zero && IsWindowEnabled(parent) ? parent : window;
    }
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint period);

    static Color field { get { return MintTheme.Field; } }
    static Color border { get { return MintTheme.Edge; } }
    static Color muted { get { return MintTheme.Sub; } }
    static GraphicsPath Round(Rectangle r,int d)
    {
        var path=new GraphicsPath();
        d=Math.Min(d,Math.Min(r.Width,r.Height));
        path.AddArc(r.Left,r.Top,d,d,180,90);
        path.AddArc(r.Right-d,r.Top,d,d,270,90);
        path.AddArc(r.Right-d,r.Bottom-d,d,d,0,90);
        path.AddArc(r.Left,r.Bottom-d,d,d,90,90);
        path.CloseFigure();
        return path;
    }
    const TextFormatFlags middle=TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine|
        TextFormatFlags.VerticalCenter|TextFormatFlags.EndEllipsis;
    sealed class Toggle : CheckBox
    {
        internal Toggle(string title,bool initial)
        {
            Text=title;
            Checked=initial;
            AutoSize=false;
            DoubleBuffered=true;
            Cursor=Cursors.Hand;
            AccessibleName=title;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            if(SystemInformation.HighContrast) { base.OnPaint(e); return; }
            var g=e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            int h=Math.Max(8,Height*3/5),gap=Math.Max(2,h/8);
            var track=new Rectangle(1,(Height-h)/2,2*h,h);
            using(var path=Round(track,h))
            using(var fill=new SolidBrush(Checked && Enabled ? Accent : border))
                g.FillPath(fill,path);
            using(var knob=new SolidBrush(!Enabled ? muted : Checked ? (MintTheme.Enabled?MintTheme.OnPrimary:Color.White) : Ink))
                g.FillEllipse(knob,track.X+gap+(Checked?h:0),track.Y+gap,h-gap*2,h-gap*2);
            TextRenderer.DrawText(g,Text,Font,new Rectangle(track.Right+6,0,Width-track.Right-6,Height),
                Enabled ? Ink : muted,middle);
            if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g,ClientRectangle,Ink,BackColor);
        }
    }
    sealed class Step : Button
    {
        readonly int direction;
        internal Step(int value,string label)
        {
            direction=value;
            DoubleBuffered=true;
            TabStop=false;
            FlatStyle=FlatStyle.Flat;
            FlatAppearance.BorderSize=0;
            Cursor=Cursors.Hand;
            AccessibleName=(value>0 ? "Увеличить " : "Уменьшить ")+label;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            bool over=ClientRectangle.Contains(PointToClient(Cursor.Position));
            var g=e.Graphics;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.Clear(field);
            if(over && Enabled) using(var hover=new SolidBrush(border))
                g.FillEllipse(hover,1,1,Width-3,Height-3);
            int x=Width/2,y=Height/2,r=Math.Max(3,Width/6);
            using(var pen=new Pen(Enabled?Ink:muted,Math.Max(1f,Width/19f)))
            {
                g.DrawLine(pen,x-r,y,x+r,y);
                if(direction>0) g.DrawLine(pen,x,y-r,x,y+r);
            }
        }
    }
    sealed class Amount : UserControl
    {
        readonly TextBox edit=new TextBox { BorderStyle=BorderStyle.None, BackColor=field, ForeColor=Ink,
            TextAlign=HorizontalAlignment.Center };
        readonly Step minus, plus;
        readonly int minimum,maximum;
        internal int Value { get; private set; }
        internal event Action Changed;
        internal Amount(string title,int min,int max,int value)
        {
            DoubleBuffered=true;
            minimum=min;
            maximum=max;
            AccessibleName=edit.AccessibleName=title;
            var caption=new Label { Text=title,ForeColor=muted,TextAlign=ContentAlignment.MiddleLeft,
                AutoEllipsis=true,Dock=DockStyle.Top,Height=23 };
            minus=new Step(-1,title);
            plus=new Step(1,title);
            edit.MaxLength=9;
            bool selectOnClick=false;
            edit.Enter+=delegate { selectOnClick=true; edit.SelectAll(); };
            edit.MouseUp+=delegate { if(selectOnClick && edit.SelectionLength==0) edit.SelectAll(); selectOnClick=false; };
            edit.KeyPress+=(s,e)=> { if(!Char.IsControl(e.KeyChar) && !Char.IsDigit(e.KeyChar))e.Handled=true; };
            edit.KeyDown+=(s,e)=> {
                selectOnClick=false;
                if(e.Control && e.KeyCode==Keys.A)
                {
                    edit.SelectAll();
                    e.SuppressKeyPress=true;
                }
                else if(e.KeyCode==Keys.Enter || e.KeyCode==Keys.Up || e.KeyCode==Keys.Down)
                {
                    Commit(e.KeyCode==Keys.Enter ? 0 : e.KeyCode==Keys.Up ? 1 : -1);
                    edit.SelectAll();
                    e.SuppressKeyPress=true;
                }
            };
            edit.GotFocus+=delegate { Invalidate(); };
            edit.LostFocus+=delegate { Commit(0); Invalidate(); };
            minus.Click+=delegate { Commit(-1); };
            plus.Click+=delegate { Commit(1); };
            Controls.AddRange(new Control[]{caption,minus,edit,plus});
            Set(value);
        }
        internal void Set(int value)
        {
            int before=Value;
            Value=Math.Max(minimum,Math.Min(maximum,value));
            edit.Text=Value.ToString();
            minus.Enabled=Value>minimum;
            plus.Enabled=Value<maximum;
            if(Value!=before && Changed!=null) Changed();
        }
        internal void Commit(int step)
        {
            int number;
            Set((int.TryParse(edit.Text,out number) ? number : Value)+step);
        }
        Rectangle FieldBounds { get { return new Rectangle(1,Height*2/5,Width-3,Height*3/5-2); } }
        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if(minus==null || Width<40 || Height<24) return;
            var box=FieldBounds;
            int gap=Math.Max(3,box.Height/9),side=box.Height-gap*2;
            minus.Bounds=new Rectangle(box.Left+gap,box.Top+gap,side,side);
            plus.Bounds=new Rectangle(box.Right-gap-side,box.Top+gap,side,side);
            edit.Bounds=new Rectangle(minus.Right+1,box.Top+(box.Height-edit.PreferredHeight)/2,
                Math.Max(16,plus.Left-minus.Right-2),edit.PreferredHeight);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode=SmoothingMode.AntiAlias;
            using(var path=Round(FieldBounds,Height/3))
            using(var fill=new SolidBrush(field))
            using(var outline=new Pen(edit.Focused?Accent:border,Math.Max(1,Height/65f)))
            {
                g.FillPath(fill,path);
                g.DrawPath(outline,path);
            }
        }
    }

    sealed class Shortcuts : Control
    {
        readonly string[] labels={"ЛКМ","ПКМ","Стоп"};
        readonly string[] keys={CompactHotkey(Keys.F6),CompactHotkey(Keys.F7),CompactHotkey(Keys.F8)};
        internal Shortcuts()
        {
            DoubleBuffered=true;
            AccessibleRole=AccessibleRole.StaticText;
            AccessibleName=labels[0]+" "+keys[0]+", "+labels[1]+" "+keys[1]+", "+labels[2]+" "+keys[2];
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            var g=e.Graphics;
            g.SmoothingMode=SmoothingMode.AntiAlias;
            g.Clear(BackColor);
            using(var path=Round(new Rectangle(0,0,Width-1,Height-1),Height/2))
            using(var fill=new SolidBrush(field))
            using(var line=new Pen(border))
            {
                g.FillPath(fill,path);
                for(int i=0;i<3;i++)
                {
                    int x=i*Width/3,w=Width/3;
                    if(i!=0) g.DrawLine(line,x,Height/4,x,Height*3/4);
                    var flags=middle|TextFormatFlags.HorizontalCenter;
                    int split=keys[i].LastIndexOf('+');
                    bool wrap=split>0 && TextRenderer.MeasureText(g,keys[i],Font).Width>w-6;
                    int h=wrap ? Height/3 : Height*2/5;
                    TextRenderer.DrawText(g,labels[i],Font,new Rectangle(x,wrap ? 0 : Height/10,w,h),
                        i<2 ? Ink : Accent,flags);
                    TextRenderer.DrawText(g,wrap ? keys[i].Substring(0,split+1) : keys[i],Font,
                        new Rectangle(x,wrap ? h : Height/2,w,h),muted,flags);
                    if(wrap) TextRenderer.DrawText(g,keys[i].Substring(split+1),Font,
                        new Rectangle(x,h*2,w,h),muted,flags);
                }
            }
        }
    }
    readonly Amount rate=new Amount("Кликов в секунду",1,40,8),
                    limit=new Amount("Лимит кликов",0,1000000,0),
                    seconds=new Amount("Лимит в секундах",0,3600,0);
    readonly Toggle doubleClick=new Toggle("Двойной клик",false),
        lockFocus=new Toggle("Стоп при смене окна",true),
        fixedPoint=new Toggle("Фиксированная точка",false);
    readonly Timer timer = new Timer { Interval=10 };
    readonly Stopwatch clock = new Stopwatch();
    readonly Label state = new Label { TextAlign = ContentAlignment.MiddleLeft, UseMnemonic=false };
    readonly Panel config=new Panel { Dock=DockStyle.Fill };
    readonly Button pick;
    Point target, targetClient;
    IntPtr targetWindow;
    uint targetThread, targetProcess, targetDpi;
    bool chosen,picking,waiting,precise,disabled,loadingSettings;
    ClickPlan plan;
    IntPtr focus, activationFrom;
    bool activationAfterRestore;
    Keys key;
    uint release;
    int shown;
    public Tool()
    {
        Text="sTools · Автокликер";
        FormBorderStyle=FormBorderStyle.FixedToolWindow;
        Padding=new Padding(18,0,18,12);
        ClientSize=new Size(572,288);
        var shortcuts=new Shortcuts { Bounds=new Rectangle(0,0,536,51) };
        rate.Bounds=new Rectangle(0,63,170,57);
        limit.Bounds=new Rectangle(183,63,170,57);
        seconds.Bounds=new Rectangle(366,63,170,57);
        doubleClick.Bounds=new Rectangle(0,129,244,30);
        lockFocus.Bounds=new Rectangle(264,129,272,30);
        fixedPoint.Bounds=new Rectangle(0,169,244,35);
        pick=new MediaButton("Выбрать точку за 3 с",272,Pick) {SmoothChrome=true};
        pick.Bounds=new Rectangle(264,169,272,35);
        var status=new Panel{Bounds=new Rectangle(0,215,536,53)};
        var stop=new MediaButton("Стоп  ·  Esc",140,()=>Stop("Остановлено")) {SmoothChrome=true};
        stop.Bounds=new Rectangle(396,7,140,37);
        state.Bounds=new Rectangle(0,0,380,51);
        state.ForeColor=muted;
        status.Controls.AddRange(new Control[]{state,stop});
        config.Controls.AddRange(new Control[]{shortcuts,rate,limit,seconds,doubleClick,lockFocus,fixedPoint,pick,status});
        Controls.Add(config);
        timer.Tick+=delegate {
            try { TickClicks(); }
            catch(Exception e) { Stop(e.Message); }
        };
        LoadSettings();
        rate.Changed+=SaveSettings;
        limit.Changed+=SaveSettings;
        seconds.Changed+=SaveSettings;
        doubleClick.CheckedChanged+=delegate { SaveSettings(); Hint(); };
        lockFocus.CheckedChanged+=delegate { SaveSettings(); };
        fixedPoint.CheckedChanged+=delegate {
            if(fixedPoint.Checked && !chosen) Pick();
            else if(!fixedPoint.Checked && picking) Stop("Выбор отменён");
        };
    }
    void Hint()
    {
        state.Text=doubleClick.Checked ? "Клики идут парами. Скорость и лимит считают каждое нажатие." :
            "Нажмите сочетание в нужном окне. Повторите для остановки.";
    }
    readonly string settings=Path.Combine(Root,"clicker-settings.json");
    public sealed class Preferences
    {
        public int Rate=8,Limit,Seconds;
        public bool DoubleClick,LockFocus=true;
    }
    void LoadSettings()
    {
        loadingSettings=true;
        try
        {
            if(File.Exists(settings))
            {
                if(new FileInfo(settings).Length>4096) throw new InvalidDataException("Слишком большой файл параметров.");
                var prefs=new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(settings));
                if(prefs!=null)
                {
                    rate.Set(prefs.Rate);
                    limit.Set(prefs.Limit);
                    seconds.Set(prefs.Seconds);
                    doubleClick.Checked=prefs.DoubleClick;
                    lockFocus.Checked=prefs.LockFocus;
                }
            }
            Hint();
        }
        catch(Exception e) { state.Text="Не удалось загрузить параметры. "+e.Message; }
        finally { loadingSettings=false; }
    }
    void SaveSettings()
    {
        if(loadingSettings)return;
        try
        {
            var prefs=new Preferences { Rate=rate.Value,Limit=limit.Value,Seconds=seconds.Value,
                DoubleClick=doubleClick.Checked,LockFocus=lockFocus.Checked };
            string temp=settings+"."+Guid.NewGuid().ToString("N")+".part";
            try
            {
                File.WriteAllText(temp,new JavaScriptSerializer().Serialize(prefs));
                if(File.Exists(settings)) File.Replace(temp,settings,null);
                else File.Move(temp,settings);
            }
            finally { if(File.Exists(temp)) File.Delete(temp); }
        }
        catch(IOException e) { state.Text=e.Message; }
        catch(UnauthorizedAccessException e) { state.Text=e.Message; }
    }
    protected override void StartModule()
    {
        Hotkey(Keys.F8,()=> { if(plan!=null || picking) Stop("Остановлено"); });
        Hotkey(Keys.F6,()=>Begin(Keys.F6));
        Hotkey(Keys.F7,()=>Begin(Keys.F7));
    }
    protected override void StopModule()
    {
        if(disabled) return;
        disabled=true;
        Stop("Остановлено");
        timer.Dispose();
    }
    protected override void CatalogAction(char code,int hostPid)
    {
        if(disabled)return;
        if(code=='X' && (plan!=null || picking))Stop("Остановлено");
        if(code=='P' && plan==null && !picking)Pick();
        if(code=='U' && plan==null && !picking){chosen=false;fixedPoint.Checked=false;ReportCardReading(-3);}
    }
    protected override void Open()
    {
        LoadSettings();
    }
    void Pick()
    {
        if(disabled) return;
        if(plan!=null || picking) { Stop("Выбор отменён"); return; }
        picking=true;
        clock.Restart();
        timer.Start();
        state.Text="Наведите курсор на цель. Esc отменяет выбор.";
        pick.Text="Отменить";
    }
    void Begin(Keys button)
    {
        if(disabled) return;
        if(picking) { Stop("Выбор отменён"); return; }
        if(plan!=null)
        {
            bool same=button==key;
            Stop("Остановлено");
            if(same) return;
        }
        LoadSettings();
        if(!ReleaseButton()) { state.Text="Windows отклонила отпускание кнопки."; return; }
        if(fixedPoint.Checked && !chosen) { Open(); state.Text="Сначала выберите точку."; return; }
        if(fixedPoint.Checked && !ValidPointWindow())
        {
            chosen=false;
            ReportCardReading(-3);
            state.Text="Окно точки закрыто или недоступно. Выберите точку снова.";
            return;
        }
        activationAfterRestore=false;
        activationFrom=GetForegroundWindow();
        focus=RootOwner(fixedPoint.Checked ? targetWindow : activationFrom);
        if(fixedPoint.Checked && RootOwner(GetForegroundWindow())!=focus)
        {
            if(IsIconic(targetWindow)) activationAfterRestore=ShowWindowAsync(targetWindow,9);
            SetForegroundWindow(targetWindow);
        }
        if(focus==IntPtr.Zero || focus==Handle)
        {
            Open();
            state.Text="Сначала перейдите в другое окно.";
            return;
        }
        rate.Commit(0);
        limit.Commit(0);
        seconds.Commit(0);
        plan=new ClickPlan(rate.Value,limit.Value,seconds.Value,doubleClick.Checked,SystemInformation.DoubleClickTime);
        key=button;
        shown=0;
        config.Enabled=false;
        waiting=true;
        state.Text="Отпустите сочетание для запуска.";
        if(plan.Rate>=16 && Environment.OSVersion.Platform==PlatformID.Win32NT)
            precise=timeBeginPeriod(1)==0;
        timer.Interval=plan.Rate>=16 ? 5 : 10;
        clock.Restart();
        timer.Start();
    }
    static bool Send(uint flags)
    {
        var input=new Input { mouse=new Mouse { flags=flags } };
        return SendInput(1,new[]{input},Marshal.SizeOf(typeof(Input)))==1;
    }
    bool ReleaseButton()
    {
        if(release==0) return true;
        if(!Send(release)) return false;
        release=0;
        return true;
    }
    void Stop(string reason)
    {
        ReportCardReading(-1);
        timer.Stop();
        clock.Stop();
        if(!ReleaseButton()) reason="Windows отклонила отпускание кнопки.";
        if(precise) { timeEndPeriod(1); precise=false; }
        timer.Interval=10;
        if(picking)
        {
            picking=false;
            if(!chosen) fixedPoint.Checked=false;
            pick.Text=chosen ? "X "+target.X+"    Y "+target.Y+"    ·    Изменить" : "Выбрать точку за 3 с";
        }
        waiting=false;
        config.Enabled=true;
        state.Text=reason+(plan==null ? "" : "   ·   Кликов "+plan.Sent);
        plan=null;
    }
    bool ValidPointWindow()
    {
        uint process;
        uint thread=GetWindowThreadProcessId(targetWindow,out process);
        return thread!=0 && thread==targetThread && process==targetProcess && IsWindowVisible(targetWindow) &&
            IsWindowEnabled(targetWindow) && RootOwner(targetWindow)!=Handle;
    }

    void TickClicks()
    {
        long ms=clock.ElapsedMilliseconds;
        if(Down(Keys.Escape) || HotkeyDown(Keys.F8))
        {
            Stop("Остановлено");
            return;
        }
        if(picking)
        {
            if(ms<3000)
            {
                state.Text="Наведите курсор на цель. Осталось "+(3-ms/1000)+" с. Esc отменяет выбор.";
                return;
            }
            var point=Cursor.Position;
            var hit=GetAncestor(WindowFromPoint(point),2);
            if(hit==IntPtr.Zero || hit==Handle) { Stop("Выберите точку за пределами автокликера."); return; }
            var local=point;
            uint process;
            uint thread=GetWindowThreadProcessId(hit,out process);
            if(thread==0 || RootOwner(hit)==Handle || !ScreenToClient(hit,ref local))
            {
                Stop("Не удалось привязать точку к окну.");
                return;
            }
            target=point;
            targetClient=local;
            targetWindow=hit;
            targetProcess=process;
            targetThread=thread;
            targetDpi=TargetDpi(hit);
            chosen=true;
            fixedPoint.Checked=true;
            Stop("Точка сохранена до выключения модуля.");
            ReportCardReading(-2);
            return;
        }
        if(plan==null)
        {
            Stop("Завершено");
            return;
        }
        if(waiting)
        {
            // Toggle mode should never send a Ctrl+Alt+click while the
            // activation chord is still pressed.
            if(!HotkeyReleased(key))
            {
                if(ms>5000) Stop("Клавиши не отпущены.");
                return;
            }
            if(fixedPoint.Checked && RootOwner(GetForegroundWindow())!=focus)
            {
                if(activationAfterRestore && !IsIconic(targetWindow) && GetForegroundWindow()==activationFrom)
                {
                    activationAfterRestore=false;
                    SetForegroundWindow(targetWindow);
                }
                if(ms>1700) Stop("Windows не активировала выбранное окно.");
                return;
            }
            waiting=false;
            clock.Restart();
            ms=0;
        }
        if(release!=0)
        {
            if(!plan.ReleaseDue(ms)) return;
            if(!ReleaseButton()) { Stop("Windows отклонила отпускание кнопки."); return; }
            plan.Released(ms);
        }
        if(plan.Done(ms)) { Stop("Достигнут лимит"); return; }
        if(!plan.Due(ms) || CurrentModifiers()!=0) return;
        var destination=Cursor.Position;
        if(fixedPoint.Checked)
        {
            if(!ValidPointWindow() || IsIconic(targetWindow) || RootOwner(GetForegroundWindow())!=focus)
            {
                Stop("Выбранное окно больше не активно.");
                return;
            }
            destination=ScalePoint(targetClient,targetDpi,TargetDpi(targetWindow));
            if(!ClientToScreen(targetWindow,ref destination) ||
               GetAncestor(WindowFromPoint(destination),2)!=targetWindow)
            {
                Stop("Выбранная точка перекрыта или вышла за пределы окна.");
                return;
            }
        }
        IntPtr active=GetForegroundWindow(),window=GetAncestor(WindowFromPoint(destination),2);
        if(!ClickPlan.AcceptTarget(lockFocus.Checked,Handle,focus,active,window,
            RootOwner(active),RootOwner(window)))
        {
            Stop("Курсор или фокус вышел за пределы окна.");
            return;
        }
        if(fixedPoint.Checked && (!SetCursorPos(destination.X,destination.Y) || Cursor.Position!=destination))
        {
            Stop("Точка недоступна");
            return;
        }
        uint down=key==Keys.F6 ? 2u : 8u;
        if(!Send(down))
        {
            Stop("Windows отклонила нажатие. Проверьте права окна.");
            return;
        }
        release=down*2;
        plan.Count(ms);
        if(plan.Sent==1 || ms-shown>=200)
        {
            ReportCardReading(plan.Sent);
            state.Text=(down==2 ? "ЛКМ" : "ПКМ")+"   ·   "+plan.Sent+"   ·   "+ms/1000+" с";
            shown=(int)ms;
        }
    }
}
