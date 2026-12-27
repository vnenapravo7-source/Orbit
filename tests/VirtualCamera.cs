using System;
using System.Collections.Generic;
using System.Drawing;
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
        internal override int Create(out IntPtr camera)
        {
            camera=At=="Create" || At=="EmptyCamera"?IntPtr.Zero:Camera;
            return Step("Create");
        }
        internal override void Configure(IntPtr camera,Guid id,uint mode)
        {
            Handle(camera);ChannelId=id;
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
            Handle(camera);if(sink!=Sink)BadPointer++;
            Count++;
            if(Entered!=null){Entered.Set();if(!Resume.WaitOne(3500))return unchecked((int)0x800705b4);}
            return Step("Start");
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
        var complete="COM Startup Create Configure Callback Start Publish Stop Shutdown Release Detach Finish Uninit".Split(' ');
        foreach(string at in complete.Concat(new[]{"EmptyCamera","EmptySink","-"}))
        {
            var device=new FakeMedia {At=at};
            int faults=0;
            string message=device.Run(Guid.NewGuid(),0,()=>false,code=>faults++,device.PublishFrames);
            Check((at=="-")==String.IsNullOrEmpty(message),"diagnostic at "+at);
            if(at!="-")Check(message.Contains("0x80004003") && !message.Contains("Object reference") &&
                !message.Contains("Ссылка на объект"),"HRESULT at "+at);
            Check(device.BadPointer==0,"wrong interface at "+at);
            var expected=complete.Take(7).TakeWhile(s=>s!=at && !(s=="Configure" && at=="EmptyCamera") &&
                !(s=="Start" && at=="EmptySink")).ToList();
            int entry=Array.IndexOf(complete,at);
            if(entry>=0 && entry<=6)expected.Add(at);
            if(expected.Contains("Publish"))expected.Add("Stop");
            if(expected.Contains("Configure")){expected.Add("Shutdown");expected.Add("Release");}
            if(expected.Contains("Start"))expected.Add("Detach");
            if(expected.Contains("Create"))expected.Add("Finish");
            if(expected.Contains("Startup"))expected.Add("Uninit");
            Check(device.Calls.SequenceEqual(expected),at+" order "+String.Join(",",device.Calls));
            if(device.Events!=null)
            {
                device.Events.Invoke(IntPtr.Zero);
                Check(faults==0,"shutdown left callback attached");
            }
        }
        foreach(string step in new[]{"Startup","Configure","Callback","Start","Publish"})
        {
            var instance=new FakeMedia {Cancel=step};
            string result=instance.Run(Guid.NewGuid(),4,()=>instance.Cancelled,code=>{},instance.PublishFrames);
            Check(result==null && instance.Count==0 && instance.Calls.Last()=="Uninit","cancellation "+step);
            if(step!="Publish")Check(!instance.Calls.Contains("Publish"),"published after cancellation "+step);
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

    static void Frames()
    {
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
            Check(!output.Pull(frame),"initial black");
            output.Offer(tile,1);
            Check(output.Pull(frame) && frame[1280*360+640]>180,"synthetic image");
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
    [MTAThread]
    static void Main(string[] args)
    {
        Setup();Lifecycle();Frames();
        if(Environment.OSVersion.Platform==PlatformID.Win32NT)
        {
            MediaEvents();
            Workers();
        }
        Console.WriteLine("Virtual camera OK · "+checks+" checks");
    }
}
