using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Threading;

static class PortraitTests
{
    static int checks;
    static void Check(bool value,string label)
    {
        if(!value)throw new InvalidOperationException("Portrait: "+label);
        checks++;
    }
    static void Near(double a,double b,string label){Check(Math.Abs(a-b)<.002,label);}
    static float[][] Output(VisionModel spec)
    {
        float[][] data=new float[spec.Lengths.Length][];
        for(int i=0;i<data.Length;i++)data[i]=new float[spec.Lengths[i]];
        return data;
    }
    static float[][] Detection(float x,float y,float width,float height)
    {
        float[][] data=Output(PortraitEngine.FaceModel);
        int ix=(int)(x/8),iy=(int)(y/8),n=iy*80+ix;
        data[0][n]=.94f;data[3][n]=.97f;
        data[6][4*n]=x/8-ix;data[6][4*n+1]=y/8-iy;
        data[6][4*n+2]=(float)Math.Log(width/8);
        data[6][4*n+3]=(float)Math.Log(height/8);
        float[] dx={-.2f,.2f,0f,-.15f,.15f},dy={-.2f,-.2f,0f,.19f,.19f};
        for(int i=0;i<5;i++)
        {
            data[9][n*10+2*i]=(x+width*dx[i])/8-ix;
            data[9][n*10+2*i+1]=(y+height*dy[i])/8-iy;
        }
        return data;
    }
    static void InputsAndBoxes()
    {
        var input=new PortraitImage();
        using(var frame=new Bitmap(320,180))
        {
            using(var g=Graphics.FromImage(frame))g.Clear(Color.FromArgb(255,6,78,234));
            input.Capture(frame,640);
            using(var g=Graphics.FromImage(frame))g.Clear(Color.Red);
        }
        Check(input.Width==640 && input.Height==360,"camera aspect ratio");
        var face=new float[640*640*3];
        input.FaceInput(face);
        Check(face[0]==0 && face[640*639]==0,"letterboxing");
        int centre=640*320+320,area=640*640;
        Check(face[centre]==234 && face[centre+area]==78 && face[centre+2*area]==6,"BGR, immutable source");
        Check(input.MatteSize()==new Size(512,288),"MODNet rectangular input");
        var color=new float[3*16*16];
        input.ColorInput(color,16,16,true);
        Near(color[0],6*2.0/255-1,"MODNet red");
        Near(color[2*256],234*2.0/255-1,"MODNet blue");
        input.ColorInput(color,16,16,false);
        Near(color[0],6.0/255,"MiDaS normalises only once");
        using(var cutout=new Bitmap(1,1,PixelFormat.Format32bppArgb))
        {
            cutout.SetPixel(0,0,Color.FromArgb(0,15,250,169));
            input.Capture(cutout,640);
            input.FaceInput(face);
            Check(face[centre]==0 && face[centre+area]==0 && face[centre+2*area]==0,"hidden RGB is ignored");
        }
        var src=Detection(480,284,100,120);
        var box=PortraitInference.Face(src,640,360,RectangleF.Empty);
        PointF[] points;
        PortraitInference.Detect(src,640,360,RectangleF.Empty,null,out points);
        Check(points.Length==5 && points[0].X<points[1].X && points[0].Y<points[2].Y,"five aligned landmarks");
        Near(points[2].X,.75,"nose horizontal");
        Near(points[2].Y,.4,"nose vertical padding");
        PointF[] smoothed;
        PortraitInference.Detect(Detection(482,284,100,120),640,360,box,points,out smoothed);
        Check(smoothed[2].X>points[2].X && smoothed[2].X<482f/640,"landmark jitter suppression");
        var partial=Detection(480,284,100,120);
        partial[9][10*(35*80+60)]=Single.NaN;
        Check(!PortraitInference.Detect(partial,640,360,box,points,out smoothed).IsEmpty &&
            smoothed.Length==0,"invalid landmarks do not invalidate face detection");
        Near(box.X+box.Width*.5,.75,"remove horizontal padding");
        Near(box.Y+box.Height*.5,.4,"remove vertical padding");
        Near(box.Height,120.0/360,"height");
        Check(PortraitInference.Face(Detection(150,75,35,35),640,360,box).IsEmpty,"reject padding");
        Check(PortraitInference.Face(Output(PortraitEngine.FaceModel),640,360,box).IsEmpty,"missing face");
        int cell=35*80+60;
        src[6][4*cell]=Single.NaN;
        Check(PortraitInference.Face(src,640,360,box).IsEmpty,"reject NaN");
        src=Detection(480,284,100,120);
        var near=Detection(175,284,103,120);
        for(int j=0;j<src.Length;j++)for(int i=0;i<src[j].Length;i++)src[j][i]+=near[j][i];
        Check(PortraitInference.Face(src,640,360,box).X>.5,"track same subject");
        var track=new PortraitFocus();
        var crop=track.Step(box,0);
        Check(crop.Width>.98f && crop.Width<1,"smooth first frame");
        for(int i=1;i<=100;i++)crop=track.Step(box,i*16);
        Check(crop.X>0 && crop.Y>=0 && crop.Right<=1.00001f && crop.Bottom<=1.00001f,"crop stays in camera frame");
        Near(crop.Width,crop.Height,"preserve image proportions");
        var output=PortraitFocus.Project(box,crop);
        var projected=PortraitInference.Project(points,crop);
        Check(projected.Length==5 && output.Contains(projected[2]),"landmarks follow crop");
        Check(PortraitInference.Project(points,new RectangleF(0,0,.2f,.2f)).Length==0,"off-screen landmarks hidden");
        Check(output.Width>box.Width && output.X>=0 && output.Right<=1.00001f,"output coordinates");
        var hold=track.Step(RectangleF.Empty,1720);
        Check(Math.Abs(hold.Width-crop.Width)<.01,"brief missed detection");
        for(int i=108;i<321;i++)crop=track.Step(RectangleF.Empty,i*16);
        Check(crop==PortraitFocus.Full,"return when subject leaves");
        FramingZone();
    }
    static void FramingZone()
    {
        var face=new RectangleF(.43f,.32f,.14f,.22f);
        var track=new PortraitFocus();
        RectangleF crop=RectangleF.Empty;
        int now=0;
        for(int i=0;i<200;i++)crop=track.Step(face,now+=17,70,43,20);
        var still=crop;
        var shifted=face;
        shifted.Offset(.037f,.014f);
        for(int i=0;i<80;i++)crop=track.Step(i%2==0?face:shifted,now+=17,70,43,20);
        Near(crop.X,still.X,"inside zone horizontal hold");
        Near(crop.Y,still.Y,"inside zone vertical hold");
        for(int i=0;i<80;i++)crop=track.Step(shifted,now+=17,70,43,0);
        Check(crop.X>still.X+.03 && crop.Y>still.Y+.01,"zero zone follows small moves");
        shifted.Offset(.12f,.09f);
        for(int i=0;i<100;i++)crop=track.Step(shifted,now+=17,70,43,20);
        var projected=PortraitFocus.Project(shifted,crop);
        Check(PortraitFocus.Guide(20,43).Contains(projected.X+projected.Width/2,
            projected.Y+projected.Height/2),"return to inner zone after larger move");
        for(int i=0;i<170;i++)crop=track.Step(face,now+=17,70,65,20);
        Check(crop.Width<still.Width-.12 && crop.Right<=1 && crop.Bottom<=1,"close framing");
        var tight=PortraitFocus.Guide(40,65);
        Check(tight.Top>.325 && tight.Width>.39,"limit vertical room to keep head in frame");
        for(int i=0;i<170;i++)crop=track.Step(face,now+=17,70,25,20);
        Check(crop.Width>.98,"wide framing");
        for(int i=0;i<100;i++)
        {
            var corner=new RectangleF(i%2==0?.01f:.85f,i%3==0?.01f:.77f,.14f,.22f);
            crop=track.Step(corner,now+=33,100,999,-30);
            Check(crop.X>=0 && crop.Y>=0 && crop.Right<=1.00001 && crop.Bottom<=1.00001,
                "clamp invalid settings and corners");
        }
    }
    static void Masks()
    {
        var raw=new float[512*288];
        for(int i=0;i<raw.Length;i++)raw[i]=(i%512)/511f;
        var mask=PortraitInference.Matte(raw,512,288,100,null);
        Check(mask.HighSize==512 && mask.HighRes.Length==512*512 && mask.Alpha.Length==192*192,"both matte sizes");
        Check(mask.HighRes[0]==0 && mask.HighRes[511]==255,"matte endpoints");
        Check(mask.Alpha[96]>=126 && mask.Alpha[96]<=131,"soft edge");
        for(int i=0;i<raw.Length;i++)raw[i]=.56f;
        var smooth=PortraitInference.Matte(raw,512,288,170,mask);
        Check(smooth.HighRes[256]>128 && smooth.HighRes[256]<142,"temporal smoothing");
        Check(smooth.HighRes[0]>=142,"motion catches up");
        raw[77]=Single.NaN;bool rejected=false;
        try{PortraitInference.Matte(raw,512,288,250,null);}catch(InvalidDataException){rejected=true;}
        Check(rejected,"bad matte rejected");
        var scene=new float[256*256];
        for(int y=0;y<256;y++)for(int x=0;x<256;x++)scene[y*256+x]=x<65?20:x<92?80:100;
        var blur=PortraitInference.Defocus(scene,new RectangleF(.5f,.3f,.2f,.4f),null);
        Check(blur[0]==255 && blur[80]>0 && blur[80]<255 && blur[128]==0,"continuous relative depth");
        var flat=PortraitInference.Defocus(new float[256*256],RectangleF.Empty,null);
        Check(Array.TrueForAll(flat,delegate(byte b){return b==0;}),"flat image stays sharp");
        scene[2]=Single.PositiveInfinity;rejected=false;
        try{PortraitInference.Defocus(scene,RectangleF.Empty,null);}catch(InvalidDataException){rejected=true;}
        Check(rejected,"invalid depth rejected");
    }
    static void Rendering()
    {
        var envelope=new PortraitEngine.DepthEnvelope();
        Check(envelope.Strength(450,200,80)==80,"fresh depth follows slider");
        Check(envelope.Strength(600,200,80)==40,"gradual fade as map gets old");
        Check(envelope.Strength(680,200,80)==0,"never extend map after 480 ms");
        Check(envelope.Strength(710,704,80)==20 && envelope.Strength(710,704,80)==20,
            "recovery depends on time, not repaint count");
        Check(envelope.Strength(800,798,80)==80,"full depth after sustained fresh maps");
        Check(envelope.Strength(805,798,0)==0,"off always immediate");
        envelope.Reset();
        Check(envelope.Strength(0,0,100)==100,"no previous session's temporal state");
        Check(PortraitEffects.Sample(0x0000ff00,0x000000ff,0,0,127,99)==0,"transparent means zero RGB");
        uint alpha=PortraitEffects.Sample(0xffff0000,0x0000ff00,0xffff0000,0x000000ff,128,64);
        Check(alpha==0x80ff0000,"transparent pixels do not tint edges");
        var effects=new PortraitEffects();
        Bitmap frame=new Bitmap(175,103,PixelFormat.Format32bppArgb);
        try
        {
            for(int y=0;y<frame.Height;y++)for(int x=0;x<frame.Width;x++)
                frame.SetPixel(x,y,x>=95?Color.Blue:(x%2==0?Color.White:Color.Black));
            var map=new byte[256*256];
            for(int y=0;y<256;y++)for(int x=0;x<132;x++)map[y*256+x]=255;
            frame.SetPixel(20,25,Color.FromArgb(0,255,255,0));
            effects.Apply(ref frame,PortraitFocus.Full,map,0,0);
            Check(frame.GetPixel(23,50).R==0,"standalone depth at zero preserves the input");
            Bitmap halfway=(Bitmap)frame.Clone();
            int middle;
            try
            {
                effects.Apply(ref halfway,PortraitFocus.Full,map,0,50);
                middle=halfway.GetPixel(23,50).R;
            }
            finally{halfway.Dispose();}
            effects.Apply(ref frame,PortraitFocus.Full,map,0);
            Check(middle>0 && middle<frame.GetPixel(23,50).R,"standalone depth responds to the same slider");
            Check(frame.GetPixel(23,50).R>35 && frame.GetPixel(23,50).R<220,"distant texture is blurred");
            Check(frame.GetPixel(136,50).ToArgb()==Color.Blue.ToArgb(),"foreground untouched");
            Check(frame.GetPixel(20,25).ToArgb()==0,"depth preserves alpha and clears RGB");
            var old=frame;
            effects.Apply(ref frame,new RectangleF(.2f,.1f,.75f,.75f),map,1);
            Check(!Object.ReferenceEquals(old,frame) && frame.Width==175 && frame.Height==103,"crop retains format and resolution");
            Check(frame.GetPixel(150,50).B>245,"crop samples correct region");
            using(var g=Graphics.FromImage(frame))g.Clear(Color.FromArgb(120,12,230,74));
            effects.Apply(ref frame,new RectangleF(.15f,.12f,.8f,.8f),null,1);
            Check(frame.GetPixel(2,2).A==120,"semi-transparent output");
        }
        finally{frame.Dispose();}
    }

