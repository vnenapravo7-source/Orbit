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
        public int FrameSpeed=50;
        public int FrameFace=PortraitFocus.DefaultFace,FrameZone=PortraitFocus.DefaultZone;
    }
    sealed class InspectorItem
    {
        internal MediaCheck Switch;
        internal MediaButton Install;
        internal Label Status,Description;
        internal CameraTable.Entry Item;
    }
    // Draw the arrow with the button, independent of symbol font coverage.
    sealed class ModelButton : MediaButton
    {
        internal ModelButton(Action action):base("",119,action){}
        protected override void DrawContent(Graphics g, Color color)
        {
            if(String.IsNullOrEmpty(Text) || !Char.IsDigit(Text[0]))
            {
                base.DrawContent(g,color);
                return;
            }
            int r=Math.Max(4,Height/7),cy=Height/2;
            int caption=TextRenderer.MeasureText(g,Text,Font,Size.Empty,
                TextFormatFlags.NoPadding|TextFormatFlags.NoPrefix|TextFormatFlags.SingleLine).Width;
            int left=Math.Max(r+6,(Width-caption-r)/2);
            if(Width-left-2*r-3<caption)
            {
                base.DrawContent(g,color);
                return;
            }
            using(var pen=new Pen(color,Math.Max(1f,Height/22f)))
            {
                g.DrawLine(pen,left,cy-r-2,left,cy+r-2);
                g.DrawLines(pen,new[]{new Point(left-r,cy-2),new Point(left,cy+r-2),new Point(left+r,cy-2)});
                g.DrawLine(pen,left-r-1,cy+r+2,left+r+1,cy+r+2);
            }
            int start=left+2*r;
            MediaStyle.Draw(g,Text,Font,new Rectangle(start,0,Width-start-3,Height),color);
        }
    }
    readonly List<InspectorItem> items=new List<InspectorItem>();
    readonly MediaSlider frameSpeed=new MediaSlider("Скорость слежения",1,100,50,FieldWidth,"%");
    readonly MediaSlider frameFace=new MediaSlider("Крупность лица",25,65,PortraitFocus.DefaultFace,FieldWidth,"%");
    readonly MediaSlider frameZone=new MediaSlider("Свободная зона",0,40,PortraitFocus.DefaultZone,FieldWidth,"%");
    bool showingEffects;
    static string ShortName(CameraTable.Entry item)
    {
        switch(item.Flag)
        {
            case Effect.Detail:return "Текстуры";
            case Effect.MultiFrame:return "Слияние кадров";
            case Effect.Lens:return "Объектив";
            case Effect.VideoMatte:return "Маска RVM";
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
        var get=new ModelButton(delegate{
            try { ToggleDownload(flag); }
            catch(Exception e) { State(e.GetBaseException().Message); }
        });
        get.AccessibleName="Загрузить или отменить · "+item.Name;
        hint.SetToolTip(on,item.Description);
        hint.SetToolTip(get,
            "Скачать проверенные файлы для эффекта. Нажмите повторно для отмены загрузки.");
        on.CheckedChanged+=delegate{if(!showingEffects && !initial && !syncQuality)SetEffect(flag,on.Checked);};
        var help=Help(item.Description);
        pages[group].Body.Controls.AddRange(new Control[]{on,status,get,help});
        items.Add(new InspectorItem{Switch=on,Status=status,Install=get,Item=item,Description=help});
    }
    void CreateInspector()
    {
        AddEffect(FrameSection,Effect.Framing);
        pages[FrameSection].Body.Controls.AddRange(new Control[]{frameFace,frameZone,frameSpeed});
        AddEffect(FrameSection,Effect.Stabilize);
        AddEffect(FrameSection,Effect.Lens);
        pages[FrameSection].Body.Controls.Add(barrel);
        foreach(var id in new[]{Effect.Motion,Effect.Detail,Effect.MultiFrame,Effect.Telemetry})
            AddEffect(ProcessingSection,id);
        hint.SetToolTip(frameSpeed,"Медленно для плавного плана, быстро для перемещений. 50% — обычная скорость.");
        frameSpeed.ValueChanged+=delegate{if(!initial && !syncQuality)Changed(false);};
        hint.SetToolTip(frameFace,"Желаемая высота лица в кадре. Выше — крупнее. Приближение ограничено размером исходного кадра.");
        hint.SetToolTip(frameZone,"Пока центр лица внутри рамки, камера не двигается. 0% — следить за каждым движением.");
        foreach(var slider in new[]{frameFace,frameZone})
        {
            slider.MouseDown+=delegate{ShowFrameGuide();};
            slider.Enter+=delegate{ShowFrameGuide();};
            slider.ValueChanged+=delegate{if(!initial && !syncQuality){Changed(false);ShowFrameGuide();}};
        }
        foreach(var id in new[]{Effect.VideoMatte,Effect.Hair})
            AddEffect(BackgroundSection,id);
    }
    void ShowFrameGuide()
    {
        if(!initial && !syncQuality && Selected(Effect.Framing))
            preview.Framing(frameZone.Value,frameFace.Value);
    }
    void LoadInspector()
    {
        frameSpeed.Value=config.FrameSpeed;
        frameFace.Value=config.FrameFace;
        frameZone.Value=config.FrameZone;
    }
    void SaveInspector()
    {
        config.FrameSpeed=frameSpeed.Value;
        config.FrameFace=frameFace.Value;
        config.FrameZone=frameZone.Value;
    }
    void ResetInspector()
    {
        frameSpeed.Value=50;
        frameFace.Value=PortraitFocus.DefaultFace;
        frameZone.Value=PortraitFocus.DefaultZone;
    }
    void InspectorOptions(CameraOptions o)
    {
        o.FrameSpeed=frameSpeed.Value;
        o.FrameFace=frameFace.Value;
        o.FrameZone=frameZone.Value;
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
        else if(sample.Reduced!=0)
            text="Кадры · быстрый расчёт коррекции. Для полной обработки выберите «Качество».";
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
                // A custom backdrop replaces the entire room. Preserve the
                // depth preference and keep any download cancellable.
                if(id==Effect.Depth)
                {
                    entry.Switch.Visible=entry.Description.Visible=DepthApplies || fetch;
                    if(!DepthApplies && !fetch)
                    {
                        entry.Install.Visible=entry.Status.Visible=false;
                        continue;
                    }
                }
                long missing=Missing(id);
                bool selected=entry.Switch.Checked=Selected(id);
                bool button=fetch || missing>0;
                entry.Install.Visible=button;
                entry.Status.Visible=!button;
                if(button)
                {
                    string text=fetch?"Стоп · "+percentages[id]+"%":CameraAssets.Size(missing);
                    if(entry.Install.Text!=text)entry.Install.Text=text;
                }
                else
                {
                    string state=!selected?"":EffectStatus(id);
                    MediaStyle.Status(entry.Status,state);
                    entry.Status.ForeColor=selected?MediaStyle.Accent:MediaStyle.Sub;
                }
            }
            frameSpeed.Visible=frameFace.Visible=frameZone.Visible=Selected(Effect.Framing);
            if(!Selected(Effect.Framing))preview.ClearFraming();
        }
        finally{showingEffects=false;}
    }
}
