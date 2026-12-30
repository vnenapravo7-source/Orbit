using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Diagnostics;
using System.Threading;

sealed partial class CameraOptions
{
    internal Effect Features;
    internal bool PrioritizeQuality;
    internal int TargetHeight,Strength,Lens;
    internal int FrameSpeed=50;
    internal int FrameFace=PortraitFocus.DefaultFace,FrameZone=PortraitFocus.DefaultZone;
    internal string ModelFolder;
    internal QualityReport Report;
}
sealed class QualityReport
{
    internal volatile FrameQuality Current;
}
sealed class FrameQuality
{
    internal Effect Failed,Paused,Waiting,Applied,Cpu,Standby,Reduced;
    internal Dictionary<Effect,int> Changes;
    internal int CorrectionChange=-1;
    internal string Note;
    internal int Width,Height;
    internal double Ms;
    internal RectangleF Face;
}
sealed partial class SuperResolution:IDisposable
{
    readonly Action<string> message;
    readonly Dictionary<Effect,ResolutionKernel> active=new Dictionary<Effect,ResolutionKernel>();
    readonly Dictionary<Effect,double> average=new Dictionary<Effect,double>();
    readonly HashSet<Effect> cpuFallback=new HashSet<Effect>();
    readonly HashSet<Effect> failure=new HashSet<Effect>();
    readonly FrameMotion motion=new FrameMotion();
    readonly Stopwatch stopwatch=new Stopwatch();
    PortraitEngine portrait;
    FrameQuality sample;
    CameraOptions current;
    bool refresh;
    int count;
    int lastBaseChange=-1;
    string note;
    internal Func<bool> Abort{get;set;}
    internal SuperResolution(Action<string> message)
    {
        this.message=message;
        Abort=()=>false;
    }
    static bool Has(Effect mask,Effect flag){return CameraAssets.Has(mask,flag);}
    internal static bool Allow(CameraOptions options,double estimated,double used,bool occasional)
    {
        if(options.PrioritizeQuality)return true;
        double free=options.FrameBudgetMs-used;
        if(free<=.5)return false;
        if(estimated==0)return options.QualityTier==0 || occasional;
        return estimated<=free*.97 || occasional && options.QualityTier==0;
    }
    void BeginFrame(CameraOptions options)
    {
        if(current!=options)
        {
            const Effect portraitEffects=Effect.Framing|Effect.VideoMatte|Effect.Hair|Effect.Depth;
            if(current==null || current.Revision!=options.Revision ||
                options.Hardware!=current.Hardware || options.TargetHeight!=current.TargetHeight ||
                ((options.Features^current.Features)&~portraitEffects)!=0 ||
                options.PrioritizeQuality!=current.PrioritizeQuality)
                Reset();
            else
            {
                // Never fuse pixels from the previous backdrop into this one.
                // The portrait worker has its own epoch for feature changes.
                if(current.Background!=options.Background || current.Image!=options.Image ||
                    current.Features!=options.Features || current.Blur!=options.Blur ||
                    current.Diffusion!=options.Diffusion || current.Separation!=options.Separation ||
                    current.EdgeStability!=options.EdgeStability || current.DepthAmount!=options.DepthAmount)
                    motion.Dispose();
                foreach(var id in active.Keys.Where(id=>!Has(options.Features,id)).ToArray())Drop(id);
            }
            current=options;
        }
        sample=new FrameQuality();
        measure=ticker.ElapsedMilliseconds>=nextProbe;
        if(measure)
        {
            changes=new Dictionary<Effect,int>();
            nextProbe=ticker.ElapsedMilliseconds+650;
        }
        count++;
        refresh=count%160==0;
    }
    internal byte[] BackgroundDepth{get;private set;}
    internal int BackgroundDepthAmount{get;private set;}
    internal PersonMask RefineMask(Bitmap frame,CameraOptions options,PersonMask fallback)
    {
        BeginFrame(options);
        BackgroundDepth=null;BackgroundDepthAmount=0;
        Effect mask=options.Features;
        if(options.CompareOriginal || options.Hidden)return fallback;
        bool face=Has(mask,Effect.Framing),hair=Has(mask,Effect.Hair) && options.Background!=Backdrop.Off;
        bool variable=options.Background==Backdrop.Blur;
        bool depth=Has(mask,Effect.Depth) && options.DepthAmount>0 && (options.Background==Backdrop.Off || variable);
        if(!depth)sample.Standby|=mask&Effect.Depth;
        bool videoMatte=Has(mask,Effect.VideoMatte) && options.Background!=Backdrop.Off;
        if(!face && !hair && !depth && !videoMatte)
        {
            // Mode zero invalidates results immediately. The owning MTA closes
            // its sessions without making the video thread wait for inference.
            if(portrait!=null)portrait.Update(false,false,false,options.Hardware,0);
            return fallback;
        }
        if(portrait==null)portrait=new PortraitEngine(options.ModelFolder,message);
        portrait.Update(face,hair,depth,options.Hardware,options.PrioritizeQuality?0:options.QualityTier,false,
            videoMatte,options.VisionGpu);
        bool paired=options.PairMatte && (hair || videoMatte);
        var previous=paired?portrait.Refine(fallback):null;
        portrait.Submit(frame,paired);
        int failures,cpu;
        portrait.GetState(out failures,out cpu);
        if(PortraitEngine.DetectorFlag(failures))sample.Failed|=mask&Effect.Framing;
        if(PortraitEngine.HairFlag(failures))sample.Failed|=mask&Effect.Hair;
        if(PortraitEngine.VideoFlag(failures))sample.Failed|=mask&Effect.VideoMatte;
        if(PortraitEngine.DepthFlag(failures))sample.Failed|=mask&Effect.Depth;
        if(PortraitEngine.DetectorFlag(cpu))sample.Cpu|=mask&Effect.Framing;
        if(PortraitEngine.HairFlag(cpu))sample.Cpu|=mask&Effect.Hair;
        if(PortraitEngine.VideoFlag(cpu))sample.Cpu|=mask&Effect.VideoMatte;
        if(PortraitEngine.DepthFlag(cpu))sample.Cpu|=mask&Effect.Depth;
        // Vary the masked background kernel only. Never run a second
        // defocus pass on the person or a replacement image.
        if(depth && variable && !Has(sample.Failed,Effect.Depth))
        {
            int strength;
            BackgroundDepth=portrait.RecentDepth(options.DepthAmount,out strength);
            BackgroundDepthAmount=strength;
            if(BackgroundDepth==null)sample.Waiting|=Effect.Depth;
            else sample.Applied|=Effect.Depth;
        }
        if(!hair && !videoMatte)return fallback;
        var better=paired?previous:portrait.Refine(fallback);
        Effect refine=videoMatte?Effect.VideoMatte:Effect.Hair;
        if(better==null || better==fallback)sample.Waiting|=refine;
        else sample.Applied|=portrait.VideoMask?Effect.VideoMatte:Effect.Hair;
        if(hair && videoMatte && !Has(sample.Applied,Effect.Hair))sample.Standby|=Effect.Hair;
        return better;
    }
    void Drop(Effect id)
    {
        ResolutionKernel old;
        if(active.TryGetValue(id,out old)){old.Dispose();active.Remove(id);}
    }
    Bitmap ApplyModel(Effect id,int k,Bitmap image,bool hardware)
    {
        ResolutionKernel kernel;
        if(!active.TryGetValue(id,out kernel) || kernel.Width!=image.Width ||
           kernel.Height!=image.Height || kernel.Factor!=k || kernel.Hardware!=hardware)
        {
            Drop(id);
            active[id]=kernel=new ResolutionKernel(id,k,image.Width,image.Height,current.ModelFolder,hardware);
        }
        return kernel.Apply(image,current.Strength,OverBudget);
    }
    void Fail(Effect flag,Exception error)
    {
        Drop(flag);failure.Add(flag);sample.Failed|=flag;
        note="Ошибка модели. "+error.GetBaseException().Message;
        message(note);
    }
    void Run(Effect id,ref Bitmap image,int k)
    {
        if(!Has(current.Features,id))return;
        if(current.Strength==0){sample.Waiting|=id;return;}
        if(!CanStart(id))return;
        double cost;
        average.TryGetValue(id,out cost);
        var before=measure?FrameProbe.Reference(image,k):null;
        var t=Stopwatch.StartNew();
        bool useGpu=current.Hardware && !cpuFallback.Contains(id);
        bool warm=active.ContainsKey(id);
        try
        {
            try { FrameOps.Replace(ref image,RenderModel(image,id,k,input=>ApplyModel(id,k,input,useGpu))); }
            catch(OperationCanceledException){throw;}
            catch(Exception)
            {
                if(!useGpu)throw;
                cpuFallback.Add(id);Drop(id);
                limited=UseSmallerInput(id);
                FrameOps.Replace(ref image,RenderModel(image,id,k,input=>ApplyModel(id,k,input,false)));
                note="Для части моделей используется CPU.";
                message(note);
            }
            if(!useGpu || cpuFallback.Contains(id))sample.Cpu|=id;
            Track(id,before,image);
            probeWarm.Remove(id);
            // Do not permanently classify model-load time as frame time.
            if(warm || cost>0)Observe(id,t.Elapsed.TotalMilliseconds);
        }
        catch(OperationCanceledException){TimedOut(id,warm);}
        catch(Exception ex){Fail(id,ex);}
    }
    internal void Process(ref Bitmap frame,CameraOptions options,bool cutout=false)
    {
        if(options.Hidden || options.CompareOriginal || Abort()){Reset();return;}
        if(current!=options || sample==null)BeginFrame(options);
        var features=options.Features;
        stopwatch.Restart();
        try
        {
            if(portrait!=null)
            {
                var previous=measure?FrameProbe.Read(frame):null;
                bool standalone=options.Background==Backdrop.Off;
                portrait.Apply(ref frame,options.FrameSpeed,standalone && Has(features,Effect.Depth),options.DepthAmount,
                    options.FrameFace,options.FrameZone);
                sample.Face=portrait.OutputFace;
                if(Has(features,Effect.Framing) && sample.Face.IsEmpty)sample.Waiting|=Effect.Framing;
                if(standalone && Has(features,Effect.Depth) && !Has(sample.Standby,Effect.Depth) && !portrait.UsedDepth)sample.Waiting|=Effect.Depth;
                Track(features&(standalone?Effect.Framing|Effect.Depth:Effect.Framing)&~(sample.Waiting|sample.Standby|sample.Failed),previous,frame);
            }
            bool geometry=Has(features,Effect.Stabilize|Effect.Lens),multi=Has(features,Effect.MultiFrame);
            if(!options.PrioritizeQuality && options.QualityTier>=2)
            {
                sample.Paused|=features&(Effect.Stabilize|Effect.MultiFrame|Effect.Lens);
                geometry=multi=false;
            }
            bool steady=geometry && Has(features,Effect.Stabilize);
            if(multi||steady)motion.Measure(frame);else motion.Dispose();
            if(geometry)
            {
                var previous=measure?FrameProbe.Read(frame):null;
                motion.Warp(ref frame,steady,Has(features,Effect.Lens)?options.Lens:0);
                Track(features&(Effect.Stabilize|Effect.Lens),previous,frame);
            }

            Run(Effect.Motion,ref frame,2);
            Run(Effect.Detail,ref frame,2);
            var target=FrameOps.Fit(frame.Size,options.TargetHeight);
            if(frame.Size!=target)
                FrameOps.Replace(ref frame,FrameOps.Scale(frame,target,options.PrioritizeQuality));
            if(multi)
            {
                if(Allow(options,0,stopwatch.Elapsed.TotalMilliseconds,false))
                {
                    var previous=measure?FrameProbe.Read(frame):null;
                    motion.Fuse(frame,options.Strength,steady);
                    Track(Effect.MultiFrame,previous,frame);
                }
                else sample.Paused|=Effect.MultiFrame;
            }
            if((cutout || options.Background==Backdrop.Remove) && (features!=0 || options.TargetHeight!=0))
                FrameOps.ClearHidden(frame);
            sample.Width=frame.Width;sample.Height=frame.Height;
            sample.Ms=stopwatch.Elapsed.TotalMilliseconds;
            sample.Note=note;
            if(sample.CorrectionChange>=0)lastBaseChange=sample.CorrectionChange;
            else sample.CorrectionChange=lastBaseChange;
            sample.Changes=changes;
            if(options.Report!=null)options.Report.Current=sample;
        }
        catch(OperationCanceledException){Reset();}
        finally{sample=null;}
    }
    internal void Reset()
    {
        FreeScale();
        motion.Dispose();
        if(portrait!=null){portrait.Dispose();portrait=null;}
        foreach(var kernel in active.Values)kernel.Dispose();
        active.Clear();average.Clear();cpuFallback.Clear();failure.Clear();constrained=0;limited=false;
        if(current!=null && current.Report!=null)current.Report.Current=null;
        current=null;sample=null;note=null;count=0;lastBaseChange=-1;
    }
    public void Dispose(){Reset();}
}
