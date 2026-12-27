using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

partial class Tool
{
    // This is the author's unmodified portable release, never an installer.
    // Check CSS, scripts and wallpapers too. Trusting only the executable
    // would allow replacing the gallery it opens in WebView2.
    const string AsciiSource="https://github.com/samet04/AsciiLive/releases/download/v1.7.1/AsciiLive-win-x64.zip";
    const string AsciiArchive="a6afaa2e4b6cbf2d544c9836a10adc77c7c14ab24104f9b915e0c7a2d9f9c1e3";
    const string AsciiExe="e19985c316ef1a719f19d20b00e914f0004b84feb93cad5f97e7caf7ad3b7c5c";
    const string AsciiTree="bae0d967e3d82b48870c10435a0d56c804cc9451337332df5707f6dfdf991321";
    const long Compressed=54989293,Unpacked=61946554;
    static readonly string Store=Path.Combine(Root,"AsciiLive"),Folder=Path.Combine(Store,"1.7.1"),
        Archive=Path.Combine(Store,"1.7.1.zip"),Executable=Path.Combine(Folder,"AsciiLive.exe"),
        LastMode=Path.Combine(Store,"mode.txt");
    readonly MediaPage catalog=new MediaPage();
    readonly MediaButton launch=new MediaButton("Скачать и открыть · 52,4 МиБ",277,null,true);
    readonly MediaButton finish=new MediaButton("Остановить",148);
    readonly MediaCheck remember=new MediaCheck("Запускать AsciiLive при включении модуля",414);
    Process child;
    Portable loading;
    bool closed,external,changing,ready;
    DateTime checkChild;

