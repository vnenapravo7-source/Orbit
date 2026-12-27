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
        new[]{"cls_8","cls_16","cls_32","obj_8","obj_16","obj_32","bbox_8","bbox_16","bbox_32"},
        new[]{6400,1600,400,6400,1600,400,25600,6400,1600});
    static readonly VisionModel hairModel=new VisionModel(
        "portrait-modnet.onnx",
        "https://huggingface.co/Xenova/modnet/resolve/fa2fa546052fba4c08921230a26cc69a333fca12/onnx/model.onnx",
        25888640,"07c308cf0fc7e6e8b2065a12ed7fc07e1de8febb7dc7839d7b7f15dd66584df9",
        new long[]{1,3,512,512},"input",new[]{"output"},new[]{512*512});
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
    public static VisionModel DepthModel {get{return depthModel;}}

    const int Detect=1,Matte=2,Depth=4,Crop=8,MaxAge=480;
    readonly object gate=new object();
    readonly AutoResetEvent changed=new AutoResetEvent(false);
    readonly Action<string> message;
    readonly Func<VisionModel,bool,IEvaluator> create;
    readonly Stopwatch clock=Stopwatch.StartNew();
    readonly PortraitFocus focus=new PortraitFocus();
    readonly PortraitEffects effects=new PortraitEffects();
    Thread worker;
    bool stopped,gpu;
    int mode,epoch,tier,width,height;
    long next,faceTime,depthTime;
    PortraitImage pending,spare;
    PersonMask mask;
    byte[] distance;
    RectangleF face,outputFace;

    internal interface IEvaluator : IDisposable
    {
        float[][] Evaluate(float[] input);
    }
    internal sealed class Evaluator : IEvaluator
    {
        readonly WinModel model;
        internal Evaluator(string folder,VisionModel spec,bool gpu){model=new WinModel(folder,spec,gpu);}
        public float[][] Evaluate(float[] input){return model.Evaluate(input);}
        public void Dispose(){model.Dispose();}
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
            OnGpu=gpu;Due=0;LastFailure=null;
        }
        internal float[][] Process(PortraitImage image,Func<VisionModel,bool,IEvaluator> create)
        {
            Size size=Feature==Matte?image.MatteSize():new Size((int)model.Shape[3],(int)model.Shape[2]);
            if(input==null || w!=size.Width || h!=size.Height)
            {
                Close();w=size.Width;h=size.Height;
                input=new float[checked(3*w*h)];
            }
            if(Session==null)
            {
                var spec=Feature==Matte?model.ForFrame(new long[]{1,3,h,w},w*h):model;
                Session=create(spec,OnGpu);
            }
            if(Feature==Detect)image.FaceInput(input);
            else image.ColorInput(input,w,h,Feature==Matte);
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
        mask=null;distance=null;face=outputFace=RectangleF.Empty;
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
    public void Update(bool frameFace,bool hair,bool depth,bool gpu,int tier,bool detectOnly=false)
    {
        int flags=(frameFace||detectOnly?Detect:0)|(frameFace?Crop:0)|(hair?Matte:0)|(depth?Depth:0);
        lock(gate)
        {
            if(stopped)return;
            this.tier=Math.Max(0,Math.Min(2,tier));
            if(mode==flags && this.gpu==gpu)return;
            if((mode&Depth)!=0 && !depth)effects.ReleaseDepth();
            this.gpu=gpu;mode=flags;
            ResetLocked();
            StartLocked();
            if(worker!=null)changed.Set();
        }
    }
    public void Submit(Bitmap frame)
    {
        int limit;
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
            next=now+((mode&(Depth|Matte))!=0?42:75)+tier*28;
            // Keep at most one waiting image. Refill that slot rather than
            // queuing older frames behind an inference or GPU warm-up.
            image=pending??spare??new PortraitImage();
            if(pending==null)spare=null;
            pending=null;
            image.Time=now;image.Epoch=epoch;
            limit=(mode&Detect)!=0?640:(mode&Matte)!=0?512:256;
        }
        image.Capture(frame,limit);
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
    public PersonMask Refine(PersonMask fallback)
    {
        lock(gate)
            return mask!=null && clock.ElapsedMilliseconds-mask.Time<=MaxAge?mask:fallback;
    }
    public void Apply(ref Bitmap frame)
    {
        RectangleF current,crop;
        byte[] depth;
        int quality,version;
        lock(gate)
        {
            if(stopped || mode==0)return;
            long now=clock.ElapsedMilliseconds;
            quality=tier;version=epoch;
            current=now-faceTime<=MaxAge?face:RectangleF.Empty;
            crop=(mode&Crop)!=0?focus.Step(current,now):PortraitFocus.Full;
            depth=now-depthTime<=MaxAge?distance:null;
        }
        effects.Apply(ref frame,crop,depth,quality);
        lock(gate)if(!stopped && epoch==version)outputFace=PortraitFocus.Project(current,crop);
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
        byte[] oldDepth;
        lock(gate)
        {
            oldFace=image.Time-faceTime<=MaxAge?face:RectangleF.Empty;
            oldDepth=image.Time-depthTime<240?distance:null;
            oldMask=mask;
        }
        switch(slot.Feature)
        {
            case Detect:
                var rect=PortraitInference.Face(output,image.Width,image.Height,oldFace);
                lock(gate)if(!stopped && epoch==image.Epoch){face=rect;faceTime=image.Time;}
                break;
            case Matte:
                var size=image.MatteSize();
                var matte=PortraitInference.Matte(output[0],size.Width,size.Height,image.Time,oldMask);
                lock(gate)if(!stopped && epoch==image.Epoch)mask=matte;
                break;
            case Depth:
                var map=PortraitInference.Defocus(output[0],oldFace,oldDepth);
                lock(gate)if(!stopped && epoch==image.Epoch){distance=map;depthTime=image.Time;}
                break;
        }
    }
    void Infer(Slot slot,PortraitImage image,int quality)
    {
        long now=clock.ElapsedMilliseconds;
        if(now<slot.Due || !Current(image))return;
        slot.Due=now+(slot.Feature==Detect?80:slot.Feature==Matte?60:75)+quality*45;
        for(;;)
        {
            try
            {
                var output=slot.Process(image,create);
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
                slot.Due=clock.ElapsedMilliseconds+8000;
                return;
            }
        }
    }
    void Run()
    {
        var slots=new[]{new Slot(Detect,"YuNet",faceModel),new Slot(Matte,"MODNet",hairModel),
                        new Slot(Depth,"MiDaS",depthModel)};
        int configured=-1;
        try
        {
            while(true)
            {
                changed.WaitOne();
                int flags,quality,version;
                bool hardware;
                PortraitImage image;
                lock(gate)
                {
                    if(stopped || mode==0)return;
                    version=epoch;flags=mode;quality=tier;hardware=gpu;
                    image=pending;pending=null;
                }
                if(configured!=version)
                {
                    foreach(var slot in slots)slot.Configure((flags&slot.Feature)!=0,hardware);
                    configured=version;
                }
                if(image==null)continue;
                foreach(var slot in slots)if((flags&slot.Feature)!=0)Infer(slot,image,quality);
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