    sealed class Fake : PortraitEngine.IEvaluator
    {
        readonly Func<float[],float[][]> infer;
        readonly Action closed;
        internal Fake(Func<float[],float[][]> infer,Action closed){this.infer=infer;this.closed=closed;}
        public float[][] Evaluate(float[] values){return infer(values);}
        public void Dispose(){if(closed!=null)closed();}
    }
    static void Lifecycle()
    {
        var detail=new PortraitEngine.VideoDetail();
        const float cpuRatio=272f/512;
        Check(detail.Ratio(true,true)==1 && detail.Ratio(true,false)==cpuRatio,"quality RVM on GPU and CPU");
        Check(detail.Ratio(false,true)==.5f && detail.Ratio(false,false)==.5f,"frame budget keeps RVM compact");
        for(int i=0;i<4;i++){detail.Completed(1,80);detail.Completed(1,10);}
        Check(detail.Ratio(true,true)==1,"one slow frame does not change recurrent state");
        for(int i=0;i<5;i++)detail.Completed(1,50);
        Check(detail.Ratio(true,true)==cpuRatio,"reduce persistently late GPU matte");
        for(int i=0;i<32;i++)detail.Completed(cpuRatio,12);
        Check(detail.Ratio(true,true)==cpuRatio,"do not oscillate after reducing");
        for(int i=0;i<5;i++)detail.Completed(cpuRatio,61);
        Check(detail.Ratio(true,true)==.5f,"keep up on slower devices");
        detail.Reset();
        Check(detail.Ratio(true,true)==1,"new stream starts with requested quality");
        foreach(bool video in new[]{false,true})
        {
            var cadence=new PortraitEngine.MatteCadence();
            int baseline=video?28:30;
            Check(cadence.Interval(true,video,0)==baseline,"bounded rate during warm-up");
            for(int i=0;i<6;i++)cadence.Completed(13);
            int interval=cadence.Interval(true,video,0);
            Check(interval>0 && interval<=15,"paired mask accepts 60 Hz with jitter");
            Check(cadence.Interval(false,video,0)==baseline,
                "low latency sampling retains its working budget");
            Check(cadence.Interval(false,video,2)>baseline,
                "adaptive sampling still reduces load");
            cadence.Completed(29);
            Check(cadence.Interval(true,video,0)==interval,"one late result cannot alternate rates");
            cadence.Completed(28);
            Check(cadence.Interval(true,video,0)==baseline,"sustained overload restores budget");
            for(int i=0;i<6;i++)cadence.Completed(10);
            cadence.Reset();
            Check(cadence.Interval(true,video,0)==baseline,"new device warms up independently");
        }
        int calls=0,gpu=0,notices=0,closed=0,wrongThread=0;
        var entered=new ManualResetEvent(false);var release=new ManualResetEvent(false);
        var finished=new ManualResetEvent(false);
        float first=0,last=0;
        int original=Thread.CurrentThread.ManagedThreadId;
        var fallback=new PersonMask(0);
        var engine=new PortraitEngine(delegate{Interlocked.Increment(ref notices);},delegate(VisionModel spec,bool hardware){
            if(hardware){Interlocked.Increment(ref gpu);throw new NotSupportedException("No GPU");}
            if(Thread.CurrentThread.ManagedThreadId==original)Interlocked.Increment(ref wrongThread);
            return new Fake(delegate(float[] input){
                if(Interlocked.Increment(ref calls)==1)
                {
                    first=input[640*320+320];entered.Set();
                    if(!release.WaitOne(2500))throw new TimeoutException();
                }
                else{last=input[640*320+320];finished.Set();}
                return Detection(460,300,90,100);
            },delegate{Interlocked.Increment(ref closed);});
        });
        Bitmap bmp=new Bitmap(128,72);
        try
        {
            engine.Update(false,false,false,true,0);
            engine.Submit(bmp);
            Check(calls==0 && engine.Refine(fallback)==fallback,"disabled is unloaded");
            engine.Update(true,false,false,true,0);
            using(var g=Graphics.FromImage(bmp))g.Clear(Color.Red);
            engine.Submit(bmp);
            Check(entered.WaitOne(2000),"inference started on worker");
            using(var g=Graphics.FromImage(bmp))g.Clear(Color.Green);
            Thread.Sleep(95);engine.Submit(bmp);
            using(var g=Graphics.FromImage(bmp))g.Clear(Color.Blue);
            Thread.Sleep(95);engine.Submit(bmp);
            release.Set();
            Check(finished.WaitOne(2000),"second frame reached inference");
            Check(first==0 && last==255 && calls==2,"latest-frame mailbox");
            Check(gpu==1 && notices==1 && wrongThread==0,"single GPU failure falls back to CPU off the caller");
            Check(SpinWait.SpinUntil(delegate{return !engine.Face.IsEmpty;},1000),"face ready");
            var before=engine.Face;
            engine.Apply(ref bmp);
            Check(engine.OutputFace.Width>before.Width,"post-crop face supplied");
            var references=engine.Landmarks;
            Check(references.Length==5 && engine.OutputLandmarks.Length==5,"tracked landmarks supplied");
            references[0]=PointF.Empty;
            Check(engine.Landmarks[0]!=PointF.Empty,"mutable point arrays never shared with caller");
            engine.Update(false,false,false,false,2);
            Check(SpinWait.SpinUntil(delegate{return closed==1;},1000),"model releases on disable");
            Check(engine.Face.IsEmpty && engine.OutputFace.IsEmpty && engine.Landmarks.Length==0 &&
                engine.OutputLandmarks.Length==0,"disabled results cleared");
            engine.Update(false,false,false,false,0,true);
            engine.Submit(bmp);
            Check(SpinWait.SpinUntil(delegate{return !engine.Face.IsEmpty;},1000),"detection independently of crop");
            var same=bmp;engine.Apply(ref bmp);
            Check(same==bmp && engine.OutputFace==engine.Face,"detection-only keeps the original");
        }
        finally
        {
            release.Set();engine.Dispose();engine.Dispose();bmp.Dispose();
            entered.Dispose();release.Dispose();finished.Dispose();
        }
    }

