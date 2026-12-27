using System;
using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows.Forms;

// Smooth is an independent GPLv3 application, fetched unmodified from its authors.
// Upstream interface: https://github.com/fursonek/smooth/tree/v0.6.0/crates/shell/src
class Tool : Orbit
{
    const string Source = "https://github.com/fursonek/smooth";
    const string Release = Source + "/releases/download/v0.6.0/smooth.exe";
    const string Digest = "bf679294d0c67624f6a3b18cb7696f0d0abe8dab573194613a09f0adfe42cfc8";
    const int Length = 4145664;
    static readonly string Home = Path.Combine(Root,"Smooth");
    static readonly string ProgramFile = Path.Combine(Home,"0.6.0","smooth.exe");
    static readonly string ModeFile = Path.Combine(Home,"mode.txt");
    readonly Label state = new Label { Dock=DockStyle.Bottom, Height=58, TextAlign=ContentAlignment.MiddleLeft };
    readonly Button trial, full, stop;
    bool busy, stopping;
    Process child;
    volatile HttpWebRequest download;

    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern IntPtr FindWindow(string cls,string title);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern bool PostMessage(IntPtr hwnd,uint message,IntPtr wp,IntPtr lp);

    static bool LocalProgram(string path)
    {
        return !String.IsNullOrEmpty(path) && path.Length>3 && Char.IsLetter(path[0]) &&
            path[1]==':' && path[2]=='\\' && path.IndexOf(':',2)<0 &&
            String.Equals(Path.GetExtension(path),".exe",StringComparison.OrdinalIgnoreCase);
    }
    static bool Verified(Stream file)
    {
        if (file.Length!=Length) return false;
        using (var sha=SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(file)).Replace("-","").ToLowerInvariant()==Digest;
    }
    void Fetch()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ProgramFile));
        if (File.Exists(ProgramFile))
        {
            using (var local=File.OpenRead(ProgramFile)) if (Verified(local)) return;
        }
        var request=(HttpWebRequest)WebRequest.Create(Release);
        request.UserAgent="sTools-Smooth";
        request.Timeout=request.ReadWriteTimeout=30000;
        request.MaximumAutomaticRedirections=4;
        download=request;
        string tmp=ProgramFile+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            using (var response=(HttpWebResponse)request.GetResponse())
            using (var stream=response.GetResponseStream())
            using (var output=File.Open(tmp,FileMode.CreateNew,FileAccess.ReadWrite))
            {
                if (response.ResponseUri.Scheme!="https") throw new IOException("Ожидалось защищённое соединение с GitHub.");
                var data=new byte[65536];
                int n;
                while ((n=stream.Read(data,0,data.Length))>0)
                {
                    if (output.Length+n>Length) throw new IOException("Размер Smooth не совпадает с релизом.");
                    output.Write(data,0,n);
                }
                output.Position=0;
                if (!Verified(output)) throw new IOException("Не совпадает SHA-256 Smooth. Файл отклонён.");
            }
            if (File.Exists(ProgramFile)) File.Replace(tmp,ProgramFile,null);
            else File.Move(tmp,ProgramFile);
        }
        finally
        {
            download=null;
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }
    static void Configure()
    {
        string config=Path.Combine(Home,"config.toml");
        if (File.Exists(config)) return;
        using (var output=File.Open(config,FileMode.CreateNew,FileAccess.Write))
        using (var writer=new StreamWriter(output))
            writer.WriteLine("[general]\nlanguage = \"ru\"\nupdates = false\nclips_key = false\n"+
                "[feeds]\nclipboard = false\n[alerts]\ncodes = false\nshots = false\n"+
                "[ai]\nt3 = false\nclaude = false\ncodex = false");
    }
    static IntPtr Host { get { return FindWindow("SmoothShellHost",Home); } }
    bool Running { get { return Host!=IntPtr.Zero || child!=null && !child.HasExited; } }
    void RefreshActions()
    {
        bool active=Running;
        trial.Enabled=full.Enabled=!active && !busy;
        stop.Enabled=active && !busy;
    }
    async void Launch(bool replace)
    {
        if (busy || Running) return;
        busy=true;
        RefreshActions();
        try
        {
            if (FindWindow("SmoothShellHost",null)!=IntPtr.Zero)
                throw new IOException("Уже открыта другая копия Smooth. Закройте её перед запуском.");
            if (!LocalProgram(ProgramFile)) throw new IOException("Выберите локальный профиль Windows.");
            state.Text=File.Exists(ProgramFile) ? "Проверка Smooth…" : "Загрузка с GitHub и проверка SHA-256…";
            await Task.Run((Action)Fetch);
            if (stopping || IsDisposed) return;
            Configure();
            var info=new ProcessStartInfo(ProgramFile,replace ? "" : "--try") {
                WorkingDirectory=Path.GetDirectoryName(ProgramFile), UseShellExecute=false };
            info.EnvironmentVariables["SMOOTH_HOME"]=Home;
            using (var file=File.Open(ProgramFile,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                if (!Verified(file)) throw new IOException("Файл Smooth изменился. Запуск отменён.");
                if (child!=null) child.Dispose();
                child=Process.Start(info);
            }
            state.Text="Запуск Smooth…";
            for(int i=0;i<100 && !stopping && Host==IntPtr.Zero && !child.HasExited;i++) await Task.Delay(100);
            if (stopping || IsDisposed) return;
            if (Host==IntPtr.Zero) throw new IOException("Smooth не открыл панель. Требуется Windows 11 x64.");
            File.WriteAllText(ModeFile,replace ? "full" : "try");
            state.Text=replace ? "Smooth заменяет панель Windows." : "Smooth работает рядом с панелью Windows.";
            Hide();
        }
        catch(Exception ex)
        {
            if (!stopping && !IsDisposed) { state.Text=ex.Message; Reveal(); }
        }
        finally { busy=false; if (!stopping && !IsDisposed) RefreshActions(); }
    }
    // Same registered message as upstream --quit. Only address our SMOOTH_HOME.
    bool EndPanel()
    {
        var host=Host;
        if (host==IntPtr.Zero && child!=null)
            for(int n=0;n<12 && !child.HasExited && host==IntPtr.Zero;n++)
            {
                System.Threading.Thread.Sleep(35);
                host=Host;
            }
        uint call=RegisterWindowMessage("SmoothShellCall");
        return host==IntPtr.Zero ? !Running : call!=0 && PostMessage(host,call,new IntPtr(2),IntPtr.Zero);
    }
    public Tool()
    {
        Text="sTools · Панель Smooth";
        MinimumSize=new Size(610,360);
        Size=new Size(680,390);
        Padding=new Padding(24);
        var details=new Label { Dock=DockStyle.Fill, TextAlign=ContentAlignment.MiddleLeft,
            Text="Оригинальная панель Smooth 0.6.0  ·  Windows 11 x64\n\n"+
                "Попробовать — оставить панель и горячие клавиши Windows.\n"+
                "Заменить — включить панель Smooth, Пуск и Alt+Tab.\n\n"+
                "При первом запуске с GitHub загрузится smooth.exe (4 МБ).\n"+
                "Историю буфера обмена и лимиты ИИ можно включить в настройках.\n"+
                "Выбранный режим сохраняется до нажатия «Остановить»." };
        var actions=new FlowLayoutPanel { Dock=DockStyle.Bottom, AutoSize=true };
        trial=ButtonFor("Попробовать",()=>Launch(false));
        full=ButtonFor("Заменить",()=>Launch(true));
        stop=ButtonFor("Остановить",delegate {
            if (!EndPanel()) throw new IOException("Не удалось остановить Smooth. Выйдите в меню панели.");
            if (File.Exists(ModeFile)) File.Delete(ModeFile);
            state.Text="Завершение Smooth…";
        });
        actions.Controls.AddRange(new Control[]{trial,full,stop,
            ButtonFor("Код · GPL-3.0",()=>Process.Start(Source+"/tree/v0.6.0"))});
        Controls.Add(details);
        Controls.Add(actions);
        Controls.Add(state);
        state.Text="Управление панелью   ·   "+HotkeyLabel(Keys.Space);
    }
    protected override void StartModule()
    {
        Hotkey(Keys.Space,delegate { if (Visible) Hide(); else Open(); });
        Every(800,delegate {
            if (Visible && !busy) {
                if (stop.Enabled && !Running) state.Text="Smooth остановлен.";
                RefreshActions();
            }
        });
        if (Environment.OSVersion.Platform!=PlatformID.Win32NT) return;
        if (Running) { state.Text="Smooth уже запущен."; return; }
        string mode=File.Exists(ModeFile) ? File.ReadAllText(ModeFile).Trim() : "";
        if ((mode=="try" || mode=="full") && File.Exists(ProgramFile)) Launch(mode=="full");
        else Open();
    }
    protected override void Open()
    {
        RefreshActions();
        Reveal();
    }
    protected override void StopModule()
    {
        stopping=true;
        var pending=download;
        if (pending!=null) pending.Abort();
        if (!EndPanel()) Console.Error.WriteLine("Не удалось завершить Smooth.");
        if (child!=null) child.Dispose();
    }
}
