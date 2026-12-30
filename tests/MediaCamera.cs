using System;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Net;
using System.Threading;
using System.Runtime.InteropServices;

// Build with the camera module sources and /unsafe /main:MediaCamera.
static class MediaCamera
{
    static int checks;
    static void Check(bool value,string name)
    {
        if(!value)throw new Exception("camera: "+name);
        checks++;
    }
    static void Reject(Action call,string name)
    {
        try {call();}
        catch(ArgumentOutOfRangeException) {checks++;return;}
        throw new Exception("camera accepted "+name);
    }
    static void Geometry()
    {
        VideoInput.VerifyPin(Check);
        Check(VideoInput.RequestedInterval(1000000,166666,1000000,60)==166667,"60 Hz negotiation");
        Check(VideoInput.CameraName(2,()=>{throw new System.Runtime.InteropServices.COMException();})=="2 · Камера","missing camera metadata");
        Check(VideoInput.CameraName(3,()=>" USB ")=="3 · USB","unshifted camera index");
        const string usb=@"\\?\usb#vid_046d&pid_085e&mi_00#7&235ee88&0&0000#{65e8773d-8f56-11d0-a3b9-00a0c9223196}";
        const string instance=@"USB\vid_046d&pid_085e&mi_00\7&235ee88&0&0000";
        Check(VideoInput.Instance(usb)==instance && VideoInput.Instance(@"@device:pnp:"+usb+@"\global")==instance,"only the selected BRIO interface");
        foreach(string bad in new[]{null,"",usb+"*",usb.Replace("usb","ROOT"),usb.Replace("mi_00","*"),
            usb.Replace("mi_00",".."),usb.Replace("mi_00","\" /remove-device \"")})
            Check(VideoInput.Instance(bad)==null,"no virtual paths or command switches");
        Check(!VideoInput.IsCameraClass("{36fc9e60-c465-11cf-8056-444553540000}") &&
            VideoInput.IsCameraClass("{CA3E7AB9-B4C3-4AE6-8251-579EF933890F}"),"never restart a USB controller");
        Check(Tool.RetryHeight(1440,0)==1440 && Tool.RetryHeight(1440,1)==1080 &&
            Tool.RetryHeight(1440,2)==720 && Tool.RetryHeight(720,1)==720,"bounded recovery retains preference");
        Check(VideoInput.FormatError(unchecked((int)0x80040217)) && !VideoInput.FormatError(unchecked((int)0x80070005)),"format-only retry");
        Check(VideoInput.RequestedInterval(1000000,333333,1000000,60)==333333,"30 Hz hardware cap");
        Check(VideoInput.RequestedInterval(555555,0,1000000,60)==555555,"missing interval");
        Check(VideoInput.ModeScore(1280,720,166667,60,1080)>VideoInput.ModeScore(1920,1080,333333,60,1080),
            "60 Hz before 1080p");
        Check(VideoInput.ModeScore(1280,720,166667,60,1080,true)<VideoInput.ModeScore(1920,1080,333333,60,1080,true),
            "quality prefers 1080p before 60 Hz");
        foreach(bool quality in new[]{true,false})
        {
            long exact=VideoInput.ModeScore(1280,720,166667,60,720,quality);
            Check(exact>VideoInput.ModeScore(1280,720,333333,60,720,quality) &&
                exact>VideoInput.ModeScore(3840,2160,166667,60,720,quality),"keep requested 720p60");
        }
        var rgb=new byte[]{0,0,1, 0,0,2, 0,0,3, 0,0,0, 0,0,4, 0,0,5, 0,0,6, 0,0,0};
        foreach(bool flip in new[]{false,true})
        foreach(bool turn in new[]{false,true})
        for(int rotate=0;rotate<4;rotate++)
        using(var converted=VideoInput.Convert24(rgb,3,2,12,flip,turn,rotate,100))
        {
            for(int y=0;y<2;y++)
            for(int x=0;x<3;x++)
            {
                int px=turn?2-x:x,py=flip?1-y:y,w=3,h=2;
                for(int r=0;r<rotate;r++)
                {
                    int t=h-1-py;py=px;px=t;t=w;w=h;h=t;
                }
                Check(converted.GetPixel(px,py).R==1+3*y+x,"RGB24 orientation");
            }
        }
        foreach(var size in new[]{1,2,3,15,32})
        foreach(var z in new[]{100,125,240,400})
        using(var sample=VideoInput.Convert24(new byte[4*size*size],size,size,size*4,false,true,3,z))
            Check(sample.Size==new Size(size,size),"small/zoom bounds");
        Reject(()=>VideoInput.Convert24(rgb,1,2,Int32.MaxValue,false,false,0,100),"stride overflow");
        Reject(()=>VideoInput.Convert24(rgb,3,3,12,false,false,0,100),"short sample");
        Reject(()=>VideoInput.Convert24(rgb,3,2,12,false,false,4,100),"invalid turn");
        Reject(()=>VideoInput.Convert24(rgb,3,2,12,false,false,0,0),"invalid zoom");
    }
    static void Gestures()
    {
        var latch=new GestureLatch();
        // Moving an open hand must not fire either a shot or privacy mode.
        for(int i=0;i<60;i++)
            Check(latch.Observe(Pose.Palm,i%2==0?.34f:.57f,100*i)==Pose.None,"moving palm "+i);
        foreach(var pose in new[]{Pose.Palm,Pose.Victory,Pose.Fist,Pose.Horns,Pose.Shush})
        {
            latch=new GestureLatch();int count=0;
            for(int i=0;i<40;i++) if(latch.Observe(pose,.4f,i*100)==pose) count++;
            Check(count==1,"one action while held "+pose);
            latch.Observe(Pose.None,.4f,5000);
            for(int i=0;i<14;i++) if(latch.Observe(pose,.4f,5100+i*100)==pose) count++;
            Check(count==1,"a single lost frame after a stall cannot re-arm "+pose);
            for(int i=0;i<6;i++) latch.Observe(Pose.None,.4f,6500+i*100);
            for(int i=0;i<14;i++) if(latch.Observe(pose,.4f,7100+i*100)==pose) count++;
            Check(count==2,"reactivation "+pose);
        }
        Check(HandPose.Classify(new float[63],.99f)==Pose.None,"degenerate hand");
        var bad=new float[63];bad[4]=Single.NaN;
        Check(HandPose.Classify(bad,.99f)==Pose.None,"nonfinite landmark");
        using(var frame=new Bitmap(13,11))
        {
            var detect=new CoverGesture();
            using(var g=Graphics.FromImage(frame))
            {
                g.Clear(Color.White);
                for(int i=0;i<12;i++)Check(!detect.Covered(frame),"bright frame");
                g.Clear(Color.Black);int n=0;
                for(int i=0;i<50;i++) if(detect.Covered(frame))n++;
                Check(n==1,"cover latch");
            }
            var input=new VisionImage(frame);
            float at;
            var scores=new float[2016];
            Check(!input.CropHand(new[]{new float[2016*18],scores},new float[224*224*3],out at),"negative palm");
        }
    }
    static void Filters(string dir)
    {
        var clean=new CpuEnhance();
        using(var image=new Bitmap(73,61))
        {
            using(var g=Graphics.FromImage(image))g.Clear(Color.FromArgb(120,74,40));
            clean.Apply(image,new Adjustment(),0);
            var pixel=image.GetPixel(7,7);
            Check(pixel.R==120 && pixel.G==74 && pixel.B==40,"identity adjustment");
            clean.Apply(image,new Adjustment{Saturation=-100},0);
            pixel=image.GetPixel(7,7);
            Check(pixel.R==pixel.G && pixel.B==pixel.G,"desaturation");
            int baseline=pixel.G;
            clean.Apply(image,new Adjustment{Exposure=20,Noise=65,Detail=70},0);
            Check(image.GetPixel(7,7).G>baseline,"exposure");
            var auto=new AutoExposure();
            using(var g=Graphics.FromImage(image))g.Clear(Color.FromArgb(23,23,23));
            Check(auto.Sample(image,0)>0,"low light");
            using(var g=Graphics.FromImage(image))g.Clear(Color.White);
            auto.Reset();
            Check(auto.Sample(image,100)<0,"bright scene");
            var input=new float[2*192*192];
            for(int i=0;i<192*192;i++) if(i%192>=96)input[i+192*192]=1;
            var mask=new PersonMask(input,0,null);
            var mixer=new BackdropMixer();
            mixer.Apply(image,Backdrop.Remove,mask,null,50);
            Check(image.GetPixel(5,5).ToArgb()==0 && image.GetPixel(69,5).A==255,"alpha and RGB removal");
            using(var data=new MemoryStream())
            {
                image.Save(data,ImageFormat.Png);data.Position=0;
                using(var decoded=new Bitmap(data)) Check(decoded.GetPixel(5,5).A==0,"editor PNG transparency");
            }
            string photo=Path.Combine(dir,"background.png");
            using(var bg=new Bitmap(30,40))
            using(var g=Graphics.FromImage(bg))
            {
                g.Clear(Color.LimeGreen);
                bg.Save(photo,ImageFormat.Png);
            }
            mixer.Apply(image,Backdrop.Picture,mask,photo,55);
            Check(image.GetPixel(3,3).G>140 && image.GetPixel(3,3).R<130,"background replacement");
            File.Delete(photo);
            mixer.Apply(image,Backdrop.Blur,mask,null,100);
            Check(image.GetPixel(69,5).R>248,"blur preserves subject");
            Check(!BackdropMixer.Local(@"\\server\background.png"),"no network photos");
            using(var tiny=new Bitmap(1,1)) mixer.Apply(tiny,Backdrop.Blur,mask,null,75);
        }
        string model=Path.Combine(dir,VisionModel.Hand.FileName);
        using(var f=File.Create(model)) f.SetLength(4099621);
        Check(!VisionModel.Hand.Installed(dir),"invalid but correctly sized model");
        int calls=0;
        VisionModel.TransferWithRetry(delegate{
            if(++calls==1)throw new WebException("dropped keep-alive",WebExceptionStatus.KeepAliveFailure);
        },CancellationToken.None);
        Check(calls==2,"recover dropped model transfer");
        Check(VisionModel.Transient(WebExceptionStatus.ProtocolError,503) &&
            !VisionModel.Transient(WebExceptionStatus.ProtocolError,404) &&
            !VisionModel.Transient(WebExceptionStatus.ProtocolError,403) &&
            !VisionModel.Transient(WebExceptionStatus.TrustFailure,0),"retry transient network failures only");
        calls=0;
        try {
            VisionModel.TransferWithRetry(delegate{calls++;throw new InvalidDataException("hash");},CancellationToken.None);
            throw new Exception("accepted bad digest");
        } catch(InvalidDataException){Check(calls==1,"digest failure never retried");}
        calls=0;
        try {
            VisionModel.TransferWithRetry(delegate{calls++;throw new WebException("timeout",WebExceptionStatus.Timeout);},CancellationToken.None);
            throw new Exception("retries not bounded");
        } catch(WebException){Check(calls==3,"bounded attempts");}
        using(var cancel=new CancellationTokenSource())
        {
            calls=0;
            try {
                VisionModel.TransferWithRetry(delegate{
                    calls++;cancel.Cancel();throw new WebException("cancel",WebExceptionStatus.ConnectionClosed);
                },cancel.Token);
                throw new Exception("cancel ignored");
            } catch(OperationCanceledException){Check(calls==1,"interrupt wait before retry");}
        }
        using(var token=new CancellationTokenSource())
        {
            token.Cancel();
            try { VisionModel.Person.Fetch(dir,token.Token);throw new Exception("cancelled download"); }
            catch(OperationCanceledException){checks++;}
        }
    }
    [DllImport("mfplat.dll",ExactSpelling=true)]
    static extern int MFCreateAttributes(out IntPtr attributes,uint count);
    [DllImport("mfplat.dll",ExactSpelling=true)]
    static extern int MFStartup(uint version,uint flags);
    [DllImport("mfplat.dll",ExactSpelling=true)]
    static extern int MFShutdown();
    delegate int GetNumber(IntPtr obj,ref Guid key,out uint result);
    delegate int GetGuid(IntPtr obj,ref Guid key,out Guid result);
    // Reads back through the real IMFAttributes ABI. No virtual device is
    // created and no part of the UAC helper is executed.
    static void NativeAttributes()
    {
        Marshal.ThrowExceptionForHR(MFStartup(0x00020070,0));
        IntPtr attributes=IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(MFCreateAttributes(out attributes,4));
            Guid pipe=Guid.NewGuid();
            VirtualCameraSession.Attributes(attributes,pipe,153,2,3);
            var methods=Marshal.ReadIntPtr(attributes);
            var read=(GetNumber)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(methods,7*IntPtr.Size),typeof(GetNumber));
            var get=(GetGuid)Marshal.GetDelegateForFunctionPointer(Marshal.ReadIntPtr(methods,10*IntPtr.Size),typeof(GetGuid));
            Guid key=new Guid("98f79cd3-346f-478d-8a29-e00742bb3ce8"),check;
            Check(get(attributes,ref key,out check)==0 && check==pipe,"MF channel attribute");
            uint number;
            key=new Guid("e273a436-76f0-4475-b0dd-621434491c4b");
            Check(read(attributes,ref key,out number)==0 && number==153,"MF PID attribute");
            key=new Guid("3daa89c3-abc0-4809-9c19-f78c3b44dcd4");
            Check(read(attributes,ref key,out number)==0 && number==2,"MF session attribute");
            key=new Guid("42828700-b8a9-43f8-80b1-019df56a68e8");
            Check(read(attributes,ref key,out number)==0 && number==3,"MF output mode");
        }
        finally
        {
            if(attributes!=IntPtr.Zero)Marshal.Release(attributes);
            Marshal.ThrowExceptionForHR(MFShutdown());
        }
    }
    static void AdapterSelection()
    {
        var first=new CameraAdapter.Description{Luid=3,Name="GPU"};
        var best=new CameraAdapter.Description{Luid=0x100000003,Name="GPU"};
        var remote=new CameraAdapter.Description{Luid=best.Luid,Flags=1};
        var warp=new CameraAdapter.Description{Luid=best.Luid,Flags=2};
        var adapters=new[]{first,warp,remote,best};
        Check(CameraAdapter.Find(best,adapters)==3,"DML ordinal uses full LUID and includes skipped slots");
        Check(CameraAdapter.Find(first,adapters)==0,"default local device");
        Check(CameraAdapter.Find(remote,adapters)<0 && CameraAdapter.Find(warp,adapters)<0,"skip virtual adapters");
        Check(CameraAdapter.Find(best,new[]{first,remote,warp})<0,"unplugged GPU");
        if(IntPtr.Size==8)
            Check(Marshal.SizeOf(typeof(CameraAdapter.Description))==312 &&
                Marshal.OffsetOf(typeof(CameraAdapter.Description),"Luid").ToInt32()==296,"DXGI_ADAPTER_DESC1 x64 ABI");
    }
    // Opt-in check on a D3D11 host. Synthetic pixels only, no camera or microphone.
    static void NativeGpu(string directory)
    {
        using(var adapter=new CameraAdapter())
        {
            Console.WriteLine("DXGI adapter #{0} · {1}",adapter.Index,adapter.Name);
            Check(adapter.Index>=0 && adapter.Index<64,"DML adapter index");
            adapter.Dispose();
            Check(adapter.Handle==IntPtr.Zero,"release requested adapter reference");
        }
        var input=new float[2*192*192];
        for(int i=0;i<192*192;i++)if(i%192>=96)input[i+192*192]=1;
        var mask=new PersonMask(input,0,null);
        string photo=Path.Combine(directory,"gpu-background.png");
        using(var green=new Bitmap(24,18))
        using(var paint=Graphics.FromImage(green))
        {
            paint.Clear(Color.LimeGreen);
            green.Save(photo,ImageFormat.Png);
        }
        using(var gpu=new GpuEnhance())
        using(var source=new Bitmap(139,111))
        {
            foreach(var kind in new[]{Backdrop.Off,Backdrop.Remove,Backdrop.Picture,Backdrop.Blur,Backdrop.Off})
            {
                using(var draw=Graphics.FromImage(source))
                {
                    draw.Clear(Color.FromArgb(110,40,22));
                    if(kind==Backdrop.Blur)
                    {
                        for(int x=0;x<66;x+=2)draw.FillRectangle(Brushes.White,x,0,1,source.Height);
                    }
                }
                var correction=kind==Backdrop.Off?new Adjustment{Exposure=20}:null;
                gpu.Apply(source,correction,0,kind,kind==Backdrop.Off?null:mask,photo,100);
                var edge=source.GetPixel(24,18);
                var centre=source.GetPixel(116,40);
                Check(centre.A==255 && centre.R>centre.B,"D3D11 colour channels");
                if(kind==Backdrop.Remove)Check(edge.ToArgb()==0,"D3D11 transparent pixel");
                if(kind==Backdrop.Picture)Check(edge.G>160 && edge.R<100,"D3D11 replacement");
                if(kind==Backdrop.Blur)Check(edge.R>130 && edge.R<225,"D3D11 blur");
                if(kind==Backdrop.Off)Check(centre.R>130,"D3D11 exposure");
            }
        }
        File.Delete(photo);
    }
    static void Fill(Bitmap image,int[] source)
    {
        var data=Pixels.Lock(image,ImageLockMode.WriteOnly);
        try
        {
            if(data.Stride!=4*image.Width || source.Length!=image.Width*image.Height)throw new ArgumentException();
            Marshal.Copy(source,0,data.Scan0,source.Length);
        }
        finally{image.UnlockBits(data);}
    }
    static void Process(GpuEnhance gpu,CpuEnhance cpu,Bitmap frame,Adjustment options,FrameTone tone)
    {
        if(gpu==null)cpu.Apply(frame,options,tone);
        else gpu.Apply(frame,options,tone,Backdrop.Off,null,null,0);
    }
    static void Quality(GpuEnhance gpu)
    {
        string backend=gpu==null?"CPU":"D3D11";
        var cpu=new CpuEnhance();
        var meter=new AutoExposure();
        using(var frame=new Bitmap(160,90))
        {
            int w=frame.Width,h=frame.Height;
            var input=new int[w*h];
            var output=new int[input.Length];
            var low=new Adjustment{Temporal=94};
            var random=new Random(2127);
            double raw=0,clean=0;
            int samples=0;
            for(int i=0;i<24;i++)
            {
                for(int p=0;p<input.Length;p++)
                    input[p]=Color.FromArgb(random.Next(18,43),random.Next(18,43),random.Next(18,43)).ToArgb();
                Fill(frame,input);
                FrameTone tone=meter.Analyze(frame,16*i,low,0);
                Check(tone.Reset==(i==0),backend+" stationary noise kept");
                Check(tone.Sigma>=3 && tone.Sigma<12,backend+" noise estimation");
                Process(gpu,cpu,frame,low,tone);
                var pixels=Pixels.Lock(frame,ImageLockMode.ReadOnly);
                try{Pixels.Copy(pixels,output);}
                finally{frame.UnlockBits(pixels);}
                if(i<10)continue;
                for(int p=0;p<input.Length;p++)
                {
                    raw+=Math.Pow((input[p]&255)-30,2);
                    clean+=Math.Pow((output[p]&255)-30,2);
                    samples++;
                }
            }
            raw=Math.Sqrt(raw/samples);clean=Math.Sqrt(clean/samples);
            Check(clean<raw*.62,backend+" temporal reduction "+clean);
            // Fast local changes have to be new pixels from the first frame.
            int trail=0;
            for(int i=0;i<9;i++)
            {
                using(var draw=Graphics.FromImage(frame))
                {
                    draw.Clear(Color.FromArgb(30,30,30));
                    draw.FillRectangle(Brushes.Red,14*i,19,12,23);
                }
                var tone=meter.Analyze(frame,400+i*17,low,0);
                Process(gpu,cpu,frame,low,tone);
                Check(frame.GetPixel(i*14+4,30).R>=254,backend+" moving foreground");
                if(i!=0)trail=Math.Max(trail,Math.Abs(frame.GetPixel((i-1)*14+4,30).R-30));
            }
            Check(trail<=1,backend+" moving edge ghost "+trail);
            using(var g=Graphics.FromImage(frame))g.Clear(Color.FromArgb(152,152,152));
            var cut=meter.Analyze(frame,590,low,0);
            Check(cut.Reset,backend+" cut detection");
            Process(gpu,cpu,frame,low,cut);
            Check(Math.Abs(frame.GetPixel(70,50).R-152)<=1,backend+" clean scene change");
            Check(meter.Analyze(frame,1200,low,0).Reset,backend+" time discontinuity");
            var natural=new Adjustment{AutoWhite=true,ProtectSkin=true};
            using(var g=Graphics.FromImage(frame))
            using(var skin=new SolidBrush(Color.FromArgb(182,118,84)))
            {
                g.Clear(Color.FromArgb(145,128,114));
                g.FillRectangle(skin,66,34,32,28);
            }
            meter.Reset();
            var balance=meter.Analyze(frame,0,natural,0);
            Process(gpu,cpu,frame,natural,balance);
            var neutral=frame.GetPixel(20,30);
            var face=frame.GetPixel(80,40);
            int tint=Math.Abs(neutral.R-neutral.B);
            int skinError=Math.Abs(face.B-84)+Math.Abs(face.R-182)+Math.Abs(face.G-118);
            Check(tint<=12,backend+" neutral cast reduction "+tint);
            Check(skinError<=14,backend+" protect skin "+skinError);
            int neutralError=0;
            for(int i=0;i<input.Length;i++)
            {
                int v=i%256;
                input[i]=Color.FromArgb(v,v,v).ToArgb();
            }
            Fill(frame,input);meter.Reset();
            Process(gpu,cpu,frame,natural,meter.Analyze(frame,0,natural,0));
            for(int i=0;i<256;i++)
            {
                var c=frame.GetPixel(i%w,i/w);
                neutralError=Math.Max(neutralError,Math.Abs(c.R-i)+Math.Abs(c.B-i)+Math.Abs(c.G-i));
            }
            Check(neutralError<=3,backend+" neutral ramp "+neutralError);
            var bright=new Adjustment{Contrast=22,Protect=true};
            Fill(frame,input);
            Process(gpu,cpu,frame,bright,new FrameTone());
            int a=frame.GetPixel(220-w,1).R,b=frame.GetPixel(234-w,1).R;
            Check(a<b && b<255,backend+" shoulder preserves highlight contrast");
            using(var g=Graphics.FromImage(frame))g.Clear(Color.FromArgb(32,32,32));
            var night=new Adjustment{Auto=true,Exposure=15,Shadows=31,Highlights=-16,Contrast=-5};
            meter.Reset();
            Process(gpu,cpu,frame,night,meter.Analyze(frame,0,night,0));
            int lifted=frame.GetPixel(17,17).R;
            Check(lifted>62 && lifted<180,backend+" lift, no washout "+lifted);
            var details=new Adjustment{Detail=95};
            for(int i=0;i<input.Length;i++)
            {
                int v=i%2==0?118:140;
                input[i]=Color.FromArgb(v,v,v).ToArgb();
            }
            Fill(frame,input);
            Process(gpu,cpu,frame,details,new FrameTone{Sigma=1});
            int contrast=frame.GetPixel(41,40).R-frame.GetPixel(40,40).R;
            Check(contrast>22 && contrast<=42,backend+" detail enhancement "+contrast);
            Fill(frame,input);
            Process(gpu,cpu,frame,details,new FrameTone{Sigma=15});
            Check(frame.GetPixel(41,40).R-frame.GetPixel(40,40).R<=23,backend+" high-noise edge guard");
            for(int i=0;i<input.Length;i++)
            {
                int v=i%w<80?30:205;
                input[i]=Color.FromArgb(v,v,v).ToArgb();
            }
            Fill(frame,input);
            Process(gpu,cpu,frame,details,new FrameTone());
            Check(Math.Abs(frame.GetPixel(79,20).R-30)<=1 && Math.Abs(frame.GetPixel(80,20).R-205)<=1,
                  backend+" no silhouette overshoot");
            var mask=new PersonMask(new float[192*192*2],0,null){HighSize=512,HighRes=new byte[512*512]};
            for(int i=0;i<mask.HighRes.Length;i++)mask.HighRes[i]=(byte)(i%512>255?255:0);
            Fill(frame,input);
            if(gpu==null)new BackdropMixer().Apply(frame,Backdrop.Remove,mask,null,0);
            else gpu.Apply(frame,null,0,Backdrop.Remove,mask,null,0);
            Check(frame.GetPixel(40,30).ToArgb()==0 && frame.GetPixel(120,30).A==255,
                  backend+" high resolution portrait mask");
            Console.WriteLine("{0}: RMS {1:F2} -> {2:F2}, trail {3}, cast 31 -> {4}, skin L1 {5}, neutral {6}, light 32 -> {7}, stripes 22 -> {8}",
                backend,raw,clean,trail,tint,skinError,neutralError,lifted,contrast);
        }
    }
    static void CameraSharing()
    {
        Size limit=StudioVideo.Limit(1);
        var data=new byte[StudioVideo.Length(limit)];
        using(var frame=new Bitmap(3840,2160))
        using(var link=new StudioLink(null))
        {
            using(var g=Graphics.FromImage(frame))g.Clear(Color.FromArgb(128,130,80,40));
            Check(link.Pull(data,limit)==0,"sharing starts private");
            link.Update(2,false);
            var active=Task.Run(()=>link.Pull(data,limit));
            Check(SpinWait.SpinUntil(()=>link.NeedsFrame,1200),"one pending request");
            link.Offer(frame,1);
            Check(link.NeedsFrame,"old generation cannot publish");
            link.Offer(frame,2);
            Check(active.Result==data.Length && StudioVideo.Read(data,limit)==limit,"4K scaled for Studio");
            Check(data[5]==20 && data[6]==40 && data[7]==65 && data[8]==128,"premultiplied transparent color");
            Check(!link.NeedsFrame,"no unrequested transmission");
            var hide=Task.Run(()=>link.Pull(data,limit));
            Check(SpinWait.SpinUntil(()=>link.NeedsFrame,1200),"new frame requested");
            link.Update(3,true);
            Check(hide.Result==0 && !link.NeedsFrame && link.Pull(data,limit)==0,"privacy cancels pending pulls");
            Reject(()=>StudioLink.Pack(frame,new byte[4],limit),"short studio output");
        }
        foreach(var size in new[]{new Size(1,1),new Size(31,35),new Size(720,1280),new Size(4095,130)})
        using(var frame=new Bitmap(size.Width,size.Height))
        {
            using(var g=Graphics.FromImage(frame))g.Clear(Color.FromArgb(255,87,63,138));
            var buffer=new byte[data.Length+4];
            var count=StudioLink.Pack(frame,buffer,limit);
            Size output=StudioVideo.Read(buffer,limit);
            Check(count==StudioVideo.Length(output) && buffer[count]==0 && buffer.Skip(count).All(b=>b==0),"bounded odd frame");
            Check(buffer[5]==138 && buffer[6]==63 && buffer[7]==87 && buffer[count-1]==255,"opaque color "+size);
        }
        using(var grid=new Bitmap(2,2))
        {
            grid.SetPixel(0,0,Color.Red);grid.SetPixel(1,0,Color.Lime);
            grid.SetPixel(0,1,Color.Blue);grid.SetPixel(1,1,Color.White);
            StudioLink.Pack(grid,data,new Size(1,1));
            Check(data[5]==128 && data[6]==128 && data[7]==128 && data[8]==255,"quarter cell averaging");
            using(var g=Graphics.FromImage(grid))g.Clear(Color.FromArgb(0,117,43,9));
            StudioLink.Pack(grid,data,new Size(1,1));
            Check(data.Skip(5).Take(4).All(b=>b==0),"zero transparent pixels before IPC");
        }
    }
    static void CameraControlChecks()
    {
        var exposure=new VideoInput.Setting{Index=VideoInput.Setting.Exposure,Min=-14,Max=0,Step=1};
        Check(exposure.Limit(30)==-5 && exposure.Limit(60)==-6,"shutter respects frame interval");
        Check(VideoInput.Setting.ExposureLabel(-6)=="1/64 с","shutter time");
        exposure.Step=2;
        Check(exposure.Limit(30)==-6 && exposure.Snap(-1)==-2,"shutter step");
        Check(Marshal.SizeOf(typeof(VideoInput.KsVideoValue))==40 &&
            Marshal.OffsetOf(typeof(VideoInput.KsVideoValue),"Value").ToInt32()==24,"KS VideoProcAmp ABI");
        var budget=new FrameBudget(60);
        Check(budget.Remaining(0)>15 && budget.Remaining(17)==0,"60 fps clock");
        for(int i=0;i<12;i++)budget.Observe(30,false);
        Check(budget.Tier==2,"overload simplifies filters");
        budget.Observe(33,true);
        Check(budget.Tier==0,"quality override");
        for(int i=0;i<40;i++)budget.Observe(29,true);
        Check(budget.Tier==0,"quality remains pinned");
        for(int i=0;i<20;i++)budget.Observe(22,false);
        for(int i=0;i<150;i++)budget.Observe(6,false);
        Check(budget.Tier==0,"quality recovers with headroom");
        var backend=new AutoBackend(60);
        for(int i=0;i<60;i++)backend.Record(i==20?350:5);
        Check(!backend.Cpu,"isolated cold GPU frame does not switch processor");
        foreach(double trial in new[]{5.0,20.0})
        {
            backend.Reset();
            for(int i=0;i<18;i++)backend.Record(19);
            Check(backend.Cpu,"measure CPU under sustained GPU pressure");
            for(int i=0;i<12;i++)backend.Record(trial);
            Check(backend.Cpu==(trial<10),"keep CPU only after a faster trial");
            for(int i=0;i<80;i++)backend.Record(60);
            Check(backend.Cpu==(trial<10),"no backend oscillation");
        }
        foreach(int h in new[]{720,1080,1440,2160})
        {
            int width=h*16/9;
            int mode=h==720?0:h==1080?1:h==1440?4:5;
            Check(VirtualFrames.Format(h,false)==mode && VirtualFrames.Format(h,true)==(h==2160?5:mode+2),
                "MF mode "+h);
            using(var stream=new VirtualFrames(width,h))
            {
                Check(stream.Length==width*h*3/2,"NV12 length "+h);
                Check(!stream.Select(0) && !stream.Select(5) && (h==2160 || !stream.Select(4)),"unsupported mode");
                Check(stream.Select(1) && stream.Length==1382400,"720p fallback");
            }
        }
        using(var output=new VirtualFrames(3840,2160))
        using(var image=new Bitmap(3840,2160))
        {
            using(var draw=Graphics.FromImage(image))draw.Clear(Color.Red);
            var buffer=new byte[output.Length];
            output.Update(1,false);
            Check(!output.Pull(buffer),"4K initial black");
            output.Offer(image,1);
            Check(output.Pull(buffer) && buffer[0]==82 && buffer.Last()==240,"4K complete red NV12");
            Check(output.Select(2) && !output.Pull(new byte[output.Length]),"no previous pixels after mode change");
        }
    }
    static void VirtualOutput()
    {
        var id=new Guid("98f79cd3-346f-478d-8a29-e00742bb3ce8");
        Check(VirtualCameraSession.PipeName(id)=="sTools.Camera.98f79cd3346f478d8a29e00742bb3ce8","wire name");
        Check(!VirtualCameraSession.ValidClient(0,0,0),"deny unknown service");
        Check(!VirtualCameraSession.ValidClient(321,1,321),"deny interactive session");
        Check(!VirtualCameraSession.ValidClient(123,0,321),"deny different process");
        Check(VirtualCameraSession.ValidClient(321,0,321),"Frame Server in isolated session");
        Reject(()=>VirtualCameraSession.Attributes(IntPtr.Zero,id,100,0,1),"session zero");
        Reject(()=>VirtualCameraSession.Attributes(IntPtr.Zero,id,0,1,1),"pid zero");
        Reject(()=>VirtualCameraSession.Attributes(IntPtr.Zero,Guid.Empty,100,1,1),"no channel");
        Reject(()=>VirtualCameraSession.Attributes(IntPtr.Zero,id,100,1,7),"invalid output mode");
        Reject(()=>new VirtualFrames(640,480),"unsupported dimensions");
        foreach(bool agree in new[]{true,false})
        foreach(bool live in new[]{true,false})
        foreach(bool tray in new[]{true,false})
            Check(Tool.MayKeepTray(agree,live,tray)==(agree && live && tray),"explicit background opt-in");
        using(var tile=new Bitmap(2,2,PixelFormat.Format32bppArgb))
        {
            byte[] nv=new byte[6];
            using(var g=Graphics.FromImage(tile))g.Clear(Color.Red);
            VirtualFrames.ConvertFrame(tile,nv,2,2);
            Check(nv.SequenceEqual(new byte[]{82,82,82,82,90,240}),"BT.601 limited-range red");
            using(var g=Graphics.FromImage(tile))g.Clear(Color.FromArgb(0,255,255,255));
            VirtualFrames.ConvertFrame(tile,nv,2,2);
            Check(nv.SequenceEqual(new byte[]{16,16,16,16,128,128}),"alpha becomes black");
            using(var g=Graphics.FromImage(tile))g.Clear(Color.White);
            VirtualFrames.ConvertFrame(tile,nv,2,2);
            Check(nv.SequenceEqual(new byte[]{235,235,235,235,128,128}),"limited-range white");
            Reject(()=>VirtualFrames.ConvertFrame(tile,nv,3,2),"odd NV12");
            Reject(()=>VirtualFrames.ConvertFrame(tile,new byte[4],2,2),"short NV12");
            var wide=new byte[24];
            VirtualFrames.ConvertFrame(tile,wide,8,2);
            Check(wide[0]==16 && wide[3]>160 && wide[7]==16,"letterbox, no stretch");
        }
        using(var producer=new VirtualFrames(1280,720))
        using(var frame=new Bitmap(1280,720))
        {
            byte[] data=new byte[producer.Length];
            using(var g=Graphics.FromImage(frame))g.Clear(Color.Red);
            producer.Update(1,false);
            producer.Offer(frame,1);
            Check(!producer.Pull(data) && data[0]==16,"idle sender does not encode");
            Check(producer.NeedsFrame,"new demand");
            producer.Offer(frame,1);
            Check(!producer.NeedsFrame,"one conversion per pull");
            Check(producer.Pull(data) && data[0]==82 && data.Last()==240,"new output frame");
            producer.Update(2,true);
            Check(!producer.Pull(data) && data[0]==16 && data.Last()==128,"black shortcut immediately invalidates");
            producer.Update(3,false);
            producer.Offer(frame,1);
            Check(!producer.Pull(data) && data[0]==16,"reject previous background revision");
            producer.Offer(frame,3);
            Check(producer.Pull(data) && data[0]==82,"new background ready");
            Thread.Sleep(280);
            Check(!producer.Pull(data) && data[0]==16,"stale video timeout");
            producer.Offer(frame,3);
            producer.Dispose();
            Check(!producer.Pull(data) && data[0]==16,"shutdown returns no previous pixels");
        }
        var assembly=typeof(Tool).Assembly;
        if(assembly.GetManifestResourceNames().Contains(VirtualSetup.Resource) ||
            assembly.GetManifestResourceNames().Contains(VirtualSetup.Digest))
        {
            Check(VirtualSetup.ReadHash().Length==64,"embedded DLL digest");
            using(var payload=assembly.GetManifestResourceStream(VirtualSetup.Resource))
                Check(payload!=null && payload.Length>4096 && payload.Length<2*1024*1024 &&
                    payload.ReadByte()=='M' && payload.ReadByte()=='Z',"embedded helper PE");
        }
    }
    // Optional synthetic CPU timing. No GUI, driver, ML, or device latency.
    static void Timing()
    {
        foreach(int h in new[]{720,1080,1440,2160})
        {
            int w=h*16/9,count=h==720?48:h==1080?24:12;
            var cpu=new CpuEnhance();
            var meter=new AutoExposure();
            var settings=new Adjustment{Temporal=42,Auto=true,AutoWhite=true,Protect=true,ProtectSkin=true,
                Noise=43,Detail=35,Contrast=5,Saturation=9,Shadows=16,Highlights=-8};
            var rng=new Random(25);
            var raw=new byte[w*h*3];
            for(int i=0;i<raw.Length;i++)raw[i]=(byte)(92+rng.Next(-8,9));
            var nv=new byte[w*h*3/2];
            var measurements=new double[count];
            for(int j=-3;j<count;j++)
            {
                long t=Stopwatch.GetTimestamp();
                using(var frame=VideoInput.Convert24(raw,w,h,w*3,true,true,0,100))
                {
                    cpu.Apply(frame,settings,meter.Analyze(frame,(j+3)*17,settings,0));
                    VirtualFrames.ConvertFrame(frame,nv,w,h);
                    if(j>=0)measurements[j]=1000.0*(Stopwatch.GetTimestamp()-t)/Stopwatch.Frequency;
                }
            }
            Array.Sort(measurements);
            Console.WriteLine("{0}p RGB24, CPU tone and NV12 ({1} frames): mean {2:F2}, median {3:F2}, p95 {4:F2} ms",
                h,count,measurements.Average(),measurements[count/2],measurements[(int)Math.Ceiling(count*.95)-1]);
        }
    }
    // An explicit online check. Keep large files out of normal CI and
    // discard each one as soon as the real download and cache paths pass.
    static void CheckDownloads(string root)
    {
        string folder=Path.Combine(root,"fresh-models");
        var assets=CameraTable.Features.SelectMany(item=>CameraAssets.For(item.Flag))
            .Concat(new[]{VisionModel.Palm,VisionModel.Hand}).Distinct().OrderBy(x=>x.SizeBytes);
        int failures=0;
        foreach(var asset in assets)
        {
            try
            {
                int last=-1;
                asset.Fetch(folder,CancellationToken.None,x=>last=x);
                Check(last==100 && asset.Installed(folder),"network digest "+asset.FileName);
                asset.Fetch(folder,CancellationToken.None,x=>{throw new Exception("redownload of a valid file");});
                File.Delete(Path.Combine(folder,asset.FileName));
                Check(!Directory.EnumerateFiles(folder).Any(),"download residue "+asset.FileName);
                Console.WriteLine("OK {0} {1}",asset.FileName,asset.SizeBytes);
            }
            catch(Exception e)
            {
                failures++;
                Console.Error.WriteLine("ERROR {0} {1} {2}",asset.FileName,e.GetType().Name,e.Message);
            }
        }
        Check(failures==0,"model download failures "+failures);
    }
    [STAThread]
    static void Main(string[] args)
    {
        string path=Path.Combine(Path.GetTempPath(),"sTools-camera-"+Guid.NewGuid());
        Directory.CreateDirectory(path);
        try
        {
            if(args.Contains("--downloads")){CheckDownloads(path);return;}
            Geometry();Gestures();Filters(path);VirtualOutput();AdapterSelection();
            CameraControlChecks();CameraSharing();Quality(null);
            if(args.Contains("--timing"))Timing();
            if(Environment.OSVersion.Platform==PlatformID.Win32NT)NativeAttributes();
            if(args.Contains("--settings"))Tool.CheckSettings(path,Check);
            if(args.Contains("--gpu"))
            {
                NativeGpu(path);
                using(var gpu=new GpuEnhance())Quality(gpu);
            }
            Console.WriteLine("MediaCamera OK · "+checks+" checks");
        }
        finally { Directory.Delete(path,true); }
    }
}

