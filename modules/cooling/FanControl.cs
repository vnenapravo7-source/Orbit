using System;
using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using System.Threading.Tasks;
using System.Runtime.InteropServices;

// FanControl is a separate, optional portable application. sTools never owns
// its driver, creates services, applies fan curves or forces its process down.
sealed class FanControlPackage : IDisposable
{
    internal const string Url="https://github.com/Rem0o/FanControl.Releases/releases/download/V291/FanControl_291_net_4_8.zip";
    internal const string ArchiveDigest="718af5b7424be90a69b13af0a7977eff333467b14b002d7c21fdaa845fecb4be";
    internal const string ExeDigest="21be5bfe5f3ed63896c1eea2e6effed19fb9d8a4add46b6b3d76856d3e46d193";
    internal const long ArchiveBytes=13484881;
    readonly Portable package=new Portable();
    readonly string folder,archive,program;
    Process child;
    internal bool Working { get; private set; }
    internal bool Running { get { return child!=null && !child.HasExited; } }
    internal bool Cached
    {
        get
        {
            var f=new FileInfo(archive);
            return f.Exists && f.Length==ArchiveBytes && (f.Attributes&FileAttributes.ReparsePoint)==0;
        }
    }
    internal string Title { get { return Running?"К FanControl":Cached?"Открыть FanControl":"FanControl · 12,9 МиБ"; } }
    internal FanControlPackage(string root)
    {
        folder=Path.Combine(root,"FanControl","291");
        archive=Path.Combine(folder,"FanControl_291_net_4_8.zip");
        program=Path.Combine(folder,"app","FanControl.exe");
    }
    internal void Prepare()
    {
        Portable.DirectoryFor(Path.GetDirectoryName(folder));
        Portable.DirectoryFor(folder);
        if(!Cached) package.Fetch(Url,ArchiveBytes,ArchiveDigest,archive);
        if(package.Cancelled)return;
        if(!Cached)throw new IOException("Проверьте размер и расположение архива FanControl.");
        // Extract hashes the archive and compares its members on each launch.
        package.Extract(archive,ArchiveDigest,Path.GetDirectoryName(program),40L*1024*1024);
    }
    static bool AlreadyRunning()
    {
        var running=Process.GetProcessesByName("FanControl");
        foreach(var handle in running)handle.Dispose();
        return running.Length>0;
    }
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window,int action);
    internal async Task Open(Form owner,MediaButton action)
    {
        if(Working || package.Cancelled)return;
        if(Running)
        {
            child.Refresh();
            var hwnd=child.MainWindowHandle;
            if(hwnd==IntPtr.Zero) throw new InvalidOperationException("FanControl работает в трее. Нажмите на его значок.");
            ShowWindowAsync(hwnd,9);
            SetForegroundWindow(hwnd);
            return;
        }
        if(AlreadyRunning())throw new InvalidOperationException("FanControl уже открыт отдельно. Используйте его значок в трее.");
        using(var consent=new DriverNotice(Cached))
            if(consent.ShowDialog(owner)!=DialogResult.OK || package.Cancelled)return;
        Working=true;
        action.Enabled=false;
        try
        {
            action.Text=Cached?"Проверка…":"Загрузка…";
            await Task.Run((Action)Prepare);
            if(owner.IsDisposed || package.Cancelled)return;
            if(AlreadyRunning())throw new InvalidOperationException("Пока шла подготовка, FanControl открылся отдельно.");
            if(child!=null)child.Dispose();
            child=null;
            child=Portable.Start(new ProcessStartInfo(program) {
                UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(program),Arguments="-w"
            },ExeDigest);
            await Task.Delay(750);
            if(!package.Cancelled && child!=null && child.HasExited && child.ExitCode!=0)
                throw new InvalidOperationException("FanControl завершил работу с кодом "+child.ExitCode+". Проверьте .NET Framework 4.8.");
        }
        finally
        {
            Working=false;
            if(!owner.IsDisposed && !package.Cancelled){ action.Text=Title; action.Enabled=true; }
        }
    }
    public void Dispose()
    {
        package.Dispose();
        if(child==null)return;
        try
        {
            // CloseMainWindow asks only the tracked instance to close. Some
            // FanControl versions can minimise to tray or use their own service.
            if(Running && (!child.CloseMainWindow() || !child.WaitForExit(900)))
                Console.Error.WriteLine("Завершите FanControl через его значок в трее.");
        }
        catch(InvalidOperationException e) { Console.Error.WriteLine(e.Message); }
        catch(System.ComponentModel.Win32Exception e) { Console.Error.WriteLine(e.Message); }
        finally { child.Dispose(); child=null; }
    }

    sealed class DriverNotice : Orbit
    {
        internal DriverNotice(bool cached)
        {
            Text="sTools · FanControl 291";
            FormBorderStyle=FormBorderStyle.FixedToolWindow;
            Padding=new Padding(20,0,20,16);
            ClientSize=new Size(604,365);
            var prompt=new Label { Dock=DockStyle.Fill,UseMnemonic=false,TextAlign=ContentAlignment.MiddleLeft,
                Text=(cached?"Открыть проверенную портативную версию FanControl?":
                    "Скачать FanControl с GitHub (12,9 МиБ) и открыть его отдельным окном?")+
                "\r\n\r\nДоступ к датчикам и управление оборотами могут потребовать драйвер PawnIO и права администратора. "+
                "Решение об установке вы принимаете отдельно в FanControl. sTools не ставит драйверы и службы."+
                "\r\n\r\nНе используйте два регулятора одновременно. FanControl может загрузить прошлые настройки. "+
                "Кривую из sTools нужно выбрать и включить в самом FanControl."+
                "\r\n\r\nПеред выходом отключите ручное управление в FanControl. Завершите его через меню в трее." };
            var row=new FlowLayoutPanel { Dock=DockStyle.Bottom,Height=46,FlowDirection=FlowDirection.RightToLeft };
            var ok=new MediaButton(cached?"Открыть FanControl":"Скачать и открыть",210,()=>DialogResult=DialogResult.OK,true);
            var cancel=new MediaButton("Отмена",114,()=>DialogResult=DialogResult.Cancel);
            var docs=new MediaButton("О драйвере",154,delegate {
                try { using(Process.Start("https://pawnio.eu/")){} }
                catch(Exception e) { Warn(e.Message); }
            });
            row.Controls.AddRange(new Control[]{ok,cancel,docs});
            Controls.AddRange(new Control[]{prompt,row});
            CancelButton=AcceptButton=cancel;
        }
    }
}
