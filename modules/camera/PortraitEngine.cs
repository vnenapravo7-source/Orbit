using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;

// Lifecycle is owned by the camera pipeline. Downloading is explicitly a UI
// action. Creating a session below only opens a previously verified model.
sealed class PortraitEngine : IDisposable
{
    static readonly VisionModel faceModel=new VisionModel(
        "portrait-yunet-2023mar.onnx",
        "https://media.githubusercontent.com/media/opencv/opencv_zoo/48b10fa505aeb51fbd127fc60a5c660040e823b7/models/face_detection_yunet/face_detection_yunet_2023mar.onnx",
        232589,"8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4",
        new long[]{1,3,640,640},"input",
        new[]{"cls_8","cls_16","cls_32","obj_8","obj_16","obj_32","bbox_8","bbox_16","bbox_32","kps_8","kps_16","kps_32"},
        new[]{6400,1600,400,6400,1600,400,25600,6400,1600,64000,16000,4000});
    static readonly VisionModel hairModel=new VisionModel(
        "portrait-modnet.onnx",
        "https://huggingface.co/Xenova/modnet/resolve/fa2fa546052fba4c08921230a26cc69a333fca12/onnx/model.onnx",
        25888640,"07c308cf0fc7e6e8b2065a12ed7fc07e1de8febb7dc7839d7b7f15dd66584df9",
        new long[]{1,3,512,512},"input",new[]{"output"},new[]{512*512});
    static readonly VisionModel videoModel=new VisionModel(
        "portrait-rvm-mobilenetv3.onnx",
        "https://github.com/PeterL1n/RobustVideoMatting/releases/download/v1.0.0/rvm_mobilenetv3_fp32.onnx",
        14975696,"88d4531297118f595bf2fd60f6f566aec2e559393802d1f436c380f0cbbd2828",
        new long[]{1,3,288,512},"src",new[]{"pha"},new[]{288*512});
    static readonly VisionModel depthModel=new VisionModel(
        "portrait-midas-small-21.onnx",
        "https://github.com/isl-org/MiDaS/releases/download/v2_1/model-small.onnx",
        66764249,"2d8c6cb8f415229daf1eb041024208e2608c9f98e17c81cc7c6ecb449c56fd58",
        new long[]{1,3,256,256},"0",new[]{"797"},new[]{256*256});
    internal static RectangleF DetectFile(Bitmap frame,string folder,bool gpu)
    {
        using(var model=new PortraitFileDetector(folder,gpu))return model.Detect(frame);
    }
    public static VisionModel FaceModel {get{return faceModel;}}
    public static VisionModel HairModel {get{return hairModel;}}
    public static VisionModel VideoModel {get{return videoModel;}}
    public static VisionModel DepthModel {get{return depthModel;}}

    const int Detect=1,Matte=2,Depth=4,Crop=8,Video=16,MaxAge=480;
    static readonly PointF[] NoPoints=new PointF[0];
    readonly object gate=new object();
    readonly AutoResetEvent changed=new AutoResetEvent(false);
    readonly Action<string> message;
    readonly Func<VisionModel,bool,IEvaluator> create;
    readonly Stopwatch clock=Stopwatch.StartNew();
    readonly PortraitFocus focus=new PortraitFocus();
    readonly PortraitEffects effects=new PortraitEffects();
    Thread worker;
    bool stopped,gpu,matteGpu;
    int mode,epoch,tier,width,height;
    int maskSource,unavailable,cpuModels;
    bool usedDepth;
    long next,faceTime,depthTime;
    PortraitImage pending,spare;
    PersonMask mask;
    readonly MatteCadence cadence=new MatteCadence();
    readonly DepthEnvelope depthEnvelope=new DepthEnvelope();
    byte[] distance;
    RectangleF face,outputFace;
    PointF[] landmarks=NoPoints,outputLandmarks=NoPoints;

    internal interface IEvaluator : IDisposable
    {
        float[][] Evaluate(float[] input);
    }
    // At 16:9 the camera is already sampled onto a 512x288 image.
    // A second halving can erase an entire moving hand. Use the full
    // grid on GPU and a lighter grid on CPU in paired quality mode.
    // Back off only for sustained lateness, never oscillate on a fringe.
    internal sealed class VideoDetail
    {
        // 272 × 153 on a 512 × 288 image. This retains small hands at
        // less cost than 307 × 172, where static background objects can
        // also be classified as part of the subject.
        const float Balanced=17f/32;
        int slow;
        float limit=1;
        internal float Ratio(bool paired,bool gpu)
        {
            return paired?Math.Min(limit,gpu?1f:Balanced):.5f;
        }
        internal void Completed(float ratio,double ms)
        {
            if(ratio<=.5f)return;
            if(ms>(ratio==1f?36:58))slow++;
            else slow=Math.Max(0,slow-2);
            if(slow>=5)
            {
                limit=ratio==1f?Balanced:.5f;
                slow=0;
            }
        }
        internal void Reset(){limit=1;slow=0;}
    }

