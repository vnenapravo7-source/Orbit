using System;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System.Runtime.InteropServices;

// WinMM can supply different rates and mono or stereo PCM16. The optional
// sTools stream supplies 48 kHz mono. Convert to the recognizer's 16 kHz once.
// A recording lives in memory until the recognizer finishes. No raw microphone
// samples are persisted or sent to a network service.
sealed class VoiceRecorder
{
    internal const int Limit=120;
    const int Rate=48000,Bytes=Rate*2,Block=Bytes/50;
    readonly VoiceInput.Endpoint source;
    readonly int noise;
    readonly bool trim;
    int capturedRate=Rate;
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
    static Format Pcm(int rate,ushort channels)
    {
        return new Format{tag=1,channels=channels,rate=(uint)rate,bytes=(uint)(rate*channels*2),
            align=(ushort)(2*channels),bits=16};
    }
    Format OpenWindows(IntPtr signal,out IntPtr device,CancellationToken token)
    {
        // A successful open through the automatic format mapper is not proof
        // that the selected input is producing samples at the requested rate.
        // Prefer a driver-confirmed direct format, including Bluetooth speech.
        const uint query=1,direct=8,callbackEvent=0x50000;
        IntPtr opened;
        foreach(int rate in new[]{48000,44100,16000,32000,22050,8000,11025,96000})
        foreach(ushort channels in new ushort[]{1,2})
        {
            token.ThrowIfCancellationRequested();
            var candidate=Pcm(rate,channels);
            IntPtr unused;
            if(waveInOpen(out unused,source.WinId,ref candidate,IntPtr.Zero,IntPtr.Zero,query|direct)!=0)continue;
            int result=waveInOpen(out opened,source.WinId,ref candidate,signal,IntPtr.Zero,callbackEvent|direct);
            if(result==32 || result==8 || result==10)continue; // unsupported format, operation or flag
            Check(result);
            device=opened;
            return candidate;
        }
        // Some WinMM implementations require the system format converter.
        var fallback=Pcm(Rate,1);
        Check(waveInOpen(out opened,source.WinId,ref fallback,signal,IntPtr.Zero,callbackEvent));
        device=opened;
        return fallback;
    }
    internal static int Downmix(byte[] pcm,int count)
    {
        if(pcm==null || count<0 || count>pcm.Length || (count&3)!=0)
            throw new InvalidDataException("Неполный стереосигнал.");
        for(int i=0;i<count;i+=4)
        {
            int mix=(BitConverter.ToInt16(pcm,i)+BitConverter.ToInt16(pcm,i+2))/2;
            pcm[i/2]=unchecked((byte)mix);pcm[i/2+1]=unchecked((byte)(mix>>8));
        }
        return count/2;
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
    internal static byte[] Prepare(byte[] pcm,int length,bool trimSilence,int rate=Rate,
        CancellationToken token=default(CancellationToken))
    {
        if(rate<8000 || rate>96000 || pcm==null || length<rate/4 || length>2*rate*Limit ||
            length>pcm.Length || (length&1)!=0)
            throw new InvalidDataException("Слишком короткая запись или микрофон недоступен.");
        int first=-1,last=0,block=2*(rate/50);
        for(int pos=0;pos<length;pos+=block)
        {
            token.ThrowIfCancellationRequested();
            int count=Math.Min(length-pos,block);
            if(!Quiet(pcm,pos,count))
            {
                if(first<0)first=pos;
                last=pos+count;
            }
        }
        if(first<0)throw new InvalidDataException("Микрофон передал тишину. Проверьте уровень и выключение звука.");
        if(!trimSilence)return LocalSpeech.Wave(pcm,length,rate,token);
        int guard=2*(rate/4);
        first=Math.Max(0,first-guard);
        last=Math.Min(length,last+guard);
        if(first>0)Buffer.BlockCopy(pcm,first,pcm,0,last-first);
        return LocalSpeech.Wave(pcm,last-first,rate,token);
    }
    readonly object audioGate=new object();
    MemoryStream activeAudio;

    internal byte[] RecentAudio(CancellationToken token)
    {
        byte[] pcm;
        int rate;
        lock(audioGate)
        {
            if(ending || activeAudio==null)return null;
            rate=capturedRate;
            int length=(int)activeAudio.Length;
            if(length<rate*4)return null;
            int size=Math.Min(length,rate*2*12);
            pcm=new byte[size];
            Buffer.BlockCopy(activeAudio.GetBuffer(),length-size,pcm,0,size);
        }
        try {return Prepare(pcm,pcm.Length,trim,rate,token);}
        catch(InvalidDataException){return null;}
        finally {Array.Clear(pcm,0,pcm.Length);}
    }
    void Append(MemoryStream data,byte[] buffer,int count)
    {
        int n=(int)Math.Min(count,2*capturedRate*Limit-data.Length);
        n-=n&1;
        if(n==0)return;
        int max=0;
        for(int i=0;i<n;i+=2)max=Math.Max(max,Math.Abs((int)BitConverter.ToInt16(buffer,i)));
        Peak=Math.Min(100,(int)(Math.Sqrt(max/32768.0)*100));
        lock(audioGate)data.Write(buffer,0,n);
        Milliseconds=(int)(data.Length*500/capturedRate);
    }
    internal byte[] Capture(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using(var data=new MemoryStream(Bytes))
        {
            lock(audioGate)activeAudio=data;
            try
            {
                if(source.Processed)ReadProcessed(data,token);
                else ReadWindows(data,token);
                token.ThrowIfCancellationRequested();
                lock(audioGate)activeAudio=null;
                return Prepare(data.GetBuffer(),(int)data.Length,trim,capturedRate,token);
            }
            finally
            {
                ending=true;
                lock(audioGate)activeAudio=null;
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
        byte[] buffer=null;
        int size=Marshal.SizeOf(typeof(Header)),index=0;
        IntPtr device=IntPtr.Zero;
        bool reset=false;
        try
        {
            var format=OpenWindows(ready.SafeWaitHandle.DangerousGetHandle(),out device,token);
            capturedRate=(int)format.rate;
            int blockBytes=(capturedRate/50)*format.align;
            buffer=new byte[blockBytes];
            for(int i=0;i<slots;i++)
            {
                var slot=blocks[i]=Marshal.AllocHGlobal(size+blockBytes);
                Marshal.StructureToPtr(new Header{data=IntPtr.Add(slot,size),size=blockBytes},slot,false);
                Check(waveInPrepareHeader(device,slot,size));
                prepared[i]=true;
                Check(waveInAddBuffer(device,slot,size));
            }
            token.ThrowIfCancellationRequested();
            if(ending)return;
            Check(waveInStart(device));
            var idle=Stopwatch.StartNew();
            while(data.Length<2*capturedRate*Limit)
            {
                token.ThrowIfCancellationRequested();
                if(ending){Check(waveInReset(device));reset=true;}
                else ready.WaitOne(45);
                for(int n=0;n<slots;n++)
                {
                    IntPtr slot=blocks[index];
                    var block=(Header)Marshal.PtrToStructure(slot,typeof(Header));
                    if((block.flags&1)==0)break;
                    if(block.recorded<0 || block.recorded>blockBytes || block.recorded%format.align!=0 ||
                       block.size!=blockBytes || block.data!=IntPtr.Add(slot,size))
                        throw new InvalidDataException("Повреждён пакет входного аудио.");
                    if(block.recorded>0)
                    {
                        Marshal.Copy(block.data,buffer,0,block.recorded);
                        Append(data,buffer,format.channels==2?Downmix(buffer,block.recorded):block.recorded);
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
                Array.Clear(buffer,0,buffer.Length);Marshal.Copy(buffer,0,IntPtr.Add(slot,size),buffer.Length);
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
