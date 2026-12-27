using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

// The table and the inspector use the same settings, download queue, runtime
// and per-frame status. No mirrored checkboxes with independent state.
partial class Tool
{
    sealed partial class Settings
    {
        public int DvdNoise=18,NvidiaCleanMode=1,NvidiaSuperMode=1,NvidiaSharp=55;
        public int LightX=-35,LightY=-40,LightZ=55,LightPower=68,LightWarmth=12;
        public int[] PortraitControls;
    }
    sealed class InspectorItem
    {
        internal MediaCheck Switch;
        internal MediaButton Install;
        internal Label Status;
        internal CameraTable.Entry Item;
    }
    readonly List<InspectorItem> items=new List<InspectorItem>();
    readonly MediaChoice cleanMode=new MediaChoice("Очистка RTX",FieldWidth,"Мягкая очистка","Сильная очистка");
    readonly MediaChoice superMode=new MediaChoice("Детали RTX",FieldWidth,"Мягкое восстановление","Сильное восстановление");
    readonly MediaSlider sharpRtx=new MediaSlider("Резкость RTX",0,100,55,FieldWidth,"%");
    readonly MediaSlider sigma=new MediaSlider("Уровень шума",1,55,18,FieldWidth);
    readonly MediaChoice beautyProfile=new MediaChoice("Ретушь",FieldWidth,"Лёгкая","Умеренная","Выраженная","Максимальная","Свои настройки");
    readonly MediaSlider[] portraitControls=new MediaSlider[14];
    readonly MediaCheck advanced=new MediaCheck("Настроить текстуру",FieldWidth);
    readonly MediaSlider lampX=new MediaSlider("Слева / справа",-100,100,-35,FieldWidth),
        lampY=new MediaSlider("Сверху / снизу",-100,100,-40,FieldWidth),
        lampZ=new MediaSlider("Рассеивание",0,100,55,FieldWidth,"%"),
        power=new MediaSlider("Яркость лампы",0,100,68,FieldWidth,"%"),
        lampTone=new MediaSlider("Оттенок света",-100,100,12,FieldWidth);
    bool showingEffects;
    bool runtimeInstalled=Maxine.Location!=null;
    MediaButton installRuntime;
    Label rtxInfo;
    static readonly string[] BeautyNames={"Ретушь","Тон кожи","Локальный цвет","Свет и тень",
        "Сглаживание","Глаза","Тонкие детали","Мелкие детали","Средние детали","Крупные детали",
        "Масштаб текстуры","Защита контуров","Область цвета","Границы цвета"};
    static readonly string[] BeautyHelp={
        "Уменьшает небольшие дефекты кожи по карте нейросети.",
        "Выравнивает оттенок по остальной коже того же человека.",
        "Смягчает цветовые пятна в соседних областях.",
        "Осветляет локальные тени и приглушает блики.",
        "Смягчает текстуру кожи в четырёх масштабах.",
        "Подсвечивает радужку и белки открытых глаз.",
        "Насколько смягчать мельчайшую фактуру.",
        "Насколько смягчать небольшие неровности.",
        "Насколько смягчать переходы среднего размера.",
        "Насколько сгладить широкие перепады.",
        "Изменяет радиусы четырёх уровней текстуры.",
        "Чем выше, тем меньше сглаживания у контуров.",
        "Радиус локального усреднения цвета.",
        "Защищает цвет у резких переходов света."};
    static string ShortName(CameraTable.Entry item)
    {
        switch(item.Flag)
        {
            case Effect.NvidiaSuper:return "RTX · детали";
            case Effect.Upscale:return "Нейросеть ×2";
            case Effect.Detail:return "Текстуры";
            case Effect.MultiFrame:return "Слияние кадров";
            case Effect.Lens:return "Объектив";
            case Effect.VideoMatte:return "Маска RVM";
            case Effect.Relight:return "Студийный свет";
            case Effect.Night:return "Ночной режим";
            case Effect.Deblock:return "Блоки MJPEG";
            case Effect.Motion:return "Смаз движения";
            case Effect.SwinLight:return "Swin2SR Light";
            default:return item.Name;
        }
    }
    void AddEffect(int group,Effect flag)
    {
        var item=CameraTable.Features.Single(x=>x.Flag==flag);
        var on=new MediaCheck(ShortName(item),212){AccessibleName=item.Name};
        var status=MediaStyle.Label("",119,34);
        status.TextAlign=ContentAlignment.MiddleRight;
        var get=Button("",119,()=>ToggleDownload(flag));
        get.AccessibleName="Загрузить или отменить · "+item.Name;
        hint.SetToolTip(on,item.Description);
        hint.SetToolTip(get,"Скачать проверенные файлы для эффекта. Нажмите повторно для отмены загрузки.");
        on.CheckedChanged+=delegate{if(!showingEffects && !initial && !syncQuality)SetEffect(flag,on.Checked);};
        var help=Help(item.Description);
        pages[group].Body.Controls.AddRange(new Control[]{on,status,get,help});
        items.Add(new InspectorItem{Switch=on,Status=status,Install=get,Item=item});
    }
    void CreateInspector()
    {
        AddEffect(5,Effect.Telemetry);
        var zoomPanel=pages[9].Body.Controls;
        zoomPanel.Add(Help("Выберите один способ увеличения. Для камеры 720p предлагается 1440p, для 1080p — 4K. Остальные фильтры можно сочетать."));
        foreach(var id in new[]{Effect.Upscale,Effect.EspcnFast,Effect.EspcnFine,Effect.Raisr})
            AddEffect(9,id);
        rtxInfo=Help("Для RTX нужны совместимая видеокарта и NVIDIA Video Effects. Пакет выбирается на сайте NVIDIA.");
        installRuntime=Button("NVIDIA Video Effects ↗",FieldWidth,OpenNvidia);
        zoomPanel.AddRange(new Control[]{rtxInfo,installRuntime});
        AddEffect(9,Effect.NvidiaSuper);zoomPanel.Add(superMode);
        AddEffect(9,Effect.NvidiaScale);zoomPanel.Add(sharpRtx);
        AddEffect(9,Effect.NvidiaClean);zoomPanel.Add(cleanMode);
        AddEffect(6,Effect.Noise);
        AddEffect(6,Effect.Dvd);
        pages[6].Body.Controls.Add(sigma);
        foreach(var id in new[]{Effect.Night,Effect.Deblock,Effect.Motion,Effect.Detail,Effect.MultiFrame,
                                Effect.Stabilize,Effect.Lens})
            AddEffect(6,id);
        pages[6].Body.Controls.Add(barrel);
        AddEffect(7,Effect.Framing);
        AddEffect(7,Effect.PortraitLight);
        AddEffect(7,Effect.Relight);
        pages[7].Body.Controls.AddRange(new Control[]{power,lampX,lampY,lampZ,lampTone});
        hint.SetToolTip(lampZ,"Близкий узкий источник слева на шкале. Справа свет мягче и шире.");
        hint.SetToolTip(lampTone,"Двигайте влево для холодного света, вправо для тёплого.");
        AddEffect(7,Effect.Beauty);
        AddEffect(7,Effect.BeautyFine);
        pages[7].Body.Controls.Add(beautyProfile);
        for(int i=0;i<portraitControls.Length;i++)
        {
            if(i==6)pages[7].Body.Controls.Add(advanced);
            var slider=portraitControls[i]=new MediaSlider(BeautyNames[i],i<10?0:25,i<10?100:200,
                PortraitRecipe.Presets[1][i],FieldWidth,"%");
            hint.SetToolTip(slider,BeautyHelp[i]);
            pages[7].Body.Controls.Add(slider);
            slider.ValueChanged+=delegate{
                if(initial || showingEffects || syncQuality)return;
                beautyProfile.SelectedIndex=4;
                Changed(false);
            };
        }
        advanced.CheckedChanged+=delegate{RefreshResolutionPanel();};
        beautyProfile.SelectedIndexChanged+=delegate{
            if(initial || showingEffects || syncQuality || beautyProfile.SelectedIndex<0 || beautyProfile.SelectedIndex>=4)return;
            SetPortrait(PortraitRecipe.Presets[beautyProfile.SelectedIndex]);
            Changed(false);
        };
        foreach(var slider in new[]{lampX,lampY,lampZ,power,lampTone,sharpRtx,sigma})
            slider.ValueChanged+=delegate{if(!initial && !syncQuality)Changed(false);};
        foreach(var mode in new[]{cleanMode,superMode})
            mode.SelectedIndexChanged+=delegate{if(!initial && !syncQuality)Changed(false);};
        AddEffect(1,Effect.VideoMatte);AddEffect(1,Effect.Hair);AddEffect(1,Effect.Depth);
        var files=pages[8].Body.Controls;
        files.Add(Help("Тяжёлые модели запускаются при сохранении снимка или файла. Выберите один способ увеличения и при желании добавьте восстановление лица."));
        foreach(var id in new[]{Effect.Real,Effect.SwinLight,Effect.Swin,Effect.RealVideo,Effect.RestoreFace})
            AddEffect(8,id);
        files.Add(openJob=Button("Обработать фото или видео",FieldWidth,OpenMediaJob,true));
        files.Add(stopJob=Button("Остановить обработку",FieldWidth,CancelQualityJob));
        files.Add(Help("FastDVDnet и RealBasicVSR используют соседние кадры в видео. Исходный файл сохраняется."));
        Activated+=delegate{
            bool available=Maxine.Location!=null;
            if(available!=runtimeInstalled){runtimeInstalled=available;Changed(true);}
        };
    }
    void OpenNvidia()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.nvidia.com/en-us/geforce/broadcasting/broadcast-sdk/resources/"){UseShellExecute=true});
        }
        catch(Exception ex){State("Не удалось открыть сайт NVIDIA. "+ex.Message);}
    }
    void SetPortrait(int[] values)
    {
        var checkedValues=new PortraitRecipe(values,false).Values;
        showingEffects=true;
        try
        {
            for(int i=0;i<portraitControls.Length;i++)portraitControls[i].Value=checkedValues[i];
            int id=Array.FindIndex(PortraitRecipe.Presets,a=>a.SequenceEqual(checkedValues));
            beautyProfile.SelectedIndex=id<0?4:id;
        }
        finally{showingEffects=false;}
    }
    void LoadInspector()
    {
        sigma.Value=config.DvdNoise;sharpRtx.Value=config.NvidiaSharp;
        cleanMode.SelectedIndex=config.NvidiaCleanMode==0?0:1;
        superMode.SelectedIndex=config.NvidiaSuperMode==0?0:1;
        lampX.Value=config.LightX;lampY.Value=config.LightY;lampZ.Value=config.LightZ;
        power.Value=config.LightPower;lampTone.Value=config.LightWarmth;
        SetPortrait(config.PortraitControls);
    }
    void SaveInspector()
    {
        config.DvdNoise=sigma.Value;config.NvidiaSharp=sharpRtx.Value;
        config.NvidiaCleanMode=cleanMode.SelectedIndex;config.NvidiaSuperMode=superMode.SelectedIndex;
        config.LightX=lampX.Value;config.LightY=lampY.Value;config.LightZ=lampZ.Value;
        config.LightPower=power.Value;config.LightWarmth=lampTone.Value;
        config.PortraitControls=portraitControls.Select(x=>x.Value).ToArray();
    }
    void ResetInspector()
    {
        sigma.Value=18;sharpRtx.Value=55;cleanMode.SelectedIndex=superMode.SelectedIndex=1;
        lampX.Value=-35;lampY.Value=-40;lampZ.Value=55;power.Value=68;lampTone.Value=12;
        SetPortrait(null);
    }
    void InspectorOptions(CameraOptions o)
    {
        o.Recipe=new PortraitRecipe(portraitControls.Select(x=>x.Value).ToArray(),CameraAssets.Has(o.Features,Effect.BeautyFine));
        o.LightX=lampX.Value;o.LightY=lampY.Value;o.LightZ=lampZ.Value;
        o.LightPower=power.Value;o.LightWarmth=lampTone.Value;
        o.NvidiaCleanMode=cleanMode.SelectedIndex;o.NvidiaSuperMode=superMode.SelectedIndex;
        o.NvidiaSharp=sharpRtx.Value;o.DvdNoise=sigma.Value;
    }
    void UpdateInsight(FrameQuality sample,bool quality)
    {
        string text;
        if(hidden)text="Картинка скрыта. Повторите жест или нажмите кнопку возврата.";
        else if(fetching.Count>0)
        {
            var id=fetching.Keys.First();
            text="Загрузка · "+CameraTable.Features.Single(i=>i.Flag==id).Name+" · "+percentages[id]+"%";
        }
        else if(session==null)text="Выберите камеру и нажмите «Включить». Эффекты можно сочетать.";
        else if(sample==null)text="Подготовка видео…";
        else if(sample.Failed!=0 || sample.Paused!=0)
        {
            bool failed=sample.Failed!=0;
            var name=String.Join(", ",CameraTable.Features.Where(i=>CameraAssets.Has(failed?sample.Failed:sample.Paused,i.Flag)).Select(ShortName));
            text=failed?"Ошибка · "+name:"Пауза ради FPS · "+name+". Попробуйте «Качество».";
        }
        else if(sample.Waiting!=0)
        {
            var item=CameraTable.Features.FirstOrDefault(e=>CameraAssets.Has(sample.Waiting,e.Flag));
            text=item==null?"Подготовка…":ShortName(item)+" · "+EffectStatus(item.Flag);
        }
        else
        {
            text=(quality?"Качество":"Кадры")+"  ·  "+sample.Width+" × "+sample.Height;
            if(improve.Checked && sample.CorrectionChange>=0)
                text+="  ·  Коррекция меняет "+sample.CorrectionChange+"% кадра";
            if(sample.Changes!=null && sample.Changes.Count>0)
                text+="  ·  Δ — доля изменённых точек";
            else if(!improve.Checked)text+="  ·  Коррекция выключена";
        }
        MediaStyle.Status(insight,text);
        if(hint.GetToolTip(insight)!=text)hint.SetToolTip(insight,text);
    }
    void ShowInspector()
    {
        showingEffects=true;
        try
        {
            foreach(var entry in items)
            {
                var id=entry.Item.Flag;
                bool fetch=fetching.ContainsKey(id);
                long missing=Missing(id);
                bool selected=entry.Switch.Checked=Selected(id);
                bool rtx=CameraAssets.Has(id,CameraAssets.Maxine);
                entry.Switch.Enabled=!rtx || runtimeInstalled || selected;
                bool button=fetch || missing>0;
                entry.Install.Visible=button;
                entry.Status.Visible=!button;
                if(button)
                {
                    string text=fetch?"Стоп · "+percentages[id]+"%":"↓ "+CameraAssets.Size(missing);
                    if(entry.Install.Text!=text)entry.Install.Text=text;
                }
                else
                {
                    string state=rtx && !runtimeInstalled?"Нужен RTX":!selected?"":EffectStatus(id);
                    MediaStyle.Status(entry.Status,state);
                    entry.Status.ForeColor=selected?MediaStyle.Accent:MediaStyle.Sub;
                }
            }
            installRuntime.Visible=rtxInfo.Visible=!runtimeInstalled;
            cleanMode.Visible=Selected(Effect.NvidiaClean);
            superMode.Visible=Selected(Effect.NvidiaSuper);
            sharpRtx.Visible=Selected(Effect.NvidiaScale);
            sigma.Visible=Selected(Effect.Dvd);
            bool face=CameraAssets.Has(requested,CameraAssets.Retouch);
            advanced.Visible=beautyProfile.Visible=face;
            for(int i=0;i<portraitControls.Length;i++)portraitControls[i].Visible=face && (i<6 || advanced.Checked);
            foreach(var light in new[]{power,lampX,lampY,lampZ,lampTone})light.Visible=Selected(Effect.Relight);
        }
        finally{showingEffects=false;}
    }
}
