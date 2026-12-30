using System;
using System.Collections.Generic;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

// No MFCreateVirtualCamera, service start, camera enumeration, registry changes
// or elevation. The last tests use only in-memory Media Foundation objects.
static class VirtualCameraTests
{
    static int checks;
    static void Check(bool ok,string condition)
    {
        if(!ok)throw new Exception(condition);
        checks++;
    }

    sealed class FakeMedia : VirtualMedia
    {
        internal readonly List<string> Calls=new List<string>();
        internal string At,Cancel;
        internal bool Cancelled;
        internal readonly IntPtr Camera=new IntPtr(61),Sink=new IntPtr(83);
        internal int BadPointer,Count;
        internal Guid ChannelId;
        internal readonly List<Guid> Channels=new List<Guid>();
        internal readonly List<uint> Modes=new List<uint>();
        internal readonly List<bool> Defaults=new List<bool>();
        internal bool LocalProbe=true;
        internal int Failure;
        internal VirtualVideoEvents Events;
        internal ManualResetEvent Entered,Resume;
        int Step(string step)
        {
            Calls.Add(step);
            if(step==Cancel)Cancelled=true;
            return step==At?Pointer:0;
        }
        void Handle(IntPtr value)
        {
            if(value!=Camera)BadPointer++;
        }
        internal override int Initialize(){return Step("COM")<0?Pointer:1;}
        internal override int Startup(){return Step("Startup");}
        internal override int Support(){return Step("Support");}
        internal override string Probe(Guid id,uint mode)
        {
            VirtualCameraTests.Check(id==ChannelId && mode==Modes.Last(),"probe uses requested session");
            ProbeSucceeded=LocalProbe;
            Step("Probe");return "Локальная проверка DLL";
        }
        internal override int Create(bool systemDefaults,out IntPtr camera)
        {
            Defaults.Add(systemDefaults);
            camera=At=="Create" || At=="EmptyCamera"?IntPtr.Zero:Camera;
            return Step("Create");
        }
        internal override void Configure(IntPtr camera,Guid id,uint mode)
        {
            Handle(camera);ChannelId=id;Channels.Add(id);Modes.Add(mode);
            VirtualMedia.Check(Step("Configure"),"Format");
        }
        internal override IntPtr Callback(VirtualVideoEvents sink)
        {
            Events=sink;
            VirtualMedia.Check(Step("Callback"),"Callback");
            return At=="EmptySink"?IntPtr.Zero:Sink;
        }
        internal override int Start(IntPtr camera,IntPtr sink)
        {
            Handle(camera);if(sink!=Sink && sink!=IntPtr.Zero)BadPointer++;
            if(Entered!=null){Entered.Set();if(!Resume.WaitOne(3500))return unchecked((int)0x800705b4);}
            int hr=Step(sink==IntPtr.Zero?"Direct":"Start");
            if(Failure!=0 && sink!=IntPtr.Zero)hr=Failure;
            if(hr>=0)Count++;
            return hr;
        }
        internal override int Stop(IntPtr camera){Handle(camera);Count--;return Step("Stop");}
        internal override int Shutdown(IntPtr camera){Handle(camera);return Step("Shutdown");}
        internal override void Release(IntPtr obj)
        {
            if(obj!=Camera && obj!=Sink)BadPointer++;
            VirtualMedia.Check(Step(obj==Camera?"Release":"Detach"),"Release");
        }
        internal override int Finish(){return Step("Finish");}
        internal override void Uninitialize(){VirtualMedia.Check(Step("Uninit"),"COM");}
        internal void PublishFrames(){VirtualMedia.Check(Step("Publish"),"Data");}
    }
    static void Lifecycle()
    {
        var complete="COM Startup Support Create Configure Callback Start Publish Stop Shutdown Release Detach Finish Uninit".Split(' ');
        foreach(string at in complete.Concat(new[]{"EmptyCamera","EmptySink","-"}))
        {
            var device=new FakeMedia {At=at};
            int faults=0;
            string message=device.Run(Guid.NewGuid(),0,()=>false,code=>faults++,device.PublishFrames);
            Check((at=="-")==String.IsNullOrEmpty(message),"diagnostic at "+at);
            if(at!="-")Check(message.Contains("0x80004003") && !message.Contains("Object reference") &&
                !message.Contains("Ссылка на объект"),"HRESULT at "+at);
            Check(device.BadPointer==0,"wrong interface at "+at);
            Check(device.RetryWithoutEvents==(at=="Start"),"retry only synchronous Start(E_POINTER) at "+at);
            var expected=complete.Take(8).TakeWhile(s=>s!=at && !(s=="Configure" && at=="EmptyCamera") &&
                !(s=="Start" && at=="EmptySink")).ToList();
            int entry=Array.IndexOf(complete,at);
            if(entry>=0 && entry<=7)expected.Add(at);
            if(expected.Contains("Publish"))expected.Add("Stop");
            if(expected.Contains("Configure")){expected.Add("Shutdown");expected.Add("Release");}
            if(expected.Contains("Start"))expected.Add("Detach");
            if(expected.Contains("Support"))expected.Add("Finish");
            if(expected.Contains("Startup"))expected.Add("Uninit");
            Check(device.Calls.SequenceEqual(expected),at+" order "+String.Join(",",device.Calls));
            if(device.Events!=null)
            {
                device.Events.Invoke(IntPtr.Zero);
                Check(faults==0,"shutdown left callback attached");
            }
        }
        foreach(string step in new[]{"Startup","Support","Configure","Callback","Start","Publish"})
        {
            var instance=new FakeMedia {Cancel=step};
            string result=instance.Run(Guid.NewGuid(),4,()=>instance.Cancelled,code=>{},instance.PublishFrames);
            Check(result==null && instance.Count==0 && instance.Calls.Last()=="Uninit","cancellation "+step);
            if(step!="Publish")Check(!instance.Calls.Contains("Publish"),"published after cancellation "+step);
        }
        foreach(string at in new[]{"Shutdown","Release","Detach","Finish","Uninit"})
        {
            var failed=new FakeMedia{Failure=VirtualMedia.Pointer,At=at};
            var failure=failed.Run(Guid.NewGuid(),4,()=>false,code=>{},failed.PublishFrames);
            Check(failure!=null && !failed.RetryWithoutEvents,"no retry on teardown failure "+at);
        }
        var error=VirtualMedia.Describe(new NullReferenceException(),"UI");
        Check(error.StartsWith("UI") && error.Contains("sTools"),"distinguish CLR null reference");
        Check(VirtualMedia.Explain(VirtualMedia.Publish,unchecked((int)0x80070005)).Contains("Windows"),
             "privacy denied");
        Check(VirtualMedia.Explain(VirtualMedia.Channel,unchecked((int)0x80070005)).Contains("FrameServer"),
             "channel permission denied");
        Check(VirtualMedia.Categories.Length==3 && !VirtualMedia.Categories.Contains(Guid.Empty) &&
            VirtualMedia.Categories.Distinct().Count()==3,"explicit default categories");
    }

