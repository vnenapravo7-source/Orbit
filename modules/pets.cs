using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

// The user's original standalone build owns its renderer, notification
// themes, character picker, Codex integration, tray and settings.
class Tool : Orbit
{
    const string Source="https://raw.githubusercontent.com/vnenapravo7-source/Orbit/7cfb3b27aba052ac5ca916b7b262c6fd1bf77e00/";
    const string App="CodexPets-0.13.1-app.zip",Themes="CodexPets-0.13.1-themes.zip";
    const string AppHash="38222c2349525f23975406fde814f5d8aacb6d4887e1ba6c8d725d0e5abec053";
    const string ThemesHash="0f275546c8f100716e2702b273f482caee65702f7ae92ff4374349858cdf2719";
    const string BinaryHash="2475cf009f9940a76e424c9f6427db51ab8607b743938df9c0714f2de8491fcd";
    static readonly string Home=Path.Combine(Root,"CodexPets","0.13.1");
    readonly Portable package=new Portable();
    Task preparation;
    Process child;
    Timer watch;
    enum Request { None, Show, Toggle }
    Request pending;
    delegate bool Callback(IntPtr window,IntPtr state);
    [DllImport("user32.dll")] static extern bool EnumWindows(Callback callback,IntPtr state);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr window,StringBuilder cls,int size);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool PostMessage(IntPtr window,uint msg,IntPtr w,IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window,out uint process);
    static IntPtr Overlay(int id)
    {
        IntPtr found=IntPtr.Zero;
        EnumWindows(delegate(IntPtr window,IntPtr state){
            uint pid;
            if(GetWindowThreadProcessId(window,out pid)==0 || (id!=0 && pid!=id))return true;
            StringBuilder cls=new StringBuilder(70);
            if(GetClassName(window,cls,cls.Capacity)==0 || cls.ToString()!="BBPetsOverlay")return true;
            found=window;return false;
        },IntPtr.Zero);
        return found;
    }
    static void Download(Portable p)
    {
        if(p.Cancelled)throw new OperationCanceledException();
        Portable.DirectoryFor(Path.GetDirectoryName(Home));
        p.Fetch(Source+App,62243681,AppHash,Path.Combine(Home,App));
        p.Fetch(Source+Themes,59118123,ThemesHash,Path.Combine(Home,Themes));
    }
    internal static void Preload(Portable p){Download(p);}
    internal static void Unpack(Portable p,string path)
    {
        p.Extract(Path.Combine(path,App),AppHash,path,130*1024*1024);
        p.Extract(Path.Combine(path,Themes),ThemesHash,path,65*1024*1024);
    }
    protected override async void StartModule()
    {
        try
        {
            await Task.Yield();
            if(package.Cancelled||IsDisposed)return;
            if(Overlay(0)!=IntPtr.Zero)throw new IOException("Закройте уже запущенный Codex Pets в трее и включите модуль снова.");
            Hotkey(Keys.P,Toggle);
            preparation=Task.Run(delegate{Download(package);Unpack(package,Home);});
            await preparation;
            if(package.Cancelled||IsDisposed)return;
            if(Overlay(0)!=IntPtr.Zero)throw new IOException("Codex Pets уже запущен.");
            child=Portable.Start(new ProcessStartInfo(Path.Combine(Home,"Codex Pets.exe")){
                UseShellExecute=false,WorkingDirectory=Home},BinaryHash);
            watch=Every(500,delegate{
                if(child.HasExited){Environment.ExitCode=child.ExitCode;Application.ExitThread();}
                else if(pending!=Request.None)Deliver();
            });
        }
        catch(Exception ex)
        {
            if(package.Cancelled||IsDisposed)return;
            Console.Error.WriteLine("Codex Pets · "+ex.Message);
            Environment.ExitCode=1;Application.ExitThread();
        }
    }
    protected override void Open()
    {
        if(package.Cancelled)return;
        pending=Request.Show;
        Deliver();
    }
    void Toggle()
    {
        if(package.Cancelled)return;
        pending=pending==Request.Toggle ? Request.None : Request.Toggle;
        Deliver();
    }
    void Deliver()
    {
        if(pending==Request.None)return;
        var h=child!=null&&!child.HasExited ? Overlay(child.Id) : IntPtr.Zero;
        if(h==IntPtr.Zero)return;
        // Upstream 0.13.1 distinguishes tray Show from hotkey Toggle.
        // The hub registered the chord first, so forward the latter to the
        // owned overlay with its native kHotkeyId, even for remapped keys.
        bool sent=pending==Request.Show
            ? PostMessage(h,0x8003,IntPtr.Zero,new IntPtr(0x0202))
            : PostMessage(h,0x0312,new IntPtr(1),new IntPtr(((int)EffectiveKey(Keys.P)<<16)|(int)EffectiveModifiers(Keys.P)));
        if(sent)pending=Request.None;
    }
    protected override void StopModule()
    {
        package.CancelAndWait(preparation);
        if(watch!=null)watch.Dispose();
        if(child==null)return;
        try{
            for(int i=0;i<16 && !child.HasExited;i++){
                IntPtr h=Overlay(child.Id);
                if(h!=IntPtr.Zero && PostMessage(h,0x10,IntPtr.Zero,IntPtr.Zero))break;
                child.WaitForExit(60);
            }
            if(!child.WaitForExit(2600)){child.Kill();child.WaitForExit(750);}
        }finally{child.Dispose();child=null;}
    }
}
