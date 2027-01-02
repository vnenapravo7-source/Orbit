using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

static class ParakeetUltra
{
    internal const string ModelName="parakeet-ultra-Q4_K_M.gguf";
    const string Package="transcribe-native-windows-x86_64-cpu-vulkan/";
    internal static readonly LocalSpeech.Asset Model=new LocalSpeech.Asset(
        ModelName,486280096,"c69b7a5f9071a7afd8a1818ef7ae542c386c4b01ed0cac380c19a99947646bf9",
        "https://huggingface.co/handy-computer/parakeet-ultra-gguf/resolve/a1539be1b849ea7463b88343e5277b373d0c4ea9/"+ModelName);
    internal static readonly LocalSpeech.Asset Engine=new LocalSpeech.Asset(
        "transcribe-native-0.6.0-windows-x86_64-cpu-vulkan.tar.gz",18044508,
        "d30604227513b5b6545544940806379b5d4e2349efd47265d4db6611cdab453f",
        "https://github.com/handy-computer/transcribe.cpp/releases/download/v0.6.0/transcribe-native-0.6.0-windows-x86_64-cpu-vulkan.tar.gz");

    static readonly LocalSpeech.Asset[] Dlls={
        new LocalSpeech.Asset("ggml-base.dll",712192,"1b654f23ed4e0a931966564eae842cbc592baa99ff186abf3c1f79faa472ba9c"),
        new LocalSpeech.Asset("ggml-cpu-alderlake.dll",1114624,"7f403f19221aec401ac729d56b92a2e81ed349dc5cd85e155dd07b1fe5f7f269"),
        new LocalSpeech.Asset("ggml-cpu-cannonlake.dll",1232896,"9213efa90456d00d7b638a19809ced43f1a0b3e2de76170a7483336e925e18d5"),
        new LocalSpeech.Asset("ggml-cpu-cascadelake.dll",1235456,"fe92aafc4d3070afcb7e3880fafa746e8e2bbd309daddf27ae35e379b3feefc1"),
        new LocalSpeech.Asset("ggml-cpu-haswell.dll",1116160,"45b56ae5547a86bb27ac4298fae6cb1a9444be6975fe99198192636b0ecd201e"),
        new LocalSpeech.Asset("ggml-cpu-icelake.dll",1235456,"1c085e030e136b525521b595f98219a2704f9e93526b67de673016e2d40ae3ba"),
        new LocalSpeech.Asset("ggml-cpu-sandybridge.dll",1094144,"5e9f9f9245db70a63aaf5fdfa7459ea66d46f7bb23083b871484e2fcdbe15858"),
        new LocalSpeech.Asset("ggml-cpu-skylakex.dll",1232896,"f3742dd33d3546df7d54bf19202190dbf38d8269646bc0e840d7b655f5781cf8"),
        new LocalSpeech.Asset("ggml-cpu-sse42.dll",861184,"db4ff45b3fd9fa8b8f371760cdb98aed53a3141c77e7b53b1938239979061a81"),
        new LocalSpeech.Asset("ggml-cpu-x64.dll",862208,"c636957d6b10291e8af897e33328534d5ae39fef4abbf5629da22143aa8de3eb"),
        new LocalSpeech.Asset("ggml.dll",61440,"c2e0953c4ec01f71a0dfb991382d8c2d240a63ade24ec390d36dfb3319fe495a"),
        new LocalSpeech.Asset("transcribe.dll",2636288,"5b6e946a852b995b1e2454c105bc418a5af30628e203d83e57ab4e6a55b852e7"),
    };

    static void Copy(Stream input,Stream output,long size,CancellationToken stop)
    {
        byte[] buffer=new byte[32768];
        while(size>0)
        {
            stop.ThrowIfCancellationRequested();
            int read=input.Read(buffer,0,(int)Math.Min(buffer.Length,size));
            if(read==0)throw new EndOfStreamException("Архив transcribe.cpp повреждён.");
            if(output!=null)output.Write(buffer,0,read);
            size-=read;
        }
    }