    static void IsolatedModels()
    {
        int warnings=0,unloaded=0;
        var fallback=new PersonMask(0);
        using(var engine=new PortraitEngine(delegate{Interlocked.Increment(ref warnings);},
            delegate(VisionModel spec,bool gpu){
                if(spec==PortraitEngine.FaceModel)throw new FileNotFoundException();
                var result=Output(spec);
                for(int i=0;i<result[0].Length;i++)result[0][i]=.81f;
                return new Fake(delegate(float[] data){
                    if(spec.Shape[2]!=288 || spec.Shape[3]!=512 || data.Length!=3*288*512)
                        throw new InvalidDataException("shape");
                    return result;
                },delegate{Interlocked.Increment(ref unloaded);});
            }))
        using(var frame=new Bitmap(320,180))
        {
            engine.Update(true,true,false,false,0);
            engine.Submit(frame);
            Check(SpinWait.SpinUntil(delegate{return engine.Refine(null)!=null;},2000),"hair survives missing face model");
            var mask=engine.Refine(fallback);
            Check(mask!=fallback && mask.HighSize==512 && mask.Alpha[0]>190,"hair alpha supplied");
            // The background result is published before the independent face
            // detector runs. Wait for its own completion signal.
            Check(SpinWait.SpinUntil(()=>Volatile.Read(ref warnings)==1,1500) && engine.Face.IsEmpty,
                "file failure reported separately");
            Check(SpinWait.SpinUntil(delegate{return engine.Refine(fallback)==fallback;},1500),"fallback after expired inference");
            engine.Update(false,false,false,false,0);
            Check(SpinWait.SpinUntil(delegate{return unloaded==1;},1000),"hair session released");
        }
        var started=new ManualResetEvent(false);var unblock=new ManualResetEvent(false);
        try
        {
            using(var engine=new PortraitEngine(null,delegate{
                return new Fake(delegate{
                    started.Set();unblock.WaitOne(1200);
                    return Detection(460,300,90,100);
                },delegate{Interlocked.Increment(ref unloaded);});
            }))
            using(var frame=new Bitmap(128,72))
            {
                engine.Update(true,false,false,false,0);engine.Submit(frame);
                Check(started.WaitOne(2000),"model evaluating");
                engine.Update(false,false,false,false,0);
                unblock.Set();
                Check(SpinWait.SpinUntil(delegate{return unloaded==2;},1000),"obsolete inference drained");
                Check(engine.Face.IsEmpty && engine.OutputFace.IsEmpty,"late result discarded after disable");
            }
        }
        finally{unblock.Set();unblock.Dispose();started.Dispose();}
    }

