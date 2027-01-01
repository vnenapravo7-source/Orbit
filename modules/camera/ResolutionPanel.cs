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
        public bool QualityFirst=true,OutputSelected;
    }
    internal static readonly string[] OutputLabels={"Как на камере","1080p · Full HD","1440p · 2K","2160p · 4K"};
    static readonly int[] Heights={0,1080,1440,2160};
    readonly MediaChoice qualityMode=new MediaChoice("Приоритет",146,"Кадры","Качество");
    readonly MediaChoice targetMode=new MediaChoice("Выход",188,"Выход · исходный","Выход · 1080p","Выход · 1440p","Выход · 2160p");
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
    int ResolutionHeight { get {return Heights[Math.Max(0,targetMode.SelectedIndex)];} }
    void CreateResolutionPanel(FlowLayoutPanel page)
    {
        page.Controls.AddRange(new Control[]{
            MediaStyle.Label("Коррекция",223),engine,
            MediaStyle.Label("Фон и жесты",223),ai,
            Button("Все эффекты",169,OpenTable),
            qualityNote=Help(""),noise,temporal,detail,
            Help("Регулировка шума или чёткости включает коррекцию. Её можно выключить в разделе «Свет и цвет»."),
            strength});
        CreateInspector();
        page.Controls.AddRange(new Control[]{qualitySize=Help(""),qualityInfo=Help("")});
        hint.SetToolTip(qualityMode,"«Качество» совмещает фон с движением. Задержка до одного кадра.\n«Кадры» показывает свежий кадр сразу и снижает нагрузку.");
        hint.SetToolTip(targetMode,"Выход в звонки и снимки. 1440p — 2K, 2160p — 4K.");
        qualityMode.SelectedIndexChanged+=delegate{SyncOutput();};
        targetMode.SelectedIndexChanged+=delegate{SyncOutput(true);};
        targetMode.SelectionRepeated+=delegate{SyncOutput(true);};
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
        config.CameraEffects=(long)requested;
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
    void SyncOutput(bool explicitSize=false)
    {
        if(syncQuality || initial || applying)return;
        if(explicitSize)config.OutputSelected=true;
        report.Current=null;
        Save();
        Changed(true);
    }
    void OpenTable()
    {
        if(table==null || table.IsDisposed)
        {
            table=new CameraTable(SetEffect,ToggleDownload,(priority,target,explicitSize)=>{
                syncQuality=true;
                qualityMode.SelectedIndex=priority;targetMode.SelectedIndex=target;
                syncQuality=false;
                SyncOutput(explicitSize);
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
            strength.Value=70;barrel.Value=24;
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
        if((id&(CameraAssets.Saved|CameraAssets.BuiltIn))!=id)return;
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
            if(on && CameraAssets.Has(id,Effect.VideoMatte|Effect.Hair) && mode.SelectedIndex==0)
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
                    if(asset==PortraitEngine.FaceModel)faceInstalled=true;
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
        if(id==Effect.Flicker)
        {
            int k=AntiFlickerMode;
            return k<0?"Недоступно":k==1?"50 Гц":k==2?"60 Гц":k==3?"Авто":"Выкл";
        }
        if(!Selected(id))return "Выкл";
        if(Missing(id)>0)return "Нужны файлы";
        if(CameraAssets.Has(id,Effect.VideoMatte|Effect.Hair) && mode.SelectedIndex==0)return "Нужен фон";
        if(id==Effect.Depth && !DepthApplies)return "Фон выбран";
        if(id==Effect.Depth && depthAmount.Value==0)return "Глубина 0%";
        if((CameraAssets.Has(id,CameraAssets.Compact|Effect.MultiFrame) && strength.Value==0) ||
            (id==Effect.Lens && barrel.Value==0))return "Сила 0";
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
                if(CameraAssets.Has(id,Effect.Framing))return sample.Face.IsEmpty?"Поиск лица":"Анализ лица";
                return "Ожидание";
            }
            if(CameraAssets.Has(sample.Applied,id))
            {
                if(CameraAssets.Has(sample.Reduced,id))return "Быстрый режим";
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
        string note=quality?"Приоритет качества сохраняет эффекты и размер кадра. Для точного контура фон добавляет до одного кадра задержки.":
            "Приоритет кадров временно снижает нагрузку для плавности видео.";
        MediaStyle.Status(qualityNote,note);
        barrel.Visible=Selected(Effect.Lens);
        RefreshDepthControl();
        var sample=report.Current;
        string actual=session==null || sample==null?"":sample.Width+" × "+sample.Height+"   ·   "+sample.Ms.ToString("0.#")+" мс";
        MediaStyle.Status(qualitySize,actual==""?(ResolutionHeight==0?"Исходное разрешение":
            "Выход · "+ResolutionHeight+"p"):actual+" на обработку");
        int n=CameraTable.Features.Count(e=>Selected(e.Flag));
        string selected="Выбрано "+n+" из "+CameraTable.Features.Length+".";
        if(sample!=null && sample.Paused!=0 && !quality)selected+=" Часть эффектов временно ограничена.";
        if(fetching.Count>0)selected+=" Загружается пакетов · "+fetching.Count;
        else if(sample!=null && !String.IsNullOrEmpty(sample.Note))selected+=" "+sample.Note;
        MediaStyle.Status(qualityInfo,selected);
        ShowInspector();
        UpdateInsight(sample,quality);
        if(table!=null && !table.IsDisposed && table.Visible)
            table.UpdateState(qualityMode.SelectedIndex,targetMode.SelectedIndex,
                selected+" "+note,Selected,EffectStatus,Missing,fetching.ContainsKey,
                id=>percentages.ContainsKey(id)?percentages[id]:0,AntiFlickerMode>=0);
    }
    Effect AvailableEffects()
    {
        var mask=requested&CameraAssets.Saved;
        foreach(var item in CameraTable.Features)
            if(CameraAssets.Has(mask,item.Flag) && Missing(item.Flag)>0)mask&=~item.Flag;
        return mask;
    }
    void SetResolutionOptions(CameraOptions options)
    {
        options.PrioritizeQuality=qualityMode.SelectedIndex==1;
        options.Features=AvailableEffects();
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
        foreach(var token in fetching.Values.ToArray())token.Cancel();
        if(table!=null)table.Dispose();
    }
}