    static void Setup()
    {
        const string file=@"C:\Program Files\sTools Camera\sTools.CameraSource.dll";
        Check(VirtualSetup.IsSource(file,file) && VirtualSetup.IsSource(
            @"C:\Program Files\sTools Camera\sTools.CameraSource.B.dll",file),"update accepts both trusted slots");
        for(char name='B';name<='H';name++)
            Check(VirtualSetup.IsSource(file.Replace(".dll","."+name+".dll"),file),"protected DLL slot "+name);
        foreach(string other in new[]{null,"",file+".other",file+@"\..\evil.dll",@"C:\Users\user\sTools.CameraSource.B.dll",
            file.Replace(".dll",".I.dll"),file.Replace(".dll",".A.dll"),file.Replace(".dll",".BB.dll"),
            file.Replace(".dll",".c.dll"),file.Replace(".dll",".C.dll:stream")})
            Check(!VirtualSetup.IsSource(other,file),"reject unrelated registration");
        for(int i=1;i<=8;i++)Check(VirtualSetup.Explain(0x5300+i).Contains("530"+i),"setup error stage");
        Check(!VirtualSetup.Explain(0x5304).Contains("программы видеосвязи") &&
            VirtualSetup.Explain(unchecked((int)0x80070020)).Contains("служба Windows"),"no invented client on access denial");
        foreach(VirtualSetup.Availability state in Enum.GetValues(typeof(VirtualSetup.Availability)))
        {
            int calls=0;
            bool refused=false;
            try { VirtualSetup.RemoveForUninstall(state, action=>{
                Check(action==VirtualSetup.Action.Remove,"only remove during uninstall");
                ++calls;
            }); }
            catch(InvalidOperationException){refused=true;}
            bool ours=state==VirtualSetup.Availability.Ready || state==VirtualSetup.Availability.Outdated;
            Check(calls==(ours?1:0) && refused==(!ours && state!=VirtualSetup.Availability.Missing),
                "safe catalog uninstall for "+state);
        }
        bool cancelled=false;
        try { VirtualSetup.RemoveForUninstall(VirtualSetup.Availability.Ready,
                action=>{throw new OperationCanceledException();}); }
        catch(OperationCanceledException){cancelled=true;}
        Check(cancelled,"declined system removal must cancel the catalog action");
        string digest=VirtualSetup.ReadHash();
        Check(digest.Length==64 && digest.All(Uri.IsHexDigit),"embedded source hash");
        using(var setup=typeof(VirtualSetup).Assembly.GetManifestResourceStream(VirtualSetup.Resource))
            Check(setup!=null && setup.Length>=4096 && setup.Length<=2*1024*1024,"embedded helper");
        foreach(VirtualSetup.Availability state in Enum.GetValues(typeof(VirtualSetup.Availability)))
            foreach(VirtualSetup.Action operation in Enum.GetValues(typeof(VirtualSetup.Action)))
            {
                string verb=null;
                try{verb=VirtualSetup.Verb(state,operation);}
                catch(InvalidOperationException){verb=null;}
                string key=state+" "+operation;
                string expected=key=="Missing Install"?"--install":key=="Outdated Update"?"--update":
                    key=="Ready Remove" || key=="Outdated Remove"?"--remove":null;
                Check(verb==expected,key);
            }
    }

