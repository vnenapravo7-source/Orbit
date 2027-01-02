using System;
using System.Windows.Forms;
using System.Linq;
using System.Drawing;
using System.Text;
using System.Runtime.InteropServices;

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

partial class Tool : Orbit
{
    readonly bool native=Environment.OSVersion.Platform==PlatformID.Win32NT;
    readonly TextBox text=new TextBox{Multiline=true,MaxLength=131072,AccessibleName="Распознанный текст",
        ScrollBars=ScrollBars.None,AcceptsReturn=true,WordWrap=true};
    readonly Label state=new Label{Dock=DockStyle.Bottom,Height=54,ForeColor=MediaStyle.Sub,
        Padding=new Padding(6,1,6,1),TextAlign=ContentAlignment.MiddleLeft,AutoEllipsis=true};
    readonly MediaButton button,cancel,copy,clear;
    readonly ToolTip voiceTip=new ToolTip();
    readonly Panel speechView=new Panel{Dock=DockStyle.Fill};
    readonly Panel layoutView=new Panel{Dock=DockStyle.Fill,Visible=false};
    readonly MediaButton[] views;
    readonly VoiceBubble bubble;
    readonly NotifyIcon indicator=new NotifyIcon{Icon=SystemIcons.Information};
    readonly Stopwatch clock=new Stopwatch();
    VoiceRecorder recording;
    System.Threading.CancellationTokenSource job;
    Task operation;
    Timer timer;
    bool closed,held,transcribing;
    IntPtr target,window;
    [StructLayout(LayoutKind.Sequential)]
    struct GuiInfo
    {
        public int size, flags;
        public IntPtr active, focus, capture, menu, move, caret;
        public int left, top, right, bottom;
    }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder name, int count);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int Style(IntPtr h, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr param, string value, uint flags, uint ms, out IntPtr result);

    // Only native editable, non-password controls can receive EM_REPLACESEL.
    // Unknown controls (including browsers) stay in preview; never synthesize global input.
    static IntPtr Focus(IntPtr owner)
    {
        if (owner == IntPtr.Zero || owner != GetForegroundWindow()) return IntPtr.Zero;
        var info = new GuiInfo { size = Marshal.SizeOf(typeof(GuiInfo)) };
        uint pid, editPid;
        uint thread = GetWindowThreadProcessId(owner, out pid);
        if (thread == 0 || !GetGUIThreadInfo(thread, ref info) || info.active != owner ||
            info.focus == IntPtr.Zero || GetWindowThreadProcessId(info.focus, out editPid) != thread ||
            editPid != pid || info.menu != IntPtr.Zero) return IntPtr.Zero;
        var name = new StringBuilder(128);
        GetClassName(info.focus, name, name.Capacity);
        string cls = name.ToString().ToUpperInvariant();
        if(cls!="EDIT" && cls!="RICHEDIT20W" && cls!="RICHEDIT50W" && cls!="RICHEDITD2DPT" &&
           !cls.StartsWith("WINDOWSFORMS10.EDIT.",StringComparison.Ordinal) &&
           !cls.StartsWith("WINDOWSFORMS10.RICHEDIT",StringComparison.Ordinal)) return IntPtr.Zero;
        int style = Style(info.focus, -16);
        IntPtr password;
        if (style == 0 || (style & (0x20 | 0x800 | 0x08000000)) != 0 ||
            SendMessageTimeout(info.focus, 0xD2, IntPtr.Zero, null, 2, 150, out password) == IntPtr.Zero ||
            password != IntPtr.Zero) return IntPtr.Zero;
        return info.focus;
    }

    public Tool()
    {
        Text="sTools · Диктовка и раскладка";
        Size=new Size(842,554);MinimumSize=new Size(700,485);
        CreatePanel();
        button=new MediaButton("Начать запись",159,()=>Toggle(false),true);
        cancel=new MediaButton("Отменить",113,Cancel);
        copy=new MediaButton("Скопировать",130,Copy);
        clear=new MediaButton("Очистить",108,()=>text.Clear());
        indicator.Text="sTools · Запись микрофона";
        indicator.DoubleClick+=delegate{Reveal();};
        bubble=new VoiceBubble(Stop,Cancel);
        voiceTip.SetToolTip(button,"Запись до "+VoiceRecorder.Limit+" секунд. Повторное нажатие завершит запись.");
        var actions=MediaStyle.Row();
        actions.Dock=DockStyle.Bottom;actions.Padding=new Padding(2,5,0,0);
        actions.Controls.AddRange(new Control[]{button,cancel,copy,clear});
        var result=new Panel{Dock=DockStyle.Fill,Padding=new Padding(8,0,4,0)};
        var caption=new Label{Text="Текст",Dock=DockStyle.Top,Height=32,Padding=new Padding(5,0,0,0),
            TextAlign=ContentAlignment.MiddleLeft,ForeColor=MediaStyle.Sub};
        string intro="Запись · "+CompactHotkey(Keys.D)+"\nОтмена · "+CompactHotkey(Keys.X);
        var hotkeys=new Label{Text=intro,ForeColor=MediaStyle.Sub,Dock=DockStyle.Top,Height=48,
            Padding=new Padding(4,0,4,0),TextAlign=ContentAlignment.MiddleLeft};
        result.Controls.AddRange(new Control[]{new VoiceEditor(text),caption,hotkeys});
        speechView.Controls.AddRange(new Control[]{result,settings,state,actions});
        var navigation=MediaStyle.Row();
        views=new[]{new MediaButton("Диктовка",118,()=>ShowView(0)),
            new MediaButton("Раскладка",118,()=>ShowView(1)),
            new MediaButton("Перевод",118,()=>ShowView(2))};
        navigation.Controls.AddRange(views);
        Controls.AddRange(new Control[]{speechView,layoutView,navigation});
        ShowView(0);
        text.TextChanged+=delegate{copy.Enabled=clear.Enabled=job==null && text.TextLength>0;};
        UpdateUi();
    }
    void Report(string message)
    {
        if(closed)return;
        MediaStyle.Status(state,message);voiceTip.SetToolTip(state,message);
    }
    protected override void StartModule()
    {
        LoadSettings();
        MountLayout(layoutView);
        ActiveControl=models;
        if(native)
        {
            Hotkey(Keys.D,()=>Toggle(true));
            Hotkey(Keys.X,Cancel);
            BeginInvoke((Action)Discover);
        }
        timer=Every(65,OnTimer);
        timer.Stop();
        UpdateUi();
    }
    protected override void CatalogAction(char code,int hostPid)
    {
        if(code=='X')Cancel();
        if(code=='D' || code=='L' || code=='T')
        {
            ShowView(code=='D'?0:code=='L'?1:2);
            Reveal();
        }
    }
    protected override void Open(){Reveal();}
    void ShowView(int index)
    {
        speechView.Visible=index==0;
        layoutView.Visible=index!=0;
        if(index!=0)Switch(index-1);
        for(int i=0;i<views.Length;i++)views[i].Highlighted=i==index;
    }
    void UpdateUi()
    {
        if(closed)return;
        bool busy=job!=null;
        settings.Enabled=!busy;
        action.Enabled=EffectiveKey(Keys.D)!=Keys.None;
        button.Enabled=!busy && (!discovering || preferred=="") || recording!=null && !recording.Ending;
        button.Text=recording==null?"Начать запись":"Завершить";
        cancel.Enabled=busy && !job.IsCancellationRequested;
        text.ReadOnly=busy;
        copy.Enabled=clear.Enabled=!busy && text.TextLength>0;
        indicator.Visible=recording!=null && !recording.Ending;
        if(recording!=null || transcribing)
        {
            if(!bubble.Visible)bubble.Present(this);
            timer.Start();
        }
        else
        {
            bubble.Hide();
            if(timer!=null)timer.Stop();
        }
    }
    void Copy()
    {
        if(text.TextLength==0 || closed)return;
        try{Clipboard.SetText(text.Text);Report("Текст скопирован.");}
        catch(ExternalException){Report("Буфер обмена занят. Текст доступен здесь.");Reveal();}
    }
    void Deliver(string result)
    {
        if(String.IsNullOrWhiteSpace(result)){Report("Речь не распознана. Попробуйте ещё раз.");Reveal();return;}
        text.Text=result;
        if(delivery.SelectedIndex==1){Copy();return;}
        IntPtr ignored;
        // Re-check the exact edit at the last possible moment. Never refocus a
        // different app, simulate Ctrl+V or type into an unknown/password field.
        if(delivery.SelectedIndex==0 && target!=IntPtr.Zero && Focus(window)==target &&
           GetForegroundWindow()==window &&
           SendMessageTimeout(target,0xC2,new IntPtr(1),text.Text,2,300,out ignored)!=IntPtr.Zero)
        {
            Report("Текст отправлен в исходное поле.");return;
        }
        Report("Проверьте текст. Кнопка «Скопировать» перенесёт его в буфер.");
        Reveal();
    }
    void OnTimer()
    {
        if(closed)return;
        if(target!=IntPtr.Zero && Focus(window)!=target)target=IntPtr.Zero;
        if(recording!=null)
        {
            if(held && !HotkeyDown(Keys.D))
            {
                held=false;
                if(StopOnRelease(action.SelectedIndex,clock.ElapsedMilliseconds))Stop();
            }
            if(clock.ElapsedMilliseconds>VoiceRecorder.Limit*1000+1000)Stop();
            bubble.UpdateMeter(recording.Peak,recording.Milliseconds,false);
            ReportCardReading(recording.Ending?-1:recording.Peak);
        }
    }
    internal static bool StopOnRelease(int mode,long elapsed)
    {
        return mode==2 || mode==0 && elapsed>=300;
    }
    void Stop()
    {
        if(recording==null || recording.Ending)return;
        recording.End();held=false;UpdateUi();Report("Завершение записи…");
    }
    void Cancel()
    {
        if(closed || job==null)return;
        target=IntPtr.Zero;
        job.Cancel();
        Stop();
        UpdateUi();Report("Отмена…");
    }
    void Toggle(bool hotkey)
    {
        if(closed)return;
        if(job!=null){Stop();return;}
        if(OwnedForms.Any(f=>f.Visible))return;
        if(discovering && preferred!=""){Report("Идёт поиск выбранного микрофона.");Reveal();return;}
        if(Input==null || Input.Id=="missing"){Report("Выберите доступный микрофон.");Reveal();return;}
        if(models.SelectedIndex<0 || !Available(Model))
        {Report("Сначала скачайте выбранную модель или укажите её локальные файлы.");Reveal();return;}
        window=hotkey?GetForegroundWindow():IntPtr.Zero;
        target=hotkey && delivery.SelectedIndex==0 && window!=Handle?Focus(window):IntPtr.Zero;
        held=hotkey && action.SelectedIndex!=1;
        Record();
    }
    async Task PreviewRecording(VoiceRecorder run,Task capture,Func<byte[],System.Threading.CancellationToken,string> recognize,
        System.Threading.CancellationToken token)
    {
        using(var partial=System.Threading.CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            while(!capture.IsCompleted && !partial.IsCancellationRequested)
            {
                if(await Task.WhenAny(capture,Task.Delay(3000,partial.Token))==capture || partial.IsCancellationRequested)
                    break;
                var sample=run.RecentAudio(partial.Token);
                if(sample==null)continue;
                var recognition=Task.Run(()=> {
                    try {return recognize(sample,partial.Token);}
                    finally {Array.Clear(sample,0,sample.Length);}
                });
                if(await Task.WhenAny(capture,recognition)==capture)partial.Cancel();
                try
                {
                    var value=await recognition;
                    if(!closed && !capture.IsCompleted && !String.IsNullOrWhiteSpace(value))
                    {
                        text.Text=value;
                        bubble.ShowDraft(value.Replace('\r',' ').Replace('\n',' '));
                    }
                }
                catch(Exception e)
                {
                    if(!partial.IsCancellationRequested)Trace.TraceWarning("Черновик диктовки: "+e.Message);
                }
            }
        }
    }

    async void Record()
    {
        var model=Model;
        string languageCode=LocalSpeech.Languages[locale.SelectedIndex];
        string system=model==null?installed[models.SelectedIndex][0]:null;
        var cts=job=new System.Threading.CancellationTokenSource();
        var run=recording=new VoiceRecorder(Input,noise.Value,trim.Checked);
        byte[] wave=null;
        string priorText=text.Text;
        try
        {
            clock.Restart();
            bubble.ShowDraft("");
            bubble.UpdateMeter(0,0,false);
            UpdateUi();
            Report("Идёт запись · до "+VoiceRecorder.Limit+" с · отмена "+CompactHotkey(Keys.X));
            Func<byte[],System.Threading.CancellationToken,string> recognize=(audio,token)=>model==null?
                WindowsSpeech.Run(system,audio,token):LocalSpeech.Run(folder,model,languageCode,audio,token);
            var capture=Task.Run(()=>run.Capture(cts.Token));
            var preview=PreviewRecording(run,capture,recognize,cts.Token);
            operation=Task.WhenAll(capture,preview);
            await operation;
            wave=capture.Result;
            cts.Token.ThrowIfCancellationRequested();
            recording=null;
            ReportCardReading(-1);
            transcribing=true;
            UpdateUi();bubble.UpdateMeter(0,0,true);
            Report("Распознавание · "+(model==null?"Windows Speech":model.Title));
            var recognition=Task.Run(()=>recognize(wave,cts.Token));
            operation=recognition;
            string result=await recognition;
            cts.Token.ThrowIfCancellationRequested();
            if(!closed)Deliver(result);
        }
        catch(Exception e)
        {
            if(!closed)
            {
                if(cts.IsCancellationRequested)text.Text=priorText;
                Report(cts.IsCancellationRequested?"Запись отменена.":VoiceError(e));
                if(!cts.IsCancellationRequested)Reveal();
            }
        }
        finally
        {
            clock.Stop();
            ReportCardReading(-1);
            if(wave!=null)Array.Clear(wave,0,wave.Length);
            target=window=IntPtr.Zero;
            held=transcribing=false;recording=null;operation=null;
            job=null;cts.Dispose();UpdateUi();
        }
    }
    protected override void StopModule(){StopLayout();Shutdown();}
    void Shutdown()
    {
        if(closed)return;
        if(pendingSave!=null)
        {
            if(pendingSave.Enabled)WritePreferences();
            pendingSave.Dispose();
        }
        closed=true;
        stopDiscovery.Cancel();
        if(discovery!=null && !discovery.IsCompleted)
        {
            try
            {
                if(!discovery.Wait(1100))Trace.TraceWarning("Audio input list still terminating.");
            }
            catch(AggregateException ex)
            {
                if(!(ex.GetBaseException() is OperationCanceledException))
                    Trace.TraceWarning("Audio input list: "+ex.GetBaseException().GetType().Name);
            }
        }
        stopDiscovery.Dispose();
        if(timer!=null)timer.Dispose();
        if(recording!=null)recording.End();
        if(job!=null)job.Cancel();
        if(operation!=null && !operation.IsCompleted)
        {
            try
            {
                if(!operation.Wait(1800))Trace.TraceWarning("Voice worker still terminating.");
            }
            catch(AggregateException ex)
            {
                if(!(ex.GetBaseException() is OperationCanceledException))
                    Trace.TraceWarning("Voice shutdown: "+ex.GetBaseException().GetType().Name);
            }
        }
        indicator.Dispose();bubble.Dispose();voiceTip.Dispose();
    }
    protected override void Dispose(bool disposing)
    {
        if(disposing)
        {
            if(!stopping)StopLayout();
            strip.Dispose();
            Shutdown();
        }
        base.Dispose(disposing);
    }
