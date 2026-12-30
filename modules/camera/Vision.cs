using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;

enum Pose { None, Palm, Victory, Fist, Cover, Shush, Horns }

// A small, immutable RGB copy. Never keep a pointer to a DirectShow sample on
// the inference thread. Resample before applying any virtual background.
sealed partial class VisionImage
{
    internal readonly int Width,Height;
    readonly byte[] rgb;
    readonly BackgroundMotion.Reference backgroundReference;
    internal VisionImage(Bitmap image):this(image,true){}
    internal unsafe VisionImage(Bitmap image,bool track)
    {
        int w=image.Width,h=image.Height;
        double scale=Math.Min(1,448.0/Math.Max(w,h));
        Width=Math.Max(1,(int)Math.Round(w*scale)); Height=Math.Max(1,(int)Math.Round(h*scale));
        rgb=new byte[Width*Height*3];
        var bits=image.LockBits(new Rectangle(0,0,w,h),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try
        {
            if (bits.Scan0==IntPtr.Zero || bits.Stride<w*4 || w>8192 || h>8192 ||
                (long)h*bits.Stride>Int32.MaxValue)
                throw new InvalidOperationException("Неверная геометрия кадра.");
            int taps=track?BackgroundGuide.Footprint(w,h,Width,Height):1;
            if(track)backgroundReference=new BackgroundMotion.Reference(bits);
            int* columns=stackalloc int[Width];
            for(int x=0;x<Width;x++)columns[x]=((2*x+1)*w)/(2*Width)*4;
            int i=0;
            for (int y=0;y<Height;y++)
            {
                byte* row=(byte*)bits.Scan0+(((2*y+1)*h)/(2*Height))*bits.Stride;
                for (int x=0;x<Width;x++)
                {
                    byte* p=row+columns[x];
                    if(taps==1){rgb[i++]=p[2];rgb[i++]=p[1];rgb[i++]=p[0];}
                    else
                    {
                        int c=BackgroundGuide.Average((uint*)p,bits.Stride/4,taps);
                        rgb[i++]=(byte)(c>>16);rgb[i++]=(byte)(c>>8);rgb[i++]=(byte)c;
                    }
                }
            }
        }
        finally { image.UnlockBits(bits); }
    }
    void Sample(float[] dst,int pixel,int step,double x,double y,bool person)
    {
        int i=person ? pixel : pixel*3;
        if (!(x>=0 && x<Width && y>=0 && y<Height))
        {
            dst[i]=dst[i+step]=dst[i+step*2]=0f;
            return;
        }
        int src=((int)y*Width+(int)x)*3;
        float gain=person?2f/255:1f/255, bias=person?-1f:0;
        dst[i]=rgb[src]*gain+bias;
        dst[i+step]=rgb[src+1]*gain+bias;
        dst[i+2*step]=rgb[src+2]*gain+bias;
    }
    public void Input(float[] data,bool person)
    {
        if (data.Length!=192*192*3) throw new ArgumentException();
        if(person) { BackgroundGuide.Input(rgb,Width,Height,data); return; }
        int max=Math.Max(Width,Height);
        double dx=max/192.0,dy=max/192.0;
        double ox=(Width-max)*.5,oy=(Height-max)*.5;
        int n=0;
        for(int y=0;y<192;y++)
            for(int x=0;x<192;x++)
                Sample(data,n++,1,(x+.5)*dx+ox,(y+.5)*dy+oy,false);
    }
    internal PersonMask Segment(float[] scores,long time,PersonMask previous,
        MatteContext context=null,WinModel model=null,float[] primary=null)
    {
        var result=new PersonMask(scores,time,previous){Reference=backgroundReference};
        // Consume the first output before a second evaluation reuses it.
        // Publish only the final mask, never alternating two predictions.
        if(context!=null)
            context.Repair(result,model.Evaluate(context.Input(primary))[0],primary);
        BackgroundGuide.Refine(result,rgb,Width,Height);
        return result;
    }
    // MediaPipe palm detector, 192px input with letterboxing. Prefer a raised
    // hand and a continuous track when several anchors (or hands) compete.
    public bool CropHand(float[][] outputs,float[] input,out float position)
    {
        HandDetection detected;
        bool found=CropHand(outputs,input,new HandDetection(),out detected);
        position=detected.X;
        return found;
    }
    internal bool CropHand(float[][] outputs,float[] input,HandDetection previous,out HandDetection detected,
        bool recoverProfile=false)
    {
        detected=new HandDetection();
        if(outputs==null || outputs.Length<2 || outputs[0]==null || outputs[1]==null || input==null ||
           outputs[0].Length!=2016*18 || outputs[1].Length!=2016 || input.Length!=224*224*3)
            throw new InvalidDataException("Проверьте модель ладони.");
        float[] boxes=outputs[0],scores=outputs[1];
        double side=Math.Max(Width,Height),scale=side/192,rank=-1;
        double cx=0,cy=0,dx=0,dy=0,size=0;
        for(int i=0;i<scores.Length;i++)
        {
            if(!(scores[i]>(recoverProfile?.3f:.7f)) || Single.IsInfinity(scores[i]))continue;
            int cell=i<1152?i/2:(i-1152)/6;
            int grid=i<1152?24:12;
            double ax=((cell%grid)+.5)*side/grid+(Width-side)/2;
            double ay=((cell/grid)+.5)*side/grid+(Height-side)/2;
            int start=i*18+4;
            double ux=boxes[start+4]-boxes[start],uy=boxes[start+5]-boxes[start+1];
            double len=Math.Sqrt(ux*ux+uy*uy);
            if(!(len>3 && len<190))continue;
            ux/=len;uy/=len;
            double left=1e6,right=-1e6,top=1e6,bottom=-1e6;
            for(int k=0;k<7;k++)
            {
                double x=boxes[start+k*2]*scale,y=boxes[start+k*2+1]*scale;
                double u=-uy*x+ux*y,v=-ux*x-uy*y;
                left=Math.Min(left,u);right=Math.Max(right,u);
                top=Math.Min(top,v);bottom=Math.Max(bottom,v);
            }
            double span=Math.Max(right-left,bottom-top);
            if(!(span>=.022*side && span<side))continue;
            double u0=(left+right)*.5,v0=(top+bottom)*.5;
            double px=(ax-uy*u0-ux*v0)/Width,py=(ay+ux*u0-uy*v0)/Height;
            if(!(px>=0 && px<=1 && py>=0 && py<=1))continue;
            double jump=Math.Sqrt((px-previous.X)*(px-previous.X)+(py-previous.Y)*(py-previous.Y));
            bool tracked=previous.Confidence>0 && jump<.27 &&
                span/Width>previous.Span*.49 && span/Width<previous.Span*2.05;
            // Side-on fingers close to a face often obscure the palm. Such a
            // proposal always ranks below an ordinary or tracked detection.
            bool weak=scores[i]<(tracked?.76f:.94f);
            if(weak && !recoverProfile)continue;
            double confidence=1/(1+Math.Exp(-scores[i]));
            double score=confidence-.09*uy+(tracked?.25-.72*jump:0)+(weak?0:1);
            if(score<=rank)continue;
            rank=score;
            detected=new HandDetection{X=(float)px,Y=(float)py,Span=(float)(span/Width),
                Upright=(float)-uy,Confidence=(float)confidence,WeakProposal=weak};
            size=3*span;
            dx=ux;dy=uy;
            v0-=.4*(bottom-top);
            cx=ax-dy*u0-dx*v0;
            cy=ay+dx*u0-dy*v0;
        }
        if(rank<0)return false;
        detected.Projection=new HandProjection(cx,cy,dx,dy,size);
        int at=0;
        for(int j=0;j<224;j++)
        {
            double v=((j+.5)/224-.5)*size;
            for(int i=0;i<224;i++)
            {
                double u=((i+.5)/224-.5)*size;
                Sample(input,at++,1,cx-dy*u-dx*v,cy+dx*u-dy*v,false);
            }
        }
        return true;
    }
}

static class HandPose
{
    static double Distance(float[] v,int a,int b)
    {
        double x=v[a*3]-v[b*3], y=v[a*3+1]-v[b*3+1];
        return Math.Sqrt(x*x+y*y);
    }
    static bool Extended(float[] v,int knuckle)
    {
        int joint=knuckle+1,tip=knuckle+3;
        double a=Distance(v,knuckle,joint),b=Distance(v,joint,tip),c=Distance(v,knuckle,tip);
        return a>1 && b>1 && c>.89*(a+b) && Distance(v,0,tip)>1.11*Distance(v,0,joint);
    }
    static bool Valid(float[] points,float confidence)
    {
        if (!(confidence>=.78f && confidence<=1.001f) || points==null || points.Length!=63)return false;
        for(int i=0;i<points.Length;i++)if(!(Math.Abs(points[i])<1024))return false;
        return true;
    }
    static bool Curled(float[] p,int k,double palm)
    {
        double tip=Distance(p,k+3,0);
        return tip<1.27*palm && tip<1.055*Distance(p,k+1,0) && !Extended(p,k);
    }
    internal static bool IndexCandidate(float[] p,float confidence)
    {
        if(!Valid(p,confidence))return false;
        double palm=Distance(p,0,9),span=Distance(p,5,17);
        // A hand near the lips is often seen edge-on. Its index alone
        // cannot trigger an action without the separate lip test.
        double reach=Distance(p,8,0);
        if(!(palm>=14 && palm<=175 && span>.12*palm && span<1.6*palm &&
             Extended(p,5) && reach>1.4*palm && Distance(p,8,5)>.54*palm))return false;
        // In profile the other fingers lie sideways across the palm. They
        // can still be far from the wrist while curled at the middle joint.
        for(int k=9;k<=17;k+=4)
        {
            double tip=Distance(p,k+3,0);
            if(Extended(p,k) || !(tip<.82*reach && tip<1.09*Distance(p,k+1,0)))return false;
        }
        return true;
    }
    internal static Pose Assess(float[] points,float certainty,ref HandDetection observation,out bool index)
    {
        observation.Confidence=.45f*observation.Confidence+.55f*certainty;
        observation.UncertainRelease=!(certainty>=.78f && certainty<=1.001f);
        Pose pose=Classify(points,certainty);
        // A weak preliminary crop is admitted only after strong landmark
        // evidence, never for a palm, fist or V.
        if(observation.WeakProposal && certainty<.91f)
        {
            index=false;
            return Pose.None;
        }
        index=pose==Pose.None && IndexCandidate(points,certainty);
        return observation.WeakProposal && pose!=Pose.Horns?Pose.None:pose;
    }
    internal static Pose Classify(float[] points,float confidence)
    {
        if(!Valid(points,confidence))return Pose.None;
        double palm=Distance(points,0,9);
        double span=Distance(points,5,17);
        if (!(palm>=14 && palm<=175 && span>.26*palm && span<1.6*palm))return Pose.None;
        bool index=Extended(points,5), middle=Extended(points,9), ring=Extended(points,13), little=Extended(points,17);
        // A raised, open palm has a thumb on the outside. A V tucks
        // that thumb over the curled fingers. A fist tucks all five.
        double thumb=Distance(points,4,17);
        if(index && middle && ring && little && Distance(points,8,20)>.68*span &&
           Distance(points,4,8)>.58*palm && thumb>.9*palm &&
           Distance(points,4,12)>.96*palm)return Pose.Palm;
        double reach=Math.Min(Distance(points,8,0),Distance(points,12,0));
        if(index && middle && !ring && !little && Distance(points,8,12)>.32*palm &&
           thumb<.98*palm && Distance(points,16,0)<.80*reach && Distance(points,20,0)<.72*reach)
            return Pose.Victory;
        if(index && little && !middle && !ring && Distance(points,8,20)>span &&
           Distance(points,8,0)>1.45*palm && Distance(points,20,0)>1.27*palm &&
           Distance(points,8,5)>.54*palm && Distance(points,20,17)>.42*palm &&
           Curled(points,9,palm) && Curled(points,13,palm))return Pose.Horns;
        double unit=Math.Max(palm,.99*span);
        if(!index && !middle && !ring && !little &&
           Distance(points,4,8)<.53*unit && Distance(points,4,12)<.61*unit &&
           Distance(points,8,0)<1.50*unit && Distance(points,12,0)<1.37*unit &&
           Distance(points,16,0)<1.29*unit && Distance(points,20,0)<1.19*unit)return Pose.Fist;
        return Pose.None;
    }
}

// Interpret a held pose once, then require a real release before repeating.
// Missing video, slow inference and switches to black output are not releases.
sealed class GestureLatch
{
    Pose candidate,held;
    long last,began,moved,cooldown,absent=-1,releaseBegan,lastRelease;
    int evidence,missing,releases;
    float anchor,anchorY,prevX,prevY,prevSpan;
    internal GestureDelays Delays;
    public Pose Current {get;private set;}
    public double Progress {get;private set;}
    public bool Held {get{return held!=Pose.None && held==candidate;}}

