using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

static class GigaamWorker
{
    const int Rate=16000;
    const int MaxSeconds=120;
    const uint LoadPrivateDll=0x100|0x800; // This DLL's directory and System32.

    // Windows x64 layout from Sherpa-ONNX v2.0.4 c-api.h. Unused model families
    // are left zero. The library version and all runtime files are pinned.
    [StructLayout(LayoutKind.Explicit,Size=640)]
    struct RecognizerConfig
    {
        [FieldOffset(0)] internal int Rate;
        [FieldOffset(4)] internal int FeatureCount;
        [FieldOffset(40)] internal IntPtr NemoCtc;
        [FieldOffset(104)] internal IntPtr Tokens;
        [FieldOffset(112)] internal int Threads;
        [FieldOffset(120)] internal IntPtr Provider;
        [FieldOffset(128)] internal IntPtr ModelType;
        [FieldOffset(544)] internal IntPtr Decoder;
    }

    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    internal static extern IntPtr LoadLibraryEx(string path,IntPtr file,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true)]
    static extern IntPtr GetProcAddress(IntPtr library,string function);
    [DllImport("kernel32.dll")] internal static extern bool FreeLibrary(IntPtr library);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Version();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Create(ref RecognizerConfig config);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr MakeStream(IntPtr recognizer);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Delete(IntPtr instance);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Feed(IntPtr stream,int rate,[In] float[] audio,int size);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Decode(IntPtr recognizer,IntPtr stream);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Result(IntPtr stream);

    internal static T Api<T>(IntPtr dll,string name) where T:class
    {
        var entry=GetProcAddress(dll,name);
        if(entry==IntPtr.Zero)throw new IOException("В библиотеке распознавания отсутствует "+name+".");
        return (T)(object)Marshal.GetDelegateForFunctionPointer(entry,typeof(T));
    }

    internal static IntPtr Utf8(string value,List<IntPtr> allocated)
    {
        var bytes=Encoding.UTF8.GetBytes(value+"\0");
        var pointer=Marshal.AllocHGlobal(bytes.Length);
        allocated.Add(pointer);
        Marshal.Copy(bytes,0,pointer,bytes.Length);
        return pointer;
    }

    internal static string ReadUtf8(IntPtr value)
    {
        if(value==IntPtr.Zero)return "";
        const int limit=131072;
        int n=0;
        while(n<limit && Marshal.ReadByte(value,n)!=0)n++;
        if(n==limit)throw new InvalidDataException("Слишком длинный текст распознавания.");
        var bytes=new byte[n];
        Marshal.Copy(value,bytes,0,n);
        return new UTF8Encoding(false,true).GetString(bytes);
    }

    internal static float[] ReadWave(Stream input)
    {
        using(var reader=new BinaryReader(input,Encoding.UTF8,true))
        {
            if(reader.ReadUInt32()!=0x46464952)throw new InvalidDataException("Нет заголовка WAV.");
            int total=reader.ReadInt32();
            if(reader.ReadUInt32()!=0x45564157 || reader.ReadUInt32()!=0x20746d66 || reader.ReadInt32()!=16 ||
                reader.ReadUInt16()!=1 || reader.ReadUInt16()!=1 || reader.ReadInt32()!=Rate ||
                reader.ReadInt32()!=Rate*2 || reader.ReadUInt16()!=2 || reader.ReadUInt16()!=16 || reader.ReadUInt32()!=0x61746164)
                throw new InvalidDataException("Ожидается моно PCM 16 бит, 16 кГц.");
            int bytes=reader.ReadInt32();
            if(bytes<2 || bytes%2!=0 || bytes>Rate*2*MaxSeconds || total!=bytes+36)
                throw new InvalidDataException("Запись повреждена или превышает 120 секунд.");
            byte[] pcm=reader.ReadBytes(bytes);
            try
            {
                if(pcm.Length!=bytes)throw new EndOfStreamException("Некорректная длина записи.");
                var samples=new float[bytes/2];
                for(int i=0;i<samples.Length;i++)
                    samples[i]=unchecked((short)(pcm[2*i]|pcm[2*i+1]<<8))/32768f;
                return samples;
            }
            finally { Array.Clear(pcm,0,pcm.Length); }
        }
    }

    internal static int Boundary(float[] samples,int start)
    {
        int tail=samples.Length-start;
        if(tail<=26*Rate)return samples.Length;
        const int window=Rate/10;
        int best=start+25*Rate;
        double minimum=Double.PositiveInfinity;
        // Look for a quieter break near the end of a 25-second window.
        for(int edge=start+20*Rate;edge<=start+25*Rate;edge+=window)
        {
            double energy=0;
            for(int i=edge-window;i<edge+window;i++)energy+=samples[i]*samples[i];
            if(energy<=minimum){minimum=energy;best=edge;}
        }
        return best;
    }

    static string Recognize(string work,float[] samples)
    {
        if(IntPtr.Size!=8)throw new PlatformNotSupportedException("GigaAM требует Windows x64.");
        IntPtr dll=LoadLibraryEx(Path.Combine(work,"sherpa-onnx-c-api.dll"),IntPtr.Zero,LoadPrivateDll);
        if(dll==IntPtr.Zero)throw new IOException("Не удалось открыть Sherpa-ONNX. Код Windows "+Marshal.GetLastWin32Error()+".");
        var allocated=new List<IntPtr>();
        try
        {
            if(ReadUtf8(Api<Version>(dll,"SherpaOnnxGetVersionStr")())!="2.0.4")
                throw new InvalidDataException("Версия Sherpa-ONNX не совпала с ожидаемой.");
            var create=Api<Create>(dll,"SherpaOnnxCreateOfflineRecognizer");
            var close=Api<Delete>(dll,"SherpaOnnxDestroyOfflineRecognizer");
            var make=Api<MakeStream>(dll,"SherpaOnnxCreateOfflineStream");
            var freeStream=Api<Delete>(dll,"SherpaOnnxDestroyOfflineStream");
            var feed=Api<Feed>(dll,"SherpaOnnxAcceptWaveformOffline");
            var decode=Api<Decode>(dll,"SherpaOnnxDecodeOfflineStream");
            var result=Api<Result>(dll,"SherpaOnnxGetOfflineStreamResult");
            var freeResult=Api<Delete>(dll,"SherpaOnnxDestroyOfflineRecognizerResult");
            var config=new RecognizerConfig {
                Rate=Rate,FeatureCount=80,Threads=Math.Max(1,Math.Min(4,Environment.ProcessorCount)),
                NemoCtc=Utf8(Path.Combine(work,"model.int8.onnx"),allocated),
                Tokens=Utf8(Path.Combine(work,"tokens.txt"),allocated),
                Provider=Utf8("cpu",allocated),ModelType=Utf8("nemo_ctc",allocated),
                Decoder=Utf8("greedy_search",allocated)
            };
            var recognizer=create(ref config);
            if(recognizer==IntPtr.Zero)throw new IOException("Движок не смог открыть модель GigaAM.");
            try
            {
                var transcript=new List<string>();
                for(int start=0;start<samples.Length;)
                {
                    int end=Boundary(samples,start);
                    var stream=make(recognizer);
                    if(stream==IntPtr.Zero)throw new IOException("Не удалось создать поток GigaAM.");
                    var segment=new float[end-start];
                    try
                    {
                        Array.Copy(samples,start,segment,0,segment.Length);
                        feed(stream,Rate,segment,segment.Length);
                        decode(recognizer,stream);
                        var value=result(stream);
                        if(value==IntPtr.Zero)throw new IOException("Распознаватель не вернул результат.");
                        try
                        {
                            var text=ReadUtf8(Marshal.ReadIntPtr(value)).Trim();
                            if(text.Length>0)transcript.Add(text);
                        }
                        finally { freeResult(value); }
                    }
                    finally
                    {
                        freeStream(stream);
                        Array.Clear(segment,0,segment.Length);
                    }
                    start=end;
                }
                return String.Join(" ",transcript);
            }
            finally { close(recognizer); }
        }
        finally
        {
            foreach(var ptr in allocated)Marshal.FreeHGlobal(ptr);
            FreeLibrary(dll);
        }
    }

    internal static int Run()
    {
        float[] samples=null;
        try
        {
            using(var input=Console.OpenStandardInput())samples=ReadWave(input);
            var work=Directory.GetCurrentDirectory();
            using(GigaamSpeech.PinPrepared(work))
            using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)))
                output.WriteLine(Recognize(work,samples));
            return 0;
        }
        catch(Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
        finally { if(samples!=null)Array.Clear(samples,0,samples.Length); }
    }
}