// Optional WinForms test. Isolates camera.json and never opens a device.
partial class Tool
{
    internal static void CheckSettings(string path,Action<bool,string> expect)
    {
        string one=Path.Combine(path,"test1.png"),two=Path.Combine(path,"test2.png");
        using(var form=new Tool(path))
        {
            form.Show();
            expect(!form.keepTray.Checked && form.broadcast==null && !form.shareStudio.Checked && form.studio==null,
                "no background mode or Studio sharing by default");
            form.shareStudio.Checked=true;
            expect(form.studio==null,"no listener unless camera active");
            form.qualityMode.SelectedIndex=1;
            form.targetMode.SelectedIndex=3;
            form.SetEffect(Effect.Telemetry,false);
            var options=new CameraOptions();
            form.SetResolutionOptions(options);
            expect(!form.Selected(Effect.Telemetry) && options.PrioritizeQuality && options.TargetHeight==2160,
                "quality, dimensions, telemetry independent");
            form.Size=form.MinimumSize;
            form.ShowTelemetry("1920 × 1080 → 3840 × 2160  ·  микрофон","вход 59,8  ·  экран 59,1 к/с  ·  7,9 мс");
            expect(form.stats.Text.Contains(Environment.NewLine) && form.stats.Height>32,"visible two-line telemetry");
            form.ShowTelemetry("","");
            expect(!form.stats.Visible,"telemetry off");
            form.RefreshTelemetry();
            expect(form.stats.Visible,"idle indicator");
            form.keepTray.Checked=true;
            form.devices.Set(new[]{"Test camera"},0);
            form.rate.SelectedIndex=form.size.SelectedIndex=1;
            form.mirror.Checked=false;form.engine.SelectedIndex=form.ai.SelectedIndex=1;
            form.orientation.SelectedIndex=2;form.zoom.SelectedIndex=3;
            form.config.Photos.Add(one);form.config.Photos.Add(two);
            form.PhotoList(1);
            form.mode.SelectedIndex=(int)Backdrop.Picture;
            form.blur.Value=79;
            form.cover.Checked=form.palm.Checked=form.fist.Checked=form.victory.Checked=form.shush.Checked=form.horns.Checked=true;
            form.waitCover.Value=5;form.waitPalm.Value=50;form.waitShush.Value=26;
            form.waitVictory.Value=8;form.waitHorns.Value=37;form.waitFist.Value=27;
            form.exposure.Value=-10;form.saturation.Value=12;form.auto.Checked=false;
            var shutter=new VideoInput.Setting{Index=VideoInput.Setting.Exposure,Min=-14,Max=0,Step=1,Current=-7,
                Name="Test control",Default=-6,SupportsAuto=true,SupportsManual=true};
            var power=new VideoInput.Setting{Index=VideoInput.Setting.Flicker,Min=0,Max=2,Step=1,Current=0,
                Name="Test frequency",SupportsManual=true};
            int writes=0;
            foreach(var item in new[]{shutter,power})
            {
                item.Read=delegate{};
                item.Apply=(value,automatic)=>{item.Current=value;item.Auto=automatic;writes++;};
            }
            var sat=new VideoInput.Setting{Index=3,Min=0,Max=128,Step=1,Current=64,
                Name="Насыщенность",SupportsManual=true};
            var focus=new VideoInput.Setting{Index=16,Min=0,Max=8,Step=1,Current=0,
                Name="Фокус",SupportsManual=true};
            form.SelectTab(0);
            form.HardwarePanel(new[]{shutter,power,sat,focus,focus,sat},60);
            expect(form.hardware.Count==4 && !form.pages[4].Expanded && form.saturation.Visible,"only software correction visible");
            form.SelectTab(4);
            expect(!form.saturation.Visible && form.pages[4].Expanded &&
                form.pages[4].Body.Controls.OfType<MediaSlider>().Count(x=>x.Text==sat.Name)==1 &&
                form.pages[4].Body.Controls.OfType<MediaSlider>().Count(x=>x.Text==focus.Name)==1,"one slider per sensor control");
            form.SelectTab(0);
            expect(form.saturation.Visible && form.saturation.Value==12 && !form.pages[4].Expanded,"back to corrections preserves color");
            expect(form.AntiFlickerMode==0 && writes==0,"no implicit hardware edits");
            form.SetAntiFlicker(1);expect(form.AntiFlickerMode==1 && writes==1,"50 Hz");
            form.SetAntiFlicker(2);expect(form.AntiFlickerMode==2 && writes==2,"60 Hz");
            form.SetAntiFlicker(5);expect(form.AntiFlickerMode==2 && writes==2,"unsupported frequency rejected");
            form.ApplyHardware(shutter,-1,false,false);
            expect(!shutter.Auto && shutter.Current==-6,"manual exposure clamped to 60fps");
            form.ApplyHardware(shutter,-7,true,false);
            expect(shutter.Auto && shutter.Current==-7,"automatic exposure");
            form.ClearHardware();form.SetAntiFlicker(0);
            expect(form.AntiFlickerMode==-1 && writes==4,"stale property ignored");
            power.Current=0;shutter.Auto=false;
            form.HardwarePanel(new[]{shutter,power},60);
            expect(form.AntiFlickerMode==2 && writes==6 && shutter.Auto,"restore per-device controls");
            form.Hide(); // flush the debounce timer before it has fired
            expect(File.Exists(form.SettingsFile),"settings flushed when hidden");
        }
        using(var form=new Tool(path))
        {
            expect(form.config.Device=="Test camera" && form.size.SelectedIndex==1 && form.rate.SelectedIndex==1,
                "device and 60 Hz choice");
            expect(!form.mirror.Checked && form.engine.SelectedIndex==1 && form.ai.SelectedIndex==1 &&
                form.orientation.SelectedIndex==2 && form.zoom.SelectedIndex==3,"geometry and backend");
            expect(form.mode.SelectedIndex==(int)Backdrop.Picture && form.photos.SelectedIndex==1 &&
                form.config.Photos.SequenceEqual(new[]{one,two}) && form.blur.Value==79,"background and path order");
            expect(form.cover.Checked && form.palm.Checked && form.fist.Checked &&
                form.victory.Checked && form.shush.Checked && form.horns.Checked,"six visual gesture switches");
            expect(form.waitCover.Value==5 && form.waitPalm.Value==50 && form.waitShush.Value==26 &&
                form.waitVictory.Value==8 && form.waitHorns.Value==37 && form.waitFist.Value==27,"independent delays after reopening");
            expect(form.exposure.Value==-10 && form.saturation.Value==12 && !form.auto.Checked &&
                form.improve.Checked && form.preset.SelectedIndex==6,"manual controls");
            expect(form.config.Controls["Test camera / Test control"].Auto,"hardware setting");
            expect(form.session==null && !form.hidden && form.broadcast==null && form.liveIcon==null,"no automatic capture or broadcast");
            expect(form.keepTray.Checked && form.shareStudio.Checked && form.studio==null,
                "retain explicit preferences without automatic capture");
            expect(form.config.Controls["Test camera / Test frequency"].Value==2,"flicker saved");
            expect(!form.Selected(Effect.Telemetry) && form.qualityMode.SelectedIndex==1 && form.ResolutionHeight==2160,
                "quality priority saved independently of requested camera mode");
            form.SetEffect(Effect.Telemetry,true);
            form.qualityMode.SelectedIndex=0;
            form.size.SelectedIndex=0;
            form.preset.SelectedIndex=4;
            form.RemovePicture();
        }
        using(var form=new Tool(path))
        {
            expect(form.Selected(Effect.Telemetry) && form.size.SelectedIndex==0 && form.rate.SelectedIndex==1 &&
                form.qualityMode.SelectedIndex==0 && form.ResolutionHeight==2160,"requested 720p60 persists");
            expect(form.preset.SelectedIndex==4 && form.exposure.Value==15 && form.detail.Value==16 && form.auto.Checked,
                "night preset after restart");
            expect(form.photos.SelectedIndex==0 && form.config.Photos.Count==1 && form.config.Photos[0]==one,
                "background removal after restart");
        }
    }
}