    static void Files()
    {
        int calls=0,closed=0;
        var model=new Fake(delegate(float[] data){
            if(data.Length!=640*640*3)throw new InvalidDataException("shape");
            if(++calls==2)return Output(PortraitEngine.FaceModel);
            return Detection(420,320,120,110);
        },delegate{closed++;});
        var detector=new PortraitFileDetector(model);
        using(var rgb=new Bitmap(319,183,PixelFormat.Format24bppRgb))
        using(var argb=new Bitmap(1920,1080,PixelFormat.Format32bppArgb))
        {
            Check(!detector.Detect(rgb).IsEmpty,"24-bit file accepted");
            Check(detector.Detect(argb).IsEmpty,"file with no detected subject");
            Check(!detector.Detect(argb).IsEmpty && calls==3,"reuse clip session");
            bool rejected=false;
            var thread=new Thread(new ThreadStart(delegate{
                try{detector.Detect(rgb);}catch(InvalidOperationException){rejected=true;}
            }));
            thread.Start();thread.Join();
            Check(rejected,"detector stays on owning MTA");
            detector.Dispose();detector.Dispose();
            Check(closed==1,"clip session disposed once");
            rejected=false;
            try{detector.Detect(rgb);}catch(ObjectDisposedException){rejected=true;}
            Check(rejected,"disposed detector rejects frames");
        }
    }