    // Thin stripes reveal point sampling and incorrect pixel centres. A
    // downscale must integrate the whole footprint, including partial edges.
    static void SmallerCalls()
    {
        foreach(int from in new[]{24,16,12,8})
        foreach(int size in new[]{6,8,12,16}.Where(x=>x<from))
        using(var tile=new Bitmap(from,from))
        {
            for(int y=0;y<from;y++)for(int x=0;x<from;x++)
                tile.SetPixel(x,y,((x+2*y)%3)==0 ? Color.White : Color.FromArgb(0,255,0,0));
            var nv=new byte[size*size*3/2];
            VirtualFrames.ConvertFrame(tile,nv,size,size);
            for(int y=0;y<size;y++)for(int x=0;x<size;x++)
            {
                int energy=0;
                for(int yy=y*from;yy<(y+1)*from;yy++)
                for(int xx=x*from;xx<(x+1)*from;xx++)
                    if((xx/size+2*(yy/size))%3==0)energy+=255;
                int expected=16+(220*((energy+from*from/2)/(from*from))+128)/256;
                Check(Math.Abs(nv[y*size+x]-expected)<=1,"virtual call "+from+" to "+size+
                    " at "+x+","+y+" expected "+expected+" got "+nv[y*size+x]);
            }
            Check(nv.Skip(size*size).All(v=>v==128),"invisible red must not tint video");
        }
    }
    // Independent scalar reference, including transparent edges, cropped
    // fractional weights, black bars and interleaved chroma.
    static void ColourAccuracy(int fromW,int fromH,int w,int h)
    {
        var noise=new Random(fromW*107+fromH);
        var expected=new byte[w*h*3/2];
        using(var tile=new Bitmap(fromW,fromH))
        {
            for(int y=0;y<fromH;y++)for(int x=0;x<fromW;x++)
                tile.SetPixel(x,y,Color.FromArgb(noise.Next(256),noise.Next(256),noise.Next(256),noise.Next(256)));
            var frame=new byte[expected.Length];
            VirtualFrames.ConvertFrame(tile,frame,w,h);
            var box=MediaView.Fit(tile.Size,new Rectangle(0,0,w,h));
            int area=fromW*fromH;
            for(int y=0;y<h;y+=2)for(int x=0;x<w;x+=2)
            {
                int r=0,g=0,b=0;
                for(int yy=y;yy<y+2;yy++)for(int xx=x;xx<x+2;xx++)
                {
                    int rr=0,gg=0,bb=0;
                    if(box.Contains(xx,yy))
                    {
                        for(int j=0;j<fromH;j++)for(int i=0;i<fromW;i++)
                        {
                            var p=tile.GetPixel(((xx-box.X)*fromW+i)/box.Width,((yy-box.Y)*fromH+j)/box.Height);
                            rr+=(p.A*p.R+127)/255;gg+=(p.A*p.G+127)/255;bb+=(p.A*p.B+127)/255;
                        }
                        rr=(rr+area/2)/area;gg=(gg+area/2)/area;bb=(bb+area/2)/area;
                    }
                    expected[yy*w+xx]=(byte)(16+(66*rr+129*gg+25*bb+128)/256);
                    r+=rr;g+=gg;b+=bb;
                }
                int k=w*h+w*y/2+x;
                expected[k]=(byte)(128+((-38*r-74*g+112*b+512)>>10));
                expected[k+1]=(byte)(128+((112*r-94*g-18*b+512)>>10));
            }
            Check(frame.SequenceEqual(expected),"colour and alpha "+fromW+"x"+fromH+" to "+w+"x"+h);
        }
    }
    static void Benchmark()
    {
        using(var frame=new Bitmap(3840,2160))
        {
            using(var g=Graphics.FromImage(frame))
                for(int i=0;i<3840;i+=16)g.FillRectangle(i%32==0?Brushes.Blue:Brushes.Red,i,0,16,2160);
            foreach(int h in new[]{720,1080,1440,2160})
            {
                int w=h*16/9;
                var nv=new byte[w*h*3/2];
                var ms=new List<double>();
                for(int i=0;i<16;i++)
                {
                    var t=Stopwatch.StartNew();
                    VirtualFrames.ConvertFrame(frame,nv,w,h);
                    if(i>=3)ms.Add(t.Elapsed.TotalMilliseconds);
                }
                ms.Sort();
                Console.WriteLine("2160p to {0}p NV12 median {1:F2} ms, max {2:F2} ms",h,ms[6],ms.Last());
                Check(nv[0]==41 && nv[w-1]==82,"retain outer edges");
            }
        }
    }
    static void Frames()
    {
        var stats=new CameraDelivery();
        int now=Int32.MaxValue-500;
        stats.Reset(now);
        for(int i=0;i<60;i++)stats.Written(i!=59,i<41);
        Check(stats.Read(now+300)=="","warm-up window");
        string line=stats.Read(unchecked(now+1000));
        Check(line.Contains("Новые 41") && line.Contains("Повторы 18") && line.Contains("Чёрные 1"),
            "delivered frames distinct from repeats and placeholders");
        Check(Tool.OutputDescription(2160,30,1080,true,line).Contains("чёрный кадр") &&
            !Tool.OutputDescription(2160,30,1080,true,line).Contains("Новые 41"),"hidden status");
        Check(Tool.OutputDescription(1440,60,720,false,line).Contains("Запрос 720p"),"call mode");
        Check(stats.Read(unchecked(now+2000)).Contains("Нет запросов"),"paused consumer");
        stats.Reset(0);
        Check(stats.Read(500)=="","renegotiation clears previous rate");
        var full=new Size(1920,1080);
        Check(VirtualFrames.ResolveHeight(0,720,full)==1080,"use actual physical size");
        Check(VirtualFrames.ResolveHeight(0,1080,new Size(1440,1080))==1080,"retain non-widescreen");
        Check(VirtualFrames.ResolveHeight(0,1080,new Size(2560,1200))==1440,"wide input");
        Check(VirtualFrames.ResolveHeight(0,1440,Size.Empty)==1440,"capture fallback");
        foreach(int h in new[]{720,1080,1440,2160})
        {
            Check(VirtualFrames.ResolveHeight(h,720,full)==h,"explicit target "+h);
            foreach(bool fast in new[]{true,false})
            {
                var format=VirtualFrames.Format(h,fast);
                Check(format<=6 && ((format&2)>0)==(fast && h<2160),"rate "+h+" "+fast);
            }
            using(var output=new VirtualFrames(h*16/9,h))
            {
                Check(!output.Select(0) && !output.Select(5),"invalid dimensions");
                Check(output.Height==h,"initial preferred height");
                foreach(int value in new[]{4,1,2,3,1})
                {
                    int wanted=new[]{720,1080,1440,2160}[value-1];
                    Check(output.Select(value)==(wanted<=h),"negotiated smaller mode");
                    Check(output.Height<=h && output.Length==output.Height*output.Height*16/9*3/2,"format buffer");
                }
            }
        }
        using(var tile=new Bitmap(4,4))
        using(var output=new VirtualFrames(1280,720))
        {
            using(var g=Graphics.FromImage(tile))g.Clear(Color.White);
            var frame=new byte[output.Length];
            output.Update(1,false);
            bool fresh;
            Check(!output.Pull(frame,out fresh) && !fresh,"initial black");
            output.Offer(tile,1);
            Check(output.Pull(frame,out fresh) && fresh && frame[1280*360+640]>180,"synthetic image");
            Check(output.Pull(frame,out fresh) && !fresh,"cached copy doesn't count as new");
            output.Offer(tile,1);
            Check(output.Pull(frame,out fresh) && fresh,"new exposure counts even if the image is still");
            output.Detach();
            Check(!output.NeedsFrame && !output.Pull(frame) && frame[1280*360+640]==16,"reconnection cannot reuse pixels");
            output.Offer(tile,1);
            output.Update(1,true);
            output.Update(1,false);
            Check(!output.Pull(frame) && frame[1280*360+640]==16,"privacy change without revision");
            output.Dispose();
            Check(!output.Select(1) && !output.Pull(frame) && !output.NeedsFrame,"closed state");
        }
    }

