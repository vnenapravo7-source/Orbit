using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

// Streaming 10 ms PCM detector. Require two sharp, short, broadband bursts,
// a quiet gap between them and an adaptive noise floor. Never store audio.
sealed class DoubleClap
{
    // At 16 kHz, shifting the analysis window 40 samples costs very little
    // and avoids decisions tied to an arbitrary WASAPI packet boundary.
    readonly ClapWindow[] windows={new ClapWindow(0),new ClapWindow(40),new ClapWindow(80),new ClapWindow(120)};
    readonly long[] votes=new long[4];
    long time,cooldown;
    internal bool Waiting {get;private set;}
    internal bool Samples(short[] data,int count)
    {
        if(count<0 || data!=null && count>data.Length)throw new ArgumentOutOfRangeException();
        bool hit=false;
        for(int offset=0;offset<count;)
        {
            int n=Math.Min(160,count-offset),waiting=0,agree=0;
            time+=n;
            for(int i=0;i<windows.Length;i++)
            {
                if(windows[i].Samples(data,offset,n))votes[i]=time;
                if(votes[i]>0 && time-votes[i]<=3200)agree++;
                if(windows[i].Waiting)waiting++;
            }
            if(agree>=2 && time>=cooldown)
            {
                hit=true;
                cooldown=time+27200;
            }
            Waiting=waiting>=2 && time>=cooldown;
            offset+=n;
        }
        return hit;
    }
}

sealed class ClapWindow
{
    internal ClapWindow(int phase){inWindow=phase;}
    const int Window=160; // mono, 16 kHz
    int inWindow,last,peak,changes,quiet,gap,strong,crossings;
    long energy,high,tick,began,first=-1000,cooldown,following;
    double floor=160,levelMax,ratioMax,crest,firstLevel,firstRatio;
    bool candidate;
    long rebound,firstRebound,peakAt,lastQuiet=-100;
    double previousLevel;
    internal bool Waiting {get{return first>=0 || following>0;}}
    internal bool Samples(short[] data,int offset,int count)
    {
        bool hit=false;
        for(int i=0;i<count;i++)
        {
            int value=data==null?0:data[offset+i];
            int diff=value-last;
            high+=(long)diff*diff;
            energy+=(long)value*value;
            if((value>0)!=(last>0))changes++;
            peak=Math.Max(peak,Math.Abs(value));
            last=value;
            if(++inWindow!=Window)continue;
            tick++;
            double level=Math.Sqrt(energy/(double)Window);
            double gate=Math.Max(290,4.6*floor);
            double ratio=high/(double)Math.Max(energy,1L);
            bool onset=level>gate && peak>1230;
            bool burst=onset && changes>=17 && ratio>.235;
            if(following!=0)
            {
                if(burst && level>levelMax*.36)following=0;
                else if(tick>=following)
                {
                    hit=true;
                    following=0;
                    cooldown=tick+170;
                }
            }
            // The very first samples of a transient may straddle a window.
            if(quiet>=11)lastQuiet=tick;
            bool separated=tick-lastQuiet<=2;
            if(!candidate && burst && !separated && level>firstLevel*.36)first=-1000;
            if(!candidate && onset && separated && tick>=cooldown)
            {
                candidate=true;
                rebound=0;
                began=tick;
                gap=strong=0;
                levelMax=0;
            }
            if(candidate)
            {
                // A mechanical key often produces a second sharp release
                // after the initial impact. Reject a pair of those envelopes.
                if(tick-began>=5 && peakAt-began<=2 && level>previousLevel*2.3 &&
                   level>levelMax*.34 && previousLevel<levelMax*.3)rebound=tick-began;
                if(level>levelMax)
                {
                    peakAt=tick;
                    levelMax=level;
                    ratioMax=ratio;
                    crossings=changes;
                    crest=peak/level;
                }
                if(burst)strong++;
                gap=level<Math.Max(gate*.76,levelMax*.155)?gap+1:0;
                if(tick-began>18)
                {
                    candidate=false;
                    first=-1000;
                }
                else if(gap>=3)
                {
                    candidate=false;
                    // Isolated clicks and short tones are not handclaps. The
                    // strongest part needs both broadband energy and a crest.
                    bool valid=levelMax>=600 && tick-began>=6 && strong>=3 &&
                        ratioMax>.195 && crossings>=23 && crest>=1.44 && crest<6.35 &&
                        (ratioMax<.83 || crossings>=57 && strong>=4 || strong>=7 && crossings>=30);
                    if(valid)
                    {
                        long delay=began-first;
                        bool keyPair=delay<48 && firstRebound>0 && rebound>0 && Math.Abs(firstRebound-rebound)<=2;
                        if(delay>=18 && delay<=72 && !keyPair &&
                           levelMax>firstLevel*.34 && levelMax<firstLevel*2.94 &&
                           ratioMax>firstRatio*.18 && ratioMax<firstRatio*5.56)
                        {
                            // Wait for the second transient to decay. A third
                            // burst here is usually typing or applause.
                            following=tick+7;
                            first=-1000;
                        }
                        else if(delay>=18)
                        {
                            first=began;
                            firstRebound=rebound;
                            firstLevel=levelMax;
                            firstRatio=ratioMax;
                        }
                        else first=-1000; // Repeated fast taps are not two claps.
                    }
                    else first=-1000;
                }
            }
            else if(!burst)floor+=.042*(Math.Min(level,Math.Max(400,floor*2.7))-floor);
            if(!candidate && tick-first>72)first=-1000;
            previousLevel=level;
            quiet=level<gate*.77?Math.Min(12,quiet+1):0;
            inWindow=peak=changes=0;
            energy=high=0;
        }
        return hit;
    }
}