    // Strided, unaligned columns at the packed-lane limit, just over it
    // and at the 4K low-cost tier. Alpha-zero colour must never enter RGB.
    static unsafe void DepthTiles()
    {
        using(var image=new Bitmap(41,32,PixelFormat.Format32bppArgb))
        {
            var bits=Pixels.Lock(image,ImageLockMode.ReadWrite);
            try
            {
                var noise=new Random(515);
                foreach(int w in new[]{1,16,17,21,22,23,31,32,33,39})
                foreach(int h in new[]{1,16,22,23,28})
                for(int test=0;test<4;test++)
                {
                    long a=0,r=0,g=0,b=0;
                    for(int y=0;y<h;y++)
                    {
                        uint* row=(uint*)((byte*)bits.Scan0+bits.Stride*y)+1;
                        for(int x=0;x<w;x++)
                        {
                            int opacity=test==2?noise.Next(256):test==3?0:255;
                            int rgb=test==0?0xffffff:noise.Next(1<<24);
                            row[x]=(uint)((opacity<<24)|rgb);
                            a+=opacity;r+=(rgb>>16)*opacity;g+=((rgb>>8)&255)*opacity;b+=(rgb&255)*opacity;
                        }
                    }
                    long mean=(a+w*h/2)/(w*h);
                    uint want=mean==0?0u:(uint)((mean<<24)|(((r+a/2)/a)<<16)|(((g+a/2)/a)<<8)|((b+a/2)/a));
                    Check(PortraitEffects.Average(bits,1,0,w+1,h)==want,"depth tile area and channel sums");
                }
            }
            finally{image.UnlockBits(bits);}
        }
    }

