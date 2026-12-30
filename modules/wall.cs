using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// AsciiLive owns the wallpapers, gallery, tray and settings. This adapter
// only handles catalog installation and the lifetime of the copy it starts.
partial class Tool : Orbit
{
    const string SingleInstance="AsciiLive.SingleInstance";
    const string ShowEvent="AsciiLive.ShowGallery";
    const string ExitEvent="AsciiLive.Exit";
    readonly Portable package=new Portable();
    Task<bool> preparation;
    Process child;
    System.Windows.Forms.Timer watch;
    bool started,pending;

    delegate bool Visit(IntPtr hwnd,IntPtr context);
    [DllImport("user32.dll",SetLastError=true)]
    static extern bool EnumWindows(Visit callback,IntPtr context);
    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern int GetClassName(IntPtr hwnd,StringBuilder name,int capacity);

    static bool Running()
    {
        Mutex existing;
        if(!Mutex.TryOpenExisting(SingleInstance,out existing))return false;
        existing.Dispose();return true;
    }

    static bool OwnUi(Process process)
    {
        if(process==null || process.HasExited)return false;
        // A second AsciiLive process only signals ShowGallery and returns
        // BEFORE WinForms initialisation. The primary has a WinForms window
        // for its NotifyIcon even when the gallery is hidden. Identify that
        // process by the original process handle and PID, never by file name.
        var name=new StringBuilder(160);
        int pid=process.Id;
        bool found=false;
        bool completed=EnumWindows(delegate(IntPtr hwnd,IntPtr state){
            uint id;
            if(GetWindowThreadProcessId(hwnd,out id)!=0 && id==pid &&
               GetClassName(hwnd,name,name.Capacity)>0 &&
               name.ToString().StartsWith("WindowsForms",StringComparison.Ordinal))
            {
                found=true;
                return false;
            }
            return true;
        },IntPtr.Zero);
        if(!completed && !found)throw new Win32Exception(Marshal.GetLastWin32Error());
        return found && !process.HasExited;
    }

    static bool Signal(string mutexName,string eventName,Func<bool> allowed)
    {
        // Retain a handle to the upstream single-instance mutex until the
        // event handle is closed. A new copy cannot inherit an old exit
        // request if the original process exits in the middle of this call.
        Mutex gate;
        if(!Mutex.TryOpenExisting(mutexName,out gate))return false;
        using(gate)
        {
            EventWaitHandle request;
            if(!EventWaitHandle.TryOpenExisting(eventName,out request))return false;
            using(request)return allowed() && request.Set();
        }
    }

    protected override void Open()
    {
        if(package.Cancelled)return;
        // The upstream ShowGallery event restores a minimised gallery or
        // recreates a closed one. Queue an early click during extraction.
        pending=!started || !Signal(SingleInstance,ShowEvent,()=>{PassActivation(child);return true;});
    }

    void Failed(Exception error)
    {
        if(package.Cancelled || IsDisposed)return;
        Console.Error.WriteLine("Обои · "+error.GetBaseException().Message);
        Environment.ExitCode=1;
        Application.ExitThread();
    }

    protected override async void StartModule()
    {
        try
        {
            await Task.Yield();
            if(package.Cancelled || IsDisposed)return;
            // Another instance may start during extraction. Never adopt it
            // as a child or replace its files. Explicit Open still works.
            for(int attempt=0;attempt<2 && !Running();attempt++)
            {
                preparation=Task.Run(()=>Prepare(package));
                bool valid=await preparation;
                if(package.Cancelled || IsDisposed)return;
                if(!valid || Running())continue;
                child=Portable.Start(StartInfo(),AsciiExe);
                if(child==null)throw new IOException("Не удалось запустить AsciiLive.");
                break;
            }
            if(child==null && !Running())throw new IOException("Включите «Обои» ещё раз. AsciiLive уже закрыт.");
            started=true;
            watch=Every(350,Observe);
            Observe();
        }
        catch(Exception ex){Failed(ex);}
    }

    void Observe()
    {
        try
        {
            if(child!=null && child.HasExited)
            {
                int code=child.ExitCode;
                child.Dispose();child=null;
                if(code!=0)throw new IOException("AsciiLive завершился с кодом "+code+". Проверьте WebView2.");
            }
            if(child==null && !Running()){Application.ExitThread();return;}
            if(pending)Open();
        }
        catch(Exception ex){Failed(ex);}
    }

    static void CloseOwn(Process process)
    {
        if(process==null || process.HasExited)return;
        try
        {
            // The upstream exit event saves settings, closes wallpaper
            // hosts, restores the desktop and removes its tray icon.
            for(int i=0;i<18 && !process.HasExited;i++)
            {
                if(Signal(SingleInstance,ExitEvent,()=>OwnUi(process)))break;
                process.WaitForExit(50);
            }
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine("Обои · запрос завершения AsciiLive не отправлен. "+ex.Message);
        }
        if(process.WaitForExit(2400) || process.HasExited)return;
        Console.Error.WriteLine("Обои · запущенная sTools копия AsciiLive не ответила на запрос завершения.");
        // Process.Start supplied this handle. Never look up or stop another
        // copy, including a screen saver or a program started independently.
        try{process.Kill();}
        catch(InvalidOperationException){if(!process.HasExited)throw;}
        if(!process.WaitForExit(500))throw new IOException("AsciiLive не завершился за отведённое время.");
    }

    protected override void StopModule()
    {
        package.Dispose();
        if(watch!=null)watch.Dispose();
        if(preparation!=null && !preparation.IsCompleted)
        {
            try
            {
                if(!preparation.Wait(1500))Console.Error.WriteLine("Обои · проверка пакета не успела завершиться.");
            }
            catch(AggregateException ex)
            {
                if(!(ex.GetBaseException() is OperationCanceledException))
                    Console.Error.WriteLine("Обои · "+ex.GetBaseException().Message);
            }
        }
        if(child==null)return;
        try{CloseOwn(child);}
        finally{child.Dispose();child=null;}
    }
}