    internal static void Extract(string archive,string work,CancellationToken stop)
    {
        var pending=Dlls.ToDictionary(d=>Package+d.Name,StringComparer.Ordinal);
        using(var file=Engine.OpenVerified(archive,stop))
        using(var gzip=new GZipStream(file,CompressionMode.Decompress))
        using(var tar=new BinaryReader(gzip,Encoding.ASCII,true))
        {
            while(pending.Count>0)
            {
                stop.ThrowIfCancellationRequested();
                var header=tar.ReadBytes(512);
                if(header.Length!=512 || header[0]==0)throw new InvalidDataException("В архиве отсутствуют DLL transcribe.cpp.");
                string name=Encoding.ASCII.GetString(header,0,100).TrimEnd('\0');
                long size=Convert.ToInt64(Encoding.ASCII.GetString(header,124,12).Trim(' ','\0'),8);
                if(size<0 || size>64*1024*1024)throw new InvalidDataException("Некорректная длина файла transcribe.cpp.");
                LocalSpeech.Asset asset;
                if(pending.TryGetValue(name,out asset))
                {
                    if(size!=asset.Size || (header[156]!=0 && header[156]!=(byte)'0'))
                        throw new InvalidDataException("Неожиданный файл transcribe.cpp.");
                    using(var output=new FileStream(Path.Combine(work,asset.Name),FileMode.CreateNew,FileAccess.ReadWrite))
                    {
                        Copy(gzip,output,size,stop);
                        asset.Verify(output,stop);
                    }
                    pending.Remove(name);
                }
                else Copy(gzip,null,size,stop);
                Copy(gzip,null,(512-size%512)%512,stop);
            }
        }
    }

    internal static string Run(string folder,byte[] wav,CancellationToken stop)
    {
        LocalSpeech.RejectLink(folder);
        string work=Path.Combine(folder,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try {
            Extract(Path.Combine(folder,Engine.Name),work,stop);
            return GigaamSpeech.RunWorker(work,"--parakeet-ultra-asr",Model.Title,wav,stop);
        }
        finally { Directory.Delete(work,true); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Backends();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Open(IntPtr path,IntPtr modelParams,IntPtr sessionParams,out IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int Decode(IntPtr session,[In] float[] pcm,int count,IntPtr options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr Text(IntPtr session);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void Free(IntPtr session);

    static void Check(int status,string operation)
    {
        if(status!=0)throw new IOException(operation+" · transcribe.cpp, код "+status+".");
    }

    static string Recognize(string work,string model,float[] samples)
    {
        IntPtr dll=GigaamWorker.LoadLibraryEx(Path.Combine(work,"transcribe.dll"),IntPtr.Zero,0x100|0x800);
        if(dll==IntPtr.Zero)throw new IOException("Не удалось открыть transcribe.cpp. Код Windows "+Marshal.GetLastWin32Error()+".");
        var allocated=new List<IntPtr>();
        try
        {
            var init=GigaamWorker.Api<Backends>(dll,"transcribe_init_backends_default");
            var open=GigaamWorker.Api<Open>(dll,"transcribe_open");
            var decode=GigaamWorker.Api<Decode>(dll,"transcribe_run");
            var text=GigaamWorker.Api<Text>(dll,"transcribe_full_text");
            var free=GigaamWorker.Api<Free>(dll,"transcribe_session_free");
            Check(init(),"Запуск CPU");
            IntPtr session;
            Check(open(GigaamWorker.Utf8(model,allocated),IntPtr.Zero,IntPtr.Zero,out session),"Открытие Parakeet Ultra");
            try
            {
                Check(decode(session,samples,samples.Length,IntPtr.Zero),"Распознавание Parakeet Ultra");
                return GigaamWorker.ReadUtf8(text(session));
            }
            finally { free(session); }
        }
        finally
        {
            foreach(var ptr in allocated) Marshal.FreeHGlobal(ptr);
            GigaamWorker.FreeLibrary(dll);
        }
    }

    internal static int Worker()
    {
        float[] samples=null;
        var handles=new List<FileStream>();
        try
        {
            string work=Directory.GetCurrentDirectory();
            LocalSpeech.RejectLink(work);
            string modelFolder=Path.GetDirectoryName(work);
            LocalSpeech.RejectLink(modelFolder);
            foreach(var dll in Dlls)
                handles.Add(dll.OpenVerified(Path.Combine(work,dll.Name),CancellationToken.None));
            string model=Path.Combine(modelFolder,ModelName);
            handles.Add(Model.OpenVerified(model,CancellationToken.None));
            using(var input=Console.OpenStandardInput())samples=GigaamWorker.ReadWave(input);
            using(var output=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)))
                output.WriteLine(Recognize(work,model,samples));
            return 0;
        }
        catch(Exception e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
        finally
        {
            if(samples!=null)Array.Clear(samples,0,samples.Length);
            foreach(var handle in handles)handle.Dispose();
        }
    }
}