    static void DepthHistory()
    {
        var scene=new float[65536];
        for(int i=0;i<scene.Length;i++)scene[i]=i%256<32?0:i%256<64?.695f:1;
        var fresh=PortraitInference.Defocus(scene,RectangleF.Empty,null);
        var prior=(byte[])fresh.Clone();
        prior[32]-=47;prior[33]-=48;prior[34]-=100;prior[35]+=100;
        prior[0]=220;prior[128]=35;
        var mixed=PortraitInference.Defocus(scene,RectangleF.Empty,prior);
        Check(Math.Abs(mixed[32]-mixed[33])<=2 && mixed[32]<fresh[32],"smooth depth response at 47/48");
        Check(mixed[34]==fresh[34] && mixed[35]==fresh[35],"fast movement releases history");
        Check(mixed[128]==0 && mixed[0]==255,"no trail on entering or leaving focus");
        byte last=mixed[32];
        for(int age=160;age<=320;age+=8)
        {
            var next=PortraitInference.Defocus(scene,RectangleF.Empty,prior,age);
            Check(next[32]>=last && next[32]-last<=2,"continuous depth history fade");
            last=next[32];
        }
        Check(last==fresh[32],"stale map has no influence");
    }

    static unsafe void DepthBands(int width,int height,int period,int tier,bool cutout)
    {
        var map=new byte[65536];
        for(int i=0;i<map.Length;i++)map[i]=255;
        var input=new PortraitImage();var tensor=new float[3*65536];
        var effects=new PortraitEffects();
        Bitmap frame=new Bitmap(width,height,PixelFormat.Format32bppArgb);
        try
        {
            for(int phase=0;phase<period;phase+=period/2)
            {
                var bits=Pixels.Lock(frame,ImageLockMode.WriteOnly);
                try
                {
                    for(int y=0;y<height;y++)
                    {
                        uint* row=(uint*)((byte*)bits.Scan0+bits.Stride*y);
                        for(int x=0;x<width;x++)
                        {
                            bool on=(x+phase)%period<period/2;
                            row[x]=cutout?(on?0x80ff0000u:0x0000ff00u):(on?0xffffffffu:0xff000000u);
                        }
                    }
                }
                finally{frame.UnlockBits(bits);}
                input.Capture(frame,256,false,true);
                input.ColorInput(tensor,256,256,false);
                double deviation=0;
                for(int i=0;i<65536;i++)
                    deviation+=cutout?1-tensor[i]+tensor[i+65536]:Math.Abs(tensor[i]-.5);
                Check(deviation/65536<(cutout?.001:.15),"prefilter depth input and exclude hidden green");
                effects.Apply(ref frame,PortraitFocus.Full,map,tier);
                for(int x=width/4;x<width*3/4;x+=37)
                {
                    var p=frame.GetPixel(x,height/2);
                    if(cutout)
                        Check((x+phase)%period<period/2?p.A==128 && p.R==255 && p.G==0:p.A==0,"cutout coverage");
                    else Check(p.A==255 && Math.Abs(p.R-128)<=10,"moving stripes keep constant exposure");
                }
            }
        }
        finally{frame.Dispose();}
    }

