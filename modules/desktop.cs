using System;
using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

// The GPL-3.0 shell from Windows All in One Utility owns the widgets and their settings.
// Its registered Show/Quit messages address only the sTools SMOOTH_HOME.
class Tool : Orbit
{
    const string Version="1.6.4";
    const string Bundle="windows-all-in-one-utility-"+Version+"-portable";
    const string Release="https://github.com/rafatahmed210907/desktopsoftware-claude/releases/download/v"+Version+"/"+Bundle+".zip";
    const string ZipDigest="fda1f2b3e6b328d27aa85fd14b0d84531544343ccc9154f03eeca497e722ca39";
    const string Digest="bdbde063af618f84d26538cc253601a205bc6c773776d4c323a4298529756b79";
    const string LicenseDigest="3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986";
    const string ReadmeDigest="c911da9fd99cee2cb2d869dd93478871a9d73cb2de6a45a41aea9f0868fc3afe";
    static readonly string Home=Path.Combine(Root,"Smooth");
    static readonly string Install=Path.Combine(Home,Version);
    static readonly string Archive=Path.Combine(Install,Bundle+".zip");
    static readonly string ProgramFile=Path.Combine(Install,Bundle,"utility-widgets.exe");
    readonly Portable package=new Portable();
    Task preparation;
    Process child;
    Timer watch;
    bool showPending,replace,handlingExit;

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
        Portable.DirectoryFor(Install);
        p.Fetch(Release,10520595,ZipDigest,Archive);
        string directory=Path.Combine(Install,Bundle);
        string license=Path.Combine(directory,"WIDGETS-LICENSE.txt");
        string readme=Path.Combine(directory,"WIDGETS-README.txt");
        Portable.DirectoryFor(directory);
        if(p.Matches(ProgramFile,4685312,Digest)&&p.Matches(license,35149,LicenseDigest)&&
            p.Matches(readme,1072,ReadmeDigest))return;
        p.Extract(Archive,ZipDigest,Install,24L*1024*1024,entry=>
            entry==Bundle+"/utility-widgets.exe" ||
            entry==Bundle+"/WIDGETS-LICENSE.txt" || entry==Bundle+"/WIDGETS-README.txt");
        if(!p.Matches(ProgramFile,4685312,Digest)||!p.Matches(license,35149,LicenseDigest)||
            !p.Matches(readme,1072,ReadmeDigest))throw new InvalidDataException("Пакет виджетов повреждён.");
    }
    internal static void Configure(string home)
    {
        string config=Path.Combine(home,"config.toml");
        bool existing=File.Exists(config);
        string text=existing ? File.ReadAllText(config) :
            "[general]\nlanguage = \"ru\"\nwelcomed = true\nupdates = false\nclips_key = false\n"+
            "[feeds]\nclipboard = false\n[alerts]\ncodes = false\nshots = false\n"+
            "[ai]\nt3 = false\nclaude = false\ncodex = false\n";
        // Smooth writes top-level tables and plain assignment keys into its TOML.
        // Preserve the saved value if the user has already chosen it.
        if(Regex.IsMatch(text,@"(?m)^\s*(?:look\s*\.\s*)?glass_spring\s*="))return;
        var look=Regex.Match(text,@"(?m)^[ \t]*\[look\][ \t]*(?:#[^\r\n]*)?(?=\r?$)");
        string newline=text.Contains("\r\n") ? "\r\n" : "\n";
        text=look.Success ? text.Insert(look.Index+look.Length,newline+"glass_spring = true") :
            text.TrimEnd('\r','\n')+newline+newline+"[look]"+newline+"glass_spring = true"+newline;
        string temp=config+"."+Guid.NewGuid().ToString("N")+".new";
        try
        {
            using(var output=File.Open(temp,FileMode.CreateNew,FileAccess.Write))
            using(var writer=new StreamWriter(output))
                writer.Write(text);
            if(existing)File.Replace(temp,config,null);
            else File.Move(temp,config);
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
            replace=Environment.GetEnvironmentVariable("STOOLS_SMOOTH_MODE")=="full";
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
                if(child.HasExited)OnChildExit();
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
    async void OnChildExit()
    {
        if(handlingExit)return;
        handlingExit=true;
        int exitCode=child.ExitCode;
        Environment.ExitCode=exitCode;
        // In replacement mode the upstream restorer may launch a successor.
        // Let it restore Explorer, then stop only a successor of this instance.
        if(replace && (exitCode==101 || unchecked((uint)exitCode)>=0xc0000000u))
        {
            for(int i=0;i<35&&!package.Cancelled;i++)
            {
                IntPtr host=FindWindow("SmoothShellHost",Home);
                uint pid;
                if(host!=IntPtr.Zero && GetWindowThreadProcessId(host,out pid)!=0)
                {
                    try
                    {
                        using(var candidate=Process.GetProcessById((int)pid))
                        {
                            uint message=RegisterWindowMessage("SmoothShellCall");
                            if(message!=0 && String.Equals(candidate.MainModule.FileName,ProgramFile,StringComparison.OrdinalIgnoreCase) &&
                                PostMessage(host,message,new IntPtr(2),IntPtr.Zero))break;
                        }
                    }
                    catch(ArgumentException){} // Process exited while being inspected.
                    catch(InvalidOperationException){}
                    catch(System.ComponentModel.Win32Exception ex){Console.Error.WriteLine(ex.Message);break;}
                }
                await Task.Delay(150);
            }
        }
        if(!package.Cancelled&&!IsDisposed)Application.ExitThread();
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