    static bool VerifyCatalog(string root,Portable package)
    {
        if(!Directory.Exists(root))return false;
        int entries=0;
        var pending=new Stack<string>();
        var paths=new List<string>();
        long total=0;
        pending.Push(root);
        while(pending.Count>0)
        {
            string dir=pending.Pop();
            Portable.DirectoryFor(dir);
            foreach(string path in Directory.EnumerateFileSystemEntries(dir))
            {
                if(++entries>900)return false;
                var attributes=File.GetAttributes(path);
                if((attributes&FileAttributes.ReparsePoint)!=0)
                    throw new InvalidDataException("Ссылка в папке AsciiLive. Выберите чистую папку модуля.");
                if((attributes&FileAttributes.Directory)!=0){pending.Push(path);continue;}
                long size=new FileInfo(path).Length;
                if(size>Unpacked-total)return false;
                total+=size;
                paths.Add(path.Substring(root.Length+1).Replace('\\','/'));
            }
        }
        if(total!=Unpacked || paths.Count!=427)return false;
        var manifest=new StringBuilder();
        foreach(string path in paths.OrderBy(p=>p,StringComparer.Ordinal))
        {
            if(package.Cancelled)throw new OperationCanceledException();
            using(var file=File.OpenRead(Path.Combine(root,path)))
                manifest.Append(path).Append('\n').Append(Portable.Hash(file)).Append('\n');
        }
        using(var stream=new MemoryStream(Encoding.UTF8.GetBytes(manifest.ToString())))
            return Portable.Hash(stream)==AsciiTree;
    }
    static void Prepare(Portable package,bool allowDownload)
    {
        Portable.DirectoryFor(Store);
        if(VerifyCatalog(Folder,package))return;
        if(!allowDownload)throw new IOException("Пакет AsciiLive неполный. Откройте каталог и загрузите его снова.");
        package.Fetch(AsciiSource,Compressed,AsciiArchive,Archive);
        package.Extract(Archive,AsciiArchive,Folder,Unpacked);
        if(!VerifyCatalog(Folder,package))
            throw new InvalidDataException("Файлы AsciiLive изменены или в папке есть лишние файлы. Запуск отменён.");
        File.Delete(Archive);
    }
    static bool AlreadyRunning()
    {
        Mutex existing;
        if(!Mutex.TryOpenExisting("AsciiLive.SingleInstance",out existing))return false;
        existing.Dispose();return true;
    }
    static bool Signal(string name)
    {
        EventWaitHandle found;
        if(!EventWaitHandle.TryOpenExisting(name,out found))return false;
        using(found)return found.Set();
    }
    void ConfigureCatalog()
    {
        var items=catalog.Body.Controls;
        items.Add(MediaStyle.Label("AsciiLive 1.7.1  ·  99 анимаций  ·  Windows x64 и WebView2",595,46));
        items.Add(MediaStyle.Label("Оригинальная галерея открывается в отдельном окне. Пока она работает, лёгкие обои sTools приостановлены.",590,60));
        items.Add(MediaStyle.Label("Фото и видео в ASCII, плейлисты, погода, день и ночь, виджеты и интерактивные сцены. На каждый монитор можно назначить свои обои.",590,74));
        items.Add(launch);
        items.Add(finish);
        items.Add(remember);
        items.Add(MediaStyle.Label("Скачивается с GitHub по вашему выбору. После распаковки занимает 59,1 МиБ. Параметры хранятся в профиле AsciiLive.",590,72));
        items.Add(new MediaButton("samet04 / AsciiLive",211,()=>Link("https://github.com/samet04/AsciiLive/tree/v1.7.1")));
        items.Add(new MediaButton("Лицензия CC BY-NC-SA 4.0",253,()=>Link("https://creativecommons.org/licenses/by-nc-sa/4.0/")));
        items.Add(MediaStyle.Label("Автор разрешает некоммерческое использование.",590,36));
        foreach(int i in new[]{0,1,2,4,5,6,8})catalog.Body.SetFlowBreak(items[i],true);
        launch.Click+=delegate{RunCatalog(false);};
        finish.Click+=delegate{
            if(loading!=null)
            {
                loading.Dispose();
                finish.Enabled=false;
                Report("Отмена загрузки…");
            }
            else Try(delegate{StopCatalog();});
        };
        remember.CheckedChanged+=delegate{
            if(changing)return;
            try {WriteMode();}
            catch(Exception ex)
            {
                changing=true;remember.Checked=!remember.Checked;changing=false;
                Report(ex.Message);
            }
            RefreshButtons();
        };
        RefreshButtons();
    }
    void Link(string url) {Try(()=>Process.Start(new ProcessStartInfo(url){UseShellExecute=true}));}
    void WriteMode()
    {
        Portable.DirectoryFor(Store);
        if(remember.Checked)
        {
            if(!File.Exists(LastMode))
                using(var output=File.Open(LastMode,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    output.WriteByte(1);
        }
        else if(File.Exists(LastMode))File.Delete(LastMode);
    }
    void RefreshButtons()
    {
        launch.Text=child!=null?"Открыть галерею":loading!=null?"Подготовка…":
            ready?"Запустить AsciiLive":"Скачать и открыть · 52,4 МиБ";
        launch.Enabled=loading==null;
        finish.Text=loading!=null?"Отменить":"Остановить";
        finish.Enabled=loading!=null || child!=null;
        remember.Enabled=(ready || remember.Checked) && loading==null;
        local.Enabled=child==null && loading==null;
    }
    async void RunCatalog(bool startup)
    {
        if(closed || loading!=null)return;
        if(child!=null)
        {
            Try(delegate{
                if(OwnInstance(child) && Signal("AsciiLive.ShowGallery"))Report("Галерея AsciiLive открыта.");
                else Report("AsciiLive запускается. Попробуйте ещё раз через несколько секунд.");
            });
            return;
        }
        var job=loading=new Portable();
        RefreshButtons();
        Report(ready?"Проверка AsciiLive…":"Загрузка 52,4 МиБ и проверка контрольных сумм…");
        try
        {
            if(AlreadyRunning())throw new IOException("Другая копия AsciiLive уже работает. Закройте её в трее.");
            bool approved=!startup && !ready;
            await Task.Run(()=>Prepare(job,approved));
            if(job.Cancelled || closed)throw new OperationCanceledException();
            ready=true;
            if(AlreadyRunning())throw new IOException("Другая копия AsciiLive уже работает. Закройте её в трее.");
            var info=new ProcessStartInfo(Executable,startup?"--tray":""){WorkingDirectory=Folder,UseShellExecute=false};
            Release();
            child=Portable.Start(info,AsciiExe);
            if(child==null)throw new IOException("Не удалось запустить галерею.");
            checkChild=DateTime.UtcNow.AddMilliseconds(600);
            Report("Работает AsciiLive. Управление доступно также из трея.");
        }
        catch(Exception ex)
        {
            if(!closed)
            {
                if(!job.Cancelled)ready=false;
                Report(job.Cancelled?"Загрузка отменена.":"AsciiLive · "+ex.GetBaseException().Message);
                reset=true;
            }
        }
        finally
        {
            job.Dispose();
            if(!closed){loading=null;RefreshButtons();}
        }
    }
    static bool OwnInstance(Process process)
    {
        if(process.HasExited)return false;
        Process[] copies=Process.GetProcessesByName("AsciiLive");
        try{return copies.All(p=>p.Id==process.Id || p.SessionId!=process.SessionId) && !process.HasExited;}
        finally{foreach(var copy in copies)copy.Dispose();}
    }
    void StopCatalog()
    {
        var process=child;
        if(process==null)return;
        // Don't signal a user's independently launched instance. The child
        // belongs to us only when the same Process handle is still live.
        if(!process.HasExited)
        {
            if(!closed)
            {
                if(OwnInstance(process) && Signal("AsciiLive.Exit"))Report("AsciiLive завершает работу…");
                else Report("Закройте галерею через её значок в трее.");
                return;
            }
            for(int i=0;i<10 && OwnInstance(process) && !Signal("AsciiLive.Exit");i++)
                process.WaitForExit(35);
            if(!process.WaitForExit(2000))
            {
                process.Kill();
                process.WaitForExit(600);
            }
        }
        ChildExited();
    }
    void ChildExited()
    {
        int result=child.HasExited?child.ExitCode:-1;
        child.Dispose();child=null;
        if(closed)return;
        RefreshButtons();reset=true;
        Report(result==0?"AsciiLive закрыт. Лёгкие обои доступны.":"AsciiLive завершился с кодом "+result+". Проверьте WebView2.");
    }
}