#if VOICE_TEST
    internal static void VerifyIntegratedViews()
    {
        string previous=Root;
        string empty=Path.Combine(Path.GetTempPath(),"stools-voice-layout-"+Guid.NewGuid().ToString("N"));
        Root=empty;
        try
        {
            using(var app=new Tool())
            {
                app.MountLayout(app.layoutView,false);
                app.Show();
                for(int index=0;index<app.views.Length;index++)
                {
                    app.views[index].PerformClick();
                    if(app.speechView.Visible!=(index==0) || app.layoutView.Visible!=(index!=0) ||
                       index!=0 && !app.pages[index-1].Visible || !app.views[index].Highlighted)
                        throw new Exception("Unified voice workspace view "+index);
                }
                app.Close();
            }
        }
        finally {Root=previous;}
    }
#endif
}
#if VOICE_TEST
static class VoiceTest
{
    static double Tone(int rate,int frequency)
    {
        var pcm=new byte[rate*2];
        for(int i=0;i<rate;i++)
        {
            int sample=(int)(12000*Math.Sin(2*Math.PI*frequency*i/rate));
            pcm[2*i]=unchecked((byte)sample);pcm[2*i+1]=unchecked((byte)(sample>>8));
        }
        var wav=VoiceRecorder.Prepare(pcm,pcm.Length,false,rate);
        if(wav.Length!=32044 || BitConverter.ToInt32(wav,24)!=16000)
            throw new Exception("Timebase "+rate);
        double energy=0;
        for(int i=0;i<15000;i++)
        {
            int value=BitConverter.ToInt16(wav,44+2*(500+i));
            energy+=(double)value*value;
        }
        return Math.Sqrt(energy/15000);
    }
    static void CheckAssets()
    {
        string folder=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).FullName;
        var token=System.Threading.CancellationToken.None;
        try
        {
            var sample=new LocalSpeech.Asset("test.bin",3,"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
            string path=Path.Combine(folder,sample.Name),source=Path.Combine(folder,"source.bin");
            File.WriteAllBytes(source,Encoding.ASCII.GetBytes("abc"));
            sample.Install(folder,source,token,n=>{});
            sample.Install(folder,null,token,n=>{throw new Exception("Missed verified cache");});
            File.WriteAllBytes(source,Encoding.ASCII.GetBytes("bad"));
            try{sample.Install(folder,source,token,n=>{});throw new Exception("Accepted damaged import");}
            catch(InvalidDataException){}
            sample.CheckInstalled(folder,token);
            File.Copy(source,path,true);
            try{sample.CheckInstalled(folder,token);throw new Exception("Accepted same-size corruption");}
            catch(LocalSpeech.BadCache e){if(e.Item!=sample)throw;}
            using(var cancel=new System.Threading.CancellationTokenSource())
            {
                try{sample.Install(folder,source,cancel.Token,n=>cancel.Cancel());throw new Exception("Ignored cancellation");}
                catch(OperationCanceledException){}
            }
            if(Directory.GetFiles(folder).Length!=2)throw new Exception("Unfinished import");
            if(Environment.GetEnvironmentVariable("VOICE_TEST_FETCH")=="1")
            {
                foreach(var asset in new[]{LocalSpeech.Engine,LocalSpeech.Models[0]})
                {
                    asset.Install(folder,null,token,n=>{});
                    asset.Install(folder,null,token,n=>{throw new Exception("Missed download cache");});
                    asset.CheckInstalled(folder,token);
                    Console.WriteLine("Downloaded and rechecked "+asset.Name);
                }
            }
        }
        finally{Directory.Delete(folder,true);}
    }
    [STAThread] static void Main(string[] args)
    {
        if(args.Length==1 && args[0]=="--gigaam-asr")Environment.Exit(GigaamWorker.Run());
        Tool.VerifyIntegratedViews();
        CheckAssets();
        foreach(int rate in new[]{8000,11025,16000,22050,32000,44100,48000,96000})
        {
            var level=Tone(rate,1000);
            if(level<7900 || level>8950)throw new Exception("Changed voice gain "+rate);
        }
        if(Tone(48000,12000)>100)throw new Exception("Aliasing");
        var stereo=new byte[]{255,127,255,127,0,128,0,128,0,0,16,0};
        if(VoiceRecorder.Downmix(stereo,stereo.Length)!=6 || BitConverter.ToInt16(stereo,0)!=32767 ||
           BitConverter.ToInt16(stereo,2)!=-32768 || BitConverter.ToInt16(stereo,4)!=8)
            throw new Exception("Stereo mix");
        try{VoiceRecorder.Downmix(stereo,6);throw new Exception("Incomplete stereo accepted");}catch(InvalidDataException){}
        var devices = VoiceInput.Parse(@"{""Ok"":[[""in:device"",""Microphone"",10,true],[""out:device"",""Speaker"",10,false],[""in:a\""b"",""invalid"",0,false]]}");
        if (devices.Length != 1 || devices[0].Id != "in:device") throw new Exception("Invalid endpoint");
        bool rejected = false;
        try { VoiceInput.Parse(@"{""Err"":""unavailable""}"); }
        catch (IOException) { rejected = true; }
        if (!rejected) throw new Exception("Error accepted");
        if (!LocalSpeech.Asset.Allowed(new Uri(LocalSpeech.Engine.Url)) ||
            LocalSpeech.Asset.Allowed(new Uri("http://github.com/download")) ||
            LocalSpeech.Asset.Allowed(new Uri("https://hf.co.example.com/file")) ||
            LocalSpeech.Asset.Allowed(new Uri("https://user@github.com/file")) ||
            !LocalSpeech.Models.All(m=>LocalSpeech.Asset.Allowed(new Uri(m.Url)))) throw new Exception("URL policy");
        var wav=LocalSpeech.Wave(new byte[96000],96000);
        if(wav.Length!=32044 || BitConverter.ToInt32(wav,24)!=16000 || BitConverter.ToInt32(wav,40)!=32000) throw new Exception("WAV");
        try { LocalSpeech.Engine.Verify(new MemoryStream(wav)); throw new Exception("hash"); } catch(InvalidDataException) {}
        if(Environment.GetEnvironmentVariable("VOICE_TEST_ZIP")!=null) {
            string dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).FullName;
            try {
                LocalSpeech.Engine.Install(dir, Environment.GetEnvironmentVariable("VOICE_TEST_ZIP"), System.Threading.CancellationToken.None,n=>{});
                LocalSpeech.Engine.Install(dir,null,System.Threading.CancellationToken.None,n=>{throw new Exception("cache");});
                LocalSpeech.Extract(Path.Combine(dir,LocalSpeech.Engine.Name),dir);
                File.Delete(Path.Combine(dir,LocalSpeech.Engine.Name));
                if (Directory.GetFiles(dir).Length!=13 || Directory.GetFiles(dir,"*.exe").Length!=1) throw new Exception("archive");
            } finally { Directory.Delete(dir,true); }
        }
        if(!Tool.StopOnRelease(0,350) || Tool.StopOnRelease(0,90) || Tool.StopOnRelease(1,1000) ||
            !Tool.StopOnRelease(2,50))throw new Exception("Hold and toggle");
        if(LocalSpeech.Models.Select(m=>m.Name).Distinct().Count()!=LocalSpeech.Models.Length ||
           LocalSpeech.Models.Length<10 || !LocalSpeech.Models.Any(m=>m.Parakeet))
            throw new Exception("Missing catalog");
        foreach(var m in LocalSpeech.Models.Where(m=>!m.Gigaam && !m.Ultra))
        {
            string cmd=LocalSpeech.Arguments(m,"ru");
            if(cmd.Contains("-otxt -of -")==m.Parakeet || !cmd.Contains("-f -") || m.Hash.Length!=64 ||
               !m.Hash.All(Uri.IsHexDigit) || m.Name!=Path.GetFileName(m.Name))throw new Exception("CLI arguments");
        }
        var giga=LocalSpeech.Models.Single(m=>m.Gigaam);
        if(LocalSpeech.EngineFor(giga)!=GigaamSpeech.Engine || LocalSpeech.EngineFor(LocalSpeech.Models[0])!=LocalSpeech.Engine)
            throw new Exception("Incorrect GigaAM runtime");
        using(var audio=new MemoryStream(wav)) {
            var samples=GigaamWorker.ReadWave(audio);
            if(samples.Length!=16000 || samples.Any(x=>x!=0))throw new Exception("GigaAM PCM bridge");
        }
        byte[] wrong=(byte[])wav.Clone();wrong[22]=2;
        try{GigaamWorker.ReadWave(new MemoryStream(wrong));throw new Exception("GigaAM accepted stereo");}
        catch(InvalidDataException){}
        var longAudio=new float[16000*40];
        for(int i=0;i<longAudio.Length;i++)longAudio[i]=0.1f;
        Array.Clear(longAudio,16000*22-1600,3200);
        if(GigaamWorker.Boundary(longAudio,0)!=16000*22 ||
           GigaamWorker.Boundary(longAudio,16000*22)!=longAudio.Length)
            throw new Exception("GigaAM must split long input at a quiet boundary");
        string gigaam=Environment.GetEnvironmentVariable("VOICE_TEST_GIGAAM");
        string phrase=Environment.GetEnvironmentVariable("VOICE_TEST_GIGAAM_WAV");
        if(!String.IsNullOrEmpty(gigaam) && !String.IsNullOrEmpty(phrase)) {
            byte[] russian=File.ReadAllBytes(phrase);
            string output=LocalSpeech.Run(gigaam,giga,"ru",russian,System.Threading.CancellationToken.None);
            if(output.IndexOf("сладкой",StringComparison.OrdinalIgnoreCase)<0 ||
               output.IndexOf("лукоморья",StringComparison.OrdinalIgnoreCase)<0)
                throw new Exception("GigaAM missed Russian fixture");
            Console.WriteLine("GigaAM v3 · Russian speech passed");
        }
        try{LocalSpeech.Arguments(LocalSpeech.Models[0],"auto -of bad");throw new Exception("Incorrect language");}
        catch(InvalidDataException){}
        try{VoiceRecorder.Prepare(new byte[96000],96000,true);throw new Exception("Silence");}
        catch(InvalidDataException){}
        byte[] test=new byte[96000*2];
        for(int i=96000;i<105600;i+=2){test[i]=0;test[i+1]=(byte)(i%4==0?25:239);}
        byte[] trimmed=VoiceRecorder.Prepare(test,test.Length,true);
        if(trimmed.Length!=44+19200)throw new Exception("Trimming");
        var source=VoiceRecorder.Default();
        if(source.Processed || !devices[0].Processed || source.WinId!=uint.MaxValue)throw new Exception("Microphone source");
        using(var cts=new System.Threading.CancellationTokenSource())
        {
            cts.Cancel();
            try{VoiceInput.Devices(cts.Token);throw new Exception("Stop discovery before launching audio worker");}
            catch(OperationCanceledException){}
            try{new VoiceRecorder(source,0,false).Capture(cts.Token);throw new Exception("Cancel");}
            catch(OperationCanceledException){}
        }
        string folder=Environment.GetEnvironmentVariable("VOICE_TEST_FOLDER");
        if(!String.IsNullOrEmpty(folder))
        {
            byte[] pcm=File.ReadAllBytes(Path.Combine(folder,"test.pcm"));
            var samples=VoiceRecorder.Prepare(pcm,pcm.Length,true);
            int n=0;
            foreach(var m in LocalSpeech.Models.Where(m=>!m.Gigaam && File.Exists(Path.Combine(folder,m.Name))))
            {
                string result=LocalSpeech.Run(folder,m,"en",samples,System.Threading.CancellationToken.None);
                if(result.IndexOf("hello world",StringComparison.OrdinalIgnoreCase)<0 ||
                   result.IndexOf("forest",StringComparison.OrdinalIgnoreCase)<0)throw new Exception("Missing transcription");
                Console.WriteLine(m.Title+" · synthetic speech passed");
                n++;
            }
            if(n<2)throw new Exception("Need Tiny Q5 and Parakeet V3 Q4");
        }
        Console.WriteLine("Voice endpoint, PCM, catalog, shortcut and integrity tests passed");
    }
}
#endif
