using System;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// Both WinMM and the optional sTools processing stream deliver mono PCM16 at 48 kHz.
// A recording lives in memory until the recognizer finishes. No raw microphone
// samples are persisted or sent to a network service.
sealed class VoiceRecorder
{
    internal const int Limit=120;
    const int Rate=48000,Bytes=Rate*2,Block=Bytes/50;
    readonly VoiceInput.Endpoint source;
    readonly int noise;
    readonly bool trim;
    volatile bool ending;
    internal volatile int Milliseconds,Peak;
    internal bool Ending{get{return ending;}}
    internal VoiceRecorder(VoiceInput.Endpoint input,int suppression,bool trimSilence)
    {
        if(input==null)throw new ArgumentNullException("input");
        source=input;noise=suppression;trim=trimSilence;
    }
    internal void End(){ending=true;}
    internal static VoiceInput.Endpoint Default()
    {
        return new VoiceInput.Endpoint{Id="win:default",Name="Системный микрофон",WinId=UInt32.MaxValue};
    }
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Caps
    {
        public ushort mid,pid;
        public uint version;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string name;
        public uint formats;
        public ushort channels,reserved;
    }
    [StructLayout(LayoutKind.Sequential,Pack=2)]
    struct Format
    {
        public ushort tag,channels;
        public uint rate,bytes;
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
    [DllImport("winmm.dll")] static extern uint waveInGetNumDevs();
    [DllImport("winmm.dll",CharSet=CharSet.Unicode)]
    static extern int waveInGetDevCaps(UIntPtr id,out Caps caps,int size);
    [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr device,uint id,ref Format format,IntPtr signal,IntPtr user,uint flags);
    [DllImport("winmm.dll")] static extern int waveInClose(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveInStart(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveInReset(IntPtr device);
    [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr device,IntPtr buffer,int size);
    [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr device,IntPtr buffer,int size);
    [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr device,IntPtr buffer,int size);
    [DllImport("winmm.dll",CharSet=CharSet.Unicode)]
    static extern int waveInGetErrorText(int code,StringBuilder text,int n);

    static VoiceInput.Endpoint Device(uint id)
    {
        Caps caps;
        if(waveInGetDevCaps(new UIntPtr(id),out caps,Marshal.SizeOf(typeof(Caps)))!=0)return null;
        return new VoiceInput.Endpoint{Id="win:"+id+":"+caps.name,Name=(id+1)+" · "+caps.name,WinId=id};
    }
    internal static IEnumerable<VoiceInput.Endpoint> Devices()
    {
        uint count=Math.Min(1024,waveInGetNumDevs());
        for(uint i=0;i<count;i++)
        {
            var device=Device(i);
            if(device!=null)yield return device;
        }
    }
    static void Check(int result)
    {
        if(result==0)return;
        var error=new StringBuilder(512);
        waveInGetErrorText(result,error,error.Capacity);
        throw new IOException("Микрофон · "+error+" ("+result+"). Проверьте доступ в параметрах Windows.");
    }
    static bool Quiet(byte[] pcm,int index,int count)
    {
        long energy=0;
        for(int i=index;i<index+count;i+=2)
        {
            int value=BitConverter.ToInt16(pcm,i);
            energy+=(long)value*value;
        }
        // Ignore only near-silence. This is not a neural voice detector.
        return energy<32L*32*(count/2);
    }
    internal static byte[] Prepare(byte[] pcm,int length,bool trimSilence)
    {
        if(pcm==null || length<Bytes/8 || length>Bytes*Limit || length>pcm.Length || (length&1)!=0)
            throw new InvalidDataException("Слишком короткая запись или микрофон недоступен.");
        int first=-1,last=0;
        for(int pos=0;pos<length;pos+=Block)
        {
            int count=Math.Min(length-pos,Block);
            if(!Quiet(pcm,pos,count))
            {
                if(first<0)first=pos;
                last=pos+count;
            }
        }
        if(first<0)throw new InvalidDataException("Микрофон передал тишину. Проверьте уровень и выключение звука.");
        if(!trimSilence)return LocalSpeech.Wave(pcm,length);
        first=Math.Max(0,first-Bytes/4);
        last=Math.Min(length,last+Bytes/4);
        if(first>0)Buffer.BlockCopy(pcm,first,pcm,0,last-first);
        return LocalSpeech.Wave(pcm,last-first);
    }
    void Append(MemoryStream data,byte[] buffer,int count)
    {
        int n=(int)Math.Min(count,Bytes*Limit-data.Length);
        n-=n&1;
        if(n==0)return;
        int max=0;
        for(int i=0;i<n;i+=2)max=Math.Max(max,Math.Abs((int)BitConverter.ToInt16(buffer,i)));
        Peak=Math.Min(100,(int)(Math.Sqrt(max/32768.0)*100));
        data.Write(buffer,0,n);
        Milliseconds=(int)(data.Length*1000/Bytes);
    }
    internal byte[] Capture(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using(var data=new MemoryStream(Bytes))
        {
            try
            {
                if(source.Processed)ReadProcessed(data,token);
                else ReadWindows(data,token);
                token.ThrowIfCancellationRequested();
                return Prepare(data.GetBuffer(),(int)data.Length,trim);
            }
            finally
            {
                ending=true;
                var buffer=data.GetBuffer();
                Array.Clear(buffer,0,buffer.Length);
            }
        }
    }
    void ReadProcessed(MemoryStream data,CancellationToken token)
    {
        using(var pipe=new VoiceInput(source.Id,noise))
        {
            var task=Task.Run(delegate{
                byte[] buffer=new byte[Block];
                try
                {
                    while(data.Length<Bytes*Limit && !token.IsCancellationRequested)
                    {
                        int n=pipe.Read(buffer,0,buffer.Length);
                        if(n==0)break;
                        Append(data,buffer,n);
                    }
                }
                finally{Array.Clear(buffer,0,buffer.Length);}
            });
            var wait=Stopwatch.StartNew();
            int progress=0;
            bool stalled=false;
            try
            {
                while(!task.Wait(40))
                {
                    if(ending || token.IsCancellationRequested)break;
                    if(Milliseconds!=progress){progress=Milliseconds;wait.Restart();}
                    if(wait.ElapsedMilliseconds>4500){stalled=true;break;}
                }
            }
            finally
            {
                // Closing stdin lets the audio worker flush its final block.
                try {pipe.Finish();}
                finally {task.GetAwaiter().GetResult();}
            }
            if(stalled || pipe.Failed)throw new IOException("Поток sTools прерван. Проверьте вход или выберите системный микрофон.");
        }
    }
    void ReadWindows(MemoryStream data,CancellationToken token)
    {
        if(source.WinId!=UInt32.MaxValue)
        {
            var current=Device(source.WinId);
            if(current==null || current.Id!=source.Id)throw new IOException("Список микрофонов изменился. Обновите входы.");
        }
        const int slots=8;
        var ready=new AutoResetEvent(false);
        var blocks=new IntPtr[slots];
        var prepared=new bool[slots];
        var buffer=new byte[Block];
        int size=Marshal.SizeOf(typeof(Header)),index=0;
        IntPtr device=IntPtr.Zero;
        bool reset=false;
        try
        {
            var format=new Format{tag=1,channels=1,rate=Rate,bytes=Bytes,align=2,bits=16};
            Check(waveInOpen(out device,source.WinId,ref format,ready.SafeWaitHandle.DangerousGetHandle(),IntPtr.Zero,0x50000));
            for(int i=0;i<slots;i++)
            {
                var slot=blocks[i]=Marshal.AllocHGlobal(size+Block);
                Marshal.StructureToPtr(new Header{data=IntPtr.Add(slot,size),size=Block},slot,false);
                Check(waveInPrepareHeader(device,slot,size));
                prepared[i]=true;
                Check(waveInAddBuffer(device,slot,size));
            }
            token.ThrowIfCancellationRequested();
            if(ending)return;
            Check(waveInStart(device));
            var idle=Stopwatch.StartNew();
            while(data.Length<Bytes*Limit)
            {
                token.ThrowIfCancellationRequested();
                if(ending){Check(waveInReset(device));reset=true;}
                else ready.WaitOne(45);
                for(int n=0;n<slots;n++)
                {
                    IntPtr slot=blocks[index];
                    var block=(Header)Marshal.PtrToStructure(slot,typeof(Header));
                    if((block.flags&1)==0)break;
                    if(block.recorded<0 || block.recorded>Block || (block.recorded&1)!=0 ||
                       block.size!=Block || block.data!=IntPtr.Add(slot,size))
                        throw new InvalidDataException("Повреждён пакет входного аудио.");
                    if(block.recorded>0)
                    {
                        Marshal.Copy(block.data,buffer,0,block.recorded);
                        Append(data,buffer,block.recorded);
                        idle.Restart();
                    }
                    if(!reset)Check(waveInAddBuffer(device,slot,size));
                    index=(index+1)%slots;
                }
                if(reset)break;
                if(idle.ElapsedMilliseconds>3500)throw new IOException("Микрофон перестал отвечать. Обновите входы.");
            }
        }
        finally
        {
            int failure=device!=IntPtr.Zero && !reset?waveInReset(device):0;
            for(int n=0;n<slots;n++)
            {
                var slot=blocks[n];
                if(slot==IntPtr.Zero)continue;
                int error=prepared[n]?waveInUnprepareHeader(device,slot,size):0;
                // Do not release buffers still owned by a malfunctioning driver.
                if(error!=0){failure=error;continue;}
                Array.Clear(buffer,0,buffer.Length);Marshal.Copy(buffer,0,IntPtr.Add(slot,size),Block);
                Marshal.FreeHGlobal(slot);
            }
            if(device!=IntPtr.Zero)
            {
                int result=waveInClose(device);
                if(result!=0)failure=result;
            }
            if(failure==0)ready.Dispose();
            Check(failure);
        }
    }
}
