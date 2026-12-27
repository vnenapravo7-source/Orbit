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
    readonly HashSet<Effect> probeWarm=new HashSet<Effect>();
    readonly Stopwatch ticker=Stopwatch.StartNew();
    long nextProbe;
    bool measure;
    Dictionary<Effect,int> changes=new Dictionary<Effect,int>();
    void FreeScale()
    {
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
        if(Allow(current,cost,stopwatch.Elapsed.TotalMilliseconds,probeWarm.Contains(flag) || refresh && cost<80))return true;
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
}
