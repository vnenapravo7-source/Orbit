using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

// Streaming 10 ms PCM detector. Require two sharp, short, broadband bursts,
// a quiet gap between them and an adaptive noise floor. Never store audio.
sealed class DoubleClap
{
    const int Window=160; // mono, 16 kHz
    int inWindow, last, peak, changes, quiet, length, gap;
    long energy, high;
    double floor=160;
    bool candidate;
    long tick, first=-1000, cooldown;

    internal bool Samples(short[] data,int count)
    {
        if (count<0 || data!=null && count>data.Length) throw new ArgumentOutOfRangeException();
        bool hit=false;
        for (int i=0;i<count;i++)
        {
            int value=data==null?0:data[i];
            int diff=value-last;
            high+=(long)diff*diff;
            energy+=(long)value*value;
            if ((value>0)!=(last>0)) changes++;
            peak=Math.Max(peak,Math.Abs(value));
            last=value;
            if (++inWindow!=Window) continue;
            tick++;
            double level=Math.Sqrt(energy/(double)Window);
            double gate=Math.Max(900,4.2*floor);
            bool burst=level>gate && peak>3800 && changes>10 && high>.25*energy;
            if (candidate)
            {
                length++;
                gap=level<gate*.77?gap+1:0;
                if (gap>=3)
                {
                    if (length<=16 && tick>=cooldown)
                    {
                        if (tick-first>=18 && tick-first<=72)
                        {
                            hit=true;
                            first=-1000;
                            cooldown=tick+170;
                        }
                        else if (tick-first>72) first=tick;
                    }
                    candidate=false;
                }
                else if (length>16) { candidate=false; first=-1000; }
            }
            else if (burst && quiet>=4)
            {
                candidate=true;
                length=gap=0;
            }
            else if (!burst)
                floor+=.035*(Math.Min(level,Math.Max(400,floor*2.7))-floor);
            quiet=level<gate*.77?Math.Min(6,quiet+1):0;
            inWindow=peak=changes=0;
            energy=high=0;
        }
        return hit;
    }
}

// WASAPI shared, event-driven. Access is opt-in and scoped to an active,
// explicitly enabled camera session. The action only mutes, never unmutes the user.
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
        void Enumerate();
        void GetDefaultAudioEndpoint(int direction,int role,out IEndpoint endpoint);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEndpoint
    {
        void Activate(ref Guid iid, uint cls,IntPtr options,[MarshalAs(UnmanagedType.IUnknown)] out object value);
        void Properties();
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
    }
    readonly ManualResetEvent stop=new ManualResetEvent(false);
    readonly Action<string> update;
    readonly Thread worker;
    internal ClapListener(Action<string> message)
    {
        update=message;
        worker=new Thread(Run){Name="sTools Camera clap",IsBackground=true};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }
    static void Release(object obj) { if (obj!=null) Marshal.ReleaseComObject(obj); }
    static bool IsCurrent(IEndpoints devices,string expected)
    {
        IEndpoint current;
        devices.GetDefaultAudioEndpoint(1,1,out current);
        try { string id; current.GetId(out id); return id==expected; }
        finally { Release(current); }
    }
    void Listen(IEndpoints devices)
    {
        IEndpoint device=null;
        object rawAudio=null,rawCapture=null;
        using (var signal=new AutoResetEvent(false))
        try
        {
            devices.GetDefaultAudioEndpoint(1,1,out device);
            string id;
            device.GetId(out id);
            var guid=typeof(IAudio).GUID;
            device.Activate(ref guid,1,IntPtr.Zero,out rawAudio);
            var client=(IAudio)rawAudio;
            var format=new Pcm{ tag=1,channels=1,samples=16000,bytes=32000,align=2,bits=16 };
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
            client.Start();
            try
            {
                update("Хлопки · слушаю системный микрофон. Звук не сохраняется.");
                while (true)
                {
                    int result=WaitHandle.WaitAny(events,1200);
                    if (result==0) return;
                    if (result==WaitHandle.WaitTimeout) throw new TimeoutException("Нет аудиоданных.");
                    if (timer.ElapsedMilliseconds>1000)
                    {
                        if (!IsCurrent(devices,id)) return;
                        timer.Restart();
                    }
                    int frames;
                    input.GetNextPacketSize(out frames);
                    while (frames>0 && !stop.WaitOne(0))
                    {
                        IntPtr p;
                        int flags;
                        input.GetBuffer(out p,out frames,out flags,IntPtr.Zero,IntPtr.Zero);
                        bool hit;
                        try
                        {
                            if (frames<0 || frames>buffer.Length) throw new InvalidOperationException("Размер пакета WASAPI.");
                            if ((flags&1)!=0) detector=new DoubleClap();
                            if ((flags&2)==0 && frames>0)
                            {
                                if (p==IntPtr.Zero) throw new InvalidOperationException("Пустой пакет WASAPI.");
                                Marshal.Copy(p,buffer,0,frames);
                                hit=detector.Samples(buffer,frames);
                            }
                            else hit=detector.Samples(null,frames);
                        }
                        finally { input.ReleaseBuffer(frames); }
                        if (hit && !stop.WaitOne(0))
                        {
                            if (!IsCurrent(devices,id)) return;
                            guid=typeof(IVolume).GUID;
                            object volume;
                            device.Activate(ref guid,1,IntPtr.Zero,out volume);
                            try
                            {
                                if (!stop.WaitOne(0))
                                {
                                    ((IVolume)volume).SetMute(true,IntPtr.Zero);
                                    update("Два хлопка · микрофон выключен в Windows.");
                                }
                            }
                            finally { Release(volume); }
                        }
                        input.GetNextPacketSize(out frames);
                    }
                }
            }
            finally { client.Stop(); Array.Clear(buffer,0,buffer.Length); }
        }
        finally { Release(rawCapture); Release(rawAudio); Release(device); }
    }
    void Run()
    {
        IEndpoints devices=null;
        try
        {
            devices=(IEndpoints)new Endpoints();
            int retries=0;
            while (!stop.WaitOne(0))
            {
                try { Listen(devices); retries=0; }
                catch (Exception ex)
                {
                    if (retries++>=2 || !(ex is COMException || ex is TimeoutException)) throw;
                    if (!stop.WaitOne(0)) update("Переподключение микрофона… "+ex.Message);
                    if (stop.WaitOne(900)) break;
                }
            }
        }
        catch (Exception ex)
        {
            if (!stop.WaitOne(0)) update("Хлопки недоступны. Проверьте доступ к микрофону. "+ex.Message);
        }
        finally { Release(devices); }
    }
    public void Dispose()
    {
        stop.Set();
        if (worker.Join(400)) stop.Dispose();
    }
}
