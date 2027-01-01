using System;
using System.IO;
using System.Linq;
using System.Drawing;
using System.Windows.Forms;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Web.Script.Serialization;

partial class Tool : Orbit
{
    const int WidthSide=394, FieldWidth=342;
    readonly string SettingsFile,Models;
    sealed class HardwareValue
    {
        public int Value;
        public bool Auto;
    }
    sealed partial class Settings
    {
        public string Device,DeviceId;
        public int Rate,Resolution=4,Preset=1,Engine=2,Vision,Turns,Zoom,Mode,Blur=48,Photo;
        public bool BoostBlur;
        public int Diffusion=45,Separation=50,EdgeStability=50,DepthAmount=75;
        public int Exposure,Contrast=5,Saturation=9,Warmth,Detail=35,Noise=43,Shadows=16,Highlights=-8;
        public int Temporal=42,QualityVersion;
        public bool AutoWhite=true,Protect=true,ProtectSkin=true;
        public bool Mirror=true,Enabled=true,Auto=true,Cover,Palm,Victory,Fist,Shush,Horns,KeepTray,ShareStudio;
        public List<string> Photos=new List<string>();
        public Dictionary<string,HardwareValue> Controls=new Dictionary<string,HardwareValue>();
    }

    readonly MediaChoice devices=new MediaChoice("Выберите камеру",224),
        rate=new MediaChoice("Частота",90,"30 к/с","60 к/с"),
        size=new MediaChoice("Вход",141,"Вход · 720p","Вход · 1080p","Вход · 1440p","Вход · 2160p","Вход · как у драйвера"),
        orientation=new MediaChoice("Поворот",86,"0°","90°","180°","270°"),
        zoom=new MediaChoice("Масштаб",90,"100 %","125 %","150 %","175 %","200 %"),
        engine=new MediaChoice("Обработка",94,"GPU","CPU","Авто"),
        ai=new MediaChoice("Фон и жесты",94,"GPU","CPU"),
        preset=new MediaChoice("Профиль",FieldWidth,"Без коррекции","Естественный","Мягкий свет","Контровой свет",
                                   "Слабый свет","Детализация","Свои настройки"),
        mode=new MediaChoice("Фон",FieldWidth,"Исходный фон","Удалить фон","Размыть фон","Заменить фон"),
        photos=new MediaChoice("Выберите изображение",FieldWidth);
    readonly MediaCheck mirror=new MediaCheck("Зеркало",128,true),
        improve=new MediaCheck("Коррекция",159), auto=new MediaCheck("Автосвет по центру",FieldWidth,true),
        balance=new MediaCheck("Автобаланс белого",FieldWidth,true),
        protect=new MediaCheck("Смягчить пересветы",FieldWidth,true),
        protectSkin=new MediaCheck("Сохранить цвет кожи",FieldWidth,true),
        cover=new MediaCheck("Закрыть объектив",FieldWidth), shush=new MediaCheck("Тшш · микрофон",FieldWidth),
        horns=new MediaCheck("Коза · начать запись",FieldWidth),
        palm=new MediaCheck("Ладонь",FieldWidth),victory=new MediaCheck("Два пальца",FieldWidth),
        fist=new MediaCheck("Кулак · остановить запись",FieldWidth);
    readonly MediaSlider exposure=new MediaSlider("Освещение",-40,40,0,FieldWidth),
        contrast=new MediaSlider("Контраст",-60,60,0,FieldWidth),
        saturation=new MediaSlider("Насыщенность",-100,100,0,FieldWidth),
        warmth=new MediaSlider("Температура",-100,100,0,FieldWidth),
        detail=new MediaSlider("Детализация",0,100,0,FieldWidth),
        noise=new MediaSlider("Шум в кадре",0,100,0,FieldWidth),
        temporal=new MediaSlider("Шум между кадрами",0,100,0,FieldWidth),
        shadows=new MediaSlider("Тени",-80,80,0,FieldWidth),
        highlights=new MediaSlider("Светлые области",-80,80,0,FieldWidth),
        blur=new MediaSlider("Радиус размытия",5,100,48,FieldWidth),
        diffusion=new MediaSlider("Рассеивание",0,100,45,FieldWidth,"%"),
        separation=new MediaSlider("Отделение фона",0,100,50,FieldWidth,"%"),
        edgeStability=new MediaSlider("Стабильность края",0,100,50,FieldWidth,"%"),
        depthAmount=new MediaSlider("Глубина",0,100,75,FieldWidth,"%");
    readonly MediaCheck boostBlur=new MediaCheck("Усилить размытие",FieldWidth);
    int BlurPower {get{return boostBlur.Checked?diffusion.Value:0;}}
    readonly CameraPreview preview=new CameraPreview{Placeholder="Камера выключена",AccessibleName="Предпросмотр камеры"};
    readonly MediaChoice inspect=new MediaChoice("Лупа",82,"×1","×2","×4");
    bool splitPreview;
    readonly List<string> deviceIds=new List<string>();
    readonly Label state=new Label{Dock=DockStyle.Bottom,Height=46,ForeColor=MediaStyle.Sub,
        TextAlign=ContentAlignment.MiddleLeft,Padding=new Padding(5,0,5,0)},
        stats=new Label{Dock=DockStyle.Fill,AutoSize=false,ForeColor=MediaStyle.Sub,Padding=new Padding(5,0,0,0),
            TextAlign=ContentAlignment.MiddleLeft};
    readonly Panel metrics=new Panel{Dock=DockStyle.Top,Height=32};
    readonly CameraGroup[] pages=new CameraGroup[7];
    readonly FlowLayoutPanel recovery=MediaStyle.Row();
    readonly MediaButton start,refresh,privacy,shot,compare,add,remove,handDownload,personDownload;
    readonly Stopwatch clock=new Stopwatch();
    readonly ToolTip hint=new ToolTip{AutoPopDelay=12000};
    readonly System.Windows.Forms.Timer saveTimer=new System.Windows.Forms.Timer{Interval=420};
    readonly System.Windows.Forms.Timer fpsTimer=new System.Windows.Forms.Timer{Interval=1000};
    readonly MediaSlider[] sliders;
    Settings config;
    CameraPipeline session;
    FrameMailbox mailbox;
    CancellationTokenSource download;
    int generation,revision,frames;
    bool initial=true,applying,hidden,sending,personInstalled,handsInstalled,faceInstalled;
    string empty="Камера выключена";
    string telemetryRate="",shownFormat="",shownRate="";
    int measuredWidth;
    Action<int> revealSettings;
    Func<bool> dismissSettings;

