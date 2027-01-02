using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

partial class Tool
{
    const string ZipDigest="02ae5eabd14b405ee372304ef290b6e1d2e5c3e558151b5d75011c4aca6ee40e";
    const string ResourcePrefix="sTools.TimerFork.";
    static string Home {get {return Path.Combine(Root,"TaskTimer");}}
    readonly Portable package=new Portable();
    Task<string> preparation;
    Process child;

    internal static void Preload(Portable package)
    {
        Portable.DirectoryFor(Root);
        InstallArchive(package,Home);
    }

    static void InstallArchive(Portable package,string home)
    {
        Portable.DirectoryFor(home);
        package.InstallResource(ResourcePrefix+"upstream.zip",Path.Combine(home,"1.0.0.zip"));
    }

    internal static void Unpack(Portable package,string directory)
    {
        package.Extract(Path.Combine(directory,"1.0.0.zip"),ZipDigest,directory,2*1024*1024);
    }

    internal static string PrepareFork(Portable package,string home)
    {
        InstallArchive(package,home);
        string directory=Path.Combine(home,"Fork");
        package.Extract(Path.Combine(home,"1.0.0.zip"),ZipDigest,directory,2*1024*1024,key=>
            key=="www/styles.css" || key=="Microsoft.Web.WebView2.Core.dll" ||
            key=="Microsoft.Web.WebView2.WinForms.dll" || key=="WebView2Loader.dll");
        string web=Path.Combine(directory,"www");
        package.InstallResource(ResourcePrefix+"index.html",Path.Combine(web,"index.html"));
        package.InstallResource(ResourcePrefix+"app.js",Path.Combine(web,"app.js"));
        return package.InstallResource(ResourcePrefix+"exe",Path.Combine(directory,"Timer.exe"));
    }

    async void OpenFork(char command)
    {
        if(package.Cancelled || IsDisposed)return;
        try
        {
            if(child!=null && child.HasExited) { child.Dispose();child=null; }
            if(child==null)
            {
                Portable.DirectoryFor(Root);
                var job=preparation ?? (preparation=Task.Run(()=>PrepareFork(package,Home)));
                string digest=await job;
                if(package.Cancelled || IsDisposed)return;
                if(child==null)
                {
                    string directory=Path.Combine(Home,"Fork");
                    child=Portable.Start(new ProcessStartInfo(Path.Combine(directory,"Timer.exe")){
                        UseShellExecute=false,WorkingDirectory=directory,
                        Arguments=command=='O'?"--from-stools":"--from-stools --background",RedirectStandardInput=true
                    },digest);
                    if(child==null)throw new IOException("Не удалось запустить трекер времени.");
                }
            }
            PassActivation(child);
            child.StandardInput.Write(command);
            child.StandardInput.Flush();
        }
        catch(Exception ex)
        {
            if(!IsDisposed && !package.Cancelled)Warn(ex.GetBaseException().Message);
        }
        finally
        {
            if(preparation!=null && preparation.IsCompleted)preparation=null;
        }
    }

    void StopClassic()
    {
        package.CancelAndWait(preparation);
        if(child==null)return;
        try
        {
            if(child.HasExited)return;
            try
            {
                child.StandardInput.Write('X');
                child.StandardInput.Close();
            }
            catch(IOException ex) { Console.Error.WriteLine(ex.Message); }
            if(!child.WaitForExit(1750) && !child.HasExited)
            {
                Console.Error.WriteLine("Таймер · процесс не завершился за отведённое время.");
                child.Kill();
                child.WaitForExit(750);
            }
        }
        finally { child.Dispose();child=null; }
    }
}