    internal sealed class Evaluator : IEvaluator
    {
        readonly WinModel model;
        readonly IntPtr[] states;
        readonly bool hardware;
        readonly VideoDetail detail=new VideoDetail();
        float lastRatio;
        internal Evaluator(string folder,VisionModel spec,bool gpu)
        {
            model=new WinModel(folder,spec,gpu);
            hardware=gpu;
            if(spec.FileName==videoModel.FileName)states=new IntPtr[4];
        }
        public float[][] Evaluate(float[] input){return states==null?model.Evaluate(input):VideoInput(input,false);}
        internal float[][] VideoInput(float[] input,bool paired)
        {
            float ratio=detail.Ratio(paired,hardware);
            // Recurrent tensor dimensions depend on both input size and
            // downsample ratio. Never bind state from the previous grid.
            if(lastRatio!=0 && lastRatio!=ratio)model.ResetVideo(states);
            lastRatio=ratio;
            long start=Stopwatch.GetTimestamp();
            var result=model.VideoFrame(input,states,ratio);
            detail.Completed(ratio,1000.0*(Stopwatch.GetTimestamp()-start)/Stopwatch.Frequency);
            return result;
        }
        internal void Reset(){model.ResetVideo(states);detail.Reset();lastRatio=0;}
        public void Dispose(){Reset();model.Dispose();}
    }

    // One session per enabled model, all owned and released on the same MTA.
    // Model outputs are reused by WinModel and never published as raw tensors.
    sealed class Slot : IDisposable
    {
        internal readonly int Feature;
        internal readonly string Name;
        readonly VisionModel model;
        internal IEvaluator Session;
        internal bool OnGpu;
        internal long Due;
        internal string LastFailure;
        float[] input;
        int w,h;
        long last;
        internal Slot(int feature,string name,VisionModel spec)
        {Feature=feature;Name=name;model=spec;}
        internal void Close()
        {
            if(Session!=null){Session.Dispose();Session=null;}
        }
        public void Dispose(){Close();input=null;}
        internal void Configure(bool enabled,bool gpu)
        {
            if(!enabled || OnGpu!=gpu)Dispose();
            if(Session is Evaluator)((Evaluator)Session).Reset();
            last=0;
            OnGpu=gpu;Due=0;LastFailure=null;
        }
        internal float[][] Process(PortraitImage image,Func<VisionModel,bool,IEvaluator> create)
        {
            bool mask=Feature==Matte || Feature==Video;
            Size size=mask?image.MatteSize():new Size((int)model.Shape[3],(int)model.Shape[2]);
            if(input==null || w!=size.Width || h!=size.Height)
            {
                Close();w=size.Width;h=size.Height;
                input=new float[checked(3*w*h)];
            }
            if(Session==null)
            {
                var spec=mask?model.ForFrame(new long[]{1,3,h,w},w*h):model;
                Session=create(spec,OnGpu);
            }
            if(Feature==Video && image.Time-last>350 && Session is Evaluator)
                ((Evaluator)Session).Reset();
            last=image.Time;
            if(Feature==Detect)image.FaceInput(input);
            else image.ColorInput(input,w,h,Feature==Matte);
            if(Feature==Video && Session is Evaluator)
                return ((Evaluator)Session).VideoInput(input,image.Paired);
            return Session.Evaluate(input);
        }
    }

