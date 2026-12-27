using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;

enum Pose { None, Palm, Victory, Fist, Wave }

// A small, immutable RGB copy. Never keep a pointer to a DirectShow sample on
// the inference thread. Resample before applying any virtual background.
sealed class VisionImage
{
    internal readonly int Width,Height;
    readonly byte[] rgb;
    internal unsafe VisionImage(Bitmap image)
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
            int i=0;
            for (int y=0;y<Height;y++)
            {
                byte* row=(byte*)bits.Scan0+(((2*y+1)*h)/(2*Height))*bits.Stride;
                for (int x=0;x<Width;x++)
                {
                    byte* p=row+(((2*x+1)*w)/(2*Width))*4;
                    rgb[i++]=p[2];rgb[i++]=p[1];rgb[i++]=p[0];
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
        int max=Math.Max(Width,Height);
        double dx=(person?Width:max)/192.0,dy=(person?Height:max)/192.0;
        double ox=person?0:(Width-max)*.5,oy=person?0:(Height-max)*.5;
        int n=0;
        for(int y=0;y<192;y++)
            for(int x=0;x<192;x++)
                Sample(data,n++,person?192*192:1,(x+.5)*dx+ox,(y+.5)*dy+oy,person);
    }
    // MediaPipe palm detector. Each anchor predicts seven palm keypoints. The
    // best one determines a centred crop rotated wrist-down for the hand model.
    public bool CropHand(float[][] outputs,float[] input,out float position)
    {
        position=0;
        float[] boxes=outputs[0],scores=outputs[1];
        if (scores.Length!=2016 || boxes.Length!=2016*18 || input.Length!=224*224*3)
            throw new InvalidDataException("Проверьте модель ладони.");
        int best=0;
        for(int i=1;i<scores.Length;i++) if (scores[i]>scores[best]) best=i;
        if (!(scores[best]>1.39f)) return false; // logit, confidence > 80%
        int cell=best<1152?best/2:(best-1152)/6;
        int grid=best<1152?24:12;
        double side=Math.Max(Width,Height), scale=side/192;
        double ax=((cell%grid)+.5)*side/grid+(Width-side)/2;
        double ay=((cell/grid)+.5)*side/grid+(Height-side)/2;
        int start=best*18+4;
        double dx=boxes[start+4]-boxes[start],dy=boxes[start+5]-boxes[start+1];
        double len=Math.Sqrt(dx*dx+dy*dy);
        if (!(len>3)) return false;
        dx/=len;dy/=len;
        double left=1e6,right=-1e6,top=1e6,bottom=-1e6;
        for(int k=0;k<7;k++)
        {
            double x=boxes[start+k*2]*scale,y=boxes[start+k*2+1]*scale;
            double u=-dy*x+dx*y,v=-dx*x-dy*y;
            left=Math.Min(left,u);right=Math.Max(right,u);
            top=Math.Min(top,v);bottom=Math.Max(bottom,v);
        }
        double size=3*Math.Max(right-left,bottom-top);
        if (!(size>=.06*side && size<=3*side)) return false;
        double cx=(left+right)*.5,cy=(top+bottom)*.5-.4*(bottom-top);
        position=(float)Math.Max(0,Math.Min(1,(ax-dy*cx-dx*cy)/Width));
        int at=0;
        for(int j=0;j<224;j++)
        {
            double v=cy+((j+.5)/224-.5)*size;
            for(int i=0;i<224;i++)
            {
                double u=cx+((i+.5)/224-.5)*size;
                Sample(input,at++,1,ax-dy*u-dx*v,ay+dx*u-dy*v,false);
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
    internal static Pose Classify(float[] points,float confidence)
    {
        if (!(confidence>=.78f) || points==null || points.Length!=63) return Pose.None;
        for(int i=0;i<points.Length;i++) if (!(Math.Abs(points[i])<1024)) return Pose.None;
        double palm=Distance(points,0,9);
        if (palm<10) return Pose.None;
        bool index=Extended(points,5), middle=Extended(points,9), ring=Extended(points,13), little=Extended(points,17);
        if (index && middle && ring && little) return Pose.Palm;
        if (index && middle && !ring && !little && Distance(points,8,12)>.28*palm) return Pose.Victory;
        if (!index && !middle && !ring && !little && Distance(points,4,5)<.68*palm && Distance(points,4,0)<1.38*palm &&
            Distance(points,8,0)<1.32*palm && Distance(points,12,0)<1.26*palm &&
            Distance(points,16,0)<1.24*palm && Distance(points,20,0)<1.19*palm) return Pose.Fist;
        return Pose.None;
    }
}

// A fixed pose must remain stable. A moving hand can trigger a photograph but
// never triggers the palm shortcut on the way across the frame.
sealed class GestureLatch
{
    Pose candidate=Pose.None;
    long last, began, moved, firstTurn, cooldown;
    int direction, turns;
    float anchor,extreme;
    bool fired,seen;
    public void Reset() { seen=false; turns=direction=0; fired=false; candidate=Pose.None; }
    public Pose Observe(Pose pose,float x,long now)
    {
        if (now<cooldown) return Pose.None;
        if (pose==Pose.None)
        {
            if (now-last>350) Reset();
            return Pose.None;
        }
        if (!seen || pose!=candidate || now-last>420 || now<last)
        {
            Reset();
            candidate=pose; anchor=extreme=x;
            began=moved=last=now;
            seen=true;
            return Pose.None;
        }
        last=now;
        if (fired) return Pose.None;
        if (pose==Pose.Palm)
        {
            if (now-firstTurn>1800 && direction!=0)
            {
                anchor=extreme=x;direction=turns=0;
            }
            if (direction==0 && Math.Abs(x-extreme)>.10)
            {
                direction=x>extreme?1:-1; firstTurn=now; extreme=x;
            }
            if (direction!=0)
            {
                if ((x-extreme)*direction>0) extreme=x;
                else if ((x-extreme)*direction<-.10)
                {
                    direction=-direction;
                    extreme=x;
                    if (++turns>=2 && now-firstTurn>=190)
                    {
                        fired=true; cooldown=now+1700;
                        return Pose.Wave;
                    }
                }
            }
        }
        if (Math.Abs(x-anchor)>.047)
        {
            anchor=x;
            moved=now;
        }
        int hold=pose==Pose.Palm ? 950 : pose==Pose.Victory ? 900 : 650;
        if (now-began<hold || now-moved<hold-150) return Pose.None;
        fired=true;
        return pose;
    }
}

sealed class PersonMask
{
    internal readonly byte[] Alpha=new byte[192*192];
    internal byte[] HighRes;
    internal int HighSize;
    internal int Side { get{return HighRes!=null && HighSize>=192 && HighSize<=1024 &&
        HighRes.Length==HighSize*HighSize ? HighSize:192;} }
    internal byte[] Matte { get{return Side==192?Alpha:HighRes;} }
    public readonly long Time;
    internal PersonMask(long time){Time=time;}
    public PersonMask(float[] scores,long time,PersonMask previous)
    {
        if(scores.Length!=Alpha.Length*2) throw new InvalidDataException("Проверьте модель фона.");
        Time=time;
        for(int i=0;i<Alpha.Length;i++)
        {
            // Foreground probability from the two-way softmax. Short temporal
            // smoothing for stationary edges, fast changes for a moving subject.
            float p=scores[i+Alpha.Length];
            if(!(p>=0 && p<=1.001f)) continue;
            float a=Math.Max(0,Math.Min(1,(p-.16f)/.68f));
            a=255*a*a*(3-2*a);
            if(previous!=null && time-previous.Time<220)
            {
                float last=previous.Alpha[i];
                a+=(last-a)*(Math.Abs(a-last)<60?.46f:.12f);
            }
            Alpha[i]=(byte)(a+.5f);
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
    readonly Action<Pose> onPose;
    readonly Action<string> onMessage;
    readonly Thread worker;
    readonly GestureLatch gestures=new GestureLatch();
    WinModel person,palm,hand;
    volatile bool stopping;
    int busy;
    long next, nextHand, timestamp;
    VisionImage input;
    volatile PersonMask mask;
    public VisionWorker(string path,bool backdrop,bool gesture,bool directX,Action<Pose> action,Action<string> message)
    {
        folder=path; background=backdrop; hands=gesture; gpu=directX;
        onPose=action; onMessage=message;
        worker=new Thread(Run){IsBackground=true,Name="sTools Camera ML"};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }
    public void Submit(Bitmap frame,long now,bool fullQuality=false)
    {
        if (stopping || now<next || Interlocked.CompareExchange(ref busy,1,0)!=0) return;
        try
        {
            input=new VisionImage(frame);
            timestamp=now;
            next=now+(background?(fullQuality?0:43):68);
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
            var crop=new float[224*224*3];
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
                                photo.Input(square,true);
                                mask=new PersonMask(person.Evaluate(square)[0],timestamp,mask);
                            }
                            if (hands && timestamp>=nextHand)
                            {
                                nextHand=timestamp+66;
                                photo.Input(square,false);
                                float position;
                                Pose pose=Pose.None;
                                if (photo.CropHand(palm.Evaluate(square),crop,out position))
                                {
                                    var result=hand.Evaluate(crop);
                                    pose=HandPose.Classify(result[0],result[1][0]);
                                }
                                var action=gestures.Observe(pose,position,timestamp);
                                if (action!=Pose.None && !stopping) onPose(action);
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
            if (!stopping) onMessage("Windows ML недоступен. "+e.GetBaseException().Message);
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
