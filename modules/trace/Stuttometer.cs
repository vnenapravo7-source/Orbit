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
// and private event names, never a path, executable arguments or shell text.
sealed class Stuttometer : IDisposable
{
    internal const string Mode="--stuttometer-gui";
    internal const string Release="https://github.com/xdr0p/stuttometer/releases/download/v0.16.2/stuttometer-v0.16.2-windows-x64.zip";
    internal const string ArchiveDigest="34dbe5ce0130618394561fbbb873aed72a535a2e79468e412190f659877836d0";
    internal const string GuiDigest="0cddcc120095e3f7b9997f7a1b5248113503bf056470de273974f41525d8f8e0";
    internal const int Bytes=1373504,GuiBytes=1832448;
    const string Image="stuttometer_gui.exe";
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
    internal string Title { get { return Running?"К Stuttometer":Cached?"Открыть Stuttometer":"Stuttometer · 1,3 МиБ"; } }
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
        if(!Cached) package.Fetch(Release,Bytes,ArchiveDigest,archive);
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
            string args=self.Id+" "+Mode+" "+self.StartTime.ToFileTimeUtc()+" "+key.ToString("N");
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
        using(var consent=new UacNotice(Cached))
            if(consent.ShowDialog(owner)!=DialogResult.OK || closed)return;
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
    internal bool Collect(out string result)
    {
        result="";
        if(closed || helper==null || !helper.HasExited)return false;
        int code=helper.ExitCode;
        result=code==0?"Stuttometer закрыт. Можно открыть экспорт JSON.":"Не удалось запустить или завершить Stuttometer. Код "+code+
            ". Проверьте согласие UAC, актуальность версии и права своей учётной записи.";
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

    sealed class UacNotice : Orbit
    {
        internal UacNotice(bool cached)
        {
            Text="sTools · Stuttometer 0.16.2";
            Padding=new Padding(20,0,20,16);
            ClientSize=new Size(604,306);
            FormBorderStyle=FormBorderStyle.FixedToolWindow;
            var first=new Label { Dock=DockStyle.Top,Height=54,TextAlign=ContentAlignment.MiddleLeft,
                Text=cached?"Открыть оригинальный Stuttometer?":"Скачать Stuttometer с GitHub (1,3 МиБ) и открыть его?" };
            var permissions=new Label { Dock=DockStyle.Top,Height=102,TextAlign=ContentAlignment.MiddleLeft,
                Text="Windows запросит права администратора для trace.exe. Этот компонент sTools запускает только проверенный "+
                    "Stuttometer и закроет его при отключении модуля. Права нужны для системной трассировки ETW." };
            var privacy=new Label { Dock=DockStyle.Fill,TextAlign=ContentAlignment.MiddleLeft,ForeColor=MediaStyle.Sub,
                Text="В отчётах могут быть имена процессов, пути и данные о драйверах. Перед передачей проверьте настройки Redact. "+
                "Для открытия CSV и JSON повышение прав не требуется." };
            var row=new FlowLayoutPanel { Dock=DockStyle.Bottom,Height=46,FlowDirection=FlowDirection.RightToLeft };
            var ok=new MediaButton(cached?"Продолжить":"Скачать и продолжить",228,()=>DialogResult=DialogResult.OK,true);
            var cancel=new MediaButton("Отмена",122,()=>DialogResult=DialogResult.Cancel);
            row.Controls.AddRange(new Control[]{ok,cancel});
            Controls.AddRange(new Control[]{privacy,permissions,first,row});
            CancelButton=AcceptButton=cancel;
        }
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
            return args!=null && args.Length==5 && args[2]==Mode && Int32.TryParse(args[1],out pid) &&
                pid>0 && Int64.TryParse(args[3],out started) && started>0 && started<=DateTime.UtcNow.ToFileTimeUtc() &&
                Guid.TryParseExact(args[4],"N",out key) && key!=Guid.Empty;
        }
        internal Host(Stuttometer package,string[] args)
        {
            int pid;long started;Guid key;
            if(!ValidArguments(args,out pid,out started,out key))throw new ArgumentException("Неверный сеанс Stuttometer.");
            using(var owner=WindowsIdentity.GetCurrent())
                if(!new WindowsPrincipal(owner).IsInRole(WindowsBuiltInRole.Administrator))
                    throw new UnauthorizedAccessException("Ожидалось подтверждение UAC.");
            using(var parent=Process.GetProcessById(pid))
            using(var self=Process.GetCurrentProcess())
            {
                if(parent.Id==self.Id || parent.SessionId!=self.SessionId || parent.StartTime.ToFileTimeUtc()!=started ||
                    !String.Equals(parent.MainModule.FileName,Application.ExecutablePath,StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Не удалось подтвердить родительский процесс.");
                try
                {
                    exit=EventWaitHandle.OpenExisting(EventName(key,"close"));
                    activate=EventWaitHandle.OpenExisting(EventName(key,"show"));
                    string programFiles=ProgramFiles();
                    LocalPath(programFiles);
                    LocalPath(Path.GetDirectoryName(package.Source));
                    if((File.GetAttributes(package.Source)&FileAttributes.ReparsePoint)!=0)
                        throw new IOException("Ссылка на приложение недопустима.");
                    using(var source=File.Open(package.Source,FileMode.Open,FileAccess.Read,FileShare.Read))
                    {
                        Verify(source);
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
                        child=Portable.Start(new ProcessStartInfo(file){UseShellExecute=false,WorkingDirectory=dir},GuiDigest);
                    }
                }
                catch { Dispose();throw; }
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