    internal void CancelCandidate(bool switchingPrivacy=false)
    {
        if(switchingPrivacy && candidate==Pose.Palm)held=Pose.Palm;
        Current=candidate=Pose.None;
        Progress=0;
        evidence=missing=0;
        absent=-1;
    }
    public void Reset() {CancelCandidate();held=Pose.None;cooldown=last=0;releases=0;}
    public Pose Observe(Pose pose,float x,long now)
    {
        return Observe(pose,new HandDetection{X=x,Y=.5f,Span=.14f,Upright=1,Confidence=1},
                       pose!=Pose.None,HandActions.All,now);
    }
    internal static bool Raised(Pose pose,float upright)
    {
        return pose==Pose.Fist || pose==Pose.Shush || upright>(pose==Pose.Victory?.04f:.25f);
    }
    void Release(Pose pose,HandDetection hand,bool detected,long now)
    {
        if(held==Pose.None || hand.UncertainRelease || (detected &&
           (!(hand.Confidence>=.78f) || pose==held && Raised(pose,hand.Upright))))
        {
            releases=0;
            return;
        }
        if(releases==0 || now<lastRelease || now-lastRelease>390)
        {
            releases=0;
            releaseBegan=now;
        }
        lastRelease=now;
        releases++;
        if(held==Pose.Shush ? (releases>=4 && now-releaseBegan>=390) :
                               (releases>=3 && now-releaseBegan>=255))
        {
            held=Pose.None;
            releases=0;
        }
    }
    internal Pose Observe(Pose pose,HandDetection hand,bool detected,HandActions enabled,long now)
    {
        if(now<last)CancelCandidate();
        Release(pose,hand,detected,now);
        if(!detected || !(Raised(pose,hand.Upright) && hand.Confidence>.68f && hand.X>=0 && hand.X<=1 &&
                          hand.Y>=0 && hand.Y<=1 && hand.Span>0))
        {
            if(absent<0)absent=now;
            missing++;
            if(now-absent>=255 && missing>=3)CancelCandidate();
            return Pose.None;
        }
        absent=-1;missing=0;
        if((pose==Pose.Palm && (enabled&HandActions.Palm)==0) ||
           (pose==Pose.Victory && (enabled&HandActions.Victory)==0) ||
           (pose==Pose.Horns && (enabled&HandActions.Horns)==0) ||
           (pose==Pose.Shush && (enabled&HandActions.Shush)==0) ||
           (pose==Pose.Fist && (enabled&HandActions.Fist)==0) ||
           pose==Pose.None || now<cooldown)
        {
            if(now-last>290)CancelCandidate();
            return Pose.None;
        }
        float x=hand.X,y=hand.Y;
        bool jump=Math.Abs(prevX-x)>.345 || Math.Abs(prevY-y)>.28 ||
                  hand.Span>prevSpan*1.95 || hand.Span<prevSpan*.51;
        if(pose!=candidate || now-last>390 || jump)
        {
            CancelCandidate();
            candidate=pose;
            anchor=x;
            anchorY=y;
            began=moved=now;
        }
        prevX=x;prevY=y;prevSpan=hand.Span;
        last=now;
        Current=pose;
        if(held==pose){Progress=1;return Pose.None;}
        if(hand.Confidence>=.77f)evidence=Math.Min(evidence+1,60);
        if(Math.Abs(x-anchor)>.05 || Math.Abs(y-anchorY)>.09)
        {
            moved=now;
            anchor=x;anchorY=y;
        }
        int hold=Delays.Milliseconds(pose);
        int stable=Math.Max(200,hold-Math.Min(125,hold/5));
        Progress=Math.Max(0,Math.Min(1,Math.Min((now-began)/(double)hold,(now-moved)/(double)stable)));
        int required=hold<400?3:hold<600?4:5;
        if(Progress<1 || evidence<required || hand.Confidence<(pose==Pose.Fist?.88f:.77f))return Pose.None;
        held=pose;
        cooldown=now+330;
        return pose;
    }
}

sealed class PersonMask
{
    internal readonly byte[] Alpha;
    internal BackgroundMotion.Reference Reference;
    internal byte[] Recovered;
    internal byte[] HighRes;
    internal int HighSize;
    internal int Side { get{return HighRes!=null && HighSize>=192 && HighSize<=1024 &&
        HighRes.Length==HighSize*HighSize ? HighSize:192;} }
    internal byte[] Matte { get{return Side==192?Alpha:HighRes;} }
    public readonly long Time;
    internal PersonMask(long time):this(time,new byte[192*192],null,0){}
    internal PersonMask(long time,byte[] alpha,byte[] high,int side)
    {
        Time=time;Alpha=alpha;HighRes=high;HighSize=side;
    }
    public PersonMask(float[] scores,long time,PersonMask previous):this(time)
    {
        if(scores.Length!=Alpha.Length*2) throw new InvalidDataException("Проверьте модель фона.");
        for(int i=0;i<Alpha.Length;i++)
        {
            // Foreground probability from the two-way softmax. Short temporal
            // smoothing for stationary edges, fast changes for a moving subject.
            float p=scores[i+Alpha.Length];
            if(!(p>=0 && p<=1.001f)) continue;
            float a=Math.Max(0,Math.Min(1,(p-.16f)/.68f));
            a=255*a*a*(3-2*a);
            if(previous!=null && time>=previous.Time && time-previous.Time<220)
            {
                float last=previous.Alpha[i];
                // Stop blending immediately on large transitions. Retaining
                // even 12% of the old subject leaves a visible moving trail.
                float difference=Math.Abs(a-last);
                if(difference<96)a+=(last-a)*(difference<28?.57f:.22f*(96-difference)/68);
            }
            Alpha[i]=(byte)(a<2?0:a>253?255:a+.5f);
        }
    }
}

// Bounded, independent inference worker. No frame waits for the GPU or AI on
// the camera callback or the UI thread, and stale masks are never retained.
sealed class VisionWorker : IDisposable
{
    readonly AutoResetEvent ready=new AutoResetEvent(false);
    readonly string folder;
    readonly bool background,hands,gpu;
    readonly System.Diagnostics.Stopwatch clock;
    readonly Action<string> onMessage;
    readonly Thread worker;
    readonly GestureStream gestures;
    WinModel person,palm,hand;
    MouthLocator mouth;
    volatile bool stopping;
    int busy;
    long next,timestamp;
    double matteBudget;
    VisionImage input;
    volatile PersonMask mask;
    public VisionWorker(string path,bool backdrop,bool directX,Action<string> message,
                        GestureStream stream=null,System.Diagnostics.Stopwatch timer=null)
    {
        folder=path; background=backdrop; hands=stream!=null; gpu=directX;
        gestures=stream;clock=timer;onMessage=message;
        worker=new Thread(Run){IsBackground=true,Name=hands?"sTools Camera hands":"sTools Camera ML"};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }
    public void Submit(Bitmap frame,long now,bool fullQuality=false,double frameMs=0)
    {
        if (stopping || now<next || Interlocked.CompareExchange(ref busy,1,0)!=0) return;
        try
        {
            input=new VisionImage(frame,background);
            timestamp=now;
            matteBudget=background && fullQuality?frameMs:0;
            next=now+(background?(fullQuality?0:30):56);
            ready.Set();
        }
        catch { Interlocked.Exchange(ref busy,0); throw; }
    }
    public PersonMask Mask(long now)
    {
        var current=mask;
        return current!=null && now-current.Time<500?current:null;
    }
    void Unload()
    {
        if (person!=null) person.Dispose();
        if (palm!=null) palm.Dispose();
        if (hand!=null) hand.Dispose();
        if (mouth!=null) {mouth.Dispose();mouth=null;}
        person=palm=hand=null;
    }
    void Load(bool hardware)
    {
        if (background) person=new WinModel(folder,VisionModel.Person,hardware);
        if (hands)
        {
            palm=new WinModel(folder,VisionModel.Palm,hardware);
            hand=new WinModel(folder,VisionModel.Hand,hardware);
        }
    }
    void Run()
    {
        bool hardware=gpu;
        try
        {
            var square=new float[192*192*3];
            var budget=new MatteBudget();
            var elapsed=new System.Diagnostics.Stopwatch();
            MatteContext context=null;
            var crop=hands?new float[224*224*3]:null;
            var prior=new HandDetection();
            long priorTime=-1000;
            while (!stopping)
            {
                try
                {
                    Load(hardware);
                    while (ready.WaitOne() && !stopping)
                    {
                        try
                        {
                            var photo=input;
                            if (background)
                            {
                                elapsed.Restart();
                                photo.Input(square,true);
                                var scores=person.Evaluate(square)[0];
                                bool extra=budget.Begin(matteBudget,elapsed.Elapsed.TotalMilliseconds);
                                if(extra && context==null)context=new MatteContext();
                                mask=photo.Segment(scores,timestamp,mask,extra?context:null,person,square);
                                if(extra)budget.Complete(matteBudget,elapsed.Elapsed.TotalMilliseconds);
                            }
                            if(hands)
                            {
                                bool shush=gestures.Tracks(HandActions.Shush);
                                if(!shush && !gestures.Tracks(HandActions.Fist) && mouth!=null){mouth.Dispose();mouth=null;}
                                if(timestamp-priorTime>280)prior=new HandDetection();
                                photo.Input(square,false);
                                HandDetection observed;
                                Pose pose=Pose.None;
                                bool recover=shush || gestures.Tracks(HandActions.Horns);
                                bool found=photo.CropHand(palm.Evaluate(square),crop,prior,out observed,recover);
                                if(found)
                                {
                                    var result=hand.Evaluate(crop);
                                    float certainty=result[1][0];
                                    bool index;
                                    pose=HandPose.Assess(result[0],certainty,ref observed,out index);
                                    if(shush && index)
                                    {
                                        if(mouth==null)mouth=new MouthLocator(folder,hardware,onMessage);
                                        bool? match=mouth.Check(photo,observed.Projection,result[0],timestamp);
                                        observed.UncertainRelease=!match.HasValue;
                                        if(match==true)pose=Pose.Shush;
                                    }
                                    if(pose==Pose.Fist)
                                    {
                                        bool active=gestures.Tracks(HandActions.Fist) && certainty>=.87f &&
                                            !observed.WeakProposal && RecordingIndicator.Running();
                                        if(active && mouth==null)mouth=new MouthLocator(folder,hardware,onMessage);
                                        if(!active || !mouth.FistAway(photo,observed.Projection,result[0],timestamp))
                                        {
                                            pose=Pose.None;
                                            observed.Suppressed=true;
                                        }
                                    }
                                    if(observed.WeakProposal && pose==Pose.None && !(shush && index) && !observed.Suppressed)
                                    {
                                        found=false;
                                        observed=new HandDetection();
                                    }
                                    if(found && certainty>=.78f){prior=observed;priorTime=timestamp;}
                                }
                                if(!stopping)gestures.Observe(pose,observed,found,timestamp,clock.ElapsedMilliseconds);
                            }
                        }
                        finally { input=null; Interlocked.Exchange(ref busy,0); }
                    }
                }
                catch (Exception ex)
                {
                    if (stopping) return;
                    if (!hardware) throw;
                    hardware=false;
                    onMessage("Модель переключена на CPU. "+ex.GetBaseException().Message);
                }
                finally { Unload(); }
            }
        }
        catch(Exception e)
        {
            if (!stopping) onMessage((hands?"Жесты рук приостановлены. ":"")+"Windows ML недоступен. "+e.GetBaseException().Message);
            stopping=true;
        }
        finally { input=null; }
    }
    public void Dispose()
    {
        stopping=true;
        ready.Set();
        if (worker.Join(350)) ready.Dispose();
    }
}