    [DllImport("mfplat.dll",ExactSpelling=true)] static extern int MFCreateMediaEvent(
        int type,ref Guid extended,int code,IntPtr value,out IntPtr mediaEvent);
    [DllImport("mfplat.dll",ExactSpelling=true)] static extern int MFCreateAsyncResult(
        IntPtr value,IntPtr callback,IntPtr state,out IntPtr result);

    static void MediaEvents()
    {
        var media=new VirtualMedia();
        bool mta=false,mf=false;
        try
        {
            Check(media.Initialize()>=0,"MTA");mta=true;
            Check(media.Startup()>=0,"MFStartup");mf=true;
            Guid key=Guid.Empty;
            foreach(int type in new[]{2,1})
            {
                const int code=unchecked((int)0x80070005);
                int seen=0,status=0;
                var sink=new VirtualVideoEvents(hr=>{seen++;status=hr;});
                IntPtr callback=IntPtr.Zero,value=IntPtr.Zero,result=IntPtr.Zero;
                try
                {
                    callback=media.Callback(sink);
                    Check(callback!=IntPtr.Zero,"non-null callback");
                    Check(MFCreateMediaEvent(type,ref key,code,IntPtr.Zero,out value)>=0 && value!=IntPtr.Zero,"IMFMediaEvent");
                    Check(MFCreateAsyncResult(value,callback,IntPtr.Zero,out result)>=0 && result!=IntPtr.Zero,"IMFAsyncResult");
                    Check(sink.Invoke(result)==0 && sink.Invoke(result)==0,"status callback returned");
                    Check(type==2?seen==0:seen==1 && status==code,"one error per session");
                    sink.Detach();
                    sink.Invoke(IntPtr.Zero);
                    Check(seen==(type==1?1:0),"ignore late notification");
                }
                finally
                {
                    sink.Detach();
                    if(result!=IntPtr.Zero)Marshal.Release(result);
                    if(value!=IntPtr.Zero)Marshal.Release(value);
                    if(callback!=IntPtr.Zero)media.Release(callback);
                    GC.KeepAlive(sink);
                }
            }
        }
        finally
        {
            if(mf)Check(media.Finish()>=0,"MFShutdown");
            if(mta)media.Uninitialize();
        }
    }

