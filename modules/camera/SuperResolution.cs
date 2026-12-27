using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Diagnostics;
using System.Threading;

sealed partial class CameraOptions
{
    internal Effect Features;
    internal bool LightPerson,PrioritizeQuality;
    internal int TargetHeight,Strength,Lens;
    internal string ModelFolder;
    internal QualityReport Report;
}
sealed class QualityReport
{
    internal volatile FrameQuality Current;
}
sealed class FrameQuality
{
    internal Effect Failed,Paused,Waiting;
    internal string Note;
    internal int Width,Height;
    internal double Ms;
    internal RectangleF Face;
}
sealed class SuperResolution:IDisposable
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
            if(current==null || current.Revision!=options.Revision ||
                options.Hardware!=current.Hardware || options.TargetHeight!=current.TargetHeight)
                Reset();
            else
                foreach(var id in active.Keys.Where(id=>!Has(options.Features,id)).ToArray())Drop(id);
            current=options;
        }
        sample=new FrameQuality();
        count++;
        refresh=count%160==0;
    }
    internal PersonMask RefineMask(Bitmap frame,CameraOptions options,PersonMask fallback)
    {
        BeginFrame(options);
        Effect mask=options.Features;
        if(options.CompareOriginal || options.Hidden)return fallback;
        bool face=Has(mask,Effect.Framing),hair=Has(mask,Effect.Hair) && (options.LightPerson||options.Background!=Backdrop.Off);
        bool depth=Has(mask,Effect.Depth) && options.Background==Backdrop.Off;
        bool detect=Has(mask,Effect.RestoreFace);
        if(!face && !hair && !depth && !detect)
        {
            if(portrait!=null){portrait.Dispose();portrait=null;}
            return fallback;
        }
        if(portrait==null)portrait=new PortraitEngine(options.ModelFolder,message);
        portrait.Update(face,hair,depth,options.Hardware,options.PrioritizeQuality?0:options.QualityTier,detect);
        portrait.Submit(frame);
        return hair?portrait.Refine(fallback):fallback;
    }
    void Drop(Effect id)
    {
        ResolutionKernel old;
        if(active.TryGetValue(id,out old)){old.Dispose();active.Remove(id);}
    }
    void ApplyModel(Effect id,int k,ref Bitmap image,bool hardware)
    {
        ResolutionKernel kernel;
        if(!active.TryGetValue(id,out kernel) || kernel.Width!=image.Width ||
           kernel.Height!=image.Height || kernel.Factor!=k || kernel.Hardware!=hardware)
        {
            Drop(id);
            active[id]=kernel=new ResolutionKernel(id,k,image.Width,image.Height,current.ModelFolder,hardware);
        }
        var result=kernel.Apply(image,current.Strength,Abort);
        FrameOps.Replace(ref image,result);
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
        if(failure.Contains(id)){sample.Failed|=id;return;}
        double cost;
        average.TryGetValue(id,out cost);
        if(!Allow(current,cost,stopwatch.Elapsed.TotalMilliseconds,refresh))
        {
            sample.Paused|=id;
            return;
        }
        var t=Stopwatch.StartNew();
        bool useGpu=current.Hardware && !cpuFallback.Contains(id);
        bool warm=active.ContainsKey(id);
        try
        {
            try { ApplyModel(id,k,ref image,useGpu); }
            catch(OperationCanceledException){throw;}
            catch(Exception)
            {
                if(!useGpu)throw;
                cpuFallback.Add(id);Drop(id);
                ApplyModel(id,k,ref image,false);
                note="Для части моделей используется CPU.";
                message(note);
            }
            // Do not permanently classify model-load time as frame time.
            if(warm || cost>0)average[id]=cost==0?t.Elapsed.TotalMilliseconds:cost*.7+t.Elapsed.TotalMilliseconds*.3;
        }
        catch(OperationCanceledException){throw;}
        catch(Exception ex){Fail(id,ex);}
    }
    internal void Process(ref Bitmap frame,CameraOptions options)
    {
        if(options.Hidden || options.CompareOriginal || Abort()){Reset();return;}
        if(current!=options || sample==null)BeginFrame(options);
        var features=options.Features;
        stopwatch.Restart();
        try
        {
            if(Has(features,Effect.PortraitLight))
            {
                if(options.Mask!=null)FrameOps.PortraitLight(frame,options.Mask,options.Strength);
                else sample.Waiting|=Effect.PortraitLight;
            }
            if(portrait!=null)
            {
                portrait.Apply(ref frame);
                sample.Face=portrait.OutputFace;
            }
            bool geometry=Has(features,Effect.Stabilize|Effect.Lens),multi=Has(features,Effect.MultiFrame);
            if(!options.PrioritizeQuality && options.QualityTier>=2)
            {
                sample.Paused|=features&(Effect.Stabilize|Effect.MultiFrame|Effect.Lens);
                geometry=multi=false;
            }
            bool steady=geometry && Has(features,Effect.Stabilize);
            if(multi||steady)motion.Measure(frame);else motion.Dispose();
            if(geometry)motion.Warp(ref frame,steady,Has(features,Effect.Lens)?options.Lens:0);

            Run(Effect.Noise,ref frame,2);
            Run(Effect.Deblock,ref frame,2);
            Run(Effect.Night,ref frame,2);
            Run(Effect.Motion,ref frame,2);
            Run(Effect.Detail,ref frame,2);
            var target=FrameOps.Fit(frame.Size,options.TargetHeight);
            if(Has(features,Effect.Upscale))
            {
                int k=CameraAssets.Factor(Effect.Upscale,frame.Height,target.Height);
                if(k==2)sample.Waiting|=Effect.Upscale;
                else
                {
                    if((long)frame.Width*frame.Height*k*k>36000000L)
                    {
                        var intermediate=new Size(target.Width*2/k,target.Height*2/k);
                        FrameOps.Replace(ref frame,FrameOps.Scale(frame,intermediate,true));
                    }
                    Run(Effect.Upscale,ref frame,k);
                }
            }
            if(frame.Size!=target)
                FrameOps.Replace(ref frame,FrameOps.Scale(frame,target,options.PrioritizeQuality));
            if(multi)
            {
                if(Allow(options,0,stopwatch.Elapsed.TotalMilliseconds,false))motion.Fuse(frame,options.Strength,steady);
                else sample.Paused|=Effect.MultiFrame;
            }
            if(options.Background==Backdrop.Remove && (features!=0 || options.TargetHeight!=0))
                FrameOps.ClearHidden(frame);
            sample.Width=frame.Width;sample.Height=frame.Height;
            sample.Ms=stopwatch.Elapsed.TotalMilliseconds;
            sample.Note=note;
            if(options.Report!=null)options.Report.Current=sample;
        }
        catch(OperationCanceledException){Reset();}
        finally{sample=null;}
    }
    internal void Reset()
    {
        motion.Dispose();
        if(portrait!=null){portrait.Dispose();portrait=null;}
        foreach(var kernel in active.Values)kernel.Dispose();
        active.Clear();average.Clear();cpuFallback.Clear();failure.Clear();
        if(current!=null && current.Report!=null)current.Report.Current=null;
        current=null;sample=null;note=null;count=0;
    }
    public void Dispose(){Reset();}
}
