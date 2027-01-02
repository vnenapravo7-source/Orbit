using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;

static class GigaamSpeech
{
    internal const string ModelName="gigaam-v3-ru-e2e-ctc-int8.tar.bz2";
    internal const string EngineName="sherpa-onnx-v2.0.4-win-x64-c-api.tar.bz2";
    internal const string CacheName="gigaam-v3-data";
    internal const string NetworkModel="sherpa-onnx-nemo-ctc-punct-giga-am-v3-russian-2025-12-16";
    internal const string NetworkEngine="sherpa-onnx-v2.0.4-win-x64-shared-MT-MinSizeRel-no-tts-lib";
    const string Release="https://github.com/k2-fsa/sherpa-onnx/releases/download/";
    internal static readonly LocalSpeech.Asset Model=new LocalSpeech.Asset(
        ModelName,163282594,"20e41e160efa6f2460a7ef6554cdbbb9e8fffb2b92e6bc708e9406bd8b9256ea",
        Release+"asr-models/"+NetworkModel+".tar.bz2");
    internal static readonly LocalSpeech.Asset Engine=new LocalSpeech.Asset(
        EngineName,7168064,"b4bd82e3e7aa3ea41e1f2f086fbcf6bc0189dbef86e7fd1cfc813c90e434e302",
        Release+"v2.0.4/"+NetworkEngine+".tar.bz2");

    sealed class Member
    {
        internal readonly string Entry;
        internal readonly LocalSpeech.Asset Leaf;
        internal Member(string folder,string name,int bytes,string hash)
        {
            Entry=folder+"/"+name;
            Leaf=new LocalSpeech.Asset(name,bytes,hash);
        }
    }

    static readonly Member[] Weights={
        new Member(NetworkModel,"model.int8.onnx",224893661,"d5fea8df94263c285e54b21e5774b707c707192d3bdbeffd7b1eb07fb6743b35"),
        new Member(NetworkModel,"tokens.txt",2007,"142de7570b3de5b3035ce111a89c228e80e6085273731d944093ddf24fa539cd")
    };
    static readonly Member[] Runtime={
        new Member(NetworkEngine+"/lib","onnxruntime.dll",14782464,"6d1f09122e4337740564c01dcb342491e768c27c9bd19d32bc56f41d0d9671c8"),
        new Member(NetworkEngine+"/lib","onnxruntime_providers_shared.dll",104960,"cbdd3a5bf8df5f4f3a832d2d24ac0013629393d80046a242cb122be3b559b81f"),
        new Member(NetworkEngine+"/lib","sherpa-onnx-c-api.dll",4547072,"78e437a937b9d9b56c7002dc201762e4a8a41cb172f594392af18c60d1ddac1f")
    };

    static void Kill(Process child)
    {
        if(child==null)return;
        try { if(!child.HasExited)child.Kill(); }
        catch(InvalidOperationException) {}
        catch(System.ComponentModel.Win32Exception e) { Trace.TraceError("GigaAM stop: "+e.NativeErrorCode); }
    }

    static void Extract(string archive,string work,Member member,CancellationToken stop)
    {
        string tar=Path.Combine(Environment.SystemDirectory,"tar.exe");
        if(!File.Exists(tar))throw new IOException("Для подготовки GigaAM v3 требуется системная tar.exe Windows 10 или 11.");
        string destination=Path.Combine(work,member.Leaf.Name);
        string temporary=destination+"."+Guid.NewGuid().ToString("N");
        var info=new ProcessStartInfo(tar,"-xOf \""+archive+"\" \""+member.Entry+"\"") {
            WorkingDirectory=work,UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardErrorEncoding=Encoding.UTF8
        };
        info.EnvironmentVariables["PATH"]=Environment.SystemDirectory;
        try
        {
            using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            using(var timer=CancellationTokenSource.CreateLinkedTokenSource(stop))
            {
                stop.ThrowIfCancellationRequested();
                timer.CancelAfter(105000);
                using(var child=Process.Start(info))
                using(timer.Token.Register(()=>Kill(child)))
                {
                    if(child==null)throw new IOException("Не удалось запустить распаковку.");
                    try
                    {
                        var log=child.StandardError.ReadToEndAsync();
                        var input=child.StandardOutput.BaseStream;
                        var buffer=new byte[128*1024];
                        int n;
                        while((n=input.Read(buffer,0,buffer.Length))>0)
                        {
                            timer.Token.ThrowIfCancellationRequested();
                            if(output.Length+n>member.Leaf.Size)
                                throw new InvalidDataException("Содержимое архива превышает заявленный размер.");
                            output.Write(buffer,0,n);
                        }
                        child.WaitForExit();
                        stop.ThrowIfCancellationRequested();
                        if(timer.IsCancellationRequested)throw new TimeoutException("Время распаковки файлов GigaAM истекло.");
                        if(child.ExitCode!=0)
                            throw new IOException("Не удалось распаковать "+member.Leaf.Name+". "+log.GetAwaiter().GetResult().Trim());
                        member.Leaf.Verify(output,stop);
                    }
                    finally { Kill(child); }
                }
            }
            stop.ThrowIfCancellationRequested();
            if(File.Exists(destination)) {
                LocalSpeech.RejectLink(destination);
                File.Replace(temporary,destination,null);
            }
            else File.Move(temporary,destination);
        }
        finally { File.Delete(temporary); }
    }