    static void LargeFrame()
    {
        Bitmap frame=new Bitmap(2048,1024,PixelFormat.Format32bppArgb);
        try
        {
            using(var g=Graphics.FromImage(frame))
            {
                g.Clear(Color.Transparent);
                g.FillRectangle(Brushes.MediumPurple,1024,0,1024,1024);
            }
            var effects=new PortraitEffects();
            var map=new byte[65536];
            for(int i=0;i<map.Length;i++)map[i]=(byte)(i%256<150?255:0);
            effects.Apply(ref frame,new RectangleF(.125f,.125f,.75f,.75f),map,2);
            Check(frame.Width==2048 && frame.Height==1024,"large output retained");
            Check(frame.GetPixel(300,120).ToArgb()==0,"large output alpha");
            Check(frame.GetPixel(1850,90).ToArgb()==Color.MediumPurple.ToArgb(),"large output colour");
            effects.ReleaseDepth();
        }
        finally{frame.Dispose();}
    }

    static string FileIn(string folder,string name){return Path.Combine(folder,name);}
    static float[] Read(string folder,string name,int n)
    {
        var file=FileIn(folder,name);
        Check(new FileInfo(file).Length==(long)n*4,name+" byte count");
        var array=new float[n];
        Buffer.BlockCopy(File.ReadAllBytes(file),0,array,0,n*4);
        return array;
    }
    static void Write(string folder,string name,float[] data)
    {
        byte[] bytes=new byte[data.Length*4];
        Buffer.BlockCopy(data,0,bytes,0,bytes.Length);
        using(var output=File.Open(FileIn(folder,name),FileMode.CreateNew,FileAccess.Write))
            output.Write(bytes,0,bytes.Length);
    }
    static void Fixture(string folder,bool prepare,bool? hardware)
    {
        VisionModel[] models={PortraitEngine.FaceModel,PortraitEngine.HairModel,PortraitEngine.DepthModel};
        foreach(var model in models)Check(model.Installed(folder),model.FileName+" hash");
        var image=new PortraitImage();
        using(var photo=new Bitmap(FileIn(folder,"portrait.jpg")))image.Capture(photo,640,true,true);
        Size size=image.MatteSize();
        float[][] inferred;
        float[] matte,depthMap;
        if(prepare || hardware.HasValue)
        {
            var face=new float[3*640*640];image.FaceInput(face);
            var hair=new float[3*size.Width*size.Height];image.ColorInput(hair,size.Width,size.Height,true);
            var depth=new float[3*256*256];image.ColorInput(depth,256,256,false);
            if(prepare)
            {
                Write(folder,"yunet.input",face);Write(folder,"modnet.input",hair);Write(folder,"midas.input",depth);
                Console.WriteLine("MODNet {0}x{1}",size.Width,size.Height);
                return;
            }
            // Optional Windows integration test. No network, camera, or
            // implicit GPU fallback: unsupported devices must be visible.
            using(var net=new WinModel(folder,models[0],hardware.Value))inferred=net.Evaluate(face);
            var spec=models[1].ForFrame(new long[]{1,3,size.Height,size.Width},size.Width*size.Height);
            using(var net=new WinModel(folder,spec,hardware.Value))matte=net.Evaluate(hair)[0];
            using(var net=new WinModel(folder,models[2],hardware.Value))depthMap=net.Evaluate(depth)[0];
            using(var photo=new Bitmap(FileIn(folder,"portrait.jpg")))
            using(var detector=new PortraitFileDetector(folder,hardware.Value))
            {
                Check(!detector.Detect(photo).IsEmpty,"WinML selected file");
                Check(!detector.Detect(photo).IsEmpty,"WinML second frame");
            }
        }
        else
        {
            inferred=Output(models[0]);
            for(int i=0;i<inferred.Length;i++)
                inferred[i]=Read(folder,models[0].OutputNames[i]+".f32",models[0].Lengths[i]);
            matte=Read(folder,"output.f32",size.Width*size.Height);
            depthMap=Read(folder,"797.f32",256*256);
        }
        PointF[] landmarks;
        var box=PortraitInference.Detect(inferred,image.Width,image.Height,RectangleF.Empty,null,out landmarks);
        Check(landmarks.Length==5 && landmarks[0].X<landmarks[1].X && landmarks[2].Y>landmarks[0].Y,
            "real YuNet eyes and nose");
        var person=PortraitInference.Matte(matte,size.Width,size.Height,0,null);
        var field=PortraitInference.Defocus(depthMap,box,null);
        Console.WriteLine("Face {0} · mask {1} · depth {2}",box,person.HighSize,field.Length);
        Check(!box.IsEmpty && box.Width>.08f,"real face");
        Check(person.HighSize==512 && Array.Exists(person.HighRes,delegate(byte v){return v>15 && v<241;}),"real matte");
        Check(Array.Exists(field,delegate(byte v){return v>225;}),"real distant background");
        int fx=(int)((box.X+.5*box.Width)*256),fy=(int)((box.Y+.5*box.Height)*256);
        Check(field[fy*256+fx]<30 && person.HighRes[fy*1024+fx*2]>210,"real face sharp and visible");
    }
    [MTAThread]
    static int Main(string[] args)
    {
        InputsAndBoxes();Masks();Rendering();Lifecycle();IsolatedModels();Files();LargeFrame();
        DepthBands(1920,1080,6,0,false);DepthBands(2560,1440,8,0,false);
        DepthBands(1279,719,2,1,false);DepthBands(1024,576,2,2,true);
        DepthBands(640,180,2,0,false);DepthBands(1024,180,2,1,true);
        DepthHistory();DepthTiles();
        if(args.Length==2 && args[0]=="--inputs")Fixture(args[1],true,null);
        else if(args.Length==2 && (args[0]=="--winml" || args[0]=="--winml-gpu"))
            Fixture(args[1],false,args[0]=="--winml-gpu");
        else if(args.Length==1)Fixture(args[0],false,null);
        else if(args.Length>0)throw new ArgumentException("Expected [--inputs | --winml | --winml-gpu] folder.");
        Console.WriteLine("Portrait: {0} checks passed",checks);
        return 0;
    }
}
