using System;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;

// The original GPL-3.0 shell owns the panel, settings and their translation.
// Its registered Show/Quit messages address only the sTools SMOOTH_HOME.
class Tool : Orbit
{
    const string Release="https://github.com/fursonek/smooth/releases/download/v0.6.0/smooth.exe";
    const string Digest="bf679294d0c67624f6a3b18cb7696f0d0abe8dab573194613a09f0adfe42cfc8";
    static readonly string Home=Path.Combine(Root,"Smooth");
    static readonly string ProgramFile=Path.Combine(Home,"0.6.0","smooth.exe");
    readonly Portable package=new Portable();
    Task preparation;
    Process child;
    Timer watch;
    bool showPending;

    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern IntPtr FindWindow(string cls,string title);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern bool PostMessage(IntPtr hwnd,uint message,IntPtr wp,IntPtr lp);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h,out uint id);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern bool PostThreadMessage(uint thread,uint message,IntPtr wp,IntPtr lp);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool TerminateProcess(IntPtr process,uint code);
    internal static bool LocalProgram(string path)
    {
        return !String.IsNullOrEmpty(path) && path.Length>3 && Char.IsLetter(path[0]) &&
            path[1]==':' && path[2]=='\\' && path.IndexOf(':',2)<0 &&
            String.Equals(Path.GetExtension(path),".exe",StringComparison.OrdinalIgnoreCase);
    }
    internal static void Preload(Portable p)
    {
        if(p.Cancelled)throw new OperationCanceledException();
        Portable.DirectoryFor(Home);
        p.Fetch(Release,4145664,Digest,ProgramFile);
    }
    internal static void Configure(string home)
    {
        string config=Path.Combine(home,"config.toml");
        if(File.Exists(config))return;
        string temp=config+"."+Guid.NewGuid().ToString("N")+".new";
        try
        {
            using(var output=File.Open(temp,FileMode.CreateNew,FileAccess.Write))
            using(var writer=new StreamWriter(output))
                writer.WriteLine("[general]\nlanguage = \"ru\"\nwelcomed = true\nupdates = false\nclips_key = false\n"+
                    "[feeds]\nclipboard = false\n[alerts]\ncodes = false\nshots = false\n"+
                    "[ai]\nt3 = false\nclaude = false\ncodex = false");
            File.Move(temp,config);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    IntPtr OwnHost()
    {
        if(child==null||child.HasExited)return IntPtr.Zero;
        IntPtr h=FindWindow("SmoothShellHost",Home);
        uint pid;
        return h!=IntPtr.Zero && GetWindowThreadProcessId(h,out pid)!=0 && pid==child.Id ? h:IntPtr.Zero;
    }
    bool SendCall(int command)
    {
        IntPtr host=OwnHost();
        uint msg=RegisterWindowMessage("SmoothShellCall");
        if(host==IntPtr.Zero || msg==0)return false;
        if(command==1)PassActivation(child);
        return PostMessage(host,msg,new IntPtr(command),IntPtr.Zero);
    }
    protected override void Open()
    {
        if(!package.Cancelled)showPending=!SendCall(1);
    }
    static void CheckSingleInstance()
    {
        if(FindWindow("SmoothShellHost",null)!=IntPtr.Zero)
            throw new IOException("Закройте другую копию Smooth перед включением панели.");
    }
    protected override async void StartModule()
    {
        try
        {
            await Task.Yield();
            if(package.Cancelled||IsDisposed)return;
            CheckSingleInstance();
            if(!LocalProgram(ProgramFile))throw new IOException("Для панели нужен локальный профиль Windows.");
            Hotkey(Keys.Space,Open);
            preparation=Task.Run(delegate {Preload(package);});
            await preparation;
            if(package.Cancelled||IsDisposed)return;
            CheckSingleInstance();
            Configure(Home);
            bool replace=Environment.GetEnvironmentVariable("STOOLS_SMOOTH_MODE")=="full";
            var start=new ProcessStartInfo(ProgramFile,replace ? "" : "--try"){
                WorkingDirectory=Path.GetDirectoryName(ProgramFile),UseShellExecute=false};
            start.EnvironmentVariables["SMOOTH_HOME"]=Home;
            child=Portable.Start(start,Digest);
            for(int i=0;i<120 && !package.Cancelled && OwnHost()==IntPtr.Zero && !child.HasExited;i++)
                await Task.Delay(100);
            if(package.Cancelled||IsDisposed)return;
            if(OwnHost()==IntPtr.Zero)throw new IOException("Smooth не запустилась. Требуется Windows 11 x64.");
            if(showPending)Open();
            watch=Every(500,delegate {
                if(child.HasExited){Environment.ExitCode=child.ExitCode;Application.ExitThread();}
                else if(showPending)Open();
            });
        }
        catch(Exception ex)
        {
            if(package.Cancelled||IsDisposed)return;
            Console.Error.WriteLine("Панель · "+ex.Message);
            Environment.ExitCode=1;Application.ExitThread();
        }
    }
    protected override void StopModule()
    {
        package.CancelAndWait(preparation);
        if(watch!=null)watch.Dispose();
        if(child==null)return;
        try
        {
            for(int i=0;i<15 && !child.HasExited && !SendCall(2);i++)
                child.WaitForExit(40);
            if(child.WaitForExit(350))return;
            // Smooth's message loop handles WM_QUIT by saving its state,
            // releasing hooks and returning the Windows taskbar.
            IntPtr host=OwnHost();
            uint id;
            if(host!=IntPtr.Zero)
            {
                uint thread=GetWindowThreadProcessId(host,out id);
                if(thread!=0 && id==child.Id && !child.HasExited &&
                    !PostThreadMessage(thread,0x0012,IntPtr.Zero,IntPtr.Zero))
                    Console.Error.WriteLine("Панель · не удалось передать запрос завершения.");
            }
            if(!child.WaitForExit(2650) && !child.HasExited)
            {
                // Kill() returns 0xffffffff, which the upstream taskbar guard
                // treats as a crash and may auto-restart. Exit 1 is deliberate.
                Console.Error.WriteLine("Панель · процесс не отвечает на запрос завершения.");
                if(!TerminateProcess(child.Handle,1))
                {
                    int error=Marshal.GetLastWin32Error();
                    if(!child.HasExited)throw new System.ComponentModel.Win32Exception(error);
                }
                child.WaitForExit(400);
            }
        }
        finally{child.Dispose();child=null;}
    }
}
