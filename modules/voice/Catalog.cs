using System;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

partial class Tool
{
    readonly string folder=Path.Combine(Root,"voice-models");
    readonly MediaChoice models=new MediaChoice("Выберите модель",332);
    readonly MediaChoice locale=new MediaChoice("Язык",332,"Русский","Определять автоматически","Английский","Украинский",
        "Немецкий","Французский","Испанский","Итальянский","Польский","Португальский","Турецкий","Японский",
        "Китайский","Корейский","Нидерландский","Чешский","Финский","Шведский");
    readonly MediaChoice inputs=new MediaChoice("Микрофон",332);
    readonly MediaChoice action=new MediaChoice("Как начать и закончить",332,
        "Короткое нажатие или удержание","Нажать ещё раз для остановки","Удерживать сочетание");
    readonly MediaChoice delivery=new MediaChoice("Вставка",332,"В поле ввода или предпросмотр","Скопировать в буфер","Только предпросмотр");
    readonly MediaSlider noise=new MediaSlider("Шумоподавление sTools",0,100,50,328," %");
    readonly MediaCheck trim=new MediaCheck("Убирать тишину по краям",332,true);
    readonly Label summary=MediaStyle.Label("",338,46),language=MediaStyle.Label("Язык",332,23),
        microphone=MediaStyle.Label("Микрофон",204,30);
    readonly MediaButton download=new MediaButton("Скачать",107),importButton=new MediaButton("Импорт",103),
        remove=new MediaButton("Удалить",102),refresh=new MediaButton("Обновить",115);
    readonly MediaPage settings=new MediaPage();
    string[][] installed=new string[0][];
    bool populating,discovering;
    readonly CancellationTokenSource stopDiscovery=new CancellationTokenSource();
    Task<VoiceInput.Endpoint[]> discovery;
    readonly HashSet<string> damaged=new HashSet<string>();
    System.Windows.Forms.Timer pendingSave;
    string preferred="";
    LocalSpeech.Asset Model
    {
        get
        {
            int i=models.SelectedIndex-installed.Length;
            return i<0?null:LocalSpeech.Models[i];
        }
    }
    VoiceInput.Endpoint Input {get{return inputs.SelectedItem as VoiceInput.Endpoint;}}
    string SettingsFile{get{return Path.Combine(folder,"preferences.txt");}}
    string ModelId {get{return Model==null?"windows:"+installed[models.SelectedIndex][0]:Model.Name;}}
    static string DeviceKey(string id)
    {
        using(var sha=SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(id))).Replace("-","");
    }
    bool Exists(LocalSpeech.Asset item)
    {
        var file=new FileInfo(Path.Combine(folder,item.Name));
        return file.Exists && file.Length==item.Size && (file.Attributes&FileAttributes.ReparsePoint)==0;
    }
    bool Cached(LocalSpeech.Asset item){return !damaged.Contains(item.Name) && Exists(item);}
    bool Available(LocalSpeech.Asset item){return item==null || Cached(item) && Cached(LocalSpeech.EngineFor(item));}
    void RefreshCatalog()
    {
        SetModels(models.SelectedIndex);Describe();
    }
    string VoiceError(Exception error)
    {
        var cache=error as LocalSpeech.BadCache;
        if(cache!=null)
        {
            damaged.Add(cache.Item.Name);RefreshCatalog();
            return cache.Message;
        }
        var network=error as System.Net.WebException;
        if(network!=null)
        {
            var response=network.Response as System.Net.HttpWebResponse;
            string reason=response==null?network.Status.ToString():"HTTP "+(int)response.StatusCode;
            if(response!=null)response.Dispose();
            return "Не удалось получить пакет ("+reason+"). Повторите загрузку или используйте «Импорт».";
        }
        return error.GetBaseException().Message;
    }
    void CreatePanel()
    {
        settings.Dock=DockStyle.Left;settings.Width=375;
        var row=settings.Body;
        var fields=row.Controls;
        fields.AddRange(new Control[]{MediaStyle.Label("Распознавание на компьютере",338,24),models,summary,
            download,importButton,remove,language,locale,microphone,refresh,inputs,noise,
            MediaStyle.Label("Режим горячей клавиши",336,23),action,MediaStyle.Label("Куда отправлять текст",336,23),delivery,trim});
        foreach(int i in new[]{2,5,7,9,10,11,13,15})row.SetFlowBreak(fields[i],true);
        models.SelectedIndexChanged+=delegate{if(!populating){Describe();Save();}};
        inputs.SelectedIndexChanged+=delegate{
            if(populating)return;
            noise.Visible=Input!=null && Input.Processed;
            preferred=Input==null?"":DeviceKey(Input.Id);Save();
        };
        locale.SelectedIndexChanged+=delegate{Save();};action.SelectedIndexChanged+=delegate{Save();};
        delivery.SelectedIndexChanged+=delegate{Save();};trim.CheckedChanged+=delegate{Save();};
        noise.ValueChanged+=delegate{Save();};
        download.Click+=delegate{Install(false);};importButton.Click+=delegate{Install(true);};
        remove.Click+=delegate{Remove();};refresh.Click+=delegate{Discover();};
        voiceTip.SetToolTip(importButton,"Проверенные локальные файлы модели и движка.");
        voiceTip.SetToolTip(action,"В первом режиме отпустите сочетание до 300 мс для переключения. Удерживайте дольше для записи до отпускания.");
        voiceTip.SetToolTip(delivery,"Вставка по хоткею возможна в исходное поле Edit или RichEdit. Пароли и другие поля остаются в предпросмотре.");
        voiceTip.SetToolTip(trim,"Перед распознаванием удаляются начальная и конечная тишина с запасом 250 мс.");
    }
    void LoadSettings()
    {
        populating=true;
        string problem="";
        var saved=new string[0];
        try
        {
            if(native)
            {
                try{installed=WindowsSpeech.List();}
                catch(Exception e)
                {
                    problem="Windows Speech недоступен. Используйте локальную модель.";
                    System.Diagnostics.Trace.TraceWarning("Windows Speech: "+e.GetType().Name);
                }
            }
            try
            {
                if(File.Exists(SettingsFile) && new FileInfo(SettingsFile).Length<=4096)
                    saved=File.ReadAllLines(SettingsFile);
            }
            catch(Exception e){problem="Настройки не прочитаны. "+e.Message;}
            string stored=saved.ElementAtOrDefault(0)??"";
            var ids=installed.Select(s=>"windows:"+s[0]).Concat(LocalSpeech.Models.Select(m=>m.Name)).ToArray();
            int index=Array.IndexOf(ids,stored);
            if(index<0)
            {
                int legacy=Array.FindIndex(LocalSpeech.Models,m=>stored.Contains(m.Name));
                if(legacy>=0)index=legacy+installed.Length;
                else if(installed.Length>0)index=0;
                else index=Math.Max(0,Array.FindIndex(LocalSpeech.Models,Available));
            }
            SetModels(index);
            var code=(saved.ElementAtOrDefault(1)??"ru").ToLowerInvariant();
            locale.SelectedIndex=Math.Max(0,Array.IndexOf(LocalSpeech.Languages,code));
            string behaviour=saved.ElementAtOrDefault(2);
            action.SelectedIndex=behaviour=="hold"?2:behaviour=="toggle"?1:0;
            delivery.SelectedIndex=saved.ElementAtOrDefault(3)=="copy"?1:saved.ElementAtOrDefault(3)=="view"?2:0;
            trim.Checked=saved.ElementAtOrDefault(4)!="full";
            int value;
            if(Int32.TryParse(saved.ElementAtOrDefault(5),out value))noise.Value=value;
            preferred=saved.ElementAtOrDefault(6)??"";
            inputs.Set(new[]{VoiceRecorder.Default()},0);
            noise.Visible=false;
        }
        finally{populating=false;}
        Describe();if(problem!="")Report(problem);
    }
    void SetModels(int index)
    {
        bool old=populating;populating=true;
        try
        {
            models.Set(installed.Select(s=>"Windows · "+s[1]).Concat(LocalSpeech.Models.Select(m=>
                m.Title+"  ·  "+m.Amount+(Available(m)?"  ·  есть":""))),index);
        }
        finally{populating=old;}
    }
    void Describe()
    {
        var model=Model;
        bool windows=model==null,ready=Available(model);
        download.Visible=importButton.Visible=remove.Visible=!windows;
        download.Text=ready?"Проверить":"Скачать";
        remove.Enabled=!windows && File.Exists(Path.Combine(folder,model.Name));
        locale.Visible=language.Visible=!windows && !model.Parakeet && !model.Gigaam && !model.Ultra;
        if(windows)summary.Text="Windows Speech · язык из системы";
        else
        {
            string needed=Cached(model)?"":model.Amount;
            var engine=LocalSpeech.EngineFor(model);
            if(!Cached(engine))needed+=(needed==""?"":" + ")+engine.Amount+" для движка";
            summary.Text=(ready?"Установлено":needed)+(model.Gigaam?" · русский, CPU":(model.Parakeet || model.Ultra)?" · автоязык":" · Whisper");
        }
        if(!windows)voiceTip.SetToolTip(summary,model.Name+" · "+model.Url);
        else voiceTip.SetToolTip(summary,"Встроенный голосовой пакет Windows");
        Report(ready?"Запишите фразу кнопкой или сочетанием клавиш.":"Скачайте модель или выберите локальные файлы. Голос остаётся на компьютере.");
    }
    void Save()
    {
        if(populating || closed || models.SelectedIndex<0)return;
        if(pendingSave==null)
        {
            pendingSave=new System.Windows.Forms.Timer{Interval=300};
            pendingSave.Tick+=delegate{pendingSave.Stop();WritePreferences();};
        }
        pendingSave.Stop();pendingSave.Start();
    }
    void WritePreferences()
    {
        string temp=SettingsFile+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            Directory.CreateDirectory(folder);
            LocalSpeech.RejectLink(folder);
            File.WriteAllLines(temp,new[]{ModelId,LocalSpeech.Languages[locale.SelectedIndex],
                action.SelectedIndex==2?"hold":action.SelectedIndex==1?"toggle":"auto",
                delivery.SelectedIndex==1?"copy":delivery.SelectedIndex==2?"view":"field",
                trim.Checked?"trim":"full",noise.Value.ToString(),preferred});
            if(File.Exists(SettingsFile)){LocalSpeech.RejectLink(SettingsFile);File.Replace(temp,SettingsFile,null);}
            else File.Move(temp,SettingsFile);
        }
        catch(Exception e){Report("Не удалось сохранить настройки. "+e.Message);}
        finally
        {
            try{if(File.Exists(temp))File.Delete(temp);}
            catch(IOException e){Report("Не удалось удалить временный файл. "+e.Message);}
        }
    }
    async void Discover()
    {
        if(discovering || job!=null || closed || !native)return;
        discovering=true;refresh.Enabled=inputs.Enabled=false;
        var list=new List<VoiceInput.Endpoint>{VoiceRecorder.Default()};
        string warning="";
        try
        {
            try{list.AddRange(await Task.Run(()=>VoiceRecorder.Devices().ToArray()));}
            catch(Exception e){warning="Не удалось обновить входы Windows. "+e.GetBaseException().Message;}
            if(!closed && !String.IsNullOrEmpty(Environment.GetEnvironmentVariable("ORBIT_AUDIO")))
            {
                var token=stopDiscovery.Token;
                try
                {
                    discovery=Task.Run(()=>VoiceInput.Devices(token),token);
                    list.AddRange(await discovery);
                }
                catch(OperationCanceledException){if(closed)return;throw;}
                catch(Exception e){warning=e.GetBaseException().Message+" Доступен системный вход.";}
                finally{discovery=null;}
            }
            if(closed)return;
            int index=list.FindIndex(device=>DeviceKey(device.Id)==preferred);
            if(index<0 && preferred!="")
            {
                list.Add(new VoiceInput.Endpoint{Id="missing",Name="Выберите микрофон"});
                index=list.Count-1;
                warning="Выбранный микрофон недоступен. Выберите другой или обновите список.";
            }
            populating=true;
            inputs.Set(list,Math.Max(0,index));
            noise.Visible=Input.Processed;
            if(warning!="" && job==null)Report(warning);
        }
        finally
        {
            populating=discovering=false;
            if(!closed){refresh.Enabled=inputs.Enabled=true;UpdateUi();}
        }
    }
    async void Install(bool fromDisk)
    {
        if(closed || job!=null || Model==null)return;
        var model=Model;
        var engine=LocalSpeech.EngineFor(model);
        string engineLabel=model.Gigaam?"Sherpa-ONNX":model.Ultra?"transcribe.cpp":"whisper.cpp";
        bool check=Available(model) && !fromDisk;
        var cts=job=new CancellationTokenSource();
        UpdateUi();Report(check?"Проверка контрольных сумм…":"Подготовка файлов…");
        IProgress<string> progress=new Progress<string>(message=>{if(!closed && job==cts)Report(message);});
        bool engineValid=false;
        try
        {
            string runtime=null,source=null;
            if(fromDisk)
            {
                if(Cached(engine))
                {
                    // A same-size damaged ZIP must be replaceable offline too.
                    try
                    {
                        operation=Task.Run(()=>engine.CheckInstalled(folder,cts.Token));
                        await operation;
                        engineValid=true;
                    }
                    catch(LocalSpeech.BadCache ex){if(!closed)Report(VoiceError(ex));}
                }
                if(closed || cts.IsCancellationRequested)return;
                using(var picker=new OpenFileDialog())
                {
                    if(!engineValid)
                    {
                        picker.Title=model.Gigaam ? "Архив Sherpa-ONNX · Windows x64" : model.Ultra ? "Архив transcribe.cpp · Windows x64" : "Движок whisper-bin-x64.zip · b5907";
                        picker.Filter=model.Gigaam ? "Движок|*.tar.bz2" : model.Ultra ? "Движок|*.tar.gz" : "Движок|*.zip";
                        if(picker.ShowDialog(this)!=DialogResult.OK || closed || cts.IsCancellationRequested)return;
                        runtime=picker.FileName;
                    }
                    if(engineValid || !Cached(model))
                    {
                        picker.FileName="";picker.Title="Модель "+model.Name;
                        picker.Filter=model.Gigaam ? "Модель|*.tar.bz2" : model.Ultra ? "Модель|*.gguf" : "Модель|*.bin";
                        if(picker.ShowDialog(this)!=DialogResult.OK || closed || cts.IsCancellationRequested)return;
                        source=picker.FileName;
                    }
                }
            }
            operation=Task.Run(delegate{
                if(check)engine.CheckInstalled(folder,cts.Token);
                else if(!engineValid)engine.Install(folder,runtime,cts.Token,n=>progress.Report(engineLabel+" · "+n+" %"));
                engineValid=true;
                if(check || fromDisk && source==null)model.CheckInstalled(folder,cts.Token);
                else model.Install(folder,source,cts.Token,n=>progress.Report(model.Title+" · "+n+" %"));
                if(model.Gigaam) {
                    progress.Report("Подготовка модели GigaAM v3…");
                    GigaamSpeech.Prepare(folder,cts.Token);
                }
            });
            await operation;
            if(!closed)
            {
                damaged.Remove(engine.Name);damaged.Remove(model.Name);RefreshCatalog();
                Report(model.Title+" · файлы проверены. Можно начать запись.");
            }
        }
        catch(Exception e)
        {
            if(!closed && engineValid && damaged.Remove(engine.Name))RefreshCatalog();
            if(!closed)Report(cts.IsCancellationRequested?"Загрузка отменена.":VoiceError(e));
        }
        finally
        {
            job=null;operation=null;cts.Dispose();
            if(!closed)UpdateUi();
        }
    }
    void Remove()
    {
        if(closed || Model==null || job!=null)return;
        var model=Model;
        var pack=LocalSpeech.EngineFor(model);
        string path=Path.Combine(folder,model.Name);
        using(var dialog=new VoiceConfirmation(model.Title))
            if(dialog.ShowDialog(this)!=DialogResult.OK || closed || job!=null)return;
        try
        {
            LocalSpeech.RejectLink(folder);
            if(File.Exists(path)){LocalSpeech.RejectLink(path);File.Delete(path);}
            if(model.Gigaam)GigaamSpeech.RemovePrepared(folder);
            if(LocalSpeech.Models.Where(m=>LocalSpeech.EngineFor(m)==pack).All(m=>!File.Exists(Path.Combine(folder,m.Name))))
            {
                string engine=Path.Combine(folder,pack.Name);
                if(File.Exists(engine)){LocalSpeech.RejectLink(engine);File.Delete(engine);}
            }
            SetModels(models.SelectedIndex);Describe();Report("Модель удалена из sTools.");
        }
        catch(Exception e){Report(e.Message);}
    }
}
