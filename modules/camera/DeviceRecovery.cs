using System;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

public sealed partial class VideoInput
{
    // Do not accept an instance ID, an executable, or a switch from settings.
    // Re-enumerate the exact DirectShow moniker chosen by the user. UVC
    // interfaces end in an interface GUID, optionally followed by "\global".
    internal static string Instance(string path)
    {
        if(String.IsNullOrEmpty(path) || path.Length>1024)return null;
        const string prefix="@device:pnp:";
        if(path.StartsWith(prefix,StringComparison.OrdinalIgnoreCase))path=path.Substring(prefix.Length);
        if(!path.StartsWith(@"\\?\",StringComparison.Ordinal))return null;
        var pieces=path.Substring(4).Split('#');
        if(pieces.Length!=4)return null;
        string type=pieces[0].ToUpperInvariant();
        if(type!="USB" && type!="PCI" && type!="ACPI" && type!="MIPI" && type!="I2C")return null;
        string category=pieces[3];
        if(category.EndsWith(@"\global",StringComparison.OrdinalIgnoreCase))
            category=category.Substring(0,category.Length-7);
        Guid guid;
        if(!Guid.TryParseExact(category,"B",out guid))return null;
        foreach(string value in new[]{pieces[1],pieces[2]})
        {
            if(value.Length==0 || value=="." || value.Contains(".."))return null;
            foreach(char c in value)if(!(c>='0' && c<='9' || c>='a' && c<='z' ||
                c>='A' && c<='Z' || "_&+-.".IndexOf(c)>=0))return null;
        }
        string instance=type+@"\"+pieces[1]+@"\"+pieces[2];
        return instance.Length<200?instance:null;
    }
    internal static bool IsCameraClass(string id)
    {
        Guid type;
        return Guid.TryParse(id,out type) && (type==new Guid("ca3e7ab9-b4c3-4ae6-8251-579ef933890f") ||
            type==new Guid("6bdd1fc6-810f-11d0-bec7-08002be2092f"));
    }
    internal static string RestartId(int index,string expected)
    {
        if(index<0 || String.IsNullOrEmpty(expected))
            throw new InvalidOperationException("Сначала выберите подключённую камеру.");
        string id=Instance(Enumerate(null,index,null,expected,true) as string);
        if(id!=null)
        {
            using(var device=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\"+id))
                if(device!=null && IsCameraClass(device.GetValue("ClassGUID") as string))return id;
        }
        throw new NotSupportedException("Windows не подтвердила физическую камеру. Для виртуальной камеры проверьте программу-источник.");
    }
    internal static void RestartSelected(int index,string expected)
    {
        string id=RestartId(index,expected);
        string tool=Path.Combine(Environment.SystemDirectory,"pnputil.exe");
        var info=new ProcessStartInfo(tool,"/restart-device \""+id+"\""){
            WorkingDirectory=Environment.SystemDirectory,UseShellExecute=true,Verb="runas",
            WindowStyle=ProcessWindowStyle.Hidden};
        using(var proc=Process.Start(info))
        {
            if(proc==null)throw new IOException("Windows не запустила перезапуск камеры.");
            if(!proc.WaitForExit(30000))throw new TimeoutException("Windows ещё перезапускает камеру. Подождите и нажмите «Обновить».");
            if(proc.ExitCode==3010)throw new IOException("Для перезапуска устройства Windows требуется перезагрузка компьютера.");
            if(proc.ExitCode!=0)throw new IOException("Windows не смогла освободить выбранную камеру. Код "+proc.ExitCode+". Проверьте программы видеосвязи.");
        }
    }
}

partial class Tool
{
    bool recovering;
    int recoveryToken;
    internal static int RetryHeight(int selected,int attempt)
    {
        return attempt==0?selected:attempt==1?Math.Min(selected,1080):720;
    }
    void LockCamera(bool locked)
    {
        recovering=locked;
        bool idle=!locked && session==null;
        refresh.Enabled=recovery.Enabled=size.Enabled=rate.Enabled=idle;
        start.Enabled=!locked && devices.SelectedIndex>=0;
        devices.Enabled=idle && devices.SelectedIndex>=0;
    }
    bool MayResume(int token,string key)
    {
        return token==recoveryToken && !IsDisposed && Visible && WindowState!=FormWindowState.Minimized &&
            session==null && !String.IsNullOrEmpty(key) && key==DeviceId;
    }
    void StartCamera(int attempt)
    {
        var problem=TryOpenCamera(attempt);
        if(problem!=null)OpenFailure(problem,attempt);
    }
    void OpenFailure(Exception error,int attempt)
    {
        string reason="Камера недоступна · 0x"+error.HResult.ToString("X8")+". "+error.Message;
        CaptureFailed(reason,attempt,session==null && VideoInput.FormatError(error.HResult));
    }
    void CaptureFailed(string reason,int attempt,bool rejected=false)
    {
        string key=DeviceId;
        if(!rejected && reason!=VideoInput.NoFrames || attempt>=2 || String.IsNullOrEmpty(key) ||
           !Visible || WindowState==FormWindowState.Minimized || hidden || broadcast!=null || SharingVideo)
        {
            InputFailure(reason==VideoInput.NoFrames?
                reason+" Проверьте подключение или освободите устройство в Windows.":reason);
            return;
        }
        Disconnect();
        State((rejected?"Режим недоступен. ":"Нет кадров. ")+"Повторяю подключение при "+
            RetryHeight(CaptureHeight,attempt+1)+"p и 30 к/с…");
        Reconnect(key,attempt+1);
    }
    void ReleaseCamera()
    {
        if(session!=null || !recovery.Visible || recovering || changing)return;
        string key=DeviceId;
        if(devices.SelectedIndex<0 || String.IsNullOrEmpty(key)){RefreshDevices();return;}
        Reconnect(key,0);
    }
    internal static bool DevicePending(Exception error)
    {
        // Device not ready, device busy / in use, or a stale PnP snapshot.
        // Never repeat elevation or retry access denied or cancelled requests.
        switch(unchecked((uint)error.HResult))
        {
            case 0x80070015:case 0x80070020:case 0x800700aa:
            case 0x8007048f:case 0x80070490:return true;
            default:return false;
        }
    }
    async void Reconnect(string key,int attempt)
    {
        bool restart=attempt==0;
        int token=++recoveryToken;
        LockCamera(true);
        Exception problem=null;
        try
        {
            if(restart)
            {
                int index=devices.SelectedIndex;
                State("Перезапуск устройства Windows прервёт видео в других программах. Подтвердите действие в запросе UAC.");
                await Task.Run(()=>VideoInput.RestartSelected(index,key));
                if(!MayResume(token,key))return;
                State("Windows перезапустила камеру. Жду её подключения…");
            }
            // Index and even the number of sources can change between tries.
            // Re-resolve the exact moniker, never another camera of the same model.
            int probes=0,limit=restart?14:3;
            for(int i=0;i<limit;i++)
            {
                await Task.Delay(i==0 && !restart?(attempt==1?550:1050):500);
                if(!MayResume(token,key))return;
                var ids=new System.Collections.Generic.List<string>();
                System.Collections.Generic.List<string> names;
                try {names=await Task.Run(()=>VideoInput.Names(ids));}
                catch(Exception error)
                {
                    if(i+1==limit || !DevicePending(error.GetBaseException()))throw;
                    continue;
                }
                if(!MayResume(token,key))return;
                int selected=ids.IndexOf(key);
                if(selected<0 || selected!=ids.LastIndexOf(key))continue;
                deviceIds.Clear();deviceIds.AddRange(ids);
                devices.Set(names,selected);
                if(!MayResume(token,key))return;
                problem=TryOpenCamera(attempt);
                if(problem==null)return;
                if(session!=null || !DevicePending(problem) || ++probes>=3)break;
            }
            if(problem==null)InputFailure("Камера не появилась в Windows. Нажмите «Обновить» и выберите эту же камеру.");
        }
        catch(Exception ex)
        {
            var cause=ex.GetBaseException();
            var win=cause as System.ComponentModel.Win32Exception;
            if(MayResume(token,key))InputFailure(win!=null && win.NativeErrorCode==1223?
                "Перезапуск камеры отменён.":cause.Message);
            return;
        }
        finally { if(!IsDisposed)LockCamera(false); }
        if(problem!=null)OpenFailure(problem,attempt);
    }
}