    static void Workers()
    {
        foreach(string scenario in new[]{"recovered","denied","failed","local-failure"})
        {
            string error=null;
            bool doubleFailure=scenario=="failed" || scenario=="local-failure";
            var api=new FakeMedia{At=doubleFailure?"Direct":"",LocalProbe=scenario!="local-failure",Failure=scenario=="denied"?
                unchecked((int)0x80070005):VirtualMedia.Pointer};
            using(var output=new VirtualCameraSession(1440,false,s=>{},s=>error=s,api))
            {
                if(scenario=="recovered")
                {
                    Check(SpinWait.SpinUntil(()=>output.Running,3500),"alternate MF publish "+error);
                    Check(output.DisplayName==VirtualMedia.AlternateName && output.DisplayName!=VirtualCameraSession.Name,
                        "show the actual fallback MF device in the call instructions");
                    output.Dispose();
                }
                Check(output.Wait(3500) && api.Count==0 && api.BadPointer==0,"retry finished "+scenario);
                Check(output.CanOfferDirect==(scenario=="failed"),"manual fallback requires a successful probe after two E_POINTER results");
                Check(!output.IsDirect && output.Consent==null,"no automatic DirectShow publication");
                Check(api.Calls.Count(s=>s=="Callback")==1,"one COM event sink");
                if(scenario=="denied")
                {
                    Check(!api.Calls.Contains("Direct") && error.Contains("80070005"),"never retry denied access");
                    continue;
                }
                Check(api.Calls.Count(s=>s=="Direct")==1 && api.Channels.Distinct().Count()==2 &&
                    api.Modes.SequenceEqual(new uint[]{4,4}),"new pipe but same 1440p30 format");
                Check(api.Defaults.SequenceEqual(new[]{false,true}),"second creation requests Windows default categories");
                Check(api.Calls.IndexOf("Uninit")<api.Calls.LastIndexOf("COM"),"old source fully closed first");
                if(doubleFailure)Check(error.Contains("0x80004003") && error.Contains("DLL") && error.Contains("MF 00/00") &&
                    api.Calls.Count(s=>s=="Probe")==1 && api.Calls.LastIndexOf("Release")<api.Calls.IndexOf("Probe") &&
                    api.Calls.LastIndexOf("Finish")>api.Calls.IndexOf("Probe"),"probe only after releasing failed camera");
                else Check(error==null && !api.Calls.Contains("Probe") && api.Calls.Count(s=>s=="Stop")==1,
                    "clean stop of direct session");
            }
        }
        using(var entered=new ManualResetEvent(false))
        using(var resume=new ManualResetEvent(false))
        {
            var blocking=new FakeMedia{Entered=entered,Resume=resume};
            var next=new FakeMedia();
            string error=null;
            using(var old=new VirtualCameraSession(720,false,s=>{},s=>error=s,blocking))
            {
                bool started=entered.WaitOne(3000);
                if(!started)throw new Exception("Test worker never started. "+error);
                old.Dispose();
                using(var output=new VirtualCameraSession(1080,true,s=>{},s=>error=s,next))
                {
                    Check(!SpinWait.SpinUntil(()=>Volatile.Read(ref next.Count)!=0,100),"overlap with earlier Start");
                    resume.Set();
                    Check(old.Wait(3500) && blocking.Count==0,"old instance stopped");
                    Check(SpinWait.SpinUntil(()=>output.Running,3000),"replacement worker "+error);
                    Check(output.TargetHeight==1080 && output.Rate==60 && !output.Connected,"replacement format");
                    Check(blocking.ChannelId!=next.ChannelId && next.ChannelId!=Guid.Empty,"fresh private channel");
                    output.Dispose();
                    Check(output.Wait(3500) && !output.Running && next.Count==0 && error==null,"cancel idle wait "+error);
                }
            }
        }
    }
    static void DirectAccess()
    {
        int notifications=0;
        var consent=new DirectConsent(text=>notifications++);
        var app=new DirectConsent.Viewer(123,456,@"C:\Apps\Call.exe");
        var again=new DirectConsent.Viewer(123,456,app.Path);
        var reused=new DirectConsent.Viewer(123,457,app.Path);
        var other=new DirectConsent.Viewer(124,456,app.Path);
        var changed=new DirectConsent.Viewer(123,456,@"C:\Other\Call.exe");
        Check(!consent.Request(null) && !consent.IsGranted(app),"empty authorization");
        Check(!consent.Request(app) && !consent.Request(again) && notifications==1,"one prompt per pending viewer");
        Check(!consent.Request(other) && !consent.Decide(again,true),"never switch pending identity");
        Check(!consent.IsGranted(app) && consent.Decide(app,false) && !consent.Request(app),"deny blocks retries");
        Check(!consent.Request(other) && consent.Decide(other,true),"explicitly accept new process");
        Check(consent.IsGranted(other) && !consent.IsGranted(app),"one process only");
        Check(!consent.Request(app) && consent.Decide(app,true) && consent.Request(again),"same process reconnects");
        Check(!consent.IsGranted(other) && !consent.IsGranted(reused) && !consent.IsGranted(changed),"check birth time and path");
        consent.Revoke();
        Check(!consent.IsGranted(app) && !consent.Decide(app,true) && consent.Pending==null,"no permission across sessions");
        Check(DirectConsent.AllowedValue(null) && DirectConsent.AllowedValue("Allow") &&
            !DirectConsent.AllowedValue("Deny") && !DirectConsent.AllowedValue("Prompt") && !DirectConsent.AllowedValue(1),
            "privacy policy cannot be overridden");
        var id=Guid.NewGuid();
        Check(DirectRegistration.PipeName(id)!=VirtualCameraSession.PipeName(id),"separate service and direct channels");
        if(Environment.OSVersion.Platform==PlatformID.Win32NT)
        {
            Check(DirectConsent.Identify(0,0)==null && DirectConsent.Identify(12,0)==null,
                "services cannot receive compatibility frames");
            var rules=VirtualCameraSession.Access(true).GetAccessRules(true,true,typeof(System.Security.Principal.SecurityIdentifier));
            Check(rules.Count==2,"direct pipe has no additional service ACL");
        }
    }

