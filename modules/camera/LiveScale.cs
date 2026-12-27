using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;

// A probe samples a regular grid, so it remains small even for 4K. Its output
// describes this frame, not an estimate of whether a switch was checked.
static class FrameProbe
{
    const int Width=72,Height=48;
    internal static byte[] Reference(Bitmap input,int factor)
    {
        return Reference(input,new Size((input.Width*factor+1)/2,(input.Height*factor+1)/2));
    }
    internal static byte[] Reference(Bitmap input,Size size)
    {
        if(size==input.Size)return Read(input);
        using(var reference=FrameOps.Scale(input,size,false))return Read(reference);
    }
    internal static unsafe byte[] Read(Bitmap image)
    {
        var grid=new byte[Width*Height*3];
        var data=Pixels.Lock(image,ImageLockMode.ReadOnly);
        try
        {
            for(int y=0;y<Height;y++)
            {
                var row=(byte*)data.Scan0+((2*y+1)*data.Height/(2*Height))*data.Stride;
                for(int x=0;x<Width;x++)
                {
                    byte* p=row+4*((2*x+1)*data.Width/(2*Width));
                    int i=(y*Width+x)*3;
                    for(int c=0;c<3;c++)grid[i+c]=p[3]==0?(byte)0:p[c];
                }
            }
        }
        finally{image.UnlockBits(data);}
        return grid;
    }
    internal static int Changed(byte[] a,byte[] b)
    {
        if(a==null || b==null || a.Length!=b.Length || a.Length==0)return 0;
        int n=0;
        for(int i=0;i<a.Length;i+=3)
            if(Math.Abs(a[i]-b[i])>1 || Math.Abs(a[i+1]-b[i+1])>1 || Math.Abs(a[i+2]-b[i+2])>1)n++;
        return n==0?0:Math.Max(1,(int)Math.Round(n*300.0/a.Length));
    }
}

