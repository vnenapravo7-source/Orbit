using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// The optional upstream journal keeps its own data and tray integration.
partial class Tool
{
    const string Release="https://github.com/alxrouse77/task-timer/releases/download/v1.0.0/TaskTimer-v1.0.0-win.zip";
    const string ZipDigest="02ae5eabd14b405ee372304ef290b6e1d2e5c3e558151b5d75011c4aca6ee40e";
    const string ProgramDigest="7bca32656ca408a9c29ea8670b5e29bb4d03e6238a989102880599897d794f5b";
    const string ShowEvent=@"Local\AgyTimerApp_ShowWindow_v1";
    const string SingleInstance=@"Local\AgyTimerApp_SingleInstance_v1";
    static string Home {get {return Path.Combine(Root,"TaskTimer");}}
    readonly Portable package=new Portable();
    Task preparation;
    Process child;
    System.Windows.Forms.Timer watch;
    bool pending;
    internal static void Preload(Portable p){p.Fetch(Release,298223,ZipDigest,Path.Combine(Home,"1.0.0.zip"));}
    internal static void Unpack(Portable p,string directory)
    {
        p.Extract(Path.Combine(directory,"1.0.0.zip"),ZipDigest,directory,2*1024*1024);
    }
    static void CheckSingleInstance()
    {
        const string busy="Открыт отдельный Task Timer. Закройте его в трее, чтобы запустить через sTools.";
        Mutex mutex;
        if(Mutex.TryOpenExisting(SingleInstance,out mutex)) { mutex.Dispose();throw new IOException(busy); }
        EventWaitHandle handle;
        if(EventWaitHandle.TryOpenExisting(ShowEvent,out handle)) { handle.Dispose();throw new IOException(busy); }
    }
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern IntPtr FindWindowEx(IntPtr parent,IntPtr after,string cls,string title);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint id);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr h,uint msg,IntPtr w,IntPtr l,uint flags,uint timeout,out UIntPtr result);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern bool PostThreadMessage(uint thread,uint msg,IntPtr w,IntPtr l);
    IntPtr OwnWindow()
    {
        // Process.MainWindowHandle does not include windows hidden in the tray.
        if(child==null||child.HasExited)return IntPtr.Zero;
        IntPtr h=IntPtr.Zero;
        for(int i=0;i<32;i++)
        {
            h=FindWindowEx(IntPtr.Zero,h,null,"Трекер времени");
            if(h==IntPtr.Zero)break;
            uint id;
            if(GetWindowThreadProcessId(h,out id)!=0 && id==child.Id)return h;
        }
        return IntPtr.Zero;
    }
    bool ShowOwn()
    {
        if(OwnWindow()==IntPtr.Zero)return false;
        EventWaitHandle handle;
        if(!EventWaitHandle.TryOpenExisting(ShowEvent,out handle))return false;
        using(handle)
        {
            PassActivation(child);
            return !child.HasExited && handle.Set();
        }
    }
    async void OpenClassic()
    {
        if(preparation!=null || package.Cancelled || IsDisposed)return;
        try
        {
            if(child!=null && !child.HasExited) { pending=!ShowOwn(); return; }
            if(child!=null) { child.Dispose(); child=null; }
            classic.Enabled=false;
            CheckSingleInstance();
            MediaStyle.Status(status,"Подготавливается классический журнал…");
            preparation=Task.Run(delegate {
                Preload(package);
                Unpack(package,Home);
            });
            await preparation;
            if(package.Cancelled||IsDisposed)return;
            CheckSingleInstance();
            child=Portable.Start(new ProcessStartInfo(Path.Combine(Home,"Timer.exe")){
                UseShellExecute=false,WorkingDirectory=Home},ProgramDigest);
            MediaStyle.Status(status,"Классический журнал запущен.");
            if(watch!=null)watch.Dispose();
            watch=Every(400,delegate {
                if(child.HasExited)
                {
                    if(child.ExitCode!=0)MediaStyle.Status(status,"Журнал завершился с кодом "+child.ExitCode+". Проверьте WebView2.");
                    child.Dispose();child=null;pending=false;
                    watch.Dispose();watch=null;
                }
                else if(pending)pending=!ShowOwn();
            });
        }
        catch(Exception ex)
        {
            if(package.Cancelled||IsDisposed)return;
            MediaStyle.Status(status,"Классический журнал. "+ex.GetBaseException().Message);
        }
        finally
        {
            preparation=null;
            if(!package.Cancelled && !IsDisposed)classic.Enabled=true;
        }
    }
    void StopClassic()
    {
        package.CancelAndWait(preparation);
        if(watch!=null)watch.Dispose();
        if(child==null)return;
        try
        {
            if(!child.HasExited)
            {
                // In 1.0.0 WM_CLOSE saves the window and hides it. Then let
                // its WinForms message loop return normally on the UI thread.
                IntPtr h=OwnWindow();
                for(int i=0;i<12 && h==IntPtr.Zero && !child.WaitForExit(50);i++)h=OwnWindow();
                uint pid;
                if(h!=IntPtr.Zero && !child.HasExited && GetWindowThreadProcessId(h,out pid)!=0 && pid==child.Id)
                {
                    UIntPtr result;
                    SendMessageTimeout(h,0x0010,IntPtr.Zero,IntPtr.Zero,3,480,out result);
                    uint thread=GetWindowThreadProcessId(h,out pid);
                    if(thread!=0 && pid==child.Id && !child.HasExited &&
                        !PostThreadMessage(thread,0x0012,IntPtr.Zero,IntPtr.Zero))
                        Console.Error.WriteLine("Таймер · не удалось передать запрос завершения.");
                }
                if(!child.WaitForExit(1750) && !child.HasExited)
                {
                    Console.Error.WriteLine("Таймер · процесс не завершился за отведённое время.");
                    child.Kill();
                    child.WaitForExit(750);
                }
            }
        }
        finally{child.Dispose();child=null;}
    }
}
