using System;
using System.Diagnostics;
using System.Drawing;
using System.Threading;

sealed partial class CameraOptions
{
    public int Turns,Zoom,Blur,Revision;
    public int Diffusion=0,Separation=50,EdgeStability=50,DepthAmount=75;
    public bool Flip,Hidden,Cover,Hardware,VisionGpu,Hands,Preview;
    public Backdrop Background;
    public string Image;
    public Adjustment Correction;
    public FrameMailbox Display;
    public VirtualFrames Output;
    public StudioLink Studio;
    public bool AutoBackend,CompareOriginal,CompareSplit;
    // Accessed only by the processing worker for the current frame.
    public int QualityTier;
    public double FrameBudgetMs;
    internal bool PairMatte { get { return PrioritizeQuality && !Hidden && Background!=Backdrop.Off; } }

    // Fuse enlargement with GPU background compositing only when no
    // subsequent effect needs the original geometry or sample grid.
    internal Size GpuTarget(Size input)
    {
        const Effect needsSource=Effect.Framing|Effect.Lens|Effect.Stabilize|Effect.MultiFrame|CameraAssets.Compact;
        if(!PairMatte || !Hardware || !VisionGpu || CompareOriginal || TargetHeight<=0 ||
           (Features&needsSource)!=0 || input.Width<4 || input.Height<4)return Size.Empty;
        var target=FrameOps.Fit(input,TargetHeight);
        if(target==input || target.Width<input.Width || target.Height<input.Height ||
           FrameOps.Fit(target,TargetHeight)!=target)return Size.Empty;
        return target;
    }

    // Revision is a video boundary, not a settings counter. A warm, filtered
    // stream can continue while another matte model starts on the same input.
    // Raw frames must never cross into a protected session.
    internal bool RequiresCut(CameraOptions before)
    {
        return before==null || Hidden!=before.Hidden ||
            (Background!=Backdrop.Off && before.Background==Backdrop.Off);
    }
    internal bool GeometryChanged(CameraOptions before)
    {
        return before==null || Turns!=before.Turns || Zoom!=before.Zoom || Flip!=before.Flip;
    }
    // A continuous slider can produce more UI events than there are frames.
    // Finish the in-flight frame only when all recipients and privacy settings
    // are still the same. Never publish an obsolete unfiltered frame.
    internal bool CanFinish(CameraOptions next)
    {
        return next==this || next!=null && next.Revision==Revision && !Hidden && !next.Hidden &&
            next.Display==Display && next.Output==Output && next.Studio==Studio &&
            next.Preview==Preview && next.CompareOriginal==CompareOriginal &&
            next.CompareSplit==CompareSplit && next.Background==Background && next.Image==Image &&
            next.TargetHeight==TargetHeight && !next.GeometryChanged(this);
    }
}

// In quality mode, a matte normally arrives between two camera exposures.
// Let inference use the new frame while the compositor uses its predecessor.
// Transfer ownership, never clone a 4K bitmap or wait on the inference thread.
sealed class MatteFrame : IDisposable
{
    Bitmap pending;
    long last=-1;

    internal void Reconfigure(CameraOptions previous,CameraOptions next)
    {
        if (previous==null || !next.PairMatte || !previous.CanFinish(next) ||
            previous.VisionGpu!=next.VisionGpu) Clear();
    }

    internal bool Take(ref Bitmap frame,long now)
    {
        // Never replay a pre-stall image. At a very low capture rate
        // use the ordinary live path instead of adding a long delay.
        bool late=last>=0 && (now<last || now-last>110);
        last=now;
        if (late)
        {
            if (pending!=null) pending.Dispose();
            pending=null;
            return true;
        }
        var previous=pending;
        pending=frame;
        frame=null;
        if (previous==null) return false;
        if (previous.Width!=pending.Width || previous.Height!=pending.Height)
        {
            previous.Dispose();
            return false;
        }
        frame=previous;
        return true;
    }