    public Tool():this(Root){}
    Tool(string root)
    {
        SettingsFile=Path.Combine(root,"camera.json");
        Models=Path.Combine(root,"camera-models");
        Text="sTools · Камера";
        Size=new Size(1184,778);
        MinimumSize=new Size(872,570);
        hint.Popup+=delegate(object sender,PopupEventArgs e)
        {
            var choice=e.AssociatedControl as MediaChoice;
            if(choice!=null && choice.MenuOpen)e.Cancel=true;
        };
        foreach(var choice in new[]{size,rate,orientation,zoom,engine,ai,preset,mode,targetMode,qualityMode})
            choice.Click+=delegate{hint.Hide(choice);};
        sliders=new[]{exposure,contrast,saturation,warmth,shadows,highlights,noise,detail,temporal};
        var top=MediaStyle.Row();
        var body=new Panel{Dock=DockStyle.Fill};
        var settings=new Panel{Visible=false,Padding=new Padding(10),BackColor=MintTheme.Card,
            BorderStyle=BorderStyle.FixedSingle};
        CreateWorkbench(settings);
        refresh=Button("Обновить",99,RefreshDevices);
        start=Button("Включить",112,Toggle,true);
        devices.Width=191;
        size.Width=129;
        refresh.Width=92;
        profiles.Width=148;
        saveView.Width=144;
        top.Controls.AddRange(new Control[]{devices,size,rate,refresh,profiles,saveView});
        var tools=new TableLayoutPanel{Dock=DockStyle.Bottom,Height=49,ColumnCount=2,RowCount=1,Padding=new Padding(0,5,0,0)};
        tools.ColumnStyles.Add(new ColumnStyle(SizeType.Percent,100));
        tools.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        privacy=Button(PrivacyTitle(),222,Black);
        shot=Button("Снимок",92,()=>Snapshot(true));
        compare=Button("До / после",117,ToggleComparison);
        var captureTools=MediaStyle.Row();
        captureTools.Dock=DockStyle.None;
        captureTools.Anchor=AnchorStyles.Left;
        captureTools.AutoSize=true;
        captureTools.WrapContents=false;
        var pictureTools=MediaStyle.Row();
        pictureTools.Dock=DockStyle.None;
        pictureTools.Anchor=AnchorStyles.Right;
        pictureTools.AutoSize=true;
        pictureTools.WrapContents=false;
        int opened=-1;
        Action placeSettings=delegate{
            if(!settings.Visible)return;
            int width=Math.Min(ThemePixels(WidthSide+22),body.ClientSize.Width);
            int bottom=tools.Top-ThemePixels(6);
            int height=Math.Min(ThemePixels(490),Math.Max(0,bottom-metrics.Bottom));
            settings.SetBounds(body.ClientSize.Width-width,bottom-height,width,height);
        };
        var settingsHeader=MediaStyle.Row();
        MediaButton frame=null,processing=null;
        Action closeSettings=delegate{
            var anchor=opened==FrameSection?frame:processing;
            settings.Hide();
            frame.Highlighted=processing.Highlighted=false;
            opened=-1;
            anchor.Focus();
        };
        var close=Button("Закрыть",97,closeSettings);
        revealSettings=delegate(int index){
            if(settings.Visible){Jump(index);return;}
            opened=index;
            frame.Highlighted=index==FrameSection;
            processing.Highlighted=!frame.Highlighted;
            foreach(var group in pages)group.SetExpanded(false);
            settings.Show();
            placeSettings();
            settings.BringToFront();
            close.Focus();
            Jump(index);
        };
        Action<int> toggleSettings=delegate(int index){
            if(settings.Visible && opened==index){closeSettings();return;}
            if(settings.Visible)closeSettings();
            revealSettings(index);
        };
        frame=Button("Кадр",86,()=>toggleSettings(FrameSection));
        processing=Button("Обработка",122,()=>toggleSettings(BackgroundSection));
        dismissSettings=delegate{
            if(!settings.Visible)return false;
            closeSettings();
            return true;
        };
        settingsHeader.Controls.AddRange(new Control[]{MediaStyle.Label("Настройки камеры",255,34),close});
        settings.Controls.Add(settingsHeader);
        settingsHeader.SendToBack();
        // Keep the frame settings over the preview while leaving the toolbar usable.
        body.Layout+=delegate{placeSettings();};
        tools.LocationChanged+=delegate{placeSettings();};
        tools.SizeChanged+=delegate{placeSettings();};
        captureTools.Controls.AddRange(new Control[]{start,compare});
        pictureTools.Controls.AddRange(new Control[]{frame,processing,shot});
        tools.Controls.Add(captureTools,0,0);
        tools.Controls.Add(pictureTools,1,0);
        hint.SetToolTip(compare,"Перетягивайте границу на кадре. В звонок и запись идёт только результат.");
        inspect.SelectedIndexChanged+=delegate{preview.Zoom(1<<Math.Max(0,inspect.SelectedIndex));};
        preview.ZoomChanged=delegate(int level){inspect.SelectedIndex=level==4?2:level==2?1:0;};
        hint.SetToolTip(inspect,"Колесо мыши приближает участок под курсором. Масштаб предпросмотра не меняет видео.");
        metrics.Controls.Add(stats);
        recovery.Visible=false;
        recovery.Dock=DockStyle.Bottom;
        var release=Button("Освободить камеру",191,ReleaseCamera,true);
        hint.SetToolTip(release,"Перезапустить только выбранную камеру в Windows. Видео в других программах временно прервётся. Потребуется подтверждение Windows.");
        recovery.Controls.Add(release);
        body.Controls.AddRange(new Control[]{preview,metrics,tools,recovery,state,insight,top,settings});
        settings.BringToFront();
        Controls.AddRange(new Control[]{body,profileForm});
        AppearanceChanged+=delegate{
            foreach(var group in pages)group.RefreshColors();
            placeSettings();
            Reflow();
        };

        pages[FrameSection].Body.Controls.AddRange(new Control[]{mirror,orientation,zoom,privacy,inspect});
        pages[ColorSection].Body.Controls.AddRange(new Control[]{improve,preset,auto,exposure,shadows,
            highlights,contrast,protect,balance,warmth,saturation,protectSkin,
            Help("Дважды нажмите на шкалу, чтобы сбросить значение.")});
        pages[BackgroundSection].Body.Controls.AddRange(new Control[]{
            personDownload=Button("Загрузить фон · 5,9 МБ",FieldWidth,()=>Fetch(false)),
            mode,blur,boostBlur,diffusion,separation,edgeStability});
        AddEffect(BackgroundSection,Effect.Depth);
        pages[BackgroundSection].Body.Controls.AddRange(new Control[]{depthAmount,
            blurHint=Help("Отделение убирает лишнее за спиной. Стабильность сглаживает край. На больших значениях он медленнее реагирует на движение."),
            photos,add=Button("Добавить",126,AddPicture),remove=Button("Убрать",130,RemovePicture),
            transparencyHint=Help("После удаления фона PNG сохраняет прозрачность. В звонке и на экране фон чёрный.")});
        pages[GestureSection].Body.Controls.AddRange(new Control[]{
            Help("Время удержания настраивается отдельно для каждого жеста. Для повтора сначала уберите руку."),
            cover,waitCover,Help("Закройте объектив и уберите руку. Повторите, чтобы вернуть изображение."),
            handDownload=Button("Загрузить жесты",FieldWidth,()=>Fetch(true)),
            palm,waitPalm,Help("Удерживайте поднятую ладонь. Повторите, чтобы вернуть изображение."),
            shush,waitShush,Help("Палец у губ переключает микрофон Windows. Для распознавания нужен только кадр."),
            victory,waitVictory,Help("Покажите V. Снимок с камеры откроется в редакторе."),
            horns,waitHorns,Help("Указательный палец и мизинец запускают запись экрана. Включите «Студию записи» в каталоге."),
            fist,waitFist,Help("Чтобы завершить запись, сожмите кулак в стороне от лица. Лицо должно оставаться в кадре."),
            new GesturePairGuide(FieldWidth)});
        CreateVirtualPanel(pages[OutputSection].Body);
        ClearHardware();
        CreateResolutionPanel(pages[ProcessingSection].Body);
        hint.SetToolTip(ai,"Распознавание человека и руки выполняет Windows ML.");
        string timingHint="Если режим недоступен, приоритет «Кадры» сохраняет частоту, «Качество» — размер. Настройка устройства действует при подключении.";
        hint.SetToolTip(size,"Вход с камеры. Размер выхода выбирается над настройками. "+timingHint);
        hint.SetToolTip(rate,timingHint);
        hint.SetToolTip(shot,"Открыть кадр в редакторе «Снимки»");
        hint.SetToolTip(remove,"Убрать фон из списка. Оригинал файла останется на диске.");
        hint.SetToolTip(exposure,"20 делений соответствуют одной ступени экспозиции.");
        hint.SetToolTip(engine,"Авто использует Direct3D 11. При медленной обработке без фона сравнит скорость с CPU.");
        hint.SetToolTip(auto,"Коррекция света по центру. Выдержка объектива регулируется ниже в настройках датчика.");
        hint.SetToolTip(balance,"Оценивать оттенок освещения по нейтральным участкам изображения.");
        hint.SetToolTip(protect,"Плавно смягчает самые светлые участки, сохраняя различия между ними.");
        hint.SetToolTip(protectSkin,"Меньшая поправка баланса белого и насыщенности для тёплых тонов кожи.");
        hint.SetToolTip(temporal,"Усреднение соседних кадров на неподвижных участках. При смене сцены история очищается.");
        hint.SetToolTip(noise,"Сглаживание мелкого шума в пределах текущего кадра.");
        hint.SetToolTip(detail,"Подчеркнуть мелкие детали. Контрастные границы и шум усиливаются меньше.");
        hint.SetToolTip(privacy,"Скрывает картинку в sTools и звонках через sTools Camera. Камера продолжает работать для жестов.");
        privacy.Enabled=shot.Enabled=start.Enabled=compare.Enabled=false;
        ShowTelemetry("Предпросмотр в sTools","");
        State("При закрытии окна устройство освобождается. Настройки сохраняются.");
        LoadConfig();
        Wire();
        LoadViews();
        CheckModels();
        Availability();
        initial=false;
        body.SizeChanged+=delegate{
            if(body.Width!=measuredWidth)ShowTelemetry(shownFormat,shownRate);
        };
        Shown+=delegate{ShowTelemetry(shownFormat,shownRate);};
        VisibleChanged+=delegate{
            if (!Visible) { ++recoveryToken; HideCamera(); }
            else if(session!=null)
            {
                if(quickOwner){quickOwner=false;ConfigureStudio();}
                Configure(false);
            }
        };
        bool minimized=false;
        Resize+=delegate{
            bool next=WindowState==FormWindowState.Minimized;
            if(minimized==next)return;
            minimized=next;
            if(minimized && broadcast==null && !SharingVideo)Disconnect();
            else if(session!=null)Configure(false);
        };
    }
    protected override bool ProcessCmdKey(ref Message message,Keys key)
    {
        if(key==Keys.Escape && dismissSettings!=null && dismissSettings())return true;
        return base.ProcessCmdKey(ref message,key);
    }
    static Label Help(string value)
    {
        var label=MediaStyle.Label(value,FieldWidth,64);
        label.Margin=new Padding(6,0,3,7);
        Action resize=delegate{
            var measure=TextRenderer.MeasureText(label.Text,label.Font,new Size(Math.Max(32,label.Width-8),600),
                TextFormatFlags.WordBreak|TextFormatFlags.NoPrefix);
            int height=measure.Height+5;
            if(label.Height!=height)label.Height=height;
        };
        label.FontChanged+=delegate{resize();};label.SizeChanged+=delegate{resize();};
        label.TextChanged+=delegate{resize();};
        resize();
        return label;
    }
    MediaButton Button(string text,int width,Action run,bool primary=false)
    {
        return new MediaButton(text,width,delegate{
            try { run(); }
            catch(Exception e) { State(e.GetBaseException().Message); }
        },primary);
    }
    void State(string value)
    {
        MediaStyle.Status(state,value);
        hint.SetToolTip(state,value);
    }
    string PrivacyTitle()
    {
        return (hidden?"Вернуть кадр":"Чёрный кадр")+
               (EffectiveKey(Keys.F9)==Keys.None?"":" · "+HotkeyLabel(Keys.F9));
    }
    void SelectTab(int index)
    {
        revealSettings(index);
    }
    void LoadConfig()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                if (new FileInfo(SettingsFile).Length>262144) throw new InvalidDataException("Слишком большой файл настроек.");
                config=new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(SettingsFile));
            }
        }
        catch(Exception ex) { State("Проверьте настройки камеры. "+ex.Message); }
        if (config==null) config=new Settings();
        var c=config;
        if (c.QualityVersion==0)
        {
            // Existing custom profiles must keep their manual white point.
            if (c.Preset==6 || c.Preset==0) {c.AutoWhite=c.Protect=c.ProtectSkin=false;c.Temporal=0;}
            else if(c.Preset==4)c.Temporal=92;
            else if(c.Preset==5)c.Temporal=24;
        }
        if (c.Controls==null) c.Controls=new Dictionary<string,HardwareValue>();
        if (c.Photos==null) c.Photos=new List<string>();
        c.Photos=c.Photos.Where(BackdropMixer.Local).Distinct(StringComparer.OrdinalIgnoreCase).Take(100).ToList();
        LoadValues(c);
    }
    void LoadValues(Settings c)
    {
        rate.SelectedIndex=c.Rate;size.SelectedIndex=c.Resolution;preset.SelectedIndex=c.Preset;
        improve.Checked=c.Enabled;mirror.Checked=c.Mirror;auto.Checked=c.Auto;
        engine.SelectedIndex=c.Engine;ai.SelectedIndex=c.Vision;
        orientation.SelectedIndex=c.Turns;zoom.SelectedIndex=c.Zoom;
        exposure.Value=c.Exposure;contrast.Value=c.Contrast;saturation.Value=c.Saturation;
        warmth.Value=c.Warmth;detail.Value=c.Detail;noise.Value=c.Noise;
        shadows.Value=c.Shadows;highlights.Value=c.Highlights;
        balance.Checked=c.AutoWhite;protect.Checked=c.Protect;
        temporal.Value=c.Temporal;protectSkin.Checked=c.ProtectSkin;
        mode.SelectedIndex=c.Mode;blur.Value=c.Blur;
        boostBlur.Checked=c.BoostBlur;diffusion.Value=c.Diffusion;
        separation.Value=c.Separation;edgeStability.Value=c.EdgeStability;depthAmount.Value=c.DepthAmount;
        shareStudio.Checked=c.ShareStudio;keepTray.Checked=c.KeepTray;cover.Checked=c.Cover;shush.Checked=c.Shush;horns.Checked=c.Horns;palm.Checked=c.Palm;
        victory.Checked=c.Victory;fist.Checked=c.Fist;LoadDelays(c);
        PhotoList(c.Photo);
        LoadResolution();
    }
    void Save()
    {
        saveTimer.Stop();
        if (initial) return;
        var c=config;
        if (devices.SelectedItem!=null)
        {
            c.Device=devices.SelectedItem.ToString();
            c.DeviceId=DeviceId;
        }
        c.Rate=rate.SelectedIndex;c.Resolution=size.SelectedIndex;c.Preset=preset.SelectedIndex;
        c.Enabled=improve.Checked;c.Mirror=mirror.Checked;c.Auto=auto.Checked;
        c.Engine=engine.SelectedIndex;c.Vision=ai.SelectedIndex;
        c.Turns=orientation.SelectedIndex;c.Zoom=zoom.SelectedIndex;
        c.Exposure=exposure.Value;c.Contrast=contrast.Value;c.Saturation=saturation.Value;
        c.Warmth=warmth.Value;c.Detail=detail.Value;c.Noise=noise.Value;
        c.Shadows=shadows.Value;c.Highlights=highlights.Value;
        c.AutoWhite=balance.Checked;c.Protect=protect.Checked;c.Temporal=temporal.Value;
        c.ProtectSkin=protectSkin.Checked;c.QualityVersion=1;
        SaveResolution();
        c.Mode=mode.SelectedIndex;c.Blur=blur.Value;c.Photo=photos.SelectedIndex;
        c.BoostBlur=boostBlur.Checked;c.Diffusion=diffusion.Value;
        c.Separation=separation.Value;c.EdgeStability=edgeStability.Value;c.DepthAmount=depthAmount.Value;
        c.ShareStudio=shareStudio.Checked;c.KeepTray=keepTray.Checked;c.Cover=cover.Checked;c.Shush=shush.Checked;c.Horns=horns.Checked;c.Palm=palm.Checked;
        c.Victory=victory.Checked;c.Fist=fist.Checked;SaveDelays(c);
        string tmp=SettingsFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.WriteAllText(tmp,new JavaScriptSerializer().Serialize(c));
            if (File.Exists(SettingsFile)) File.Replace(tmp,SettingsFile,null);
            else File.Move(tmp,SettingsFile);
        }
        catch(Exception ex) { State("Не удалось сохранить настройки камеры. "+ex.Message); }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch(Exception ex) { State("Не удалён временный файл настроек. "+ex.Message); }
        }
    }
    void Wire()
    {
        fpsTimer.Tick+=delegate{ Measure(); };
        saveTimer.Tick+=delegate{ Save(); };
        keepTray.CheckedChanged+=delegate{ OutputControls(); Save(); };
        shareStudio.CheckedChanged+=delegate{ ConfigureStudio(); Configure(false); Save(); };
        foreach (var choice in new[]{devices,size,rate,engine})
            choice.SelectedIndexChanged+=delegate{ Changed(false); };
        foreach (var choice in new[]{ai,orientation,zoom,mode,photos})
            choice.SelectedIndexChanged+=delegate{ Changed(true); };
        foreach (var check in new[]{improve,cover})
            check.CheckedChanged+=delegate{ Changed(false); };
        foreach (var check in new[]{mirror,palm,victory,fist,shush,horns})
            check.CheckedChanged+=delegate{ Changed(true); };
        foreach(var option in new[]{auto,balance,protect,protectSkin})
            option.CheckedChanged+=delegate{ Adjusted(); };
        foreach (var slider in sliders)
            slider.ValueChanged+=delegate{ Adjusted(); };
        foreach(var delay in new[]{waitCover,waitPalm,waitShush,waitVictory,waitHorns,waitFist})
            delay.ValueChanged+=delegate{Changed(false);};
        foreach(var control in new[]{blur,diffusion,separation,edgeStability,depthAmount})
            control.ValueChanged+=delegate{ Changed(false); };
        boostBlur.CheckedChanged+=delegate{ Changed(false); };
        hint.SetToolTip(blur,"Размер размытия. Чем больше радиус, тем крупнее детали, которые исчезнут.");
        hint.SetToolTip(diffusion,"Сглаживает и крупные пятна цвета. При 100% фон почти однотонный.");
        hint.SetToolTip(separation,"Увеличьте, если в резком контуре остаются кресло и предметы. Уменьшите, если пропадают волосы или пальцы.");
        hint.SetToolTip(edgeStability,"Влево — быстрее реакция на движение. Вправо — меньше дрожит контур.");
        hint.SetToolTip(depthAmount,"Чем выше значение, тем сильнее размываются дальние предметы. Расстояния оценивает MiDaS.");
        preset.SelectedIndexChanged+=delegate
        {
            if (initial || applying || preset.SelectedIndex==6) return;
            applying=true;
            int[][] profiles={
                new[]{0,0,0,0,0,0,0,0,0},new[]{0,5,9,0,16,-8,43,35,42},
                new[]{4,-9,6,14,16,-20,60,10,54},new[]{7,4,11,-4,52,-42,35,38,38},
                new[]{15,-5,2,6,31,-16,82,16,92},new[]{0,8,7,0,10,-10,24,80,24}};
            int index=preset.SelectedIndex;
            auto.Checked=index!=0 && index!=5;
            balance.Checked=protect.Checked=protectSkin.Checked=index!=0;
            for (int i=0;i<sliders.Length;i++) sliders[i].Value=profiles[index][i];
            improve.Checked=index!=0;
            applying=false;
            Changed(false);
        };
    }
    void Adjusted()
    {
        if (initial || applying) return;
        applying=true;
        preset.SelectedIndex=6;
        improve.Checked=true;
        applying=false;
        Changed(false);
    }
    void Changed(bool reset)
    {
        if (initial || applying) return;
        saveTimer.Stop();saveTimer.Start();
        Availability();
        Configure(reset);
        RefreshResolutionPanel();
    }
    void CheckModels()
    {
        personInstalled=VisionModel.Person.Installed(Models);
        handsInstalled=VisionModel.Palm.Installed(Models) && VisionModel.Hand.Installed(Models);
        faceInstalled=PortraitEngine.FaceModel.Installed(Models);
        if(faceInstalled)readyModels.Add(PortraitEngine.FaceModel.FileName);
        else readyModels.Remove(PortraitEngine.FaceModel.FileName);
    }
    readonly Label transparencyHint,blurHint;
    void Availability()
    {
        bool person=personInstalled;
        bool hands=handsInstalled;
        handDownload.Visible=!hands || !faceInstalled;
        handDownload.Text=hands?"Загрузить модель лица · "+CameraAssets.Size(PortraitEngine.FaceModel.SizeBytes):
            "Загрузить жесты · "+CameraAssets.Size(VisionModel.Palm.SizeBytes+VisionModel.Hand.SizeBytes+
                (faceInstalled?0:PortraitEngine.FaceModel.SizeBytes));
        personDownload.Visible=!person;
        handDownload.Enabled=personDownload.Enabled=download==null;
        palm.Enabled=victory.Enabled=horns.Enabled=hands;
        shush.Enabled=fist.Enabled=hands && faceInstalled;
        DelayVisibility();
        mode.Enabled=person || mode.SelectedIndex!=0;
        transparencyHint.Visible=mode.SelectedIndex==(int)Backdrop.Remove;
        bool blurring=mode.SelectedIndex==(int)Backdrop.Blur;
        blur.Visible=boostBlur.Visible=blurHint.Visible=separation.Visible=blurring;
        edgeStability.Visible=mode.SelectedIndex>(int)Backdrop.Off;
        diffusion.Visible=blurring && boostBlur.Checked;
        RefreshDepthControl();
        photos.Visible=remove.Visible=add.Visible=mode.SelectedIndex==(int)Backdrop.Picture;
        remove.Enabled=photos.Enabled=photos.SelectedIndex>=0;
        engine.Enabled=true;
    }
    bool DepthApplies
    {
        get{return mode.SelectedIndex==(int)Backdrop.Blur || mode.SelectedIndex==(int)Backdrop.Off;}
    }
    void RefreshDepthControl()
    {
        depthAmount.Visible=DepthApplies && Selected(Effect.Depth) && Missing(Effect.Depth)==0;
    }
    async void Fetch(bool hands)
    {
        if (download!=null) return;
        var cancel=download=new CancellationTokenSource();
        Availability();
        State("Загружаю и проверяю файлы OpenCV Zoo…");
        try
        {
            await downloads.WaitAsync(cancel.Token);
            try
            {
                await Task.Run(delegate{
                    if (hands)
                    {
                        VisionModel.Palm.Fetch(Models,cancel.Token);
                        VisionModel.Hand.Fetch(Models,cancel.Token);
                        PortraitEngine.FaceModel.Fetch(Models,cancel.Token);
                    }
                    else VisionModel.Person.Fetch(Models,cancel.Token);
                },cancel.Token);
            }
            finally{downloads.Release();}
            if (!cancel.IsCancellationRequested)
            {
                CheckModels();
                State("Модели готовы. Обработка выполняется на этом компьютере.");
                Changed(true);
            }
        }
        catch(Exception e)
        {
            if (!cancel.IsCancellationRequested && !IsDisposed)
            {
                CheckModels();
                Changed(true);
                State("Не удалось получить модель. "+e.GetBaseException().Message);
            }
        }
        finally
        {
            cancel.Dispose();
            download=null;
            if (!IsDisposed) Availability();
        }
    }
    void PhotoList(int index)
    {
        var names=config.Photos.Select(Path.GetFileName).ToArray();
        photos.Set(names,index);
    }
    void AddPicture()
    {
        using (var dialog=new OpenFileDialog{Title="Добавить фон",Filter="Изображение|*.png;*.jpg;*.jpeg;*.bmp"})
        {
            if (dialog.ShowDialog(this)!=DialogResult.OK) return;
            string path=dialog.FileName;
            using (BackdropMixer.Load(path,64,36)) {}
            config.Photos.RemoveAll(p=>String.Equals(p,path,StringComparison.OrdinalIgnoreCase));
            if (config.Photos.Count>=100) throw new IOException("Сначала уберите один из ста фонов.");
            config.Photos.Insert(0,path);
            PhotoList(0);
        }
    }
    void RemovePicture()
    {
        if (photos.SelectedIndex<0) return;
        int index=photos.SelectedIndex;
        config.Photos.RemoveAt(index);
        applying=true;
        if (config.Photos.Count==0) mode.SelectedIndex=(int)Backdrop.Remove;
        PhotoList(index);
        applying=false;
        Changed(true);
    }
    protected override void StartModule()
    {
        BindCameraKeys();
        try{DirectRegistration.Cleanup();}
        catch(Exception ex){Console.Error.WriteLine("Завершение прошлого сеанса DirectShow. "+ex.Message);}
        quick=QuickCamera.Connect(this,QuickCommand);
    }
    protected override void BindCameraKeys()
    {
        privacy.Text=PrivacyTitle();
        Hotkey(Keys.F9,Black);
        Hotkey(Keys.F13,Black);
        Hotkey(Keys.F14,ToggleMicrophone);
        Hotkey(Keys.F15,()=>Snapshot(false));
        Hotkey(Keys.F16,()=>Command(1));
        Hotkey(Keys.F17,()=>Command(3));
    }
    protected override void Open()
    {
        Reveal();
        if (session==null && !recovering) RefreshDevices();
    }
    protected override void StopModule()
    {
        if(quick!=null){quick.Close();quick=null;}
        CloseSession();
    }
    void InputFailure(string reason)
    {
        Disconnect();
        recovery.Visible=DeviceId!=null;
        preview.Placeholder="Нет изображения";
        State(reason);
    }
    void CloseSession()
    {
        ++recoveryToken;
        Disconnect();
        if (download!=null) download.Cancel();
        if (saveTimer.Enabled) Save();
    }
    void RefreshDevices()
    {
        if (session!=null) return;
        string selected=devices.SelectedItem as string ?? config.Device;
        string id=DeviceId??config.DeviceId;
        try
        {
            deviceIds.Clear();
            var names=Environment.OSVersion.Platform==PlatformID.Win32NT?VideoInput.Names(deviceIds):new List<string>();
            int preferred=String.IsNullOrEmpty(id)?-1:deviceIds.IndexOf(id);
            devices.Set(names,preferred<0?names.IndexOf(selected):preferred);
            start.Enabled=devices.Enabled=names.Count>0;
            recovery.Visible=false;
            empty=start.Enabled ? "Камера готова" : "Нет подключённых камер";
            preview.Placeholder=empty;
            State(start.Enabled ? "Выберите камеру и нажмите «Включить». Настройки сохраняются." :
                "Подключите камеру, разрешите доступ в Windows и нажмите «Обновить».");
        }
        catch(Exception ex)
        {
            start.Enabled=false;
            InputFailure("Не удалось получить список камер. "+ex.GetBaseException().Message);
        }
    }
    void Toggle()
    {
        if(recovering)return;
        if (session!=null) { Disconnect(); return; }
        StartCamera(0);
    }
    Exception TryOpenCamera(int attempt)
    {
        if(session!=null || IsDisposed)return null;
        var name=devices.SelectedItem as string;
        if (String.IsNullOrEmpty(name)) { RefreshDevices(); return null; }
        if (name.IndexOf(VirtualCameraSession.Name,StringComparison.OrdinalIgnoreCase)>=0)
        {
            State("Выберите физическую камеру. sTools Camera служит для вывода в другие приложения.");
            return null;
        }
        recovery.Visible=false;
        int id=++generation;
        try
        {
            bool driverMode=size.SelectedIndex==4 && attempt==0;
            int height=driverMode?0:RetryHeight(CaptureHeight,attempt);
            session=new CameraPipeline(devices.SelectedIndex,attempt==0 && rate.SelectedIndex==1?60:30,
                height,Models,
                text=>Post(id,()=>State(text)),
                text=>Post(id,()=>CaptureFailed(text,attempt)),
                ()=>Post(id,()=>Gesture(Pose.Cover)),
                pose=>Post(id,()=>Gesture(pose)),DeviceId,attempt>0 || qualityMode.SelectedIndex==1,
                info=>Post(id,()=>ShowGesture(info)));
            devices.Enabled=size.Enabled=rate.Enabled=refresh.Enabled=false;
            start.Text="Отключить";
            privacy.Enabled=true;
            Size format=session.Input.Size;
            double actual=session.Input.NegotiatedRate;
            int fps=rate.SelectedIndex==1?60:30;
            if(!driverMode && (attempt>0 || format.Height!=CaptureHeight || format.Width!=CaptureHeight*16/9 || actual>0 && Math.Abs(actual-fps)>.75))
                State("Запрошено "+CaptureHeight+"p, "+fps+" к/с. Камера выдаёт "+format.Width+" × "+format.Height+
                    (actual>0?", "+actual.ToString("0.#")+"\u00a0к/с.":". Частота неизвестна."));
            else State("Изображение обрабатывается в sTools. Для звонков откройте «Передача видео».");
            RestoreHardware();
            session.CountFrames();frames=0;clock.Restart();
            fpsTimer.Start();
            if(!QuickOnly)ConfigureStudio();
            OutputControls();
            Configure(true);
            return null;
        }
        catch(Exception ex){return ex.GetBaseException();}
    }
    void Post(int id,Action callback)
    {
        try { BeginInvoke((Action)delegate{ if (!IsDisposed && generation==id && session!=null) callback(); }); }
        catch (InvalidOperationException) { if (IsHandleCreated && !IsDisposed) throw; }
    }
    void Black()
    {
        if (session==null) return;
        hidden=!hidden;
        privacy.Text=PrivacyTitle();
        OutputControls();
        Configure(true);
        State(hidden ? "Кадр скрыт. Камера остаётся активна. Для остановки нажмите «Отключить»." :
                       "Изображение включено.");
    }
    void ToggleComparison()
    {
        splitPreview=!splitPreview;
        compare.Highlighted=splitPreview;
        if(!splitPreview)preview.ClearReference();
        Configure(false);
    }
    void Configure(bool reset,bool original=false,bool freshDisplay=false)
    {
        if (session==null) return;
        SyncBroadcastFormat();
        var background=(Backdrop)mode.SelectedIndex;
        string path=photos.SelectedIndex<0?null:config.Photos[photos.SelectedIndex];
        bool missing=background==Backdrop.Picture && (path==null || !File.Exists(path));
        bool unavailable=background!=Backdrop.Off && !personInstalled;
        var previous=session.Current;
        var options=new CameraOptions{
            Background=background,Image=path,Blur=blur.Value,Diffusion=BlurPower,
            Separation=separation.Value,EdgeStability=edgeStability.Value,DepthAmount=depthAmount.Value,
            Turns=orientation.SelectedIndex,Zoom=100+25*zoom.SelectedIndex,Flip=mirror.Checked,
            Hidden=hidden || missing || unavailable};
        if(options.Hidden)CancelPendingSnapshot();
        bool cut=mailbox==null || options.RequiresCut(previous);
        bool newInput=cut || options.GeometryChanged(previous);
        if(newInput){revision++;reset=true;}
        if(quickOriginal!=original)freshDisplay=true;
        quickOriginal=original;
        if(reset)
        {
            report=new QualityReport();
            telemetryRate="";
        }
        // A gesture is posted independently from the preview. Invalidate
        // prior UI callbacks without restarting the models or virtual output.
        if(reset || freshDisplay)
        {
            if (mailbox!=null) mailbox.Dispose();
            mailbox=new FrameMailbox(this,(frame,before)=>{
                if (session==null || hidden) {frame.Dispose();if(before!=null)before.Dispose();return;}
                if(!splitPreview && before!=null){before.Dispose();before=null;}
                QuickFrame(frame);
                preview.Pair(frame,before);frames++;
                shot.Enabled=!sending && !awaitingShot;
                if(awaitingShot)CompletePendingSnapshot(frame);
            });
        }
        // Keep the last processed preview while a refinement model loads.
        // The basic mask, studio and call stay live on a settings-only change.
        if(cut || options.Hidden)
        {
            shot.Enabled=false;
            preview.Black=hidden;
            preview.Pair(null,null);
            preview.Placeholder=missing?"Выберите доступный фон":unavailable?"Загрузите модель фона":
                background==Backdrop.Off?"Подключение…":"Подготовка фона…";
        }
        var output=broadcast==null ? null : broadcast.Frames;
        if(output!=null)output.Update(revision,options.Hidden);
        if(studio!=null)studio.Update(revision,options.Hidden);
        bool compareOnly=original && output==null && !SharingVideo;
        options.Studio=studio;options.Output=output;options.Display=mailbox;
        options.Preview=quickPreview || Visible && WindowState!=FormWindowState.Minimized || awaitingShot;
        options.Revision=revision;options.Cover=cover.Checked;
        options.Hardware=engine.SelectedIndex!=1;options.VisionGpu=ai.SelectedIndex==0;
        options.AutoBackend=engine.SelectedIndex==2;options.CompareOriginal=compareOnly;
        options.CompareSplit=splitPreview && Visible;
        options.Hands=palm.Enabled && (palm.Checked || victory.Checked || fist.Checked && fist.Enabled ||
            horns.Checked || shush.Checked && shush.Enabled);
        options.Correction=compareOnly || !improve.Checked?null:new Adjustment{
            Auto=auto.Checked,Exposure=exposure.Value,Temperature=warmth.Value,Contrast=contrast.Value,
            Saturation=saturation.Value,Shadows=shadows.Value,Highlights=highlights.Value,
            Noise=noise.Value,Detail=detail.Value,Temporal=temporal.Value,
            AutoWhite=balance.Checked,Protect=protect.Checked,ProtectSkin=protectSkin.Checked};
        SetResolutionOptions(options);
        if(QuickOnly)options.Hands=false;
        ConfigureGestures(options);
        session.Configure(options);
        if(newInput || freshDisplay)QuickReset();
        else if(reset && quick!=null)quick.Send(QuickPacket(QuickStatus()),false);
        RefreshTelemetry();
    }
    void RefreshTelemetry()
    {
        if(initial || stats.IsDisposed)return;
        if(session==null)
        {
            ShowTelemetry("Предпросмотр в sTools","");
            return;
        }
        if(!Selected(Effect.Telemetry))
        {
            ShowTelemetry("","");
            return;
        }
        var input=session.Input.Size;
        double negotiated=session.Input.NegotiatedRate;
        string format=input.Width+" × "+input.Height+(negotiated>0?" при "+negotiated.ToString("0.#")+" к/с":"");
        var sample=report.Current;
        if(!hidden && sample!=null && (sample.Width!=input.Width || sample.Height!=input.Height))
            format+=" → "+sample.Width+" × "+sample.Height;
        ShowTelemetry(format,telemetryRate);
    }
    void ShowTelemetry(string format,string speed)
    {
        shownFormat=format;shownRate=speed;
        measuredWidth=metrics.Parent.ClientSize.Width;
        metrics.Visible=format.Length!=0;
        if(format.Length==0){MediaStyle.Status(stats,"");return;}
        string text=speed.Length==0?format:format+"  ·  "+speed;
        int available=Math.Max(1,measuredWidth-stats.Padding.Horizontal-6);
        if(speed.Length!=0 && TextRenderer.MeasureText(text,stats.Font).Width>available)
            text=format+Environment.NewLine+speed;
        MediaStyle.Status(stats,text);
        int height=TextRenderer.MeasureText(text,stats.Font,new Size(available,Int32.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        metrics.Height=Math.Max(stats.Font.Height+14,height+7);
    }
    void Measure()
    {
        if (session==null) return;
        if(broadcast!=null)OutputControls();
        if(awaitingShot && Environment.TickCount-shotRequestAt>=8000)
        {
            CancelPendingSnapshot();Configure(false);
            State("С камеры не пришёл кадр для снимка. Проверьте изображение.");
        }
        double seconds=Math.Max(.001,clock.Elapsed.TotalSeconds);
        int input=session.CountFrames(),shown=frames;
        frames=0;clock.Restart();
        ReadHardware();
        var camera=session.Input;
        double original,enhanced;
        double cost=session.MeasureMilliseconds(out original,out enhanced);
        string speed=cost>0?String.Format("{0:0.#} мс",cost):"без обработки";
        telemetryRate=String.Format("вход {0:0.#}  ·  экран {1:0.#} к/с  ·  {2}",input/seconds,shown/seconds,speed);
        RefreshTelemetry();
        string scaling=new[]{"полное качество","снижена нагрузка","приоритет частоты"}[session.QualityTier];
        string info=(size.SelectedIndex==4?"Вход · формат драйвера. ":"Запрошено "+CaptureHeight+"p, "+rate.SelectedItem+". ")+"Режим устройства "+
            camera.Size.Width+" × "+camera.Size.Height+(camera.NegotiatedRate>0?", "+camera.NegotiatedRate.ToString("0.#")+" к/с. ":". Частота не указана. ")+
            "Обработка кадра "+speed+" · "+scaling+".";
        if(size.SelectedIndex!=4 && camera.Size.Height!=CaptureHeight)
            info+=" Изменение размера на выходе не меняет режим камеры.";
        if(input>0 && input/seconds<camera.NegotiatedRate*.8)
            info+=" На входе меньше кадров, чем заявлено. Проверьте освещение, выдержку и подключение USB.";
        if(improve.Checked)
        {
            string adapter=session.AdapterName;
            info+=" Коррекция на "+(session.CpuActive?"CPU":adapter.Length==0?"GPU":adapter)+".";
        }
        if(original>0 && enhanced>0)
            info+=" До "+original.ToString("0.#")+" мс, после "+enhanced.ToString("0.#")+" мс.";
        hint.SetToolTip(stats,info);
        hint.SetToolTip(compare,"Перетащите границу на кадре. Фон сохраняется. "+info);
    }
    void Disconnect()
    {
        CancelPendingSnapshot();
        if (session==null) return;
        generation++;
        fpsTimer.Stop();
        var old=session;
        session=null;
        report=new QualityReport();
        telemetryRate="";
        StopStudio();
        StopBroadcast();
        OutputControls();
        if (mailbox!=null) { mailbox.Dispose();mailbox=null; }
        hidden=false;
        quickOwner=quickPreview=quickOriginal=false;
        QuickReset();
        preview.Black=false;
        preview.Pair(null,null);
        preview.Feedback(null);
        preview.Placeholder=empty;
        start.Text="Включить";
        privacy.Text=PrivacyTitle();
        privacy.Enabled=shot.Enabled=false;
        devices.Enabled=size.Enabled=rate.Enabled=refresh.Enabled=true;
        ClearHardware();
        RefreshTelemetry();
        hint.SetToolTip(stats,"");
        State("Камера выключена.");
        try { old.Dispose(); }
        catch(Exception ex) { recovery.Visible=true;State("Не удалось остановить устройство. "+ex.Message); }
    }
    void Gesture(Pose pose)
    {
        HandleGesture(pose);
    }
    void ShowGesture(GestureInfo info){preview.Feedback(info);}
    async void Command(byte code)
    {
        int id=generation;
        try
        {
            int result=await Task.Run(()=>MediaPeer.Exchange("studio",new[]{code}));
            if (generation!=id) return;
            if (result==1) State(code==1?"Студия начинает запись основного экрана.":"Студия завершает запись.");
            else State(code==1?"Студия уже занята.":"Нет активной записи.");
        }
        catch(Exception e)
        {
            if (generation==id) State("Включите «Студию записи» в каталоге. "+e.GetBaseException().Message);
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) { CloseSession();DisposeResolution();fpsTimer.Dispose();saveTimer.Dispose();hint.Dispose(); }
        base.Dispose(disposing);
    }
}
