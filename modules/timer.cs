using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Run the upstream application unmodified. It provides its own WebView2
// popup, miniature mode, progress icon and persisted task database.
class Tool:Orbit
{
    const string Release="https://github.com/alxrouse77/task-timer/releases/download/v1.0.0/TaskTimer-v1.0.0-win.zip";
    const string ZipDigest="02ae5eabd14b405ee372304ef290b6e1d2e5c3e558151b5d75011c4aca6ee40e";
    const string ProgramDigest="7bca32656ca408a9c29ea8670b5e29bb4d03e6238a989102880599897d794f5b";
    const string ShowEvent=@"Local\AgyTimerApp_ShowWindow_v1";
    static readonly string Home=Path.Combine(Root,"TaskTimer");
    readonly Portable package=new Portable();
    Process child;
    System.Windows.Forms.Timer watch;
    bool pending;
    internal static void Preload(Portable p){p.Fetch(Release,298223,ZipDigest,Path.Combine(Home,"1.0.0.zip"));}
    static bool ShowExisting()
    {
        EventWaitHandle handle;
        if(!EventWaitHandle.TryOpenExisting(ShowEvent,out handle))return false;
        using(handle)return handle.Set();
    }
    protected override async void StartModule()
    {
        try
        {
            if(ShowExisting())throw new IOException("Открыт отдельный Task Timer. Закройте его в трее, чтобы запустить через sTools.");
            await Task.Run(delegate {
                string zip=Path.Combine(Home,"1.0.0.zip");
                Preload(package);
                package.Extract(zip,ZipDigest,Home,2*1024*1024);
            });
            if(package.Cancelled||IsDisposed)return;
            child=Portable.Start(new ProcessStartInfo(Path.Combine(Home,"Timer.exe")){
                UseShellExecute=false,WorkingDirectory=Home},ProgramDigest);
            watch=Every(400,delegate {
                if(child.HasExited){Environment.ExitCode=child.ExitCode;Application.ExitThread();}
                else if(pending)pending=!ShowExisting();
            });
        }
        catch(Exception ex)
        {
            if(package.Cancelled||IsDisposed)return;
            Console.Error.WriteLine("Таймер · "+ex.Message); Environment.ExitCode=1;Application.ExitThread();
        }
    }
    protected override void Open(){pending=!ShowExisting();}
    protected override void StopModule()
    {
        package.Dispose();
        if(watch!=null)watch.Dispose();
        if(child==null)return;
        try
        {
            if(!child.HasExited)
            {
                child.CloseMainWindow();
                // 1.0.0 maps WM_CLOSE to hiding in the tray. Only the exact
                // process we launched is owned, never an existing instance.
                if(!child.WaitForExit(1000)){child.Kill();child.WaitForExit(900);}
            }
        }
        finally{child.Dispose();}
    }
}
