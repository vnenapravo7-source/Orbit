using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;

// Event-driven 44.1 kHz PCM capture. Paused audio is discarded. Muted audio
// never reaches disk, including blocks queued before the mute was lifted.
sealed class StudioMicrophone : IDisposable
{
    [StructLayout(LayoutKind.Sequential,Pack=2)]
    struct Format
    {
        public ushort tag,channels;
        public uint samples,bytes;
        public ushort align,bits,extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Header
    {
        public IntPtr data;
        public int size,recorded;
        public IntPtr user;
        public int flags,loops;
        public IntPtr next,reserved;
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct InputCaps
    {
        public ushort manufacturer,product;
        public uint driver;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string name;
        public uint formats;
        public ushort channels,reserved;
    }
    [DllImport("winmm.dll")] static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll",CharSet=CharSet.Unicode)] static extern int waveInGetDevCaps(UIntPtr id,out InputCaps caps,uint size);
    internal static string[] Names()
    {
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return new string[0];
        var entries=new string[Math.Min(1024u,waveInGetNumDevs())];
        for(uint i=0;i<entries.Length;i++)
        {
            InputCaps info;
            var ok=waveInGetDevCaps((UIntPtr)i,out info,(uint)Marshal.SizeOf(typeof(InputCaps)))==0;
            entries[i]=(i+1)+" · "+(ok?info.name:"Недоступно");
        }
        return entries;
    }
    static uint Resolve(string name)
    {
        if(String.IsNullOrEmpty(name))return UInt32.MaxValue;
        int idx=Array.IndexOf(Names(),name);
        if(idx<0)throw new IOException("Микрофон отключён. Обновите список устройств.");
        return (uint)idx;
    }
    [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr device,uint id,ref Format format,IntPtr signal,
                                                            IntPtr user,uint flags);
    [DllImport("winmm.dll")] static extern int waveInClose(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveInStart(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveInReset(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr device,IntPtr buffer,int size);
    [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr device,IntPtr buffer,int size);
    [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr device,IntPtr buffer,int size);
    [DllImport("winmm.dll",CharSet=CharSet.Unicode)] static extern int waveInGetErrorText(int code,StringBuilder text,int n);
    const int Packet=Movie.AudioRate*2/50;
    readonly AutoResetEvent ready=new AutoResetEvent(false);
    readonly int size=Marshal.SizeOf(typeof(Header));
    readonly IntPtr[] blocks=new IntPtr[6];
    readonly bool[] prepared=new bool[6],privateBlock=new bool[6];
    readonly byte[] buffer=new byte[Packet],zeros=new byte[Packet];
    readonly BinaryWriter output;
    IntPtr device;
    bool started,disposed;
    int index;
    long samples;
    static void Check(int result)
    {
        if (result==0) return;
        var error=new StringBuilder(512);
        waveInGetErrorText(result,error,error.Capacity);
        throw new InvalidOperationException("Микрофон · "+error+" ("+result+")");
    }
    public StudioMicrophone(string path,string deviceName=null)
    {
        try
        {
            var format=new Format{tag=1,channels=1,samples=Movie.AudioRate,bytes=Movie.AudioRate*2,align=2,bits=16};
            Check(waveInOpen(out device,Resolve(deviceName),ref format,ready.SafeWaitHandle.DangerousGetHandle(),IntPtr.Zero,0x50000));
            output=new BinaryWriter(File.Open(path,FileMode.CreateNew,FileAccess.Write,FileShare.Read));
            StudioWave.Header(output);
            for (int i=0;i<blocks.Length;i++)
            {
                var slot=blocks[i]=Marshal.AllocHGlobal(size+Packet);
                Marshal.StructureToPtr(new Header{data=IntPtr.Add(slot,size),size=Packet},slot,false);
                Check(waveInPrepareHeader(device,slot,size));
                prepared[i]=true;
                Check(waveInAddBuffer(device,slot,size));
            }
        }
        catch { Dispose();throw; }
    }
    public void Start() { Check(waveInStart(device));started=true; }
    public void RedactQueued()
    {
        for(int i=0;i<blocks.Length;i++) privateBlock[i]=true;
    }
    // Called on the recording thread. Correct for device clock drift or a
    // missed packet without allowing the voice to move ahead of the video.
    public void Drain(long milliseconds,bool pause,bool muted)
    {
        if (!started || !ready.WaitOne(0)) return;
        long target=(milliseconds*Movie.AudioRate)/1000;
        for (int n=0;n<blocks.Length;n++)
        {
            var slot=blocks[index];
            var info=(Header)Marshal.PtrToStructure(slot,typeof(Header));
            if ((info.flags&1)==0) break;
            if (info.recorded<0 || info.recorded>Packet || (info.recorded&1)!=0 || info.data!=IntPtr.Add(slot,size))
                throw new InvalidDataException("Неверный размер пакета микрофона.");
            if (!pause && samples<target+Packet)
            {
                while (target-samples>Movie.AudioRate/5)
                {
                    output.Write(zeros); samples+=Packet/2;
                }
                bool silence=muted || privateBlock[index];
                if (!silence) Marshal.Copy(info.data,buffer,0,info.recorded);
                output.Write(silence?zeros:buffer,0,info.recorded);
                long before=samples;
                samples+=info.recorded/2;
                if (before/Movie.AudioRate!=samples/Movie.AudioRate) StudioWave.Length(output);
            }
            privateBlock[index]=pause || muted;
            Check(waveInAddBuffer(device,slot,size));
            index=(index+1)%blocks.Length;
        }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed=true;
        int failure=0;
        if (device!=IntPtr.Zero) failure=waveInReset(device);
        for (int i=0;i<blocks.Length;i++)
        {
            if (blocks[i]==IntPtr.Zero) continue;
            int result=prepared[i]?waveInUnprepareHeader(device,blocks[i],size):0;
            // Do not release a buffer that is still in the driver's queue.
            if (result==0) Marshal.FreeHGlobal(blocks[i]);
            else failure=result;
        }
        if (device!=IntPtr.Zero)
        {
            int result=waveInClose(device);
            if (result!=0) failure=result;
        }
        if (failure==0) ready.Dispose();
        Array.Clear(buffer,0,buffer.Length);
        if (output!=null)
        {
            try { if(output.BaseStream.Length>=44) StudioWave.Length(output); }
            finally { output.Dispose(); }
        }
        Check(failure);
    }
}

static class StudioWave
{
    internal static void Header(BinaryWriter output)
    {
        output.Write(Encoding.ASCII.GetBytes("RIFF"));
        output.Write(36);
        output.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
        output.Write(16);output.Write((short)1);output.Write((short)1);
        output.Write(Movie.AudioRate);output.Write(Movie.AudioRate*2);
        output.Write((short)2);output.Write((short)16);
        output.Write(Encoding.ASCII.GetBytes("data"));
        output.Write(0);
    }
    internal static void Length(BinaryWriter output)
    {
        int bytes=checked((int)(output.BaseStream.Length-44));
        output.BaseStream.Position=4;
        output.Write(bytes+36);
        output.BaseStream.Position=40;
        output.Write(bytes);
        output.BaseStream.Position=44+bytes;
        output.Flush();
    }
}
