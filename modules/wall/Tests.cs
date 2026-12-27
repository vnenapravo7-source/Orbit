#if WALL_TEST
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Windows.Forms;

partial class Tool
{
    static int checks;
    static void Check(bool success,string label)
    {
        if(!success)throw new Exception(label);
        checks++;
    }
    static string HashText(string text)
    {
        using(var bytes=new MemoryStream(Encoding.UTF8.GetBytes(text)))return Portable.Hash(bytes);
    }
    static void Add(ZipArchive zip,string name,string text)
    {
        using(var file=zip.CreateEntry(name).Open())
        {
            byte[] data=Encoding.UTF8.GetBytes(text);
            file.Write(data,0,data.Length);
        }
    }

    static void LocalPackage()
    {
        // This is a tiny inert fixture. It is never executed, installed
        // in a real profile or used to satisfy the pinned release checks.
        const string app="Not an executable",css="div{color:red}";
        const int length=17+14;
        string folder=Path.Combine(Path.GetTempPath(),"sTools-wall-"+Guid.NewGuid().ToString("N"));
        string file=Path.Combine(folder,"fixture.zip"),dest=Path.Combine(folder,"copy");
        string program=HashText(app);
        string digest=HashText("AsciiLive.exe\n"+program+"\nui/scene.css\n"+HashText(css)+"\n");
        Directory.CreateDirectory(folder);
        try
        {
            using(var output=File.Open(file,FileMode.CreateNew,FileAccess.Write))
            using(var zip=new ZipArchive(output,ZipArchiveMode.Create))
            {
                Add(zip,"ui/scene.css",css);
                Add(zip,"AsciiLive.exe",app);
            }
            using(var package=new Portable())
            {
                string archiveHash;
                using(var data=File.OpenRead(file))archiveHash=Portable.Hash(data);
                package.Extract(file,archiveHash,dest,length);
                Func<bool> valid=()=>VerifyTree(dest,package,length,2,digest,program);
                Check(valid() && File.Exists(file),"extract ZIP and retain original");
                Check(!VerifyCatalog(dest,package),"synthetic package cannot pass release validation");
                string saver=Path.Combine(dest,"AsciiLive.scr");
                File.Copy(Path.Combine(dest,"AsciiLive.exe"),saver);
                Check(valid(),"official screen saver copy is optional");
                File.WriteAllText(saver,new string('X',app.Length),new UTF8Encoding(false));
                Check(!valid(),"reject a replacement screen saver");
                File.Delete(saver);
                string script=Path.Combine(dest,"ui","scene.css");
                File.WriteAllText(script,new string('x',css.Length),new UTF8Encoding(false));
                Check(!valid(),"detect same-length resource modification");
                package.Extract(file,archiveHash,dest,length);
                Check(valid(),"repair from checked cache");
                string extra=Path.Combine(dest,"unexpected.dll");
                File.WriteAllText(extra,"");
                Check(!valid() && File.Exists(extra),"reject and preserve unknown file");
                File.Delete(extra);
                File.Delete(script);
                Check(!valid(),"missing resource");
                try
                {
                    package.Extract(file,new string('0',64),dest,length);
                    throw new Exception("bad archive accepted");
                }
                catch(InvalidDataException){Check(!File.Exists(script),"hash verified before extraction");}
            }
        }
        finally{Directory.Delete(folder,true);}
        var cancelled=new Portable();
        cancelled.Dispose();
        try{Preload(cancelled);throw new Exception("cancelled download continued");}
        catch(OperationCanceledException){checks++;}
    }

    static void LocalEvents()
    {
        // Never address the user's AsciiLive. Exercise the same IPC path
        // with isolated names and a hidden WinForms test window.
        Check(!OwnUi(null),"external session cannot be owned");
        string prefix="sTools-wall-test-"+Guid.NewGuid().ToString("N");
        string gate=prefix+"-mutex",name=prefix+"-event";
        using(var signal=new EventWaitHandle(false,EventResetMode.AutoReset,name))
        {
            Check(!Signal(gate,name,()=>true) && !signal.WaitOne(0),"no unguarded signals");
            using(var mutex=new Mutex(false,gate))
            {
                Check(!Signal(gate,prefix+"-missing",()=>true),"pending until upstream listener exists");
                Check(!Signal(gate,name,()=>OwnUi(null)) && !signal.WaitOne(0),"foreign exit rejected");
                Check(Signal(gate,name,()=>true) && signal.WaitOne(0) && !signal.WaitOne(0),"open once");
                if(Environment.OSVersion.Platform==PlatformID.Win32NT)
                using(var self=Process.GetCurrentProcess())
                {
                    var window=new NativeWindow();
                    try
                    {
                        window.CreateHandle(new CreateParams());
                        Check(Signal(gate,name,()=>OwnUi(self)) && signal.WaitOne(0),"own hidden UI can exit");
                    }
                    finally{window.DestroyHandle();}
                }
            }
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        var info=StartInfo();
        Check(!info.UseShellExecute && String.IsNullOrEmpty(info.Arguments),"plain gallery launch");
        Check(info.FileName==Path.Combine(Root,"AsciiLive","1.7.1","AsciiLive.exe") &&
              info.WorkingDirectory==Path.GetDirectoryName(info.FileName),"pinned program folder");
        Check(Archive==Path.Combine(Root,"AsciiLive","1.7.1.zip") && Compressed==54989293,
            "catalog download location");
        Check(AsciiSource.EndsWith("/v1.7.1/AsciiLive-win-x64.zip",StringComparison.Ordinal) &&
            AsciiArchive=="a6afaa2e4b6cbf2d544c9836a10adc77c7c14ab24104f9b915e0c7a2d9f9c1e3","release metadata");
        Check(SingleInstance=="AsciiLive.SingleInstance" && ShowEvent=="AsciiLive.ShowGallery" &&
              ExitEvent=="AsciiLive.Exit","v1.7.1 signal names");
        LocalPackage();LocalEvents();
        if(args.Length>0)using(var package=new Portable())
        {
            Check(VerifyCatalog(args[0],package),"original portable release");
            if(args.Length>1)Check(!VerifyCatalog(args[1],package),"modified catalog");
            if(args.Length>2)
            using(var zip=File.OpenRead(args[2]))
                Check(zip.Length==Compressed && package.CheckedHash(zip)==AsciiArchive,"original ZIP digest");
        }
        Console.WriteLine("AsciiLive adapter: "+checks+" checks passed");
    }
}
#endif