sealed class ClapDevice
{
    public readonly string Id,Name;
    public ClapDevice(string id,string name){Id=id;Name=name;}
    public override string ToString(){return Name;}
    internal static int Choose(List<ClapDevice> inputs,string selected)
    {
        inputs.Insert(0,new ClapDevice(null,"Микрофон Windows"));
        if(String.IsNullOrEmpty(selected))return 0;
        int n=inputs.FindIndex(d=>d.Id==selected);
        if(n>=0)return n;
        // Never start collecting sound from another microphone as a fallback.
        inputs.Add(new ClapDevice(selected,"Источник отключён"));
        return inputs.Count-1;
    }
}

// WASAPI shared, event-driven. Access is opt-in and scoped to an active
// camera. A listener may use a second user-selected microphone. Only the
// current default Windows input is ever changed.
sealed class ClapListener : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Pack=2)]
    struct Pcm
    {
        public ushort tag,channels;
        public uint samples,bytes;
        public ushort align,bits,extra;
    }
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class Endpoints {}
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEndpoints
    {
        void Enumerate(int direction,int mask,out IDevices endpoints);
        void GetDefaultAudioEndpoint(int direction,int role,out IEndpoint endpoint);
        void Device([MarshalAs(UnmanagedType.LPWStr)] string name,out IEndpoint endpoint);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEndpoint
    {
        void Activate(ref Guid iid, uint cls,IntPtr options,[MarshalAs(UnmanagedType.IUnknown)] out object value);
        void Properties(int access,out IProperties store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }
    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudio
    {
        void Initialize(int share,uint flags,long duration,long periodicity,ref Pcm format,IntPtr session);
        void BufferSize();
        void Latency();
        void Padding();
        void Supports();
        void MixFormat();
        void Period();
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid,[MarshalAs(UnmanagedType.IUnknown)] out object value);
    }
    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICapture
    {
        void GetBuffer(out IntPtr data,out int frames,out int flags,IntPtr device,IntPtr counter);
        void ReleaseBuffer(int frames);
        void GetNextPacketSize(out int frames);
    }
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IVolume
    {
        void Register();
        void Unregister();
        void Channels();
        void SetMaster();
        void SetMasterScalar();
        void GetMaster();
        void GetMasterScalar();
        void SetChannel();
        void SetChannelScalar();
        void GetChannel();
        void GetChannelScalar();
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute,IntPtr context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }
    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-C0A3CFEDE1CB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices
    {
        void Count(out int count);
        void Item(int index,out IEndpoint endpoint);
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey
    {
        public Guid Id;
        public uint Field;
    }
    [StructLayout(LayoutKind.Explicit,Size=24)]
    struct PropertyValue
    {
        [FieldOffset(0)]public ushort Type;
        [FieldOffset(8)]public IntPtr Text;
    }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IProperties
    {
        void Count();
        void Item();
        void GetValue(ref PropertyKey key,out PropertyValue value);
    }
    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PropertyValue value);

    static string Name(IEndpoint endpoint)
    {
        IProperties store;
        endpoint.Properties(0,out store);
        try
        {
            var key=new PropertyKey{Id=new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),Field=14};
            PropertyValue value;
            store.GetValue(ref key,out value);
            try
            {
                if(value.Type==31 && value.Text!=IntPtr.Zero)
                {
                    string label=Marshal.PtrToStringUni(value.Text);
                    if(!String.IsNullOrWhiteSpace(label))return label.Trim();
                }
                return "Микрофон";
            }
            finally {Marshal.ThrowExceptionForHR(PropVariantClear(ref value));}
        }
        finally {Release(store);}
    }
    internal static List<ClapDevice> Devices()
    {
        var list=new List<ClapDevice>();
        var devices=(IEndpoints)new Endpoints();
        IDevices all=null;
        try
        {
            devices.Enumerate(1,1,out all); // eCapture, DEVICE_STATE_ACTIVE
            int count;
            all.Count(out count);
            for(int i=0;i<count;i++)
            {
                IEndpoint endpoint;
                all.Item(i,out endpoint);
                try
                {
                    string id;
                    endpoint.GetId(out id);
                    string name=Name(endpoint),label=name;
                    int number=1;
                    while(list.Exists(entry=>entry.Name==label))label=name+" · "+(++number);
                    list.Add(new ClapDevice(id,label));
                }
                finally {Release(endpoint);}
            }
        }
        finally {Release(all);Release(devices);}
        return list;
    }
    readonly ManualResetEvent stop=new ManualResetEvent(false);
    readonly Action<string> update;
    readonly Action<GestureInfo> progress;
    readonly Func<bool> enabled;
    readonly string source;
    readonly Thread worker;
    readonly Stopwatch clock=Stopwatch.StartNew();
    long next;

    internal ClapListener(string input,Action<string> message,Action<GestureInfo> info,Func<bool> active)
    {
        source=input;
        update=message;
        progress=info;
        enabled=active;
        worker=new Thread(Run){Name="sTools Camera clap",IsBackground=true};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }
    static void Release(object obj){if(obj!=null)Marshal.ReleaseComObject(obj);}
    bool Active {get{return !stop.WaitOne(0) && enabled();}}

    static string DefaultId(IEndpoints devices)
    {
        IEndpoint current;
        devices.GetDefaultAudioEndpoint(1,1,out current);
        try {string id;current.GetId(out id);return id;}
        finally {Release(current);}
    }
    internal static bool? Toggle(Func<bool> read,Action<bool> apply,Func<bool> current)
    {
        bool target=!read();
        if(!current())return null;
        apply(target);
        bool actual=read();
        if(actual!=target)throw new InvalidOperationException("Windows не подтвердила состояние микрофона.");
        return actual;
    }
    bool? Muted(IEndpoints devices,string expected,bool toggle)
    {
        IEndpoint endpoint;
        devices.GetDefaultAudioEndpoint(1,1,out endpoint);
        object raw=null;
        try
        {
            string id;
            endpoint.GetId(out id);
            if(id!=expected)return null;
            var iid=typeof(IVolume).GUID;
            endpoint.Activate(ref iid,23,IntPtr.Zero,out raw);
            var volume=(IVolume)raw;
            Func<bool> read=delegate{bool muted;volume.GetMute(out muted);return muted;};
            return toggle?Toggle(read,muted=>volume.SetMute(muted,IntPtr.Zero),()=>Active && DefaultId(devices)==id):read();
        }
        finally {Release(raw);Release(endpoint);}
    }
    internal static string Description(bool muted,bool sameSource,bool toggled)
    {
        string prefix=toggled?"Два хлопка · ":"Хлопки · ";
        if(muted && sameSource)
            return prefix+"микрофон выключен. Если Windows глушит вход, выберите второй микрофон для хлопков.";
        if(toggled)return prefix+(muted?"микрофон Windows выключен.":"микрофон Windows включён.");
        return prefix+(sameSource?"слушаю микрофон Windows.":"слушаю выбранный микрофон.")+" Звук не сохраняется.";
    }
    void Show(bool muted,bool sameSource,bool fired)
    {
        if(!Active)return;
        update(Description(muted,sameSource,fired));
        if(progress!=null && fired)progress(new GestureInfo(Pose.Clap,1,1,true,muted?"Микрофон выключен":"Микрофон включён"));
    }
    void Listen(IEndpoints devices)
    {
        IEndpoint device=null;
        object rawAudio=null,rawCapture=null;
        using(var signal=new AutoResetEvent(false))
        try
        {
            if(String.IsNullOrEmpty(source))devices.GetDefaultAudioEndpoint(1,1,out device);
            else devices.Device(source,out device);
            string id;
            device.GetId(out id);
            if(!String.IsNullOrEmpty(source) && source!=id)throw new InvalidOperationException("Источник хлопков изменился.");
            string target=DefaultId(devices);
            bool? initial=Muted(devices,target,false);
            if(!initial.HasValue || !Active)return;
            bool muted=initial.Value;
            var guid=typeof(IAudio).GUID;
            device.Activate(ref guid,23,IntPtr.Zero,out rawAudio);
            var client=(IAudio)rawAudio;
            var format=new Pcm{tag=1,channels=1,samples=16000,bytes=32000,align=2,bits=16};
            // EVENTCALLBACK + AUTOCONVERTPCM + SRC_DEFAULT_QUALITY
            client.Initialize(0,0x88040000U,1000000,0,ref format,IntPtr.Zero);
            client.SetEventHandle(signal.SafeWaitHandle.DangerousGetHandle());
            guid=typeof(ICapture).GUID;
            client.GetService(ref guid,out rawCapture);
            var input=(ICapture)rawCapture;
            var events=new WaitHandle[]{stop,signal};
            var detector=new DoubleClap();
            var buffer=new short[16000];
            var timer=Stopwatch.StartNew();
            if(!Active)return;
            client.Start();
            try
            {
                Show(muted,id==target,false);
                while(Active)
                {
                    int result=WaitHandle.WaitAny(events,1200);
                    if(result==0)return;
                    if(result==WaitHandle.WaitTimeout)throw new TimeoutException("Нет аудиоданных.");
                    if(timer.ElapsedMilliseconds>950)
                    {
                        bool? actual=Muted(devices,target,false);
                        if(!actual.HasValue)return;
                        if(muted!=actual.Value)
                        {
                            muted=actual.Value;
                            detector=new DoubleClap();
                            Show(muted,id==target,false);
                        }
                        timer.Restart();
                    }
                    int frames;
                    input.GetNextPacketSize(out frames);
                    while(frames>0 && Active)
                    {
                        IntPtr p;
                        int flags;
                        input.GetBuffer(out p,out frames,out flags,IntPtr.Zero,IntPtr.Zero);
                        bool hit,waiting=detector.Waiting;
                        try
                        {
                            if(frames<0 || frames>buffer.Length)throw new InvalidOperationException("Размер пакета WASAPI.");
                            if((flags&1)!=0)detector=new DoubleClap();
                            if((flags&2)==0 && frames>0)
                            {
                                if(p==IntPtr.Zero)throw new InvalidOperationException("Пустой пакет WASAPI.");
                                Marshal.Copy(p,buffer,0,frames);
                                hit=detector.Samples(buffer,frames);
                                Array.Clear(buffer,0,frames);
                            }
                            else hit=detector.Samples(null,frames);
                        }
                        finally {input.ReleaseBuffer(frames);}
                        if(hit && Active && clock.ElapsedMilliseconds>=next)
                        {
                            // Refresh both the identity and the actual mute state
                            // immediately before changing the endpoint.
                            bool? changed=Muted(devices,target,true);
                            if(!changed.HasValue)return;
                            next=clock.ElapsedMilliseconds+1700;
                            muted=changed.Value;
                            Show(muted,id==target,true);
                        }
                        else if(progress!=null && waiting!=detector.Waiting && Active)
                            progress(detector.Waiting?
                                new GestureInfo(Pose.Clap,.5,1,false,"Хлопок · жду второй"):
                                new GestureInfo(Pose.None,0,0,false,""));
                        input.GetNextPacketSize(out frames);
                    }
                }
            }
            finally {client.Stop();Array.Clear(buffer,0,buffer.Length);}
        }
        finally {Release(rawCapture);Release(rawAudio);Release(device);}
    }
    void Run()
    {
        IEndpoints devices=null;
        try
        {
            devices=(IEndpoints)new Endpoints();
            int retries=0;
            while(Active)
            {
                try {Listen(devices);retries=0;}
                catch(Exception ex)
                {
                    if(!(ex is COMException || ex is TimeoutException))throw;
                    if(++retries==1 && Active)
                        update("Переподключение микрофона… "+ex.Message);
                    if(retries==3 && Active)
                        update("Хлопки недоступны. Проверьте выбранный микрофон и разрешения Windows. "+ex.Message);
                    if(stop.WaitOne(retries<3?900:5000))break;
                }
            }
        }
        catch(Exception ex)
        {
            if(Active)update("Хлопки недоступны. "+ex.Message);
        }
        finally {Release(devices);}
    }
    public void Dispose()
    {
        stop.Set();
        if(worker.Join(400))stop.Dispose();
    }
}