    [MTAThread]
    static void Publication()
    {
        var channel=Guid.NewGuid();
        using(var p=CameraPublication.Listen(channel))
        {
            Check(p.Read()==0,"start with no observations");
            for(int i=1;i<=CameraPublication.Phases;i++)
            {
                using(var signal=EventWaitHandle.OpenExisting(CameraPublication.Name(channel,i),
                    System.Security.AccessControl.EventWaitHandleRights.Modify))
                    Check(signal.Set(),"service can report phase "+i);
                Check(p.Read()==(1<<i)-1,"marks are cumulative");
            }
            using(var fresh=CameraPublication.Listen(Guid.NewGuid()))
                Check(fresh.Read()==0,"fresh attempt cannot inherit a mark");
        }
        bool closed=false;
        try{using(var h=EventWaitHandle.OpenExisting(CameraPublication.Name(channel,1))){}}
        catch(WaitHandleCannotBeOpenedException){closed=true;}
        Check(closed,"local probe cannot signal a closed attempt");
        Check(VirtualMedia.PublicationStep(-1,-1).StartsWith("MF –/–."),"restricted permissions are distinct from no calls");
        Check(VirtualMedia.PublicationStep(3,31).StartsWith("MF 03/1F."),"both phase codes are visible first");
        Check(VirtualMedia.PublicationStep(0x801f,0x805f).Contains("NV12"),"live service verified a usable clone");
        Check(VirtualMedia.PublicationStep(0x1f,0x405f).StartsWith("MF 1F/405F.") &&
            VirtualMedia.PublicationStep(0x1f,0x405f).Contains("пустым"),"native pointer and retry stages");
        Check(new VirtualMedia().DeviceName==VirtualCameraSession.Name,"primary device name before startup");
    }

    static void Main(string[] args)
    {
        if(args.Contains("--bench"))Benchmark();
        Setup();Lifecycle();Frames();SmallerCalls();DirectAccess();
        foreach(int size in new[]{12,16,18,24,36,39})ColourAccuracy(size,size,12,12);
        ColourAccuracy(21,13,16,14);
        ColourAccuracy(23,31,20,16);
        ColourAccuracy(24,18,16,10);
        ColourAccuracy(4,8,6,8);
        if(Environment.OSVersion.Platform==PlatformID.Win32NT)
        {
            MediaEvents();
            Publication();
            Workers();
        }
        Console.WriteLine("Virtual camera OK · "+checks+" checks");
    }
}