    public PortraitEngine(string folder,Action<string> message)
        :this(message,delegate(VisionModel model,bool gpu){return new Evaluator(folder,model,gpu);}){}
    internal PortraitEngine(Action<string> message,Func<VisionModel,bool,IEvaluator> factory)
    {
        if(factory==null)throw new ArgumentNullException("factory");
        this.message=message;create=factory;
    }
    void ResetLocked()
    {
        epoch++;
        maskSource=unavailable=cpuModels=0;usedDepth=false;
        mask=null;cadence.Reset();distance=null;depthEnvelope.Reset();face=outputFace=RectangleF.Empty;
        landmarks=outputLandmarks=NoPoints;
        pending=spare=null;next=0;
        focus.Reset();
    }
    void StartLocked()
    {
        if(worker!=null || stopped || mode==0)return;
        worker=new Thread(Run){Name="sTools Camera Portrait",IsBackground=true};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }
    // Called on the processing thread before Submit. Tier changes affect the
    // sampling rates without discarding model sessions or their last results.
    public void Update(bool frameFace,bool hair,bool depth,bool gpu,int tier,bool detectOnly=false,
        bool videoMatte=false,bool? matteGpu=null)
    {
        int flags=(frameFace||detectOnly?Detect:0)|(frameFace?Crop:0)|(hair?Matte:0)|(depth?Depth:0)|(videoMatte?Video:0);
        bool matteHardware=(hair||videoMatte) && (matteGpu??gpu);
        lock(gate)
        {
            if(stopped)return;
            this.tier=Math.Max(0,Math.Min(2,tier));
            if(mode==flags && this.gpu==gpu && this.matteGpu==matteHardware)return;
            if((mode&Depth)!=0 && !depth)effects.ReleaseDepth();
            this.gpu=gpu;this.matteGpu=matteHardware;mode=flags;
            ResetLocked();
            StartLocked();
            if(worker!=null)changed.Set();
        }
    }
    public void Submit(Bitmap frame,bool paired=false)
    {
        int limit;
        bool matte,depth;
        PortraitImage image;
        long now=clock.ElapsedMilliseconds;
        lock(gate)
        {
            if(stopped || mode==0)return;
            if(width!=frame.Width || height!=frame.Height)
            {
                width=frame.Width;height=frame.Height;
                ResetLocked();
            }
            if(now<next)return;
            // Gate matting once, here. A second 60/150 ms timer on the
            // worker used to reject every other already throttled image.
            matte=(mode&(Matte|Video))!=0;
            next=now+(matte?cadence.Interval(paired,(mode&Video)!=0,tier):
                ((mode&Depth)!=0?42:75)+tier*28);
            // Keep at most one waiting image. Refill that slot rather than
            // queuing older frames behind an inference or GPU warm-up.
            image=pending??spare??new PortraitImage();
            if(pending==null)spare=null;
            pending=null;
            image.Time=now;image.Epoch=epoch;image.Paired=paired;
            depth=(mode&Depth)!=0;
            limit=(mode&Detect)!=0?640:matte?512:256;
        }
        image.Capture(frame,limit,matte,depth);
        lock(gate)
        {
            if(stopped || image.Epoch!=epoch)return;
            pending=image;
            changed.Set();
        }
    }
    public RectangleF Face
    {
        get{lock(gate)return clock.ElapsedMilliseconds-faceTime<=MaxAge?face:RectangleF.Empty;}
    }
    // Normalised coordinates in the last rendered image, including its crop.
    public RectangleF OutputFace {get{lock(gate)return outputFace;}}
    public PointF[] Landmarks
    {
        get { lock(gate)return clock.ElapsedMilliseconds-faceTime<=MaxAge?(PointF[])landmarks.Clone():NoPoints; }
    }
    public PointF[] OutputLandmarks { get { lock(gate)return (PointF[])outputLandmarks.Clone(); } }
    // When inference is slower than half the mask lifetime, switching to
    // every late result can alternate two silhouettes several times a second.
    // After an expiry prefer the compact model until two distinct results
    // have enough lifetime left to bridge the observed capture interval.
    internal sealed class MatteCadence
    {
        long last;
        int recovering,headroom;
        internal void Reset(){last=0;recovering=headroom=0;}
        // A fixed 28-30 ms gate rejects every other 60 Hz exposure.
        // Admit the faster rate only after sustained headroom, measured
        // from submission through publication (including any queue time).
        internal void Completed(long elapsed)
        {
            if(elapsed>=0 && elapsed<=14)headroom=Math.Min(6,headroom+1);
            else if(elapsed<0 || elapsed>18)headroom=Math.Max(0,headroom-2);
        }
        internal int Interval(bool paired,bool video,int tier)
        {
            if(paired && headroom>=4)return 12;
            return video?28+tier*15:30+tier*20;
        }
        internal PersonMask Select(PersonMask precise,PersonMask fallback,long now)
        {
            if(precise==null)return fallback;
            long age=now-precise.Time;
            bool behind=fallback!=null && fallback.Reference!=null && precise.Reference!=null &&
                unchecked(fallback.Reference.Tick-precise.Reference.Tick)>150;
            if(age<0 || age>MaxAge || behind)
            {
                last=precise.Time;recovering=2;
                return fallback;
            }
            if(recovering>0 && precise.Time>last)
            {
                long interval=precise.Time-last;
                last=precise.Time;
                recovering=age+interval<=MaxAge?recovering-1:2;
            }
            return recovering>0 && fallback!=null?fallback:precise;
        }
    }
    public PersonMask Refine(PersonMask fallback)
    {
        lock(gate)return cadence.Select(mask,fallback,clock.ElapsedMilliseconds);
    }
    // The inspector must distinguish a working RVM mask from a fallback
    // MODNet mask, and a pending depth map from a rendered depth effect.
    internal bool VideoMask{get{lock(gate)return maskSource==Video;}}
    internal bool UsedDepth{get{lock(gate)return usedDepth;}}
    internal void GetState(out int errors,out int cpu)
    {
        lock(gate){errors=unavailable;cpu=cpuModels;}
    }
    internal static bool DetectorFlag(int flags){return (flags&Detect)!=0;}
    internal static bool DepthFlag(int flags){return (flags&Depth)!=0;}
    internal static bool HairFlag(int flags){return (flags&Matte)!=0;}
    internal static bool VideoFlag(int flags){return (flags&Video)!=0;}
    // At low inference rates avoid a one-frame jump from full defocus to
    // none at the freshness cutoff. Never extend the life of a stale map.
    // Compute before mixing so the preview, CPU and D3D use the same gain.
    internal sealed class DepthEnvelope
    {
        long last=-1;
        int gain;
        internal void Reset(){last=-1;gain=0;}
        internal int Strength(long now,long stamp,int requested)
        {
            long age=now-stamp;
            int target=age<0 || age>=MaxAge?0:(int)Math.Min(100,(MaxAge-age)*100/160);
            int rise=last<0?100:(int)Math.Max(0,Math.Min(100,(now-last)*100/120));
            last=now;
            gain=Math.Min(target,gain+rise);
            return (gain*Math.Max(0,Math.Min(100,requested))+50)/100;
        }
    }
    // Completed maps are immutable. Subsequent inferences publish a new array.
    internal byte[] RecentDepth(int requested,out int strength)
    {
        lock(gate)
        {
            strength=stopped || (mode&Depth)==0 || distance==null?0:
                depthEnvelope.Strength(clock.ElapsedMilliseconds,depthTime,requested);
            return strength>0?distance:null;
        }
    }
    public void Apply(ref Bitmap frame,int speed=50,bool allowStandaloneDepth=true,int amount=100,
        int facePercent=PortraitFocus.DefaultFace,int freeZone=PortraitFocus.DefaultZone)
    {
        RectangleF current,crop;
        PointF[] points;
        byte[] depth;
        int quality,version;
        lock(gate)
        {
            if(stopped || mode==0)return;
            long now=clock.ElapsedMilliseconds;
            quality=tier;version=epoch;
            current=now-faceTime<=MaxAge?face:RectangleF.Empty;
            points=current.IsEmpty?NoPoints:landmarks;
            crop=(mode&Crop)!=0?focus.Step(current,now,speed,facePercent,freeZone):PortraitFocus.Full;
            if(allowStandaloneDepth && distance!=null && (mode&Depth)!=0)
                amount=depthEnvelope.Strength(now,depthTime,amount);
            else amount=0;
            depth=amount>0?distance:null;
            usedDepth=depth!=null;
        }
        effects.Apply(ref frame,crop,depth,quality,amount);
        lock(gate)if(!stopped && epoch==version)
        {
            outputFace=PortraitFocus.Project(current,crop);
            outputLandmarks=PortraitInference.Project(points,crop);
        }
    }
    bool Current(PortraitImage image)
    {
        lock(gate)return !stopped && image.Epoch==epoch && clock.ElapsedMilliseconds-image.Time<=MaxAge;
    }
    void Report(PortraitImage image,string text)
    {
        lock(gate)if(stopped || image.Epoch!=epoch)return;
        if(message!=null)message(text);
    }
    void Publish(Slot slot,PortraitImage image,float[][] output)
    {
        if(!Current(image))return;
        PersonMask oldMask;
        RectangleF oldFace;
        PointF[] oldPoints;
        byte[] oldDepth;long depthAge;
        lock(gate)
        {
            oldFace=image.Time-faceTime<=MaxAge?face:RectangleF.Empty;
            oldPoints=oldFace.IsEmpty?NoPoints:landmarks;
            oldDepth=distance;depthAge=image.Time-depthTime;
            oldMask=mask;
        }
        switch(slot.Feature)
        {
            case Detect:
                PointF[] points;
                var rect=PortraitInference.Detect(output,image.Width,image.Height,oldFace,oldPoints,out points);
                lock(gate)if(!stopped && epoch==image.Epoch){face=rect;landmarks=points;faceTime=image.Time;}
                break;
            case Matte:
            case Video:
                var size=image.MatteSize();
                var matte=PortraitInference.Matte(output[0],size.Width,size.Height,image.Time,slot.Feature==Video?null:oldMask);
                // The image slot will be reused. Transfer its reference to
                // the immutable result before returning it to the capture thread.
                matte.Reference=image.Reference;
                image.Reference=null;
                lock(gate)if(!stopped && epoch==image.Epoch)
                {
                    mask=matte;maskSource=slot.Feature;
                    cadence.Completed(clock.ElapsedMilliseconds-image.Time);
                }
                break;
            case Depth:
                var map=PortraitInference.Defocus(output[0],oldFace,oldDepth,depthAge);
                lock(gate)if(!stopped && epoch==image.Epoch){distance=map;depthTime=image.Time;}
                break;
        }
    }
    void Infer(Slot slot,PortraitImage image,int quality)
    {
        long now=clock.ElapsedMilliseconds;
        if(now<slot.Due || !Current(image))return;
        slot.Due=slot.Feature==Matte || slot.Feature==Video ? now :
            now+(slot.Feature==Detect?80:75)+quality*45;
        for(;;)
        {
            try
            {
                var output=slot.Process(image,create);
                lock(gate)if(!stopped && epoch==image.Epoch)
                {
                    unavailable&=~slot.Feature;
                    if(slot.OnGpu)cpuModels&=~slot.Feature;else cpuModels|=slot.Feature;
                }
                Publish(slot,image,output);
                slot.LastFailure=null;
                return;
            }
            catch(Exception e)
            {
                slot.Close();
                var error=e.GetBaseException();
                bool file=error is IOException || error is UnauthorizedAccessException ||
                    error is InvalidDataException;
                if(slot.OnGpu && !file)
                {
                    slot.OnGpu=false;
                    Report(image,slot.Name+" переходит на CPU. "+error.Message);
                    if(Current(image))continue;
                    return;
                }
                // Failed models do not interrupt live video or the other effects.
                string description=file?"Проверьте файл модели "+slot.Name+".":slot.Name+" недоступна. "+error.Message;
                if(description!=slot.LastFailure)Report(image,description);
                slot.LastFailure=description;
                lock(gate)if(!stopped && epoch==image.Epoch)unavailable|=slot.Feature;
                slot.Due=clock.ElapsedMilliseconds+8000;
                return;
            }
        }
    }
    void Run()
    {
        var video=new Slot(Video,"RVM",videoModel);
        var hair=new Slot(Matte,"MODNet",hairModel);
        var slots=new[]{video,hair,new Slot(Detect,"YuNet",faceModel),new Slot(Depth,"MiDaS",depthModel)};
        int configured=-1;
        try
        {
            while(true)
            {
                changed.WaitOne();
                int flags,quality,version;
                bool hardware,matteHardware;
                PortraitImage image;
                lock(gate)
                {
                    if(stopped || mode==0)return;
                    version=epoch;flags=mode;quality=tier;hardware=gpu;matteHardware=matteGpu;
                    image=pending;pending=null;
                }
                if(configured!=version)
                {
                    foreach(var slot in slots)slot.Configure((flags&slot.Feature)!=0,
                        slot.Feature==Matte || slot.Feature==Video?matteHardware:hardware);
                    configured=version;
                }
                if(image==null)continue;
                foreach(var slot in slots)
                {
                    if((flags&slot.Feature)==0)continue;
                    // MODNet is a fallback when both refinements are selected.
                    // Never run two large matting networks on each frame.
                    if(slot==hair && (flags&Video)!=0 && video.LastFailure==null)
                    {
                        if(hair.Session!=null)hair.Dispose();
                        continue;
                    }
                    Infer(slot,image,quality);
                }
                lock(gate)if(!stopped && epoch==version)spare=image;
            }
        }
        finally
        {
            foreach(var slot in slots)slot.Dispose();
            lock(gate)
            {
                worker=null;
                if(stopped)changed.Dispose();
                else StartLocked();
            }
        }
    }
    public void Dispose()
    {
        Thread thread;
        lock(gate)
        {
            if(stopped)return;
            stopped=true;mode=0;
            ResetLocked();
            thread=worker;
            if(thread==null)changed.Dispose();else changed.Set();
        }
        // Never dispose a WinML session from the camera thread. A slow GPU
        // call releases its own resources after returning, even after timeout.
        if(thread!=null && thread!=Thread.CurrentThread)thread.Join(300);
    }
}
