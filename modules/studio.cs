using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Web.Script.Serialization;

partial class Tool : Orbit
{
    const int BaseHeight=388;
    static readonly string DefaultFolder=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),"sTools");
    string Folder=DefaultFolder;
    static readonly int[] Delays={0,3,5,10};
    static readonly string FileName=Path.Combine(Root,"studio.json");
    static readonly int[] Rates={15,24,30,60};
    sealed class Preferences
    {
        public string Display,Camera,Microphone,Folder;
        public int Rate=2,Resolution=1,Countdown=-1;
        public bool Mic,Inset,Delay=true,SystemAudio,TrayOnly,Cover;
    }
    readonly MediaChoice sourceKind=new MediaChoice("Источник",116,"Экран","Окно"),
        monitor=new MediaChoice("Выберите источник",289),
        cameras=new MediaChoice("Камера",289,"Без камеры"),
        microphones=new MediaChoice("Микрофон",289,"По умолчанию"),
        delay=new MediaChoice("Обратный отсчёт",192,"Сразу","Отсчёт 3 с","Отсчёт 5 с","Отсчёт 10 с"),
        size=new MediaChoice("Разрешение",139,"До 720p","До 1080p","Исходное"),
        rate=new MediaChoice("Частота",140,"15 к/с","24 к/с","30 к/с","60 к/с");
    readonly MediaCheck sound=new MediaCheck("Микрофон",143),
        cover=new MediaCheck("Скрывать камеру жестом",292),
        bake=new MediaCheck("Камера в видео",191),
        system=new MediaCheck("Звук Windows",161),
        trayOnly=new MediaCheck("Скрыть панель записи",208);
    readonly Label micLabel=MediaStyle.Label("Вход",116);
    readonly Label state=new Label{Dock=DockStyle.Bottom,Height=50,ForeColor=MediaStyle.Sub,
        TextAlign=ContentAlignment.MiddleLeft,Padding=new Padding(5,0,5,0)};
    readonly FlowLayoutPanel controls=MediaStyle.Row();
    readonly MediaButton area,start,pause,recent,open,folderButton;
    readonly Timer ticker=new Timer{Interval=140};
    readonly ToolTip hint=new ToolTip{AutoPopDelay=12000};
    readonly Stopwatch countdown=new Stopwatch();
    Preferences settings=new Preferences();
    StudioCommands commands;
    StudioOverlay overlay;
    StudioEditor editor;
    StudioFeed feed;
    Recording recording;
    System.Threading.EventWaitHandle recordingIndicator;
    NotifyIcon tray;
    ContextMenuStrip trayMenu;
    ToolStripLabel trayStats;
    Rectangle selection,capture;
    StudioWindow selectedWindow;
    Screen[] screens=new Screen[0];
    Size output;
    int frequency,camera,countdownSeconds;
    StudioMeter.Reading previousDesktop,previousCamera;
    double measuredAt;
    bool overloaded;
    string statistics;
    long markedUntil;
    bool markerAccepted;
    bool countdownActive,selecting,stopping,draining,initial=true;
    string last,file,rateText="Запуск…",details,warning;

    public Tool()
    {
        Text="sTools · Студия записи";
        Size=new Size(704,BaseHeight);
        MinimumSize=new Size(685,BaseHeight);
        var run=MediaStyle.Row();
        var library=MediaStyle.Row();
        controls.Controls.AddRange(new Control[]{sourceKind,monitor,
            area=Button("Область",105,Pick),Button("Обновить",103,Devices),
            MediaStyle.Label("Качество",116),size,rate,delay,
            MediaStyle.Label("Камера",116),cameras,bake,
            MediaStyle.Label("Запись",116),sound,system,trayOnly,micLabel,microphones,cover});
        foreach(int end in new[]{3,7,10,14,16}) controls.SetFlowBreak(controls.Controls[end],true);
        run.Padding=new Padding(1,10,1,6);
        start=Button(StartLabel(),CompactHotkey(Keys.F10).Length>16 ? 344 : 243,Toggle,true);
        pause=Button("Пауза",132,()=>Pause(false));
        run.Controls.AddRange(new Control[]{start,pause});
        library.Controls.AddRange(new Control[]{
            open=Button("Открыть проект",164,SelectProject),
            recent=Button("Последний проект",165,()=>Edit(last)),
            folderButton=Button("Папка",111,OpenProjectsFolder),
            Button("Сменить папку",145,ChooseFolder)});
        Controls.AddRange(new Control[]{state,library,run,controls});
        hint.SetToolTip(bake,"Записать отдельную дорожку камеры. В редакторе её можно переместить или скрыть. Иначе камера остаётся только на панели.");
        hint.SetToolTip(cameras,"В модуле «Камера» разрешите передачу в «Студию» в группе «Передача в приложения».");
        hint.SetToolTip(sound,"Записать выбранный микрофон на отдельную дорожку.");
        hint.SetToolTip(system,"Записать все звуки устройства вывода Windows по умолчанию, включая уведомления.");
        hint.SetToolTip(trayOnly,"Скрыть панель во время записи. Управлять можно в трее или горячими клавишами.");
        hint.SetToolTip(cover,"Закройте объектив на полсекунды и откройте. Повторите для возврата картинки. Вход sTools использует команды из модуля «Камера».");
        hint.SetToolTip(sourceKind,"Выберите рабочий стол или отдельное окно. Запись окна остановится при его сворачивании или закрытии.");
        hint.SetToolTip(start,"Пауза · "+HotkeyLabel(Keys.F8)+" · Приблизить под курсором · "+HotkeyLabel(Keys.Z));
        hint.SetToolTip(size,"Исходное разрешение ограничено 3840 × 2160. Размер кадра всегда чётный.");
        hint.SetToolTip(area,"Выделите прямоугольник мышью. Повторное нажатие вернёт весь экран.");
        State("Запись откроется в отдельном редакторе.");
        try
        {
            if (File.Exists(FileName) && new FileInfo(FileName).Length<65536)
                settings=new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(FileName))??new Preferences();
            if(!String.IsNullOrEmpty(settings.Folder))Folder=LocalFolder(settings.Folder);
            FolderChanged();
        }
        catch(Exception ex) { State("Проверьте папку записи. "+ex.Message); }
        rate.SelectedIndex=settings.Rate;size.SelectedIndex=settings.Resolution;
        system.Checked=settings.SystemAudio;trayOnly.Checked=settings.TrayOnly;
        delay.SelectedIndex=settings.Countdown<0?(settings.Delay?1:0):Math.Min(3,settings.Countdown);
        sound.CheckedChanged+=delegate{MicrophoneRow();};
        sound.Checked=settings.Mic;bake.Checked=settings.Inset;cover.Checked=settings.Cover;
        MicrophoneRow();
        cameras.SelectedIndexChanged+=delegate{bake.Enabled=cameras.SelectedIndex>0;MicrophoneRow();};
        sourceKind.SelectedIndexChanged+=delegate{if(!initial)Safe(Sources);};
        monitor.SelectedIndexChanged+=delegate{
            if (!initial)
            {
                selection=Rectangle.Empty;area.Text="Область";
                if(sourceKind.SelectedIndex==1)
                    State("Захватывается одно окно. При его сворачивании или закрытии запись завершится.");
                else State("Запись откроется в отдельном редакторе.");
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
    void MicrophoneRow()
    {
        micLabel.Visible=microphones.Visible=sound.Checked;
        cover.Visible=cameras.SelectedIndex>=2;
        double scale=size.Width/139.0;
        // Include the custom title bar and status row after toggling the microphone
        // or camera. Windows applies the minimum to the *outer* form.
        int target=(int)Math.Ceiling((BaseHeight+(sound.Checked?41:0)+(cameras.SelectedIndex>=2?38:0))*scale);
        bool compact=Height<=MinimumSize.Height+26*scale;
        MinimumSize=new Size((int)Math.Round(685*scale),target);
        if(WindowState==FormWindowState.Normal && (compact || Height<target))Height=target;
    }
    internal static string LocalFolder(string path)
    {
        if(String.IsNullOrWhiteSpace(path) || path.Length<3 || path.Length>190 ||
           !Char.IsLetter(path[0]) || path[1]!=':' || path[2]!='\\' || path.IndexOf('"')>=0 ||
           path.IndexOf(':',2)>=0 || path.Any(Char.IsControl))
            throw new InvalidDataException("Выберите локальную папку с коротким путём.");
        string full=Path.GetFullPath(path);
        var drive=new DriveInfo(Path.GetPathRoot(full));
        if(drive.DriveType!=DriveType.Fixed && drive.DriveType!=DriveType.Removable)
            throw new InvalidDataException("Для записи выберите локальный диск.");
        return full;
    }
    void FolderChanged()
    {
        last=Directory.Exists(Folder)?Directory.EnumerateFiles(Folder,"*.strec").Where(p=>new FileInfo(p).Length>=40)
            .OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault():null;
        hint.SetToolTip(folderButton,Folder);
    }
    void ChooseFolder()
    {
        if(recording!=null || selecting || countdownActive)return;
        selecting=true;Available();
        try
        {
            using(var dialog=new FolderBrowserDialog{Description="Папка для проектов студии",SelectedPath=Folder})
            {
                if(dialog.ShowDialog(this)!=DialogResult.OK)return;
                string path=LocalFolder(dialog.SelectedPath);
                if(!Directory.Exists(path))throw new DirectoryNotFoundException("Папка недоступна.");
                Folder=path;
                FolderChanged();Save();
                State("Папка записей · "+Folder);
            }
        }
        finally{selecting=false;Available();}
    }
    string StartLabel()
    {
        string label=recording==null?"Записать":"Стоп";
        return EffectiveKey(Keys.F10)==Keys.None?label:label+" · "+CompactHotkey(Keys.F10);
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
        Hotkey(Keys.F10,()=>Safe(Toggle));
        Hotkey(Keys.F8,()=>Safe(()=>Pause(false)));
        Hotkey(Keys.Z,()=>Safe(Mark));
        if (Environment.OSVersion.Platform==PlatformID.Win32NT)
            commands=new StudioCommands(this,Accept,text=>Post(()=>State(text)));
    }
    void OpenProjectsFolder()
    {
        Directory.CreateDirectory(Folder);
        Process.Start("explorer.exe","\""+Folder+"\"");
    }

    protected override void CatalogAction(char code,int hostPid)
    {
        // Explicit pause/finish only. Never toggle an idle recorder on.
        if(code=='R' && recording==null && !countdownActive && !selecting && !draining)Safe(Toggle);
        else if(code=='P')Accept(2);
        else if(code=='X')Accept(3);
        else if(code=='L' && last!=null && File.Exists(last))Safe(()=>Edit(last));
        else if(code=='F')Safe(OpenProjectsFolder);
        else if(recording==null && !countdownActive && !selecting && !draining && editor==null)
            Safe(()=>QuickSetup(code));
    }
    void QuickSetup(char code)
    {
        if(screens.Length==0)Devices();
        MediaChoice choices;
        switch(code)
        {
            case 'S':case 'W':
                sourceKind.SelectedIndex=code=='S'?0:1;
                Sources();
                choices=monitor;
                break;
            case 'A':
                sourceKind.SelectedIndex=0;
                selection=Rectangle.Empty;
                Pick();
                return;
            case 'Q':choices=size;break;
            case 'H':choices=rate;break;
            case 'C':choices=cameras;break;
            case 'M':choices=microphones;break;
            case 'U':system.Checked=!system.Checked;Save();return;
            default:return;
        }
        choices.ShowChoices(Cursor.Position,delegate{
            if(code=='M')sound.Checked=true;
            Save();
        });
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
            if(sourceKind.SelectedIndex==0 && monitor.SelectedIndex>=0 && monitor.SelectedIndex<screens.Length)
                settings.Display=screens[monitor.SelectedIndex].DeviceName;
            settings.Camera=cameras.SelectedItem as string;
            settings.Rate=rate.SelectedIndex;settings.Resolution=size.SelectedIndex;
            settings.Mic=sound.Checked;settings.Inset=bake.Checked;
            settings.Cover=cover.Checked;
            settings.Microphone=microphones.SelectedIndex>0?microphones.SelectedItem as string:null;
            settings.SystemAudio=system.Checked;settings.TrayOnly=trayOnly.Checked;
            settings.Countdown=delay.SelectedIndex;settings.Delay=settings.Countdown>0;
            settings.Folder=Folder==DefaultFolder?null:Folder;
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
    void Sources()
    {
        var old=monitor.SelectedItem as StudioWindow;
        bool windows=sourceKind.SelectedIndex==1;
        area.Enabled=!windows;
        selection=Rectangle.Empty;area.Text="Область";
        if(!windows)
        {
            monitor.Set(screens.Select((s,i)=>(s.Primary?"Основной экран":"Экран "+(i+1))+
                " · "+s.Bounds.Width+" × "+s.Bounds.Height),Array.FindIndex(screens,s=>s.DeviceName==settings.Display));
            return;
        }
        monitor.Set(new[]{"Выберите окно"},0);
        var list=StudioWindow.List();
        int selected=old==null?-1:list.FindIndex(x=>x.Handle==old.Handle);
        monitor.Set(new object[]{"Выберите окно"}.Concat(list),selected+1);
        if(list.Count==0)State("Нет доступных окон. Разверните нужное окно и обновите список.");
    }
    void Devices()
    {
        if (recording!=null || selecting || countdownActive) return;
        if(!initial) Save();
        initial=true;
        screens=Screen.AllScreens.OrderByDescending(s=>s.Primary).ToArray();
        Sources();
        var list=new List<string>{"Без камеры",StudioVideo.Title};
        if (Environment.OSVersion.Platform==PlatformID.Win32NT)
            try { list.AddRange(VideoInput.Names()); }
            catch(Exception e) { State("Без камеры. "+e.GetBaseException().Message); }
        cameras.Set(list,list.IndexOf(settings.Camera));
        var input=new List<string>{"По умолчанию"};
        input.AddRange(StudioMicrophone.Names());
        int selected=input.IndexOf(settings.Microphone);
        if(selected<0 && settings.Microphone!=null && sound.Checked)
        {
            sound.Checked=false;
            State("Выбранный микрофон отключён. Проверьте вход перед записью.");
        }
        microphones.Set(input,Math.Max(0,selected));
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
        if (!Visible)Open();
        Prepare(false);
    }
    bool Accept(int command)
    {
        if (stopping || draining || selecting || editor!=null || !Enabled) return false;
        try
        {
            if(command==3)
            {
                if(countdownActive){CancelCountdown();return true;}
                if(recording==null)return false;
                StopRecording();return true;
            }
            if(countdownActive)return false;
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
        bool app=!gesture && sourceKind.SelectedIndex==1;
        selectedWindow=app?monitor.SelectedItem as StudioWindow:null;
        if(app && selectedWindow==null)throw new InvalidOperationException("Выберите окно для записи.");
        if(!gesture && !app && (monitor.SelectedIndex<0 || monitor.SelectedIndex>=screens.Length))
            throw new InvalidOperationException("Проверьте подключение монитора.");
        capture=gesture ? Screen.PrimaryScreen.Bounds :
            app?selectedWindow.Area():selection.IsEmpty?screens[monitor.SelectedIndex].Bounds:selection;
        if (!app && !SystemInformation.VirtualScreen.Contains(capture))throw new InvalidOperationException("Выберите экран заново.");
        output=OutputSize(capture,size.SelectedIndex);
        frequency=Rates[rate.SelectedIndex];
        // The camera is already active in the gestures module. Never open it a
        // second time on devices whose driver disallows concurrent sessions.
        camera=CameraSource(cameras.SelectedIndex,gesture);
        Directory.CreateDirectory(Folder);
        Save();
        countdownSeconds=Delays[Math.Max(0,delay.SelectedIndex)];
        if(gesture)countdownSeconds=Math.Max(3,countdownSeconds);
        if (countdownSeconds==0) { BeginSession();return; }
        countdownActive=true;
        details=gesture?"Жест «Коза» · основной экран":"Отсчёт до записи";
        details+=sound.Checked?system.Checked?" · микрофон и Windows":" · с микрофоном":
            system.Checked?" · звук Windows":" · без звука";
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
            int seconds=countdownSeconds-(int)(countdown.ElapsedMilliseconds/1000);
            if (seconds>0) State(details+"   ·   "+seconds+" с   ·   Esc — отменить");
            else { countdownActive=false;countdown.Stop();BeginSession(); }
        }
        else UpdateStats();
    }
    void BeginSession()
    {
        file=Path.Combine(Folder,DateTime.Now.ToString("yyyyMMdd-HHmmss-fff")+".strec");
        details=selectedWindow==null?"DXGI":"Окно Windows";warning=null;markedUntil=0;
        rateText="Запуск…";
        try
        {
            overlay=new StudioOverlay(new Point(capture.X+16,capture.Y+16),sound.Checked,camera!=-1,
                ()=>Safe(()=>Pause(false)),()=>Safe(StopRecording),()=>Safe(Mute),
                system.Checked?(Action)(()=>Safe(MuteWindows)):null);
            bool protectedWindow=!trayOnly.Checked && overlay.Protect();
            if(protectedWindow)
            {
                overlay.Show();
                protectedWindow=overlay.Protected();
                if(!protectedWindow)overlay.Hide();
            }
            if (camera!=-1 && (protectedWindow || bake.Checked))
            {
                feed=new StudioFeed(camera,frequency,output,bake.Checked,
                    protectedWindow?new FrameMailbox(this,overlay.Camera.Present):null,
                    message=>Post(()=>warning=message),cover.Checked);
            }
            if(!protectedWindow)
            {
                FallbackTray();
                if(!trayOnly.Checked)warning="Панель не скрывается от захвата. Управление перенесено в трей.";
            }
            Hide();
            recording=new Recording(file,capture,output,frequency,sound.Checked,bake.Checked?feed:null,
                message=>Post(()=>details=message),()=>Post(Finished),system.Checked,
                sound.Checked && microphones.SelectedIndex>0?microphones.SelectedItem as string:null,
                selectedWindow,protectedWindow?overlay.Bounds:Rectangle.Empty);
            if(protectedWindow)
            {
                overlay.LocationChanged+=delegate{if(recording!=null)recording.Exclude(overlay.Bounds);};
                overlay.SizeChanged+=delegate{if(recording!=null)recording.Exclude(overlay.Bounds);};
            }
            try{recordingIndicator=RecordingIndicator.Start();}
            catch(Exception e){warning="Жест остановки недоступен. "+e.GetBaseException().Message;}
            ResetStats();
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
        trayStats=new ToolStripLabel("Запуск…"){TextAlign=ContentAlignment.MiddleLeft};
        trayMenu.Items.Add(trayStats);
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("Пауза / Продолжить",null,delegate{Safe(()=>Pause(false));});
        if(sound.Checked) trayMenu.Items.Add("Микрофон",null,delegate{Safe(Mute);});
        if(system.Checked)trayMenu.Items.Add("Звук Windows",null,delegate{Safe(MuteWindows);});
        trayMenu.Items.Add("Остановить запись",null,delegate{Safe(StopRecording);});
        tray=new NotifyIcon{Icon=Icon??SystemIcons.Application,Text="sTools · Идёт запись",
            Visible=true,ContextMenuStrip=trayMenu};
        tray.MouseClick+=(s,e)=>{if(e.Button==MouseButtons.Left)trayMenu.Show(Cursor.Position);};
        tray.ShowBalloonTip(2200,"sTools · Запись",trayOnly.Checked?"Запись началась. Управление в трее.":
                            "Панель не скрывается от захвата. Управляйте записью в трее.",
                            ToolTipIcon.Info);
    }
    void Pause(bool onlyPause)
    {
        if (recording==null || draining) return;
        recording.Pause(onlyPause || !recording.Paused);
        Text=recording.Paused?"sTools · На паузе":"sTools · Идёт запись";
        ResetStats();
        Available();UpdateStats();
    }
    void Mute()
    {
        if (recording==null || draining || !sound.Checked) return;
        recording.Mute();
        UpdateStats();
    }
    void MuteWindows()
    {
        if(recording==null || draining || !system.Checked)return;
        recording.MuteWindows();UpdateStats();
    }
    void Mark()
    {
        if(recording==null || draining || recording.Paused)return;
        markerAccepted=recording.Mark();
        markedUntil=Stopwatch.GetTimestamp()+Stopwatch.Frequency;
        UpdateStats();
    }
    void ResetStats()
    {
        measuredAt=recording.Elapsed.TotalSeconds;
        previousDesktop=recording.Meter.Sample();
        previousCamera=feed==null ? new StudioMeter.Reading() : feed.Meter.Sample();
        rateText="Запуск…";statistics=null;overloaded=false;
    }
    void UpdateStats()
    {
        if (recording==null || overlay==null || draining) return;
        var elapsed=recording.Elapsed;
        string time=elapsed.ToString(@"hh\:mm\:ss");
        double seconds=elapsed.TotalSeconds-measuredAt;
        if (!recording.Paused && seconds>=1)
        {
            var sample=recording.Meter.Sample();
            var screen=sample.Since(previousDesktop);
            previousDesktop=sample;
            measuredAt=elapsed.TotalSeconds;
            overloaded=screen.Overloaded;
            statistics=screen.Line("Экран",seconds,true);
            rateText=screen.Speed(seconds);
            if(feed!=null)
            {
                var now=feed.Meter.Sample();
                var video=now.Since(previousCamera);
                previousCamera=now;
                bool track=bake.Checked;
                statistics+=Environment.NewLine+video.Line("Камера",seconds,track);
                if(track)
                {
                    rateText+=" / "+video.Speed(seconds);
                    overloaded|=video.Overloaded;
                }
            }
            rateText+=" к/с";
        }
        string info=output.Width+" × "+output.Height+" · цель "+frequency+" к/с · "+details;
        if(statistics!=null)info+=Environment.NewLine+statistics;
        if(overloaded)info+=Environment.NewLine+"Кадры пропускаются. Снизьте разрешение или частоту.";
        if(!String.IsNullOrEmpty(warning))info+=Environment.NewLine+warning;
        string label=Stopwatch.GetTimestamp()<markedUntil?(markerAccepted?"Метка":"Нет метки"):rateText;
        overlay.SetStats(time,label,recording.Paused,recording.Muted,info,recording.WindowsMuted,overloaded);
        if(trayStats!=null && trayStats.Text!=info)trayStats.Text=info;
        if (tray!=null) tray.Text="sTools · "+(recording.Paused?"Пауза":"Запись")+" "+time+
                                   (recording.Muted?" · микрофон выкл.":"")+(recording.WindowsMuted?" · звук выкл.":"");
        State(time+"   ·   "+rateText+"   ·   "+info);
    }
    void StopRecording()
    {
        if (recording==null || draining) return;
        draining=true;
        CloseIndicator();
        recording.Stop();
        Available();
        if (overlay!=null) overlay.SetStats("Готово","Запись…",false,recording.Muted,"Сохранение проекта");
        State("Сохраняю запись…");
    }
    void CloseIndicator()
    {
        if(recordingIndicator==null)return;
        recordingIndicator.Reset();
        recordingIndicator.Dispose();
        recordingIndicator=null;
    }
    void ReleaseSession()
    {
        CloseIndicator();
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
        trayStats=null;
    }
    void Finished()
    {
        if (recording==null || stopping) return;
        ticker.Stop();
        string error=recording.Error;
        int samples=recording.Samples;
        double seconds=recording.Elapsed.TotalSeconds;
        var saved=recording.Meter.Sample();
        string actual=seconds>.1 ? "Экран "+saved.Speed(seconds) : "";
        if(seconds>.1 && feed!=null && bake.Checked)actual+=" · камера "+feed.Meter.Sample().Speed(seconds);
        if(seconds>.1)actual+=" к/с";
        int missed=saved.Dropped+(feed==null ? 0 : feed.Meter.Sample().Dropped);
        if(missed>0)actual+=" · пропущено "+missed;
        ReleaseSession();
        draining=false;Text="sTools · Студия записи";
        if (samples>0) last=file;
        Available();Reveal();
        if (samples==0) {State(error??"В проекте нет кадров.");return;}
        State(error??warning??("Записано новых кадров экрана "+saved.Fresh+" · "+actual));
        Edit(last,error??warning??(missed>0?actual:null));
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
