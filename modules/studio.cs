using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Web.Script.Serialization;

class Tool : Orbit
{
    static readonly string Folder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),"sTools");
    static readonly string FileName=Path.Combine(Root,"studio.json");
    static readonly int[] Rates={15,24,30,60};
    sealed class Preferences
    {
        public string Display,Camera;
        public int Rate=2,Resolution=1;
        public bool Mic,Inset,Delay=true;
    }
    readonly MediaChoice monitor=new MediaChoice("Выберите экран",289),
        cameras=new MediaChoice("Камера",289,"Без камеры"),
        size=new MediaChoice("Разрешение",139,"До 720p","До 1080p","Исходное"),
        rate=new MediaChoice("Частота",140,"15 к/с","24 к/с","30 к/с","60 к/с");
    readonly MediaCheck sound=new MediaCheck("Микрофон",153),
        bake=new MediaCheck("Камера в видео",191),
        delay=new MediaCheck("Отсчёт 3 с",150,true);
    readonly Label state=new Label{Dock=DockStyle.Bottom,Height=50,ForeColor=MediaStyle.Sub,
        TextAlign=ContentAlignment.MiddleLeft,Padding=new Padding(5,0,5,0)};
    readonly FlowLayoutPanel controls=MediaStyle.Row();
    readonly MediaButton area,start,pause,recent,open;
    readonly Timer ticker=new Timer{Interval=140};
    readonly ToolTip hint=new ToolTip{AutoPopDelay=12000};
    readonly Stopwatch countdown=new Stopwatch(),fpsClock=new Stopwatch();
    Preferences settings=new Preferences();
    StudioCommands commands;
    StudioOverlay overlay;
    StudioEditor editor;
    StudioFeed feed;
    Recording recording;
    NotifyIcon tray;
    ContextMenuStrip trayMenu;
    Rectangle selection,capture;
    Screen[] screens=new Screen[0];
    Size output;
    int frequency,camera,frames;
    bool countdownActive,selecting,stopping,draining,initial=true;
    string last,file,rateText="Запуск…",details,warning;

    public Tool()
    {
        Text="sTools · Студия записи";
        Size=new Size(704,363);
        MinimumSize=new Size(685,356);
        var run=MediaStyle.Row();
        var library=MediaStyle.Row();
        controls.Controls.AddRange(new Control[]{MediaStyle.Label("Источник",116),monitor,
            area=Button("Область",105,Pick),Button("Обновить",103,Devices),
            MediaStyle.Label("Качество",116),size,rate,delay,
            MediaStyle.Label("Камера",116),cameras,bake,
            MediaStyle.Label("Звук",116),sound});
        foreach(int end in new[]{3,7,10}) controls.SetFlowBreak(controls.Controls[end],true);
        run.Padding=new Padding(1,10,1,6);
        start=Button(StartLabel(),243,Toggle,true);
        pause=Button("Пауза",132,()=>Pause(false));
        run.Controls.AddRange(new Control[]{start,pause});
        library.Controls.AddRange(new Control[]{
            open=Button("Открыть проект",164,SelectProject),
            recent=Button("Последний проект",165,()=>Edit(last)),
            Button("Папка записей",161,delegate{
                Directory.CreateDirectory(Folder);
                Process.Start("explorer.exe","\""+Folder+"\"");
            })});
        Controls.AddRange(new Control[]{state,library,run,controls});
        hint.SetToolTip(bake,"Добавить камеру в правый нижний угол записи. Без этого переключателя она видна только на панели.");
        hint.SetToolTip(cameras,"Для видео с эффектами разрешите передачу в «Студию» на вкладке «Вывод» модуля «Камера».");
        hint.SetToolTip(sound,"Использовать микрофон Windows по умолчанию.");
        hint.SetToolTip(size,"Исходное разрешение ограничено 3840 × 2160. Размер кадра всегда чётный.");
        hint.SetToolTip(area,"Выделите прямоугольник мышью. Повторное нажатие вернёт весь экран.");
        State("Запись откроется в отдельном редакторе.");
        try
        {
            if (File.Exists(FileName) && new FileInfo(FileName).Length<65536)
                settings=new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(FileName))??new Preferences();
            if (Directory.Exists(Folder))
                last=Directory.EnumerateFiles(Folder,"*.strec").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        }
        catch(Exception ex) { State("Проверьте папку записи. "+ex.Message); }
        rate.SelectedIndex=settings.Rate;size.SelectedIndex=settings.Resolution;
        sound.Checked=settings.Mic;bake.Checked=settings.Inset;delay.Checked=settings.Delay;
        cameras.SelectedIndexChanged+=delegate{ bake.Enabled=cameras.SelectedIndex>0; };
        monitor.SelectedIndexChanged+=delegate{
            if (!initial)
            {
                selection=Rectangle.Empty;area.Text="Область";
                State("Запись откроется в отдельном редакторе.");
            }
        };
        ticker.Tick+=delegate{
            try { Tick(); }
            catch(Exception e) { StopRecording();State(e.GetBaseException().Message); }
        };
        VisibleChanged+=delegate { if (!Visible && countdownActive) CancelCountdown(); };
        FormClosing+=delegate { if (!stopping) Save(); };
        Available();
    }
    string StartLabel()
    {
        string label=recording==null?"Записать":"Стоп";
        return EffectiveKey(Keys.F10)==Keys.None?label:label+" · "+HotkeyLabel(Keys.F10);
    }
    MediaButton Button(string label,int width,Action run,bool primary=false)
    {
        return new MediaButton(label,width,()=>Safe(run),primary);
    }
    void Safe(Action call)
    {
        try { call(); }
        catch(Exception ex) { State(ex.Message); }
    }
    void State(string value)
    {
        MediaStyle.Status(state,value);
        hint.SetToolTip(state,value);
    }
    void Post(Action callback)
    {
        if (stopping) return;
        try { BeginInvoke((Action)delegate{ if (!stopping && !IsDisposed) Safe(callback); }); }
        catch (InvalidOperationException) { if (!stopping && IsHandleCreated && !IsDisposed) throw; }
    }
    void Available()
    {
        bool free=recording==null && !countdownActive && !selecting && !draining;
        controls.Enabled=open.Enabled=free;
        start.Enabled=!draining && !selecting;
        pause.Visible=recording!=null;
        pause.Enabled=recording!=null && !draining;
        recent.Enabled=free && last!=null && File.Exists(last);
        bake.Enabled=cameras.SelectedIndex>0;
        pause.Text=recording!=null && recording.Paused?"Продолжить":"Пауза";
        start.Text=draining?"Завершаю…":countdownActive?"Отмена":StartLabel();
    }
    protected override void StartModule()
    {
        Hotkey(Keys.F10,Toggle);
        if (Environment.OSVersion.Platform==PlatformID.Win32NT)
            commands=new StudioCommands(this,Accept,text=>Post(()=>State(text)));
    }
    protected override void Open()
    {
        if (editor!=null) {editor.ActivateEditor();return;}
        if (recording!=null && overlay!=null && overlay.Visible) {overlay.Activate();return;}
        Reveal();
        if (recording==null && !countdownActive && screens.Length==0) Devices();
    }
    protected override void StopModule() { Shutdown(); }
    void Shutdown()
    {
        if(stopping) return;
        stopping=true;ticker.Stop();Save();
        if (commands!=null) commands.Dispose();
        if (editor!=null) editor.Shutdown();
        ReleaseSession();
    }
    void Save()
    {
        if(initial) return;
        string tmp=FileName+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            settings.Display=monitor.SelectedIndex>=0 && monitor.SelectedIndex<screens.Length ?
                screens[monitor.SelectedIndex].DeviceName:null;
            settings.Camera=cameras.SelectedItem as string;
            settings.Rate=rate.SelectedIndex;settings.Resolution=size.SelectedIndex;
            settings.Mic=sound.Checked;settings.Inset=bake.Checked;settings.Delay=delay.Checked;
            File.WriteAllText(tmp,new JavaScriptSerializer().Serialize(settings));
            if(File.Exists(FileName)) File.Replace(tmp,FileName,null); else File.Move(tmp,FileName);
        }
        catch(Exception ex) { State("Не сохранены настройки. "+ex.Message); }
        finally
        {
            try { if(File.Exists(tmp)) File.Delete(tmp); }
            catch(Exception ex) { State(ex.Message); }
        }
    }
    void Devices()
    {
        if (recording!=null || selecting || countdownActive) return;
        if(!initial) Save();
        initial=true;
        screens=Screen.AllScreens.OrderByDescending(s=>s.Primary).ToArray();
        monitor.Set(screens.Select((s,i)=>(s.Primary?"Основной экран":"Экран "+(i+1))+
            " · "+s.Bounds.Width+" × "+s.Bounds.Height),Array.FindIndex(screens,s=>s.DeviceName==settings.Display));
        selection=Rectangle.Empty;area.Text="Область";
        var list=new List<string>{"Без камеры",StudioVideo.Title};
        if (Environment.OSVersion.Platform==PlatformID.Win32NT)
            try { list.AddRange(VideoInput.Names()); }
            catch(Exception e) { State("Без камеры. "+e.GetBaseException().Message); }
        cameras.Set(list,list.IndexOf(settings.Camera));
        initial=false;
        Available();
    }
    void Pick()
    {
        if (!selection.IsEmpty)
        {
            selection=Rectangle.Empty;area.Text="Область";
            State("Будет записан весь выбранный экран.");
            return;
        }
        selecting=true;Available();Hide();
        try
        {
            using(var selector=new Selector())
            {
                if (selector.ShowDialog()!=DialogResult.OK) return;
                selection=selector.Chosen;
                area.Text="Сбросить";
                State("Область записи · "+selection.Width+" × "+selection.Height);
            }
        }
        finally { selecting=false;Available();if(!stopping)Reveal(); }
    }
    void Toggle()
    {
        if (stopping || selecting || draining || editor!=null) return;
        if (countdownActive) {CancelCountdown();return;}
        if (recording!=null) {StopRecording();return;}
        if (!Visible) {Open();return;}
        Prepare(false);
    }
    bool Accept(int command)
    {
        if (stopping || draining || selecting || countdownActive || editor!=null || !Enabled) return false;
        try
        {
            if(command==2)
            {
                if(recording==null) return false;
                Pause(true);return true;
            }
            if(command!=1 || recording!=null) return false;
            Open();
            Prepare(true);
            return true;
        }
        catch(Exception ex) {State(ex.Message);return false;}
    }
    internal static Size OutputSize(Rectangle area,int format)
    {
        int maxW=format==2?3840:format==1?1920:1280;
        int maxH=format==2?2160:format==1?1080:720;
        double scale=Math.Min(1,Math.Min(maxW/(double)area.Width,maxH/(double)area.Height));
        int w=(int)(area.Width*scale)&~1,h=(int)(area.Height*scale)&~1;
        if(w<16 || h<16) throw new InvalidOperationException("Слишком узкая область записи.");
        return new Size(w,h);
    }
    internal static int CameraSource(int choice,bool gesture)
    {
        if(choice==1)return StudioVideo.Source;
        return gesture || choice<2?-1:choice-2;
    }
    void Prepare(bool gesture)
    {
        if(screens.Length==0) Devices();
        if (monitor.SelectedIndex<0 || monitor.SelectedIndex>=screens.Length)
            throw new InvalidOperationException("Проверьте подключение монитора.");
        capture=gesture ? Screen.PrimaryScreen.Bounds :
            selection.IsEmpty?screens[monitor.SelectedIndex].Bounds:selection;
        if (!SystemInformation.VirtualScreen.Contains(capture)) throw new InvalidOperationException("Выберите экран заново.");
        output=OutputSize(capture,size.SelectedIndex);
        frequency=Rates[rate.SelectedIndex];
        // The camera is already active in the gestures module. Never open it a
        // second time on devices whose driver disallows concurrent sessions.
        camera=CameraSource(cameras.SelectedIndex,gesture);
        Directory.CreateDirectory(Folder);
        Save();
        if (!gesture && !delay.Checked) { BeginSession();return; }
        countdownActive=true;
        details=gesture?"Жест V · основной экран":"Отсчёт до записи";
        details+=sound.Checked?" · с микрофоном":" · без звука";
        countdown.Restart();ticker.Start();Available();Tick();
    }
    void CancelCountdown()
    {
        countdownActive=false;countdown.Stop();ticker.Stop();Available();
        State("Запись отменена.");
    }
    void Tick()
    {
        if (countdownActive)
        {
            if (!Visible || WindowState==FormWindowState.Minimized) {CancelCountdown();return;}
            int seconds=3-(int)(countdown.ElapsedMilliseconds/1000);
            if (seconds>0) State(details+"   ·   "+seconds+" с   ·   Esc — отменить");
            else { countdownActive=false;countdown.Stop();BeginSession(); }
        }
        else UpdateStats();
    }
    void BeginSession()
    {
        file=Path.Combine(Folder,DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+".strec");
        details="DXGI";warning=null;frames=0;
        rateText="Запуск…";
        try
        {
            overlay=new StudioOverlay(new Point(capture.X+16,capture.Y+16),sound.Checked,camera!=-1,
                ()=>Safe(()=>Pause(false)),()=>Safe(StopRecording),()=>Safe(Mute));
            bool protectedWindow=overlay.Protect();
            if (camera!=-1)
            {
                feed=new StudioFeed(camera,frequency,output,bake.Checked,
                    new FrameMailbox(this,overlay.Camera.Present),message=>Post(()=>warning=message));
            }
            if (protectedWindow) {overlay.Show();Hide();}
            else
            {
                FallbackTray();
                WindowState=FormWindowState.Minimized;
                warning="Панель не скрывается от захвата. Управление перенесено в трей.";
            }
            recording=new Recording(file,capture,output,frequency,sound.Checked,bake.Checked?feed:null,
                message=>Post(()=>details=message),()=>Post(Finished));
            fpsClock.Restart();
            ticker.Start();
            Text="sTools · Идёт запись";
            Available();UpdateStats();
        }
        catch
        {
            ticker.Stop();
            ReleaseSession();Available();Reveal();
            throw;
        }
    }
    void FallbackTray()
    {
        trayMenu=new ContextMenuStrip();
        trayMenu.Items.Add("Пауза / Продолжить",null,delegate{Safe(()=>Pause(false));});
        if(sound.Checked) trayMenu.Items.Add("Микрофон",null,delegate{Safe(Mute);});
        trayMenu.Items.Add("Остановить запись",null,delegate{Safe(StopRecording);});
        tray=new NotifyIcon{Icon=Icon??SystemIcons.Application,Text="sTools · Идёт запись",
            Visible=true,ContextMenuStrip=trayMenu};
        tray.MouseClick+=(s,e)=>{if(e.Button==MouseButtons.Left)trayMenu.Show(Cursor.Position);};
        tray.ShowBalloonTip(2200,"sTools · Запись","Панель не скрывается от захвата. Управляйте записью в трее.",
                            ToolTipIcon.Info);
    }
    void Pause(bool onlyPause)
    {
        if (recording==null || draining) return;
        recording.Pause(onlyPause || !recording.Paused);
        Text=recording.Paused?"sTools · На паузе":"sTools · Идёт запись";
        frames=recording.Encoded;fpsClock.Restart();
        Available();UpdateStats();
    }
    void Mute()
    {
        if (recording==null || draining || !sound.Checked) return;
        recording.Mute();
        UpdateStats();
    }
    void UpdateStats()
    {
        if (recording==null || overlay==null || draining) return;
        var elapsed=recording.Elapsed;
        string time=elapsed.ToString(@"hh\:mm\:ss");
        if (fpsClock.ElapsedMilliseconds>=900)
        {
            int captured=recording.Encoded;
            rateText=Math.Round((captured-frames)/fpsClock.Elapsed.TotalSeconds,1)+" к/с";
            frames=captured;
            fpsClock.Restart();
        }
        int missed=Math.Max(0,(int)(elapsed.TotalSeconds*frequency)-recording.Encoded);
        string info=details+"   ·   "+output.Width+" × "+output.Height+
            "   ·   пропущено "+missed+"   ·   новых кадров "+recording.Updates;
        if (!String.IsNullOrEmpty(warning)) info+="   ·   "+warning;
        overlay.SetStats(time,rateText,recording.Paused,recording.Muted,info);
        if (tray!=null) tray.Text="sTools · "+(recording.Paused?"Пауза":"Запись")+" "+time+
                                   (recording.Muted?" · микрофон выкл.":"");
        State(time+"   ·   "+rateText+"   ·   "+info);
    }
    void StopRecording()
    {
        if (recording==null || draining) return;
        draining=true;
        recording.Stop();
        Available();
        if (overlay!=null) overlay.SetStats("Готово","Запись…",false,recording.Muted,"Сохранение проекта");
        State("Сохраняю запись…");
    }
    void ReleaseSession()
    {
        var current=recording;recording=null;
        if (current!=null) current.Dispose();
        if (feed!=null)
        {
            try { feed.Dispose(); }
            catch(Exception ex) {warning=ex.GetBaseException().Message;}
            feed=null;
        }
        if (overlay!=null) {overlay.Dispose();overlay=null;}
        if (tray!=null) {tray.Visible=false;tray.Dispose();tray=null;}
        if (trayMenu!=null) {trayMenu.Dispose();trayMenu=null;}
    }
    void Finished()
    {
        if (recording==null || stopping) return;
        ticker.Stop();
        string error=recording.Error;
        int samples=recording.Samples;
        double seconds=recording.Elapsed.TotalSeconds;
        string actual=seconds>.1?Math.Round(samples/seconds,1)+" к/с":"";
        ReleaseSession();
        draining=false;Text="sTools · Студия записи";
        if (samples>0) last=file;
        Available();Reveal();
        if (samples==0) {State(error??"В проекте нет кадров.");return;}
        State(error??warning??("Запись завершена · "+samples+" кадров · "+actual));
        Edit(last,error??warning);
    }
    void SelectProject()
    {
        selecting=true;Available();
        try
        {
            using(var dialog=new OpenFileDialog{InitialDirectory=Folder,Filter="Проекты sTools|*.strec"})
            {
                if(dialog.ShowDialog(this)==DialogResult.OK) Edit(dialog.FileName);
            }
        }
        finally { selecting=false;Available(); }
    }
    void Edit(string path,string status=null)
    {
        if (editor!=null || recording!=null || countdownActive || stopping) return;
        var window=new StudioEditor(path,status);
        window.FormClosed+=delegate{
            editor=null;
            if(!stopping) {Available();Reveal();}
        };
        try
        {
            editor=window;
            window.ActivateEditor();
            last=path;
            Hide();
        }
        catch {editor=null;window.Dispose();throw;}
    }
    protected override bool ProcessCmdKey(ref Message msg,Keys key)
    {
        if(key==Keys.Escape && countdownActive) {CancelCountdown();return true;}
        return base.ProcessCmdKey(ref msg,key);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) {Shutdown();ticker.Dispose();hint.Dispose();}
        base.Dispose(disposing);
    }
}
