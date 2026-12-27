using System;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

// Per-session WASAPI loopback, opened only after the user checks «Звук Windows».
// The renderer can be silent for minutes. Preserve those gaps on the same
// recording clock as the desktop instead of joining unrelated sounds.
sealed class StudioLoopback : IDisposable
{
    [ComImport,Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] sealed class Enumerator {}
    [ComImport,Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevices
    {
        void Enumerate();
        void Default(int flow,int role,out IDevice device);
    }
    [ComImport,Guid("D666063F-1587-4E43-81F1-B948E807363F"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDevice
    {
        void Activate(ref Guid iid,int context,IntPtr parameters,[MarshalAs(UnmanagedType.IUnknown)]out object device);
    }
    [ComImport,Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudio
    {
        void Initialize(int share,int flags,long duration,long periodicity,IntPtr format,IntPtr session);
        void Size(out int length);
        void Latency();
        void Padding();
        void Supports();
        void MixFormat(out IntPtr pointer);
        void Period();
        void Start();
        void Stop();
        void Reset();
        void Signal();
        void Service(ref Guid iid,[MarshalAs(UnmanagedType.IUnknown)]out object service);
    }
    [ComImport,Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICapture
    {
        [PreserveSig]int Buffer(out IntPtr data,out int frames,out int flags,IntPtr position,out ulong stamp);
        void Release(int frames);
        void Next(out int frames);
    }
    internal sealed class Converter
    {
        readonly int channels,rate,bits;
        readonly bool floating;
        internal readonly int Align;
        int phase;
        double previous;
        bool first=true;
        internal Converter(int count,int frequency,int sampleBits,bool ieee,int alignment)
        {
            if(count<1 || count>32 || frequency<8000 || frequency>384000 ||
               (sampleBits!=16 && sampleBits!=24 && sampleBits!=32) || ieee && sampleBits!=32 ||
               alignment!=count*(sampleBits/8))throw new InvalidDataException("Неподдерживаемый формат звука Windows.");
            channels=count;rate=frequency;bits=sampleBits;floating=ieee;Align=alignment;
        }
        internal static Converter Open(IntPtr mix)
        {
            if(mix==IntPtr.Zero)throw new InvalidDataException("Устройство не сообщило формат звука.");
            int tag=(ushort)Marshal.ReadInt16(mix,0);
            if(tag==65534 && (ushort)Marshal.ReadInt16(mix,16)>=22)
            {
                var format=(Guid)Marshal.PtrToStructure(IntPtr.Add(mix,24),typeof(Guid));
                if(format==new Guid("00000003-0000-0010-8000-00AA00389B71"))tag=3;
                if(format==new Guid("00000001-0000-0010-8000-00AA00389B71"))tag=1;
            }
            if(tag!=1 && tag!=3)throw new InvalidDataException("Нужен формат PCM или Float для звука Windows.");
            return new Converter(Marshal.ReadInt16(mix,2),Marshal.ReadInt32(mix,4),
                Marshal.ReadInt16(mix,14),tag==3,Marshal.ReadInt16(mix,12));
        }
        internal void Reset(){phase=0;previous=0;first=true;}
        internal int Capacity(int frames){return checked((int)(((long)frames*Movie.AudioRate+rate-1)/rate));}
        double Sample(byte[] src,int pos)
        {
            if(floating)
            {
                double x=BitConverter.ToSingle(src,pos);
                return x>=-8 && x<=8 ? x*32768 : 0;
            }
            if(bits==16)return BitConverter.ToInt16(src,pos);
            if(bits==24)return ((src[pos]<<8)|(src[pos+1]<<16)|(src[pos+2]<<24))/65536.0;
            return BitConverter.ToInt32(src,pos)/65536.0;
        }
        // Keep the fractional source position between packets. A discontinuity,
        // pause or mute resets the interpolation history.
        internal int Convert(byte[] src,int frames,byte[] dst)
        {
            if(frames<0 || frames>rate || src!=null && src.Length<frames*Align ||
               dst.Length<2*Capacity(frames))throw new InvalidDataException("Неполный пакет звука Windows.");
            int wrote=0;
            for(int i=0;i<frames;i++)
            {
                double mono=0;
                if(src!=null)
                {
                    for(int ch=0;ch<channels;ch++)mono+=Sample(src,i*Align+ch*(bits/8));
                    mono/=channels;
                }
                if(first){first=false;previous=mono;}
                phase+=Movie.AudioRate;
                while(phase>=rate)
                {
                    phase-=rate;
                    double v=mono+(previous-mono)*phase/Movie.AudioRate;
                    int result=(int)Math.Max(-32768,Math.Min(32767,Math.Round(v)));
                    dst[wrote++]=(byte)result;dst[wrote++]=(byte)(result>>8);
                }
                previous=mono;
            }
            return wrote;
        }
    }
    IDevices devices;
    IDevice device;
    IAudio audio;
    ICapture capture;
    readonly Converter converter;
    readonly BinaryWriter output;
    readonly byte[] input,pcm;
    readonly byte[] silence=new byte[16384];
    int bufferFrames;
    long samples;
    bool started,disposed;

    internal StudioLoopback(string path)
    {
        try
        {
            devices=(IDevices)(object)new Enumerator();
            devices.Default(0,1,out device);
            object endpoint;
            var iid=typeof(IAudio).GUID;
            device.Activate(ref iid,23,IntPtr.Zero,out endpoint);
            audio=(IAudio)endpoint;
            IntPtr format;
            audio.MixFormat(out format);
            try
            {
                converter=Converter.Open(format);
                audio.Initialize(0,0x20000,2500000,0,format,IntPtr.Zero);
            }
            finally{Marshal.FreeCoTaskMem(format);}
            audio.Size(out bufferFrames);
            if(bufferFrames<1 || bufferFrames>384000)throw new IOException("Недоступен буфер Windows Audio.");
            input=new byte[bufferFrames*converter.Align];pcm=new byte[converter.Capacity(bufferFrames)*2];
            object reader;
            iid=typeof(ICapture).GUID;
            audio.Service(ref iid,out reader);
            capture=(ICapture)reader;
            output=new BinaryWriter(File.Open(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read));
            StudioWave.Header(output);
        }
        catch(Exception ex)
        {
            Dispose();
            throw new IOException("Не удалось открыть звук Windows. Проверьте устройство вывода. "+ex.Message);
        }
    }
    internal void Start(){audio.Start();started=true;}
    internal static long SampleStart(long elapsed,long packet,long clock,int count)
    {
        if(elapsed<0 || count<0)throw new ArgumentOutOfRangeException();
        long age=clock>=packet && packet>0 && clock-packet<10000000 ? clock-packet:0;
        long before=age*Movie.AudioRate/10000000;
        return Math.Max(0,elapsed-Math.Max(count,before));
    }
    internal void Drain(long ticks,bool pause,bool reset)
    {
        if(!started)return;
        long before=samples;
        if(pause || reset)converter.Reset();
        for(int i=0;i<64;i++)
        {
            int frames,flags;
            capture.Next(out frames);
            if(frames<=0)break;
            IntPtr source;
            ulong stamp;
            int hr=capture.Buffer(out source,out frames,out flags,IntPtr.Zero,out stamp);
            if(hr==0x08890001)break; // AUDCLNT_S_BUFFER_EMPTY
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                if(frames<1 || frames>bufferFrames)throw new InvalidDataException("Ошибка чтения Windows Audio.");
                if(pause || reset)continue;
                if((flags&1)!=0)converter.Reset();
                bool quiet=(flags&2)!=0;
                if(!quiet)
                {
                    if(source==IntPtr.Zero)throw new InvalidDataException("Пустой звуковой буфер.");
                    Marshal.Copy(source,input,0,frames*converter.Align);
                }
                int bytes=converter.Convert(quiet?null:input,frames,pcm);
                long elapsed=ticks*Movie.AudioRate/System.Diagnostics.Stopwatch.Frequency;
                long now=(long)(System.Diagnostics.Stopwatch.GetTimestamp()*(10000000.0/System.Diagnostics.Stopwatch.Frequency));
                long first=SampleStart(elapsed,(flags&4)==0?(long)stamp:0,now,bytes/2);
                // Ignore sub-packet jitter. Large gaps are periods of silence.
                if(first-samples>Movie.AudioRate/40)
                {
                    while(samples<first)
                    {
                        int n=(int)Math.Min(silence.Length/2,first-samples);
                        output.Write(silence,0,n*2);
                        samples+=n;
                    }
                }
                if(samples>elapsed+Movie.AudioRate/20)continue;
                output.Write(pcm,0,bytes);samples+=bytes/2;
            }
            finally{capture.Release(frames);}
        }
        if(samples/Movie.AudioRate!=before/Movie.AudioRate)StudioWave.Length(output);
    }
    static void Release(object value)
    {
        if(value!=null && Marshal.IsComObject(value))Marshal.ReleaseComObject(value);
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        try{if(started)audio.Stop();}
        finally
        {
            Release(capture);Release(audio);Release(device);Release(devices);
            if(input!=null)Array.Clear(input,0,input.Length);
            if(pcm!=null)Array.Clear(pcm,0,pcm.Length);
            if(output!=null)
            {
                try{if(output.BaseStream.Length>=44)StudioWave.Length(output);}
                finally{output.Dispose();}
            }
        }
    }
}