// Exercise IAMStreamConfig's native VIDEOINFOHEADER layout without a device.
public sealed partial class VideoInput
{
    sealed class ModePin : StreamConfig
    {
        public int Current=-1,Sets;
        public bool Unknown,Reject,Smaller;
        public int[] Actual={666667,333333};
        public readonly Guid Info=new Guid("05589F80-C356-11CE-BF01-00AA0055595A");
        public int GetNumberOfCapabilities(out int count,out int size)
        {count=Actual.Length;size=128;return 0;}
        public int GetStreamCaps(int index,out IntPtr ptr,IntPtr caps)
        {
            Marshal.WriteInt64(caps,104,333333);
            Marshal.WriteInt64(caps,112,333333);
            ptr=Create(index,333333);return 0;
        }
        IntPtr Create(int index,int interval)
        {
            var m=new Media {format=Info,length=88,data=Marshal.AllocCoTaskMem(88),
                subtype=new Guid(index==0?"47504A4D-0000-0010-8000-00AA00389B71":"32595559-0000-0010-8000-00AA00389B71")};
            Marshal.WriteInt64(m.data,40,interval);
            Marshal.WriteInt32(m.data,52,2560);Marshal.WriteInt32(m.data,56,1440);
            Marshal.WriteInt32(m.data,64,index);
            IntPtr ptr=Marshal.AllocCoTaskMem(Marshal.SizeOf(typeof(Media)));
            Marshal.StructureToPtr(m,ptr,false);return ptr;
        }
        public int SetFormat(IntPtr ptr)
        {
            int index=Marshal.ReadInt32(((Media)Marshal.PtrToStructure(ptr,typeof(Media))).data,64);
            Sets++;
            if(Reject && index==0)return -1;
            Current=index;return 0;
        }
        public int GetFormat(out IntPtr ptr)
        {
            ptr=Unknown?IntPtr.Zero:Create(Current,Actual[Current]);
            if(!Unknown && Smaller && Current==0)
            {
                var m=(Media)Marshal.PtrToStructure(ptr,typeof(Media));
                Marshal.WriteInt32(m.data,52,1920);Marshal.WriteInt32(m.data,56,1080);
            }
            return Unknown?-1:0;
        }
    }
    VideoInput(ModePin pin){ChooseMode(pin,pin.Info,30,1440,false);}
    internal static void VerifyPin(Action<bool,string> check)
    {
        var pin=new ModePin();
        using(var input=new VideoInput(pin))
            check(pin.Current==1 && pin.Sets==2,"driver silently reduced 30 to 15; use working alternative");
        pin=new ModePin{Actual=new[]{333333,333333}};
        using(var input=new VideoInput(pin))
        {
            check(pin.Current==0 && pin.Sets==1 && input.alternate,"one choice on a working profile");
            input.ChooseMode(pin,pin.Info,30,1440,false);
            check(pin.Current==1,"decoder fallback uses another encoding");
        }
        pin=new ModePin{Smaller=true,Actual=new[]{333333,333333}};
        using(var input=new VideoInput(pin))check(pin.Current==1,"readback 1080p despite accepted 1440p");
        pin=new ModePin{Unknown=true};
        using(var input=new VideoInput(pin))check(pin.Current==0 && pin.Sets==1,"optional readback rejected");
        pin=new ModePin{Reject=true};
        using(var input=new VideoInput(pin))check(pin.Current==1,"SetFormat failed");
        pin=new ModePin{Actual=new[]{500000,666667,666667,666667}};
        using(var input=new VideoInput(pin))check(pin.Current==0 && pin.Sets==4,"bounded probes restore best mode");
    }
}
