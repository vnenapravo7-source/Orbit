using System;
using System.Collections.Generic;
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
    }
    sealed class InspectorItem
    {
        internal MediaCheck Switch;
        internal MediaButton Install;
        internal Label Status,Description;
        internal CameraTable.Entry Item;
    }
    readonly List<InspectorItem> items=new List<InspectorItem>();
    readonly MediaChoice cleanMode=new MediaChoice("Очистка RTX",FieldWidth,"Мягкая очистка","Сильная очистка");
    readonly MediaChoice superMode=new MediaChoice("Детали RTX",FieldWidth,"Мягкое восстановление","Сильное восстановление");
    readonly MediaSlider sharpRtx=new MediaSlider("Резкость RTX",0,100,55,FieldWidth,"%");
    readonly MediaSlider sigma=new MediaSlider("Уровень шума",1,55,18,FieldWidth);
    readonly MediaSlider lampX=new MediaSlider("Слева / справа",-100,100,-35,FieldWidth),
        lampY=new MediaSlider("Сверху / снизу",-100,100,-40,FieldWidth),
        lampZ=new MediaSlider("Рассеивание",0,100,55,FieldWidth,"%"),
        power=new MediaSlider("Яркость лампы",0,100,68,FieldWidth,"%"),
        lampTone=new MediaSlider("Оттенок света",-100,100,12,FieldWidth);
    bool showingEffects;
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
        bool nvidia=CameraAssets.Has(flag,CameraAssets.Maxine);
        get.AccessibleName=(nvidia?"Настроить NVIDIA · ":"Загрузить или отменить · ")+item.Name;
        hint.SetToolTip(on,item.Description);
        hint.SetToolTip(get,nvidia?"Показать, как включить эффекты RTX.":
            "Скачать проверенные файлы для эффекта. Нажмите повторно для отмены загрузки.");
        on.CheckedChanged+=delegate{if(!showingEffects && !initial && !syncQuality)SetEffect(flag,on.Checked);};
        var help=Help(item.Description);
        pages[group].Body.Controls.AddRange(new Control[]{on,status,get,help});
        items.Add(new InspectorItem{Switch=on,Status=status,Install=get,Item=item,Description=help});
    }
    void CreateInspector()
    {
        AddEffect(5,Effect.Telemetry);
        var zoomPanel=pages[8].Body.Controls;
        zoomPanel.Add(Help("Выберите один способ увеличения. Для камеры 720p предлагается 1440p, для 1080p — 4K. Остальные фильтры можно сочетать."));
        foreach(var id in new[]{Effect.Upscale,Effect.EspcnFast,Effect.EspcnFine,Effect.Raisr})
            AddEffect(8,id);
        SetupNvidia(zoomPanel);
        AddEffect(8,Effect.NvidiaSuper);zoomPanel.Add(superMode);
        AddEffect(8,Effect.NvidiaScale);zoomPanel.Add(sharpRtx);
        AddEffect(8,Effect.NvidiaClean);zoomPanel.Add(cleanMode);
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
        foreach(var slider in new[]{lampX,lampY,lampZ,power,lampTone,sharpRtx,sigma})
            slider.ValueChanged+=delegate{if(!initial && !syncQuality)Changed(false);};
        foreach(var mode in new[]{cleanMode,superMode})
            mode.SelectedIndexChanged+=delegate{if(!initial && !syncQuality)Changed(false);};
        AddEffect(1,Effect.VideoMatte);AddEffect(1,Effect.Hair);AddEffect(1,Effect.Depth);
    }
    void LoadInspector()
    {
        sigma.Value=config.DvdNoise;sharpRtx.Value=config.NvidiaSharp;
        cleanMode.SelectedIndex=config.NvidiaCleanMode==0?0:1;
        superMode.SelectedIndex=config.NvidiaSuperMode==0?0:1;
        lampX.Value=config.LightX;lampY.Value=config.LightY;lampZ.Value=config.LightZ;
        power.Value=config.LightPower;lampTone.Value=config.LightWarmth;
    }
    void SaveInspector()
    {
        config.DvdNoise=sigma.Value;config.NvidiaSharp=sharpRtx.Value;
        config.NvidiaCleanMode=cleanMode.SelectedIndex;config.NvidiaSuperMode=superMode.SelectedIndex;
        config.LightX=lampX.Value;config.LightY=lampY.Value;config.LightZ=lampZ.Value;
        config.LightPower=power.Value;config.LightWarmth=lampTone.Value;
    }
    void ResetInspector()
    {
        sigma.Value=18;sharpRtx.Value=55;cleanMode.SelectedIndex=superMode.SelectedIndex=1;
        lampX.Value=-35;lampY.Value=-40;lampZ.Value=55;power.Value=68;lampTone.Value=12;
    }
    void InspectorOptions(CameraOptions o)
    {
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
        else if(sample.Region!=0 || sample.Reduced!=0)
        {
            text=sample.Region!=0?"Кадры · ИИ увеличивает область в фокусе. Для всего кадра выберите «Качество».":
                "Кадры · быстрый расчёт коррекции. Для полной обработки выберите «Качество».";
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
                bool setup=NeedsNvidia(id);
                bool button=fetch || missing>0 || setup;
                entry.Install.Visible=button;
                entry.Status.Visible=!button;
                if(button)
                {
                    string text=setup?"Настроить":fetch?"Стоп · "+percentages[id]+"%":"↓ "+CameraAssets.Size(missing);
                    if(entry.Install.Text!=text)entry.Install.Text=text;
                }
                else
                {
                    string state=!selected?"":EffectStatus(id);
                    MediaStyle.Status(entry.Status,state);
                    entry.Status.ForeColor=selected?MediaStyle.Accent:MediaStyle.Sub;
                }
            }
            ShowNvidia();
            cleanMode.Visible=Selected(Effect.NvidiaClean);
            bool super=Selected(Effect.NvidiaSuper);
            superMode.Visible=super;
            sharpRtx.Visible=Selected(Effect.NvidiaScale) || super;
            if(sharpRtx.Visible)
            {
                var controls=pages[8].Body.Controls;
                int current=controls.GetChildIndex(sharpRtx);
                var previous=super?(Control)superMode:items.Single(x=>x.Item.Flag==Effect.NvidiaScale).Description;
                int target=controls.GetChildIndex(previous);
                if(current>target)target++;
                if(current!=target)controls.SetChildIndex(sharpRtx,target);
            }
            sigma.Visible=Selected(Effect.Dvd);
            foreach(var light in new[]{power,lampX,lampY,lampZ,lampTone})light.Visible=Selected(Effect.Relight);
        }
        finally{showingEffects=false;}
    }
}