    static bool Prepared(string destination,Member file,CancellationToken stop)
    {
        if(!File.Exists(Path.Combine(destination,file.Leaf.Name)))return false;
        try { file.Leaf.CheckInstalled(destination,stop); return true; }
        catch(LocalSpeech.BadCache) { return false; }
    }

    static void PrepareMembers(string folder,string work,LocalSpeech.Asset pack,Member[] entries,CancellationToken stop)
    {
        var missing=entries.Where(m=>!Prepared(work,m,stop)).ToArray();
        if(missing.Length==0)return;
        string archive=Path.Combine(folder,pack.Name);
        using(pack.OpenVerified(archive,stop)) {
            foreach(var entry in missing) Extract(archive,work,entry,stop);
        }
    }

    internal static void Prepare(string folder,CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        LocalSpeech.RejectLink(folder);
        string work=Path.Combine(folder,CacheName);
        Directory.CreateDirectory(work);
        LocalSpeech.RejectLink(work);
        PrepareMembers(folder,work,Engine,Runtime,stop);
        PrepareMembers(folder,work,Model,Weights,stop);
    }

    internal static void RemovePrepared(string folder)
    {
        string work=Path.Combine(folder,CacheName);
        if(!Directory.Exists(work))return;
        LocalSpeech.RejectLink(work);
        foreach(var member in Weights.Concat(Runtime))
        {
            string item=Path.Combine(work,member.Leaf.Name);
            if(!File.Exists(item))continue;
            LocalSpeech.RejectLink(item);
            File.Delete(item);
        }
        if(!Directory.EnumerateFileSystemEntries(work).Any())Directory.Delete(work);
    }

    sealed class PreparedFiles : IDisposable
    {
        internal readonly List<FileStream> Handles=new List<FileStream>();
        public void Dispose()
        {
            foreach(var handle in Handles)handle.Dispose();
        }
    }

    internal static IDisposable PinPrepared(string work)
    {
        LocalSpeech.RejectLink(work);
        var pinned=new PreparedFiles();
        try
        {
            // Validate and lock bytes in the process that loads the native APIs.
            foreach(var member in Weights.Concat(Runtime))
                pinned.Handles.Add(member.Leaf.OpenVerified(Path.Combine(work,member.Leaf.Name),CancellationToken.None));
            return pinned;
        }
        catch
        {
            pinned.Dispose();
            throw;
        }
    }

    internal static string Run(string folder,byte[] wav,CancellationToken stop)
    {
        Prepare(folder,stop);
        string work=Path.Combine(folder,CacheName);
        return RunWorker(work,"--gigaam-asr","GigaAM v3",wav,stop);
    }

    internal static string RunWorker(string work,string command,string title,byte[] wav,CancellationToken stop)
    {
        var info=new ProcessStartInfo(Application.ExecutablePath,command) {
            WorkingDirectory=work,UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=Encoding.UTF8,
            StandardErrorEncoding=Encoding.UTF8
        };
        info.EnvironmentVariables["PATH"]=Environment.SystemDirectory;
        using(var timer=CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            timer.CancelAfter(180000);
            stop.ThrowIfCancellationRequested();
            using(var child=Process.Start(info))
            using(timer.Token.Register(()=>Kill(child)))
            {
                if(child==null)throw new IOException("Не удалось открыть процесс "+title+".");
                try
                {
                    var captured=child.StandardOutput.ReadToEndAsync();
                    var errors=child.StandardError.ReadToEndAsync();
                    try {
                        child.StandardInput.BaseStream.Write(wav,0,wav.Length);
                        child.StandardInput.Close();
                    }
                    catch(IOException) {
                        if(!child.WaitForExit(1000))throw;
                    }
                    child.WaitForExit();
                    stop.ThrowIfCancellationRequested();
                    if(timer.IsCancellationRequested)throw new TimeoutException("Время распознавания "+title+" истекло.");
                    if(child.ExitCode!=0) {
                        var error=errors.GetAwaiter().GetResult().Trim();
                        throw new IOException("Сбой "+title+"."+(error.Length>0?" "+error:""));
                    }
                    return captured.GetAwaiter().GetResult().Trim();
                }
                finally { Kill(child); }
            }
        }
    }
}