sealed partial class SuperResolution
{
    Espcn espcn;
    Raisr raisr;
    Maxine maxine;
    Size raisrInput;
    int raisrRatio;
    TemporalNet dvd;
    readonly Queue<Bitmap> history=new Queue<Bitmap>();
    readonly HashSet<Effect> probeWarm=new HashSet<Effect>();
    long lastVideo;
    readonly Stopwatch ticker=Stopwatch.StartNew();
    long nextProbe;
    bool measure;
    Dictionary<Effect,int> changes=new Dictionary<Effect,int>();
    void FreeVideo()
    {
        while(history.Count>0)history.Dequeue().Dispose();
        if(dvd!=null){dvd.Dispose();dvd=null;}
    }
    void DropExtra(Effect flag)
    {
        if(flag==Effect.Dvd)FreeVideo();
        if(Has(flag,CameraAssets.Espcn) && espcn!=null){espcn.Dispose();espcn=null;}
        if(flag==Effect.Raisr && raisr!=null){raisr.Dispose();raisr=null;}
        if(Has(flag,CameraAssets.Maxine) && maxine!=null){maxine.Dispose();maxine=null;}
    }
    void FreeScale()
    {
        FreeVideo();
        if(espcn!=null){espcn.Dispose();espcn=null;}
        if(raisr!=null){raisr.Dispose();raisr=null;}
        if(maxine!=null){maxine.Dispose();maxine=null;}
        nextProbe=0;
        probeWarm.Clear();
        changes=new Dictionary<Effect,int>();
    }
    void Track(Effect key,byte[] before,Bitmap image)
    {
        if(key==0)return;
        sample.Applied|=key;
        if(before!=null)changes[key]=FrameProbe.Changed(before,FrameProbe.Read(image));
    }
    internal byte[] BaseProbe(Bitmap frame)
    {
        return measure && current.Background==Backdrop.Off?FrameProbe.Read(frame):null;
    }
    internal void RecordBase(byte[] before,Bitmap frame,bool cpu)
    {
        if(sample==null || current.Correction==null)return;
        var correction=current.Correction;
        Effect f=(correction.AutoWhite || correction.ProtectSkin?Effect.Natural:0)|
            (correction.Temporal>0?Effect.Temporal:0)|(correction.Protect?Effect.Highlights:0);
        if(cpu)sample.Cpu|=f;
        if(before!=null)sample.CorrectionChange=FrameProbe.Changed(before,FrameProbe.Read(frame));
        sample.Applied|=f;
    }
    static Size InputLimit(Size source,Size target,int k)
    {
        if((long)source.Width*source.Height*k*k<=36000000L)return source;
        return new Size(Math.Max(1,target.Width*2/k),Math.Max(1,target.Height*2/k));
    }
    void Observe(Effect flag,double ms)
    {
        double last;
        average.TryGetValue(flag,out last);
        average[flag]=last==0?ms:last*.7+ms*.3;
        if(!current.PrioritizeQuality && !limited && Has(flag,AdaptiveModels) && ms>current.FrameBudgetMs*.94)
        {
            constrained|=flag;
            average.Remove(flag);
        }
    }
    bool CanStart(Effect flag)
    {
        if(failure.Contains(flag)){sample.Failed|=flag;return false;}
        double cost;
        average.TryGetValue(flag,out cost);
        limited=UseSmallerInput(flag);
        if(limited)
        {
            // A loaded graph is much cheaper than the first frame. If even
            // the small pass is expensive, periodically retry it, never latch
            // it off. Stop earlier stages pre-empting every later effect.
            if(cost==0 || cost<=Math.Max(16,current.FrameBudgetMs*1.35) || refresh ||
                count%Math.Min(12,Math.Max(2,(int)Math.Ceiling(cost/15)))==0)return true;
            sample.Paused|=flag;
            return false;
        }
        if(!current.PrioritizeQuality && (cost==0 || refresh) &&
            Has(flag,CameraAssets.Maxine|Effect.Relight|Effect.Dvd))return true;
        bool collecting=flag==Effect.Dvd && history.Count>0 && cost==0;
        if(Allow(current,cost,stopwatch.Elapsed.TotalMilliseconds,collecting || probeWarm.Contains(flag) || refresh && cost<80))return true;
        sample.Paused|=flag;
        return false;
    }
    bool OverBudget()
    {
        return Abort() || !limited && !current.PrioritizeQuality &&
            stopwatch.Elapsed.TotalMilliseconds>Math.Max(42,current.FrameBudgetMs*1.6);
    }
    void TimedOut(Effect flag,bool warm)
    {
        if(Abort() || current.PrioritizeQuality)throw new OperationCanceledException();
        sample.Paused|=flag;
        if(Has(flag,AdaptiveModels))
        {
            constrained|=flag;average.Remove(flag);return;
        }
        // Model compilation and DLL loading are one-time costs. A large
        // first frame cannot predict latency on a loaded execution session.
        if(!warm && probeWarm.Add(flag)){average.Remove(flag);return;}
        probeWarm.Remove(flag);
        average[flag]=Math.Max(45,stopwatch.Elapsed.TotalMilliseconds);
    }
    void FastDvd(ref Bitmap frame)
    {
        if(!Has(current.Features,Effect.Dvd) || current.Strength==0)
        {
            FreeVideo();
            return;
        }
        long now=ticker.ElapsedMilliseconds;
        bool run=CanStart(Effect.Dvd);
        if(Has(sample.Failed,Effect.Dvd)){FreeVideo();return;}
        var source=WorkingSize(Effect.Dvd,frame.Size);
        if(history.Count>0 && (history.Peek().Size!=source || !current.PrioritizeQuality && now-lastVideo>250))
            while(history.Count>0)history.Dequeue().Dispose();
        lastVideo=now;
        history.Enqueue(source==frame.Size?(Bitmap)frame.Clone():FrameOps.Scale(frame,source,false));
        if(history.Count<5){sample.Waiting|=Effect.Dvd;return;}
        if(!run){history.Dequeue().Dispose();return;}
        bool warm=dvd!=null;
        try
        {
            var before=measure?FrameProbe.Read(frame):null;
            if(!warm)dvd=new TemporalNet(current.ModelFolder,current.Hardware,message);
            var timer=Stopwatch.StartNew();
            var group=history.ToArray();
            var restored=dvd.Apply(group,current.Strength,current.DvdNoise,OverBudget);
            if(source==frame.Size)FrameOps.Replace(ref frame,restored);
            else
            {
                using(restored)RestoreDetail(frame,group[2],restored,group[4]);
                sample.Reduced|=Effect.Dvd;
            }
            if(warm)Observe(Effect.Dvd,timer.Elapsed.TotalMilliseconds);
            probeWarm.Remove(Effect.Dvd);
            Track(Effect.Dvd,before,frame);
            if(!dvd.Gpu)sample.Cpu|=Effect.Dvd;
        }
        catch(OperationCanceledException){TimedOut(Effect.Dvd,warm);}
        catch(Exception e){Fail(Effect.Dvd,e);}
        finally{if(history.Count>0)history.Dequeue().Dispose();}
    }
    Bitmap RunColor(Bitmap input,Effect mode,bool gpu,Size target,int ratio)
    {
        if(Has(mode,CameraAssets.Maxine))
        {
            if(!gpu)throw new InvalidOperationException("Для RTX выберите GPU или Авто.");
            if(maxine==null || maxine.Input!=input.Size || maxine.Target!=target || maxine.Mode!=mode ||
               maxine.CleanMode!=current.NvidiaCleanMode || maxine.SuperMode!=current.NvidiaSuperMode ||
               maxine.Sharpness!=current.NvidiaSharp)
            {
                if(maxine!=null){maxine.Dispose();maxine=null;}
                maxine=new Maxine(mode,input.Size,target,current.NvidiaCleanMode,current.NvidiaSuperMode,current.NvidiaSharp);
            }
            return maxine.Process(input);
        }
        if(mode==Effect.Raisr)
        {
            int k=ratio;
            if(raisr==null || raisrInput!=input.Size || raisrRatio!=k)
            {
                if(raisr!=null){raisr.Dispose();raisr=null;}
                raisr=new Raisr(current.ModelFolder,input.Size,k);
                raisrInput=input.Size;raisrRatio=k;
            }
            return raisr.Scale(input,current.Strength,OverBudget);
        }
        if(espcn==null || espcn.Model!=mode || espcn.Gpu!=gpu ||
            espcn.Width!=input.Width || espcn.Height!=input.Height)
        {
            if(espcn!=null){espcn.Dispose();espcn=null;}
            espcn=new Espcn(current.ModelFolder,mode,gpu,input.Size);
        }
        return espcn.Scale(input,current.Strength,OverBudget);
    }
    void ColorPass(Effect mode,ref Bitmap image,Size target)
    {
        if(Has(mode,CameraAssets.Espcn|Effect.Raisr) && current.Strength==0)
        {
            sample.Waiting|=mode;return;
        }
        if(mode==Effect.None || !CanStart(mode))return;
        bool gpu=current.Hardware && !cpuFallback.Contains(mode) && mode!=Effect.Raisr;
        var started=Stopwatch.StartNew();
        int ratio=mode==Effect.Raisr && target.Height*2<=image.Height*3?3:4;
        byte[] before=null;
        bool warm=mode==Effect.Raisr?raisr!=null:Has(mode,CameraAssets.Maxine)?maxine!=null:espcn!=null;
        Bitmap temp=null;
        try
        {
            Bitmap input=image;
            if(Has(mode,CameraAssets.Espcn|Effect.Raisr))
            {
                var required=InputLimit(image.Size,target,ratio);
                if(required!=image.Size)input=temp=FrameOps.Scale(image,required,true);
            }
            if(measure)before=Has(mode,CameraAssets.Maxine)?
                FrameProbe.Reference(input,Maxine.Output(mode,input.Size,target)):
                mode==Effect.Raisr && !limited?FrameProbe.Reference(input,Raisr.OutputSize(input.Size,ratio)):
                FrameProbe.Reference(input,ratio);
            try { FrameOps.Replace(ref image,RenderModel(input,mode,ratio,x=>RunColor(x,mode,gpu,target,ratio))); }
            catch(OperationCanceledException){throw;}
            catch(Exception)
            {
                if(!gpu || !Has(mode,CameraAssets.Espcn))throw;
                gpu=false;cpuFallback.Add(mode);
                limited=UseSmallerInput(mode);
                FrameOps.Replace(ref image,RenderModel(input,mode,ratio,x=>RunColor(x,mode,false,target,ratio)));
                message("ESPCN работает на CPU. DirectML недоступен.");
            }
            if(!gpu)sample.Cpu|=mode;
            if(warm)Observe(mode,started.Elapsed.TotalMilliseconds);
            probeWarm.Remove(mode);
            Track(mode,before,image);
        }
        catch(OperationCanceledException){TimedOut(mode,warm);}
        catch(Exception error){Fail(mode,error);}
        finally{if(temp!=null)temp.Dispose();}
    }
    void ScaleLive(ref Bitmap frame,Size target)
    {
        var flags=current.Features;
        Effect nvidia=flags&CameraAssets.Maxine;
        if(target.Height<=frame.Height || target.Width<=frame.Width)
        {
            sample.Waiting|=flags&CameraAssets.LiveScale;
            nvidia&=Effect.NvidiaClean;
        }
        ColorPass(nvidia,ref frame,target);
        if(target.Height>frame.Height && target.Width>frame.Width)
            ColorPass(flags&(CameraAssets.Espcn|Effect.Raisr),ref frame,target);
    }
}
