using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Drawing;
using System.Windows.Forms;
using System.Collections.Generic;

partial class Tool
{
    sealed partial class Settings
    {
        public long CameraEffects=(long)Effect.Telemetry;
        public int TargetHeight,Strength=70,Barrel=24;
        public bool QualityFirst;
    }
    internal static readonly string[] OutputLabels={"Как на камере","1080p · Full HD","1440p · 2K","2160p · 4K"};
    static readonly int[] Heights={0,1080,1440,2160};
    readonly MediaChoice qualityMode=new MediaChoice("Приоритет",FieldWidth,"Кадры","Качество");
    readonly MediaChoice targetMode=new MediaChoice("Разрешение",FieldWidth,OutputLabels);
    readonly MediaSlider strength=new MediaSlider("Сила улучшения",0,100,70,FieldWidth);
    readonly MediaSlider barrel=new MediaSlider("Объектив",-65,65,24,FieldWidth);
    readonly HashSet<string> readyModels=new HashSet<string>();
    readonly Dictionary<Effect,CancellationTokenSource> fetching=new Dictionary<Effect,CancellationTokenSource>();
    readonly Dictionary<Effect,int> percentages=new Dictionary<Effect,int>();
    readonly SemaphoreSlim downloads=new SemaphoreSlim(1,1);
    QualityReport report=new QualityReport();
    CameraTable table;
    Effect requested;
    bool syncQuality,qualityClosed;
    Label qualityNote,qualityInfo,qualitySize;
    MediaButton openJob,stopJob;
    int ResolutionHeight { get {return Heights[Math.Max(0,targetMode.SelectedIndex)];} }
    void CreateResolutionPanel(FlowLayoutPanel page)
    {
        page.Controls.AddRange(new Control[]{
            MediaStyle.Label("Приоритет всей обработки",FieldWidth,26),qualityMode,
            qualityNote=MediaStyle.Label("",FieldWidth,66),
            Button("Таблица эффектов",FieldWidth,OpenTable,true),
            MediaStyle.Label("Разрешение на выходе",FieldWidth,25),targetMode,
            qualitySize=MediaStyle.Label("",FieldWidth,54),
            strength,qualityInfo=MediaStyle.Label("",FieldWidth,64),
            Help("«До / после» делит кадр. Перетащите линию или включите лупу ×2 и ×4. После смены размера заново включите передачу в виртуальную камеру.")});
        CreateInspector();
        hint.SetToolTip(qualityMode,"Приоритет важнее пресета, набора эффектов и движка. Защита камеры всегда включается первой.");
        hint.SetToolTip(targetMode,"Выберите один из способов увеличения ниже. Без него применяется обычное масштабирование.");
        qualityMode.SelectedIndexChanged+=delegate{SyncOutput();};
        targetMode.SelectedIndexChanged+=delegate{SyncOutput();};
        strength.ValueChanged+=delegate{if(!syncQuality)Changed(false);};
        barrel.ValueChanged+=delegate{if(!syncQuality)Changed(false);};
        fpsTimer.Tick+=delegate{RefreshResolutionPanel();};
        VisibleChanged+=delegate{if(!Visible && table!=null && !table.IsDisposed)table.Hide();};
        Shown+=delegate{RefreshResolutionPanel();CheckCachedFiles();};
    }
    void LoadResolution()
    {
        syncQuality=true;
        requested=(Effect)config.CameraEffects&CameraAssets.Saved;
        // A restored or hand-edited profile may name multiple alternatives.
        // Exactly one of each family can define the size of the next frame.
        foreach(var family in new[]{CameraAssets.LiveScale,CameraAssets.HeavyScale|Effect.RealVideo,CameraAssets.Retouch})
        {
            long bits=(long)(requested&family);
            if(bits!=0)requested=(requested&~family)|(Effect)(bits&-bits);
        }
        targetMode.SelectedIndex=Math.Max(0,Array.IndexOf(Heights,config.TargetHeight));
        qualityMode.SelectedIndex=config.QualityFirst?1:0;
        strength.Value=config.Strength;barrel.Value=config.Barrel;
        LoadInspector();
        syncQuality=false;
        readyModels.Clear();
        foreach(var feature in CameraTable.Features)
        foreach(var model in CameraAssets.For(feature.Flag))
        {
            // Existence only for the initial UI. Inference also checks SHA-256
            // under a read handle before loading, even for cached downloads.
            try
            {
                var info=new FileInfo(Path.Combine(Models,model.FileName));
                if(info.Exists && info.Length==model.SizeBytes)readyModels.Add(model.FileName);
            }
            catch(IOException e){State(e.Message);}
            catch(UnauthorizedAccessException e){State(e.Message);}
        }
        RefreshResolutionPanel();
    }
    async void CheckCachedFiles()
    {
        var assets=CameraTable.Features.SelectMany(item=>CameraAssets.For(item.Flag))
            .Where(item=>item!=VisionModel.Person && ModelOnDisk(item)).Distinct().ToList();
        if(assets.Count==0)return;
        // Never block the UI hashing several hundred MiB. A separate lock and
        // hash in WinModel protects each actual load, even during this check.
        var invalid=await Task.Run(()=>assets.Where(m=>!m.Installed(Models)).ToArray());
        if(qualityClosed || IsDisposed || invalid.Length==0)return;
        foreach(var asset in invalid)readyModels.Remove(asset.FileName);
        State("Часть файлов не прошла проверку. Скачайте их заново в таблице эффектов.");
        Changed(true);
    }
    void SaveResolution()
    {
        config.CameraEffects=(long)(requested&CameraAssets.Saved);
        config.TargetHeight=ResolutionHeight;
        config.QualityFirst=qualityMode.SelectedIndex==1;
        config.Strength=strength.Value;config.Barrel=barrel.Value;
        SaveInspector();
    }
    void SyncOutput()
    {
        if(syncQuality||initial)return;
        if(job==null)jobStatus="";
        report.Current=null;
        Changed(true);
    }
    void OpenTable()
    {
        if(table==null || table.IsDisposed)
        {
            table=new CameraTable(SetEffect,ToggleDownload,(priority,target)=>{
                syncQuality=true;
                qualityMode.SelectedIndex=priority;targetMode.SelectedIndex=target;
                syncQuality=false;
                SyncOutput();
            },ResetEffects);
        }
        if(!table.Visible)table.Show(this);
        table.WindowState=FormWindowState.Normal;
        table.Activate();RefreshResolutionPanel();
    }
    void ResetEffects()
    {
        requested=Effect.Telemetry;
        syncQuality=true;
        applying=true;
        try
        {
            qualityMode.SelectedIndex=0;
            targetMode.SelectedIndex=0;strength.Value=70;barrel.Value=24;
            balance.Checked=protectSkin.Checked=protect.Checked=false;
            temporal.Value=0;preset.SelectedIndex=6;
            ResetInspector();
        }
        finally{syncQuality=false;applying=false;}
        if(AntiFlickerMode>0)SetAntiFlicker(0);
        SyncOutput();
    }
    bool Selected(Effect effect)
    {
        switch(effect)
        {
            case Effect.Natural:return improve.Checked && (balance.Checked || protectSkin.Checked);
            case Effect.Highlights:return improve.Checked && protect.Checked;
            case Effect.Flicker:return AntiFlickerMode>0;
            case Effect.Temporal:return improve.Checked && temporal.Value>0;
            default:return CameraAssets.Has(requested,effect);
        }
    }
    long Missing(Effect id)
    {
        return CameraAssets.For(id).Where(m=>!ModelOnDisk(m)).Sum(m=>(long)m.SizeBytes);
    }
    bool ModelOnDisk(VisionModel model)
    {
        return model==VisionModel.Person ? personInstalled:readyModels.Contains(model.FileName);
    }
    void SetEffect(Effect id,bool on)
    {
        if(on && NeedsNvidia(id))
        {
            GoNvidia(id);return;
        }
        if(job==null)jobStatus="";
        if(id==Effect.Telemetry)
        {
            requested=CameraAssets.Toggle(requested,id,on);
            RefreshTelemetry();RefreshResolutionPanel();Save();return;
        }
        if(id==Effect.Flicker){SetAntiFlicker(on?1:0);RefreshResolutionPanel();return;}
        if(CameraAssets.Has(CameraAssets.BuiltIn,id))
        {
            applying=true;
            try
            {
                if(on)improve.Checked=true;
                if(id==Effect.Temporal)temporal.Value=on?Math.Max(50,temporal.Value):0;
                if(id==Effect.Natural)balance.Checked=protectSkin.Checked=on;
                if(id==Effect.Highlights)protect.Checked=on;
                preset.SelectedIndex=6;
            }
            finally{applying=false;}
        }
        else
        {
            requested=CameraAssets.Toggle(requested,id,on);
            if(on && CameraAssets.Has(id,CameraAssets.LiveScale) && ResolutionHeight<=CaptureHeight)
            {
                syncQuality=true;
                targetMode.SelectedIndex=CaptureHeight<=720 ? 2:3;
                syncQuality=false;
            }
            if(on && CameraAssets.Has(id,Effect.VideoMatte|Effect.Hair) && mode.SelectedIndex==0 &&
                !Selected(Effect.PortraitLight) && !Selected(Effect.Relight))
            {
                applying=true;mode.SelectedIndex=(int)Backdrop.Blur;applying=false;
            }
        }
        report.Current=null;
        Changed(true);
        if(on && Missing(id)>0 && !fetching.ContainsKey(id))ToggleDownload(id);
    }
    async void ToggleDownload(Effect id)
    {
        if(CameraAssets.Has(id,CameraAssets.Maxine)){GoNvidia(id);return;}
        CancellationTokenSource existing;
        if(fetching.TryGetValue(id,out existing)){existing.Cancel();return;}
        var list=CameraAssets.For(id).Where(x=>!ModelOnDisk(x)).ToArray();
        if(list.Length==0)return;
        var stop=new CancellationTokenSource();
        fetching[id]=stop;percentages[id]=0;
        RefreshResolutionPanel();
        try
        {
            await downloads.WaitAsync(stop.Token);
            try
            {
                long total=list.Sum(m=>(long)m.SizeBytes),sum=0;
                foreach(var asset in list)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    long before=sum;
                    IProgress<int> progress=new Progress<int>(p=>{
                        if(!qualityClosed && fetching.ContainsKey(id))
                        {
                            percentages[id]=(int)((before*100L+p*(long)asset.SizeBytes)/total);
                            RefreshResolutionPanel();
                        }
                    });
                    await Task.Run(()=>asset.Fetch(Models,stop.Token,progress.Report),stop.Token);
                    if(qualityClosed)return;
                    sum+=asset.SizeBytes;
                    readyModels.Add(asset.FileName);
                    if(asset==VisionModel.Person)personInstalled=true;
                }
            }
            finally{downloads.Release();}
            if(!qualityClosed)State("Файлы проверены. Модель готова к работе.");
        }
        catch(Exception e)
        {
            if(!qualityClosed)
            {
                requested&=~id;
                State(stop.IsCancellationRequested?"Загрузка отменена.":"Модель не загружена · "+e.GetBaseException().Message);
            }
        }
        finally
        {
            fetching.Remove(id);percentages.Remove(id);
            stop.Dispose();
            if(!qualityClosed)Changed(true);
        }
    }
    string EffectStatus(Effect id)
    {
        if(fetching.ContainsKey(id))return "Загружается";
        if(CameraAssets.Has(id,CameraAssets.Maxine) && !vfx.Supports(id))
            return vfx.Folder==null?"Нет пакета":"Нет модели";
        if(id==Effect.Flicker)
        {
            int k=AntiFlickerMode;
            return k<0?"Недоступно":k==1?"50 Гц":k==2?"60 Гц":k==3?"Авто":"Выкл";
        }
        if(CameraAssets.Has(id,CameraAssets.Maxine) && engine.SelectedIndex==1)return "Выбран CPU";
        if(!Selected(id))return "Выкл";
        if(Missing(id)>0)return "Нужны файлы";
        if(id==Effect.RealVideo)return "Видеофайлы";
        if(CameraAssets.Has(id,CameraAssets.StillOnly))
            return "Для файлов";
        if(CameraAssets.Has(id,Effect.VideoMatte|Effect.Hair) && mode.SelectedIndex==0 &&
            !Selected(Effect.PortraitLight) && !Selected(Effect.Relight))return "Нужен фон";
        if(id==Effect.Depth && mode.SelectedIndex!=0)return "Фон выбран";
        if(CameraAssets.Has(id,CameraAssets.LiveScale) && ResolutionHeight==0)return "Задайте размер";
        if((CameraAssets.Has(id,CameraAssets.Compact|CameraAssets.Retouch|CameraAssets.Espcn|Effect.PortraitLight|
            Effect.Dvd|Effect.Raisr|Effect.MultiFrame) && strength.Value==0) ||
            (id==Effect.Relight && power.Value==0) || (id==Effect.Lens && barrel.Value==0))return "Сила 0";
        if(session==null)return "Выбрано";
        if(hidden)return "Скрыто";
        if(id==Effect.Telemetry)return "Включено";
        var sample=report.Current;
        if(sample!=null)
        {
            if(CameraAssets.Has(sample.Failed,id))return "Ошибка";
            if(CameraAssets.Has(sample.Standby,id))return "В резерве";
            if(CameraAssets.Has(sample.Paused,id))return "Лимит FPS";
            if(CameraAssets.Has(sample.Waiting,id))
            {
                if(CameraAssets.Has(id,CameraAssets.LiveScale))return "Уже крупнее";
                if(CameraAssets.Has(id,CameraAssets.Retouch|Effect.Framing))return sample.Face.IsEmpty?"Поиск лица":"Анализ лица";
                return id==Effect.Dvd?"Сбор кадров":"Ожидание";
            }
            if(CameraAssets.Has(sample.Applied,id))
            {
                int change;
                if(sample.Changes!=null && sample.Changes.TryGetValue(id,out change))
                    return change==0?"Без разницы":"Δ "+change+"%";
                return CameraAssets.Has(sample.Cpu,id)?"Работает · ЦП":"Работает";
            }
        }
        return "Запуск";
    }
    void RefreshResolutionPanel()
    {
        if(qualityInfo==null || qualityClosed || syncQuality || qualityInfo.IsDisposed)return;
        bool quality=qualityMode.SelectedIndex==1;
        string note=quality?"Сохраняет выбранные эффекты и размер кадра. Частота может снизиться.":
            "Временно упрощает обработку, если кадр не успевает к сроку. Ваш выбор сохранится.";
        MediaStyle.Status(qualityNote,note);
        barrel.Visible=Selected(Effect.Lens);
        var sample=report.Current;
        string actual=session==null || sample==null?"":sample.Width+" × "+sample.Height+"   ·   "+sample.Ms.ToString("0.#")+" мс";
        var zoom=CameraTable.Features.FirstOrDefault(e=>CameraAssets.Has(CameraAssets.LiveScale,e.Flag) && Selected(e.Flag));
        MediaStyle.Status(qualitySize,actual==""?(ResolutionHeight==0?"Исходное разрешение":
            zoom==null?"Обычное масштабирование":ShortName(zoom)+" · "+EffectStatus(zoom.Flag)):actual+" на улучшения");
        openJob.Visible=job==null;
        stopJob.Visible=job!=null;
        int n=CameraTable.Features.Count(e=>Selected(e.Flag));
        string selected="Выбрано "+n+" из "+CameraTable.Features.Length+".";
        if(CameraAssets.Has(requested,CameraAssets.HeavyScale))selected+=" Модель ×2 для файлов выбрана.";
        if(sample!=null && sample.Paused!=0 && !quality)selected+=" Часть эффектов временно ограничена.";
        if(jobStatus!="")selected=jobStatus;
        else if(fetching.Count>0)selected+=" Загружается пакетов · "+fetching.Count;
        else if(sample!=null && !String.IsNullOrEmpty(sample.Note))selected+=" "+sample.Note;
        MediaStyle.Status(qualityInfo,selected);
        ShowInspector();
        UpdateInsight(sample,quality);
        if(table!=null && !table.IsDisposed && table.Visible)
            table.UpdateState(qualityMode.SelectedIndex,targetMode.SelectedIndex,
                selected+" "+note,Selected,EffectStatus,Missing,fetching.ContainsKey,
                id=>percentages.ContainsKey(id)?percentages[id]:0,AntiFlickerMode>=0,NeedsNvidia);
    }
    Effect AvailableEffects()
    {
        var mask=requested;
        mask&=~CameraAssets.Maxine | (engine.SelectedIndex==1?Effect.None:vfx.Ready);
        foreach(var item in CameraTable.Features)
            if(CameraAssets.Has(mask,item.Flag) && Missing(item.Flag)>0)mask&=~item.Flag;
        return mask;
    }
    void SetResolutionOptions(CameraOptions options)
    {
        options.PrioritizeQuality=qualityMode.SelectedIndex==1;
        options.Features=AvailableEffects();
        options.LightPerson=CameraAssets.Has(options.Features,Effect.PortraitLight|Effect.Relight) && !options.CompareOriginal;
        options.Strength=strength.Value;
        options.Lens=barrel.Value;
        options.TargetHeight=ResolutionHeight;
        options.ModelFolder=Models;
        options.Report=report;
        InspectorOptions(options);
    }
    void DisposeResolution()
    {
        if(qualityClosed)return;
        qualityClosed=true;
        if(nvidiaCheck!=null)nvidiaCheck.Cancel();
        CancelQualityJob();
        foreach(var token in fetching.Values.ToArray())token.Cancel();
        if(table!=null)table.Dispose();
    }
}