    internal void Clear()
    {
        if (pending!=null) pending.Dispose();
        pending=null;
        last=-1;
    }
    public void Dispose(){Clear();}
}

// COM graph lives on its creating STA. Worker owns filter state.
// Vision workers have separate MTAs.
sealed partial class CameraPipeline : IDisposable
{
    readonly AutoResetEvent ready=new AutoResetEvent(false);
    readonly Action<string> message,failed;
    readonly GestureStream gestures;
    readonly string folder;
    readonly Stopwatch clock=Stopwatch.StartNew();
    readonly Thread worker;
    internal readonly VideoInput Input;
    volatile CameraOptions options;
    internal CameraOptions Current {get{return options;}}
    volatile bool stopping;
    int captureFrames;
    readonly FrameBudget budget;
    readonly AutoBackend backend;
    readonly object samples=new object();
    long processingTime;
    int processed;
    double originalMs,enhancedMs;
    volatile bool cpuActive;
    volatile string adapterName="";
    internal string AdapterName {get{return adapterName;}}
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
        message=notice;failed=error;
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
    void Run()
    {
        VisionWorker vision=null,hands=null;
        GpuEnhance gpu=null;
        CpuEnhance cpu=null;
        BackdropMixer mixer=null;
        var photo=new BackdropPhoto();
        var pairing=new MatteFrame();
        BackgroundMotion tracking=null;
        CameraOptions previous=null;
        var light=new AutoExposure();
        SuperResolution resolution=null;
        var cover=new CoverGesture();
        long nextIdle=0,nextCover=0;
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
                    pairing.Reconfigure(previous,current);
                    if(current.Hidden || current.Background!=Backdrop.Picture)photo.Clear();
                    if(current.Hidden || current.CompareOriginal)resolution.Reset();
                    gestures.Configure(current.Gestures,current.Hidden,current.Cover,clock.ElapsedMilliseconds,current.Delays);
                    // The hand model keeps running across privacy toggles. Its
                    // workload and failures are independent of segmentation.
                    if(hands!=null && (!current.Hands || previous.VisionGpu!=current.VisionGpu))
                    {
                        hands.Dispose();hands=null;
                    }
                    if(current.Hands && hands==null)
                        hands=new VisionWorker(folder,false,current.VisionGpu,message,gestures,clock);
                    int hold=current.Delays.Milliseconds(Pose.Cover);
                    if (previous==null || current.Cover!=previous.Cover || hold!=cover.HoldMs) cover.Reset();
                    cover.HoldMs=hold;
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
                    if (previous==null || current.Revision!=previous.Revision ||
                        current.Hidden!=previous.Hidden || current.VisionGpu!=previous.VisionGpu ||
                        (current.Background==Backdrop.Off)!=(previous.Background==Backdrop.Off))
                    {
                        if (vision!=null) { vision.Dispose(); vision=null; }
                        bool background=!current.Hidden && current.Background!=Backdrop.Off;
                        if (background)
                            vision=new VisionWorker(folder,true,current.VisionGpu,message);
                        mixer=background ? new BackdropMixer() : null;
                        tracking=background ? new BackgroundMotion() : null;
                    }
                    previous=current;
                }
                bool output=current.Output!=null && current.Output.NeedsFrame ||
                            current.Studio!=null && current.Studio.NeedsFrame;
                // A black output only needs the enabled local gesture inputs.
                // Discard unused samples without allocating a full-size bitmap.
                bool idle=current.Hidden || !current.Preview && !output;
                if(idle)pairing.Clear();
                if(idle && (!current.Cover && hands==null || clock.ElapsedMilliseconds<nextIdle) &&
                   Input.DiscardFrame())
                {
                    continue;
                }
                long started=clock.ElapsedTicks;
                Bitmap frame=Input.Frame(current.Flip,current.Turns,current.Zoom);
                Bitmap before=null;
                if (frame==null)
                {
                    if(Input.StreamStalled)throw new TimeoutException(VideoInput.NoFrames);
                    continue;
                }
                try
                {
                    long now=clock.ElapsedMilliseconds;
                    if(idle)nextIdle=now+28;
                    if(current.Cover && now>=nextCover)
                    {
                        nextCover=now+46;
                        double progress,confidence;
                        bool fired=cover.Covered(frame,now,out progress,out confidence);
                        gestures.Lens(fired,progress,confidence,now);
                        if(fired){pairing.Clear();continue;}
                    }
                    if(hands!=null)hands.Submit(frame,now);
                    // Never pass a private source frame to a regular output.
                    if(current.Hidden || !current.Preview && !output)continue;
                    // Snapshot the completed result before submitting the
                    // next sample. A fast GPU must not skip into the future.
                    PersonMask basic=current.PairMatte && vision!=null ? vision.Mask(now) : null;
                    if (vision!=null) vision.Submit(frame,now,current.PrioritizeQuality,budget.Remaining(0));
                    var backdrop=current.Background;
                    int[] picture=null;
                    if(backdrop==Backdrop.Picture)
                    {
                        picture=photo.Read(current.Image,frame.Width,frame.Height,message);
                        // Keep the subject live on black until the new picture
                        // is available. Never show the room or an old photo.
                        if(picture==null)backdrop=Backdrop.Remove;
                    }
                    current.QualityTier=level=current.PrioritizeQuality?0:budget.Tier;
                    current.FrameBudgetMs=budget.Remaining(1000.0*(clock.ElapsedTicks-started)/Stopwatch.Frequency);
                    if(!current.PairMatte && vision!=null)basic=vision.Mask(now);
                    PersonMask mask=resolution.RefineMask(frame,current,basic);
                    if(current.PairMatte && !pairing.Take(ref frame,now))continue;
                    // Realign once on the current raw sample. Both output paths
                    // and the comparison preview receive the exact same edge.
                    if(tracking!=null)mask=tracking.Follow(frame,mask,basic,current.Background!=Backdrop.Blur,
                        current.Separation,current.EdgeStability);
                    // Never show an unfiltered frame while the selected model loads
                    // or if Windows ML fails or its result has expired.
                    if (current.Background!=Backdrop.Off && mask==null) continue;
                    // This copy belongs only to the local split preview. Apply
                    // the very same privacy mask before it leaves this thread.
                    if(current.Preview && current.CompareSplit)
                    {
                        before=(Bitmap)frame.Clone();
                        if(current.Background!=Backdrop.Off)
                            mixer.Apply(before,backdrop,mask,current.Image,current.Blur,current.Diffusion,picture,
                                resolution.BackgroundDepth,resolution.BackgroundDepthAmount);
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
                            var enlarged=gpu.Apply(frame,cpuFirst?null:adjust,tone,
                                gpuBackground?backdrop:Backdrop.Off,mask,current.Image,current.Blur,current.Diffusion,picture,
                                resolution.BackgroundDepth,resolution.BackgroundDepthAmount,current.GpuTarget(frame.Size));
                            if(enlarged!=null)FrameOps.Replace(ref frame,enlarged);
                            string error=gpu.TakeScaleError();
                            if(error!=null)message("Масштабирование переключено на CPU. "+error);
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
                    adapterName=cpuActive || gpu==null || adjust==null?"":gpu.AdapterName;
                    if(adjust!=null)resolution.RecordBase(baseBefore,frame,cpuActive);
                    if(mixer!=null && (!gpuBackground || gpuFailed))
                        mixer.Apply(frame,backdrop,mask,current.Image,current.Blur,current.Diffusion,picture,
                            resolution.BackgroundDepth,resolution.BackgroundDepthAmount);
                    if (!stopping && current.CanFinish(options))
                    {
                        current.FrameBudgetMs=budget.Remaining(1000.0*(clock.ElapsedTicks-started)/Stopwatch.Frequency);
                        if(!current.CompareOriginal)resolution.Process(ref frame,current,backdrop==Backdrop.Remove);
                        if(stopping || !current.CanFinish(options))continue;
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
            pairing.Dispose();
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
