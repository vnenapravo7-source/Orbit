using System;
using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// The UAC helper can only open the pinned GUI. It accepts a parent identity
// a private session nonce and a palette, never a path or shell text.
sealed class Stuttometer : IDisposable
{
    internal const string Mode="--stuttometer-gui";
    internal const string Release="https://raw.githubusercontent.com/vnenapravo7-source/Orbit/7022e5aafd3581039757f041685dbfb2fc69c9cf/stuttometer-stools-0.16.2-windows-x64.zip";
    internal const string ArchiveDigest="6ccf3ff0fec525222d9d533862629ddcba655c9280bb5adfeff07faa37bcafd3";
    internal const string GuiDigest="e6be91a160994c9974f2b0cf137d82ba11b063d7e25c5867e9cc7b6b0c1d3eaf";
    internal const int Bytes=1186413,GuiBytes=3300948;
    const string Image="stuttometer_gui.exe";
    internal enum Stage { Parent=0x535401, Elevation, Channel, ProgramFiles, Package, Start }
    sealed class LaunchFailure : IOException
    {
        internal readonly Stage Stage;
        internal LaunchFailure(Stage stage,Exception cause):base(DescribeExit((int)stage),cause){Stage=stage;}
    }
    internal static int StartupCode(Exception failure)
    {
        var known=failure as LaunchFailure;
        return known==null?1:(int)known.Stage;
    }
    internal static string DescribeExit(int code)
    {
        switch((Stage)code)
        {
            case Stage.Parent:return "Сеанс sTools завершился или изменился. Откройте «Анализ FPS» снова.";
            case Stage.Elevation:return "Windows не предоставила права для захвата ETW.";
            case Stage.Channel:return "Служебное окно не подключилось к текущему сеансу sTools.";
            case Stage.ProgramFiles:return "Не удалось создать защищённую временную папку Stuttometer.";
            case Stage.Package:return "Не удалось открыть проверенный пакет Stuttometer из этого профиля.";
            case Stage.Start:return "Windows не смогла запустить проверенный Stuttometer.";
            default:return code==0?"Stuttometer закрыт.":"Stuttometer завершился с кодом "+code+".";
        }
    }
    readonly string folder,archive;
    readonly Portable package=new Portable();
    Process helper;
    EventWaitHandle exit,activate;
    bool closed;
    internal bool Working { get; private set; }
    internal bool Running { get { return helper!=null && !helper.HasExited; } }
    internal bool Cached
    {
        get
        {
            var f=new FileInfo(archive);
            return f.Exists && f.Length==Bytes && (f.Attributes&FileAttributes.ReparsePoint)==0;
        }
    }
    internal string Title { get { return Running?"К Stuttometer":Cached?"Открыть Stuttometer":"Stuttometer · 1,1 МиБ"; } }
    internal Stuttometer(string root)
    {
        folder=Path.Combine(root,"Stuttometer","0.16.2");
        archive=Path.Combine(folder,"windows-x64.zip");
    }
    string Source { get { return Path.Combine(folder,"app",Image); } }
    internal void Prepare()
    {
        Portable.DirectoryFor(Path.GetDirectoryName(folder));
        Portable.DirectoryFor(folder);
        package.Fetch(Release,Bytes,ArchiveDigest,archive);
        if(package.Cancelled)return;
        if(!Cached)throw new IOException("Проверьте размер и расположение архива Stuttometer.");
        package.Extract(archive,ArchiveDigest,Path.GetDirectoryName(Source),4*1024*1024);
        using(var program=File.OpenRead(Source))Verify(program);
    }
    static void Verify(FileStream stream)
    {
        if(stream.Length!=GuiBytes || Portable.Hash(stream)!=GuiDigest)
            throw new InvalidDataException("Проверка Stuttometer не пройдена. Запуск отменён.");
        stream.Position=0;
    }
    static string EventName(Guid key,string kind) { return @"Local\sTools-Stuttometer-"+key.ToString("N")+"-"+kind; }
    static EventWaitHandle NewEvent(Guid key,string kind)
    {
        bool fresh;
        var signal=new EventWaitHandle(false,EventResetMode.AutoReset,EventName(key,kind),out fresh);
        if(!fresh) { signal.Dispose(); throw new IOException("Сеанс уже занят."); }
        return signal;
    }
    static void LocalPath(string path)
    {
        if(!Path.IsPathRooted(path) || path.StartsWith(@"\\") ||
            new DriveInfo(Path.GetPathRoot(path)).DriveType!=DriveType.Fixed)
            throw new IOException("Для запуска требуется локальный диск.");
        for(var dir=new DirectoryInfo(path);dir!=null;dir=dir.Parent)
            if(!dir.Exists || (dir.Attributes&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Нельзя запускать через ссылку на папку.");
    }
    static Process LaunchHelper(Guid key)
    {
        var path=Application.ExecutablePath;
        string directory=Path.GetDirectoryName(path);
        LocalPath(directory);
        if(!String.Equals(Path.GetFileName(path),"trace.exe",StringComparison.OrdinalIgnoreCase) ||
            (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0 || File.Exists(path+".config") ||
            Directory.Exists(path+".local") || File.Exists(path+".local") ||
            Directory.EnumerateFiles(directory,"*.dll").Any())
            throw new IOException("В папке модуля обнаружены посторонние компоненты. Восстановите модуль из каталога.");
        using(var locked=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        using(var self=Process.GetCurrentProcess())
        {
            string args=self.Id+" "+Mode+" "+self.StartTime.ToFileTimeUtc()+" "+key.ToString("N")+(MintTheme.Dark?" dark":" light");
            return Process.Start(new ProcessStartInfo(path,args) {
                UseShellExecute=true,Verb="runas",WorkingDirectory=Environment.SystemDirectory,ErrorDialog=false
            });
        }
    }
    internal async Task Open(Form owner,MediaButton action)
    {
        if(Working || closed)return;
        if(Running) { activate.Set(); return; }
        if(helper!=null)ReleaseHandles();
        Working=true;
        action.Enabled=false;
        try
        {
            action.Text=Cached?"Проверка…":"Загрузка…";
            await Task.Run((Action)Prepare);
            if(owner.IsDisposed || closed)return;
            var key=Guid.NewGuid();
            exit=NewEvent(key,"close");
            activate=NewEvent(key,"show");
            action.Text="Запрос Windows…";
            helper=LaunchHelper(key);
            if(helper==null)throw new IOException("Не удалось запустить Stuttometer.");
            if(closed && exit!=null)exit.Set();
        }
        catch(System.ComponentModel.Win32Exception e)
        {
            if(e.NativeErrorCode!=1223)throw;
            throw new OperationCanceledException("Windows отменила запуск. Файлы доступны без прав администратора.");
        }
        finally
        {
            Working=false;
            if(helper==null)ReleaseHandles();
            if(!closed && !owner.IsDisposed){ action.Text=Title; action.Enabled=true; }
        }
    }
    internal bool Collect(out string result,out int code)
    {
        result="";
        code=0;
        if(closed || helper==null || !helper.HasExited)return false;
        code=helper.ExitCode;
        result=DescribeExit(code);
        ReleaseHandles();
        return true;
    }
    void ReleaseHandles()
    {
        if(exit!=null) { exit.Dispose();exit=null; }
        if(activate!=null){ activate.Dispose();activate=null; }
        if(helper!=null){ helper.Dispose();helper=null; }
    }
    public void Dispose()
    {
        if(closed)return;
        closed=true;
        package.Dispose();
        try { if(exit!=null)exit.Set(); }
        finally { ReleaseHandles(); }
    }

    // Only the helper executes this class. It receives no user-selected files.
    // The pinned GUI depends on Windows libraries only. Run its single EXE in
    // an isolated temporary directory with no standard-user write permission.
    internal sealed class Host : IDisposable
    {
        readonly EventWaitHandle exit,activate;
        readonly string file;
        Process child;
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window,int action);
        [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid id,uint flags,IntPtr token,out IntPtr path);
        static string ProgramFiles()
        {
            Guid id=new Guid("6D809377-6AF0-444B-8957-A3773F02200E");
            IntPtr path=IntPtr.Zero;
            try
            {
                Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(ref id,0x400,IntPtr.Zero,out path));
                if(path==IntPtr.Zero)throw new IOException("Недоступна папка Program Files.");
                return Marshal.PtrToStringUni(path);
            }
            finally { if(path!=IntPtr.Zero)Marshal.FreeCoTaskMem(path); }
        }
        internal static bool ValidArguments(string[] args,out int pid,out long started,out Guid key)
        {
            pid=0; started=0; key=Guid.Empty;
            return args!=null && args.Length==6 && (args[5]=="dark" || args[5]=="light") && args[2]==Mode && Int32.TryParse(args[1],out pid) &&
                pid>0 && Int64.TryParse(args[3],out started) && started>0 && started<=DateTime.UtcNow.ToFileTimeUtc() &&
                Guid.TryParseExact(args[4],"N",out key) && key!=Guid.Empty;
        }
        internal Host(string[] args)
        {
            int pid;long started;Guid key;
            if(!ValidArguments(args,out pid,out started,out key))
                throw new LaunchFailure(Stage.Parent,new ArgumentException("Неверный сеанс Stuttometer."));
            using(var owner=WindowsIdentity.GetCurrent())
                if(!new WindowsPrincipal(owner).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new LaunchFailure(Stage.Elevation,new UnauthorizedAccessException("Ожидалось подтверждение UAC."));
            var stage=Stage.Parent;
            try
            {
                using(var parent=Process.GetProcessById(pid))
                using(var self=Process.GetCurrentProcess())
                {
                    string parentPath=Orbit.HostPath(parent.Id);
                    if(parent.Id==self.Id || parent.SessionId!=self.SessionId || parent.StartTime.ToFileTimeUtc()!=started ||
                        !String.Equals(parentPath,Application.ExecutablePath,StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Не удалось подтвердить родительский процесс.");
                    stage=Stage.Channel;
                    exit=EventWaitHandle.OpenExisting(EventName(key,"close"));
                    activate=EventWaitHandle.OpenExisting(EventName(key,"show"));
                    stage=Stage.ProgramFiles;
                    string programFiles=ProgramFiles();
                    LocalPath(programFiles);
                    // The elevated helper may be launched by a different account.
                    // Locate the fixed package next to the validated parent's version directory.
                    string profile=Path.GetDirectoryName(Path.GetDirectoryName(parentPath));
                    stage=Stage.Package;
                    string image=Path.Combine(profile,"Stuttometer","0.16.2","app",Image);
                    LocalPath(Path.GetDirectoryName(image));
                    if((File.GetAttributes(image)&FileAttributes.ReparsePoint)!=0)
                        throw new IOException("Ссылка на приложение недопустима.");
                    using(var source=File.Open(image,FileMode.Open,FileAccess.Read,FileShare.Read))
                    {
                        Verify(source);
                        stage=Stage.ProgramFiles;
                        string dir=Path.Combine(programFiles,"sTools-Stuttometer-"+Guid.NewGuid().ToString("N"));
                        var security=new DirectorySecurity();
                        security.SetAccessRuleProtection(true,false);
                        foreach(var role in new[]{WellKnownSidType.BuiltinAdministratorsSid,WellKnownSidType.LocalSystemSid})
                            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(role,null),FileSystemRights.FullControl,
                                InheritanceFlags.ObjectInherit|InheritanceFlags.ContainerInherit,PropagationFlags.None,AccessControlType.Allow));
                        if(Directory.Exists(dir))throw new IOException("Временная папка уже существует.");
                        Directory.CreateDirectory(dir,security);
                        file=Path.Combine(dir,Image);
                        using(var output=File.Open(file,FileMode.CreateNew,FileAccess.Write,FileShare.None))source.CopyTo(output);
                        if(parent.HasExited || exit.WaitOne(0))return;
                        stage=Stage.Start;
                        var process=new ProcessStartInfo(file){UseShellExecute=false,WorkingDirectory=dir};
                        process.EnvironmentVariables["STOOLS_STUTTOMETER_THEME"]=args[5]=="dark"?"d":"l";
                        child=Portable.Start(process,GuiDigest);
                    }
                }
            }
            catch(Exception error)
            {
                try{Dispose();}
                catch(Exception cleanup){throw new LaunchFailure(stage,new AggregateException(error,cleanup));}
                throw new LaunchFailure(stage,error);
            }
        }
        internal bool Complete()
        {
            if(child==null || exit.WaitOne(0))return true;
            if(child.HasExited){ Environment.ExitCode=child.ExitCode;return true; }
            if(activate.WaitOne(0))
            {
                child.Refresh();
                var window=child.MainWindowHandle;
                if(window!=IntPtr.Zero) { ShowWindowAsync(window,9);SetForegroundWindow(window); }
            }
            return false;
        }
        public void Dispose()
        {
            try
            {
                if(child!=null)
                {
                    // WM_CLOSE lets the original application release its own
                    // ETW session. Never address a PID looked up by name.
                    for(int i=0;i<20 && !child.HasExited;i++)
                    {
                        child.Refresh();
                        if(child.CloseMainWindow() && child.WaitForExit(600))break;
                        if(child.WaitForExit(150))break;
                    }
                    if(!child.HasExited)Environment.ExitCode=6;
                }
            }
            finally
            {
                if(child!=null)child.Dispose();
                if(exit!=null)exit.Dispose();
                if(activate!=null)activate.Dispose();
                if(file!=null)
                {
                    if(File.Exists(file))File.Delete(file);
                    Directory.Delete(Path.GetDirectoryName(file),false);
                }
            }
        }
    }
}
