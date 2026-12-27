using System;
using System.Drawing;
using System.Drawing.Imaging;

// Per-frame data. White-point offsets (scaled by 256) are proportional to
// luminance, so that black objects do not acquire a tint. No recognition of
// identity is involved in the exposure or colour estimates.
struct FrameTone
{
    internal int Compensation,Blue,Green,Red,Sigma,Quality;
    internal bool Reset;
    internal int MotionLimit {get{return Math.Max(12,Math.Min(52,10+Sigma*4));}}
    internal int DetailFloor {get{return Math.Max(2,Math.Min(24,Sigma*2));}}
}

sealed class AutoExposure
{
    const int GridX=48,GridY=32,N=GridX*GridY;
    readonly int[] histogram=new int[256],deviation=new int[256];
    readonly byte[] lastLuma=new byte[N];
    double ev,blue,green,red,sigma;
    long last=-1;
    public void Reset(){last=-1;}
    public int Sample(Bitmap image,long now)
    {
        return Analyze(image,now,new Adjustment{Auto=true},0).Compensation;
    }
    static int Quantile(int[] counts,int threshold)
    {
        int i=0;
        while(i<255 && threshold>counts[i])threshold-=counts[i++];
        return i;
    }
    static double Bound(double value,double limit)
    {
        return Math.Max(-limit,Math.Min(limit,value));
    }
    static unsafe int Y(byte* p){return (p[0]*19+p[1]*183+p[2]*54+128)>>8;}
    internal unsafe FrameTone Analyze(Bitmap image,long now,Adjustment a,int quality)
    {
        Array.Clear(histogram,0,256);
        Array.Clear(deviation,0,256);
        int delta=0,large=0,total=0,neutralWeight=0,castB=0,castR=0,temporalDelta=0;
        var bits=Pixels.Lock(image,ImageLockMode.ReadOnly);
        try
        {
            for(int j=0;j<GridY;j++)
            {
                int y=(2*j+1)*bits.Height/(GridY*2);
                byte* row=(byte*)bits.Scan0+bits.Stride*y;
                int below=y+1<bits.Height?bits.Stride:0;
                for(int i=0;i<GridX;i++)
                {
                    int x=(2*i+1)*bits.Width/(GridX*2),idx=j*GridX+i;
                    byte* p=row+x*4;
                    int b=p[0],g=p[1],r=p[2],luma=Y(p);
                    int change=luma-lastLuma[idx];
                    temporalDelta+=change;
                    delta+=Math.Abs(change);
                    if(Math.Abs(change)>60)large++;
                    lastLuma[idx]=(byte)luma;
                    // Median absolute deviation of the 2x2 diagonal high-pass.
                    // A gradient has zero response. Texture outliers do not
                    // set the sharpening threshold for the rest of the image.
                    int side=x+1<bits.Width?4:0;
                    int diff=luma-Y(p+side)-Y(p+below)+Y(p+side+below);
                    deviation[Math.Abs(diff)>>1]++;
                    int dx=i-24,dy=j-14;
                    int centre=dx*dx+dy*dy;
                    int weight=centre<99?5:centre<185?2:1;
                    bool warm=r>g+6 && g>b && r-b>20 && b>12 && r-b<155;
                    if(warm && centre<150 && luma>32 && luma<235)weight*=2;
                    histogram[luma]+=weight;
                    total+=weight;
                    // Use light, low-chroma references only. Prefer a neutral
                    // wall to an orange lamp or skin in the middle of the frame.
                    int span=Math.Max(b,Math.Max(g,r))-Math.Min(b,Math.Min(g,r));
                    if(luma>40 && luma<238 && span<=Math.Min(58,luma/3+5) &&
                       !(warm && r-b>35 && r-g>18))
                    {
                        int w=luma>105?2:1;
                        neutralWeight+=luma*w;
                        castB+=(g-b)*w;castR+=(g-r)*w;
                    }
                }
            }
        }
        finally{image.UnlockBits(bits);}
        bool cut=last<0 || now<last || now-last>170 || delta>36*N ||
                 Math.Abs(temporalDelta)>17*N || large>N/4;
        double mix=cut?1:1-Math.Exp(-Math.Max(1,now-last)/380.0);
        int median=Quantile(histogram,total/2);
        // Keep already well-exposed portraits stable. Gentle headroom is
        // especially important when bright windows occupy the upper corners.
        double target=20*Math.Log((256-median)/(median+1.0)*.84,2);
        target=Math.Max(-18,Math.Min(30,target));
        if(Math.Abs(target)<2)target=0;
        ev+=(target-ev)*mix;
        double noise=Quantile(deviation,N/2)*1.4826;
        sigma+=(Math.Min(18,noise)-sigma)*(cut?1:Math.Max(.06,mix));
        double strength=neutralWeight>=N*6?200.0/neutralWeight:0;
        double b0=Bound(castB*strength,42),r0=Bound(castR*strength,42);
        double g0=-(b0*19+r0*54)/256;
        blue+=(b0+g0-blue)*mix;
        green+=(g0-green)*mix;
        red+=(r0+g0-red)*mix;
        last=now;
        return new FrameTone{
            Compensation=a.Auto?(int)Math.Round(ev):0,Blue=a.AutoWhite?(int)Math.Round(blue):0,
            Green=a.AutoWhite?(int)Math.Round(green):0,Red=a.AutoWhite?(int)Math.Round(red):0,
            Sigma=(int)Math.Round(sigma),Reset=cut,Quality=quality};
    }
}

