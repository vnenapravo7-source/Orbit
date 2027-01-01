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
    const string Source="https://raw.githubusercontent.com/vnenapravo7-source/Orbit/8f73674a59e9b5dd21ce2f40d42bb8dbdb953d0a/";
    const string App="CodexPets-0.13.1-app-original.zip",Themes="CodexPets-0.13.1-themes-selected.zip";
    internal const long AppSize=30387876,ThemesSize=31038374;
    const string AppHash="2335b40da72a04b29c2c141d0314de7f42bd593accc3bd656d8bf6903a0e0024";
    const string ThemesHash="8ac500bc61dd2c5b77cacf712b44905db89da13bd608b5a0269797ad67180c8c";
    const string BinaryHash="2475cf009f9940a76e424c9f6427db51ab8607b743938df9c0714f2de8491fcd";
    const long RuntimeSize=91081032;
    const string RuntimeHash="48d1892809ac34d21aed7b21b3fbf6d6a4273b34a6637215e02f2d8fcefcb38e";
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
        p.Fetch(Source+App,AppSize,AppHash,Path.Combine(Home,App));
        p.Fetch(Source+Themes,ThemesSize,ThemesHash,Path.Combine(Home,Themes));
    }
    internal static void Preload(Portable p){Download(p);}
    internal static bool KeepAsset(string key)
    {
        const string prefix="resources/pets/";
        if(!key.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))return true;
        string model=key.Substring(prefix.Length).Split('/')[0];
        switch(model.ToLowerInvariant())
        {
            case "fern-goth-plus":case "reze-set-plus":case "reze-torn-plus":return true;
            default:return false;
        }
    }
    internal static void Unpack(Portable p,string path,string host)
    {
        string runtime=Path.Combine(path,"resources","node.exe");
        bool needsRuntime=!p.Matches(runtime,RuntimeSize,RuntimeHash);
        p.Extract(Path.Combine(path,App),AppHash,path,110L*1024*1024,
            key=>KeepAsset(key) && (needsRuntime || key!="resources/node.exe.xz"));
        if(needsRuntime)RestoreRuntime(p,host,runtime);
        p.Extract(Path.Combine(path,Themes),ThemesHash,path,32L*1024*1024,KeepAsset);
        RemoveSupersededArchive(p,Path.Combine(path,"CodexPets-0.13.1-app-selected.zip"),42311396,"a7c7a83149463332bea2ccaa1a0ea7a41eda3d4622ca5aaec1dea0fefc0db741");
        RemoveSupersededArchive(p,Path.Combine(path,"CodexPets-0.13.1-app-compact.zip"),27483562,"7083a5f3d0669c23d38b64df20e4c57ed1166490c5fcc211aa665da3255325ab");
        RemoveSupersededArchive(p,Path.Combine(path,"CodexPets-0.13.1-themes-compact.zip"),12864378,"93a5a9ee291b29f18af3daa5738d97c419b609d6bcb337e44830a1a8619bbd7a");
        RemoveSupersededArchive(p,Path.Combine(path,"CodexPets-0.13.1-app-optimized.zip"),38660826,"714d91db0cdc57f17823dd79a976110624caf5d2db26e69ceab4e4b9e21f63fb");
        RemoveSupersededArchive(p,Path.Combine(path,"CodexPets-0.13.1-themes-optimized.zip"),19178780,"c2c32dba45ed42a80cea4096bb2ad456bd89345305139db941e700db0d706b54");
    }
    static void RestoreRuntime(Portable package,string host,string destination)
    {
        string encoded=destination+".xz";
        string pending=destination+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            var info=new ProcessStartInfo(host,"--decode-pets-runtime"){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true
            };
            using(var decoder=Process.Start(info))
            {
                var transfer=Task.Run(delegate{
                    using(var from=File.OpenRead(encoded))
                    using(var to=decoder.StandardInput.BaseStream)
                        from.CopyTo(to);
                    using(var from=decoder.StandardOutput.BaseStream)
                    using(var to=new FileStream(pending,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    {
                        var buffer=new byte[65536];
                        for(int n;(n=from.Read(buffer,0,buffer.Length))>0;)
                        {
                            if(to.Length+n>RuntimeSize)throw new InvalidDataException("Слишком большой файл Node.js.");
                            to.Write(buffer,0,n);
                        }
                    }
                });
                var elapsed=Stopwatch.StartNew();
                try
                {
                    while(!transfer.IsCompleted || !decoder.WaitForExit(80))
                    {
                        if(package.Cancelled)throw new OperationCanceledException();
                        if(transfer.IsFaulted)transfer.GetAwaiter().GetResult();
                        if(elapsed.ElapsedMilliseconds>60000)throw new TimeoutException("Распаковка Node.js не завершилась.");
                        if(!transfer.IsCompleted)System.Threading.Thread.Sleep(60);
                    }
                    transfer.GetAwaiter().GetResult();
                    if(decoder.ExitCode!=0 || !package.Matches(pending,RuntimeSize,RuntimeHash))
                        throw new InvalidDataException("Не удалось восстановить проверенную среду Node.js.");
                }
                finally
                {
                    if(!decoder.HasExited){decoder.Kill();decoder.WaitForExit(1000);}
                    if(!transfer.IsCompleted)try {transfer.Wait(1000);} catch(AggregateException error)
                    { Console.Error.WriteLine(error.GetBaseException().Message); }
                }
            }
            if(package.Cancelled)throw new OperationCanceledException();
            if(File.Exists(destination))File.Replace(pending,destination,null);
            else File.Move(pending,destination);
            File.Delete(encoded);
        }
        finally {if(File.Exists(pending))File.Delete(pending);}
    }
    static void RemoveSupersededArchive(Portable package,string path,long size,string digest)
    {
        try { if(package.Matches(path,size,digest))File.Delete(path); }
        catch(IOException e){Console.Error.WriteLine("Codex Pets · "+e.Message);}
        catch(UnauthorizedAccessException e){Console.Error.WriteLine("Codex Pets · "+e.Message);}
    }
    protected override async void StartModule()
    {
        try
        {
            await Task.Yield();
            if(package.Cancelled||IsDisposed)return;
            if(Overlay(0)!=IntPtr.Zero)throw new IOException("Закройте уже запущенный Codex Pets в трее и включите модуль снова.");
            Hotkey(Keys.P,Toggle);
            int parent;
            var arguments=Environment.GetCommandLineArgs();
            if(arguments.Length<2 || !Int32.TryParse(arguments[1],out parent))
                throw new InvalidOperationException("Откройте Codex Pets из каталога sTools.");
            string host=HostPath(parent);
            preparation=Task.Run(delegate{Download(package);Unpack(package,Home,host);});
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
