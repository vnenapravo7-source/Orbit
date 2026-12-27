using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;

sealed partial class CameraOptions
{
    public int Turns,Zoom,Blur,Revision;
    public bool Flip,Hidden,Cover,Hardware,VisionGpu,Hands,Clap,Preview;
    public Backdrop Background;
    public string Image;
    public Adjustment Correction;
    public FrameMailbox Display;
    public VirtualFrames Output;
    public StudioLink Studio;
    public bool AutoBackend,CompareOriginal,CompareSplit;
    // Accessed only by the processing worker for the current frame.
    public PersonMask Mask;
    public int QualityTier;
    public double FrameBudgetMs;
}

// COM graph lives on its creating STA. Worker owns filter state and consumes
// at most one frame at a time. ML and microphone listeners have separate MTAs.
sealed class CameraPipeline : IDisposable
{
    readonly AutoResetEvent ready=new AutoResetEvent(false);
    readonly Action<string> message,failed;
    readonly Action<GestureInfo> showGesture;
    readonly GestureStream gestures;
    readonly string folder;
    readonly Stopwatch clock=Stopwatch.StartNew();
    readonly Thread worker;
    internal readonly VideoInput Input;
    volatile CameraOptions options;
    volatile bool stopping;
    int captureFrames;
    readonly FrameBudget budget;
    readonly AutoBackend backend;
    readonly object samples=new object();
    long processingTime;
    int processed;
    double originalMs,enhancedMs;
    volatile bool cpuActive;
    volatile int level;
    internal int QualityTier {get{return level;}}
    internal bool CpuActive {get{return cpuActive;}}
    internal double MeasureMilliseconds(out double original,out double enhanced)
    {
        lock(samples)
        {
            original=originalMs;enhanced=enhancedMs;
            double ms=processed==0?0:1000.0*processingTime/Stopwatch.Frequency/processed;
            processed=0;processingTime=0;
            return ms;
        }
    }
    public int CountFrames() { return Interlocked.Exchange(ref captureFrames,0); }
    public CameraPipeline(int device,int fps,int resolution,string modelDirectory,
                          Action<string> notice,Action<string> error,Action onCover,Action<Pose> onGesture,
                          string identity=null,bool qualityFirst=false,Action<GestureInfo> progress=null)
    {
        message=notice;failed=error;showGesture=progress;
        gestures=new GestureStream(onGesture,onCover,progress);
        folder=modelDirectory;
        try
        {
            Input=new VideoInput(device,fps,delegate{
                if (!stopping) { Interlocked.Increment(ref captureFrames); ready.Set(); }
            },resolution,identity,qualityFirst);
            double actual=Input.NegotiatedRate>0?Math.Min(fps,Input.NegotiatedRate):fps;
            budget=new FrameBudget(actual);
            backend=new AutoBackend(actual);
            worker=new Thread(Run){Name="sTools Camera video",IsBackground=true};
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
        }
        catch
        {
            stopping=true;
            try { if (Input!=null) Input.Dispose(); }
            finally { ready.Dispose(); }
            throw;
        }
    }
    public void Configure(CameraOptions settings)
    {
        options=settings;
        ready.Set();
    }
    internal bool AcceptGesture(Pose pose)
    {
        var current=options;
        return !stopping && current!=null && gestures.Accept(pose,current.Gestures,current.Hidden,
                                                            current.Cover,clock.ElapsedMilliseconds);
    }
    bool Listening(string device)
    {
        var current=options;
        return !stopping && current!=null && current.Clap && current.ClapDevice==device;
    }
    void Run()
    {
        VisionWorker vision=null,hands=null;
        GpuEnhance gpu=null;
        CpuEnhance cpu=null;
        BackdropMixer mixer=null;
        ClapListener clap=null;
        CameraOptions previous=null;
        var light=new AutoExposure();
        SuperResolution resolution=null;
        long noMask=-1;
        bool warned=false;
        var cover=new CoverGesture();
        long lastFrame=clock.ElapsedMilliseconds,nextIdle=0,nextCover=0;
        bool gpuFailed=false;
        try
        {
            resolution=new SuperResolution(message);
            resolution.Abort=()=>stopping || (options!=null && options.Hidden);
            while (ready.WaitOne(900) || !stopping)
            {
                if (stopping) break;
                var current=options;
                if (current==null) continue;
                if (previous!=current)
                {
                    if(current.Hidden || current.CompareOriginal)resolution.Reset();
                    gestures.Configure(current.Gestures,current.Hidden,current.Cover,clock.ElapsedMilliseconds);
                    if(clap!=null && (!current.Clap || previous.ClapDevice!=current.ClapDevice))
                    {
                        clap.Dispose();clap=null;
                    }
                    if(current.Clap && clap==null)
                    {
                        string device=current.ClapDevice;
                        clap=new ClapListener(device,message,showGesture,()=>Listening(device));
                    }
                    // The hand model keeps running across privacy toggles. Its
                    // workload and failures are independent of segmentation.
                    if(hands!=null && (!current.Hands || previous.VisionGpu!=current.VisionGpu))
                    {
                        hands.Dispose();hands=null;
                    }
                    if(current.Hands && hands==null)
                        hands=new VisionWorker(folder,false,current.VisionGpu,message,gestures,clock);
                    if (previous==null || current.Cover!=previous.Cover) cover.Reset();
                    if(previous==null || current.Hardware!=previous.Hardware ||
                        current.VisionGpu!=previous.VisionGpu || current.Hidden ||
                        current.Correction==null && (!current.VisionGpu || current.Background==Backdrop.Off))
                    {
                        if (gpu!=null) { gpu.Dispose(); gpu=null; }
                        gpuFailed=false;
                    }
                    if (current.Correction==null || previous==null || previous.Correction==null ||
                        previous.Revision!=current.Revision || current.Hardware!=previous.Hardware)
                    {
                        light.Reset();
                        cpu=null;
                    }
                    if(previous==null || current.PrioritizeQuality!=previous.PrioritizeQuality ||
                       current.Hardware!=previous.Hardware || current.AutoBackend!=previous.AutoBackend ||
                       current.CompareOriginal!=previous.CompareOriginal || current.Background!=previous.Background ||
                       (current.Correction==null)!=(previous.Correction==null))
                    {
                        budget.Reset();
                        backend.Reset();
                    }
                    if (previous==null || current.Revision!=previous.Revision || current.LightPerson!=previous.LightPerson)
                    {
                        if (vision!=null) { vision.Dispose(); vision=null; }
                        bool background=current.Background!=Backdrop.Off;
                        bool person=background || current.LightPerson;
                        if (!current.Hidden && person)
                            vision=new VisionWorker(folder,true,current.VisionGpu,message);
                        noMask=-1;warned=false;
                        mixer=background ? new BackdropMixer() : null;
                    }
                    previous=current;
                }
                bool output=current.Output!=null && current.Output.NeedsFrame ||
                            current.Studio!=null && current.Studio.NeedsFrame;
                // A black output only needs the enabled local gesture inputs.
                // Discard unused samples without allocating a full-size bitmap.
                bool idle=current.Hidden || !current.Preview && !output;
                if(idle && (!current.Cover && hands==null || clock.ElapsedMilliseconds<nextIdle) &&
                   Input.DiscardFrame())
                {
                    lastFrame=clock.ElapsedMilliseconds;
                    continue;
                }
                long started=clock.ElapsedTicks;
                Bitmap frame=Input.Frame(current.Flip,current.Turns,current.Zoom);
                Bitmap before=null;
                if (frame==null)
                {
                    if (clock.ElapsedMilliseconds-lastFrame>5000)
                        throw new TimeoutException("Камера перестала передавать кадры. Подключите устройство снова.");
                    continue;
                }
                try
                {
                    long now=lastFrame=clock.ElapsedMilliseconds;
                    if(idle)nextIdle=now+28;
                    if(current.Cover && now>=nextCover)
                    {
                        nextCover=now+46;
                        double progress,confidence;
                        bool fired=cover.Covered(frame,now,out progress,out confidence);
                        gestures.Lens(fired,progress,confidence,now);
                        if(fired)continue;
                    }
                    if(hands!=null)hands.Submit(frame,now);
                    // Never pass a private source frame to a regular output.
                    if(current.Hidden)continue;
                    if (vision!=null) vision.Submit(frame,now,current.PrioritizeQuality);
                    if(!current.Preview && !output)continue;
                    current.QualityTier=level=current.PrioritizeQuality?0:budget.Tier;
                    current.FrameBudgetMs=budget.Remaining(1000.0*(clock.ElapsedTicks-started)/Stopwatch.Frequency);
                    PersonMask mask=vision==null?null:vision.Mask(now);
                    mask=resolution.RefineMask(frame,current,mask);
                    current.Mask=mask;
                    if(mask==null && current.LightPerson && current.Background==Backdrop.Off)
                    {
                        if(noMask<0)noMask=now;
                        if(!warned && now-noMask>1300)
                        {
                            warned=true;
                            message("Пока маска недоступна, коррекция света на лице приостановлена.");
                        }
                    }
                    else {noMask=-1;warned=false;}
                    // Never show an unfiltered frame while the selected model loads
                    // or if Windows ML fails or its result has expired.
                    if (current.Background!=Backdrop.Off && mask==null) continue;
                    // This copy belongs only to the local split preview. Apply
                    // the very same privacy mask before it leaves this thread.
                    if(current.Preview && current.CompareSplit)
                    {
                        before=(Bitmap)frame.Clone();
                        if(current.Background!=Backdrop.Off)
                            mixer.Apply(before,current.Background,mask,current.Image,current.Blur);
                    }
                    var adjust=current.Correction;
                    FrameTone tone=adjust==null?new FrameTone():light.Analyze(frame,now,adjust,level);
                    bool adaptive=current.AutoBackend && !current.PrioritizeQuality && adjust!=null &&
                        !gpuFailed && current.Background==Backdrop.Off;
                    bool cpuFirst=adjust!=null && (!current.Hardware || adaptive && backend.Cpu);
                    byte[] baseBefore=adjust!=null?resolution.BaseProbe(frame):null;
                    long filterStart=clock.ElapsedTicks;
                    if(cpuFirst)
                    {
                        if(cpu==null)cpu=new CpuEnhance();
                        cpu.Apply(frame,adjust,tone);
                    }
                    bool gpuBackground=current.VisionGpu && mixer!=null;
                    if(!gpuFailed && (gpuBackground || !cpuFirst && adjust!=null))
                    {
                        try
                        {
                            if(gpu==null)gpu=new GpuEnhance();
                            gpu.Apply(frame,cpuFirst?null:adjust,tone,
                                gpuBackground?current.Background:Backdrop.Off,mask,current.Image,current.Blur);
                        }
                        catch(Exception ex)
                        {
                            gpuFailed=true;
                            if(gpu!=null){gpu.Dispose();gpu=null;}
                            message("Обработка переключена на CPU. "+ex.GetBaseException().Message);
                        }
                    }
                    if(gpuFailed && adjust!=null && !cpuFirst)
                    {
                        if(cpu==null)cpu=new CpuEnhance();
                        cpu.Apply(frame,adjust,tone);
                    }
                    if(adaptive && !gpuFailed)
                    {
                        backend.Record(1000.0*(clock.ElapsedTicks-filterStart)/Stopwatch.Frequency);
                        if(backend.Cpu!=cpuFirst)
                        {
                            // Switching processors always starts with a new history.
                            if(gpu!=null){gpu.Dispose();gpu=null;}
                            cpu=null;
                        }
                    }
                    cpuActive=cpuFirst || gpuFailed;
                    if(adjust!=null)resolution.RecordBase(baseBefore,frame,cpuActive);
                    if(mixer!=null && (!gpuBackground || gpuFailed))
                        mixer.Apply(frame,current.Background,mask,current.Image,current.Blur);
                    if (!stopping && current==options)
                    {
                        current.FrameBudgetMs=budget.Remaining(1000.0*(clock.ElapsedTicks-started)/Stopwatch.Frequency);
                        if(!current.CompareOriginal)resolution.Process(ref frame,current);
                        if(stopping || current!=options)continue;
                        if(current.Output!=null)current.Output.Offer(frame,current.Revision);
                        if(current.Studio!=null && !current.CompareOriginal)current.Studio.Offer(frame,current.Revision);
                        long cost=clock.ElapsedTicks-started;
                        double ms=1000.0*cost/Stopwatch.Frequency;
                        lock(samples)
                        {
                            processingTime+=cost;processed++;
                            if(current.CompareOriginal)originalMs=originalMs==0?ms:originalMs*.84+ms*.16;
                            else enhancedMs=enhancedMs==0?ms:enhancedMs*.84+ms*.16;
                        }
                        budget.Observe(ms,current.PrioritizeQuality);
                        if(current.Preview)
                        {
                            current.Display.Offer(frame,before);
                            frame=null;before=null;
                        }
                    }
                }
                finally { if (frame!=null) frame.Dispose();if(before!=null)before.Dispose(); }
            }
        }
        catch(Exception ex)
        {
            if (!stopping) failed(ex.GetBaseException().Message);
        }
        finally
        {
            if (clap!=null) clap.Dispose();
            if(hands!=null)hands.Dispose();
            if (vision!=null) vision.Dispose();
            if (gpu!=null) gpu.Dispose();
            if (resolution!=null) resolution.Dispose();
        }
    }
    public void Dispose()
    {
        stopping=true;
        ready.Set();
        try { Input.Dispose(); }
        finally { if (worker.Join(1200)) ready.Dispose(); }
    }
}