// Measurements include RGB conversion, processing and output conversion.
// Hysteresis prevents a single stalled frame (e.g. shader compilation) from
// switching the processing quality. Never change the negotiated camera mode.
sealed class FrameBudget
{
    readonly double interval;
    double average;
    int overload,headroom,tier;
    internal FrameBudget(double rate)
    {
        interval=1000.0/Math.Min(60,Math.Max(1,rate));
    }
    internal double Remaining(double spent){return Math.Max(0,interval*.95-spent);}
    internal int Tier {get{return tier;}}
    internal double Cost {get{return average;}}
    internal void Reset(){average=0;tier=overload=headroom=0;}
    internal void Observe(double milliseconds,bool quality)
    {
        if(!(milliseconds>=0 && milliseconds<60000))return;
        double cost=Math.Min(2.5*interval,milliseconds);
        average=average==0?cost:average*.84+cost*.16;
        if(quality){tier=overload=headroom=0;return;}
        overload=milliseconds>interval*.94 && average>interval*.92?overload+1:Math.Max(0,overload-1);
        headroom=average<interval*.60?headroom+1:0;
        if(overload>=5 && tier<2){tier++;headroom=overload=0;}
        else if(headroom>=60 && tier>0){tier--;headroom=overload=0;}
    }
}

// In Auto mode a slow read-back can be more expensive than the CPU curve.
// Compare like-for-like timings after warm-up. Never alternate per frame.
sealed class AutoBackend
{
    readonly double deadline;
    int warmup,pressure,samples;
    double average,trial;
    bool chosen;
    internal bool Cpu {get;private set;}
    internal AutoBackend(double rate){deadline=1000.0/Math.Min(60,Math.Max(1,rate));}
    internal void Reset(){Cpu=chosen=false;warmup=pressure=samples=0;average=trial=0;}
    internal void Record(double milliseconds)
    {
        if(chosen || !(milliseconds>=0 && milliseconds<3000))return;
        if(++warmup<=4)return;
        if(Cpu)
        {
            trial+=milliseconds;
            if(++samples==8)
            {
                Cpu=trial/8<average*.87;
                chosen=true;
            }
        }
        else
        {
            average=average<=0?milliseconds:average*.84+milliseconds*.16;
            pressure=average>deadline*.84?pressure+1:0;
            if(pressure>=14){Cpu=true;warmup=0;}
        }
    }
}
