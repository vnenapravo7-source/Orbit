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
            if(value.Length==0 || value=="." || value=="..")return null;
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
        refresh.Enabled=recovery.Enabled=size.Enabled=rate.Enabled=!locked;
        start.Enabled=devices.Enabled=!locked && devices.SelectedIndex>=0;
    }
    bool MayResume(int token,string key)
    {
        return token==recoveryToken && !IsDisposed && Visible && WindowState!=FormWindowState.Minimized &&
            session==null && !String.IsNullOrEmpty(key) && key==DeviceId;
    }
    async void CaptureFailed(string reason,int attempt)
    {
        string key=DeviceId;
        if(reason!=VideoInput.NoFrames || attempt>=2 || String.IsNullOrEmpty(key) ||
           !Visible || WindowState==FormWindowState.Minimized || hidden || broadcast!=null || SharingVideo)
        {
            InputFailure(reason==VideoInput.NoFrames?
                reason+" Проверьте подключение или освободите устройство в Windows.":reason);
            return;
        }
        Disconnect();
        int token=++recoveryToken;
        LockCamera(true);
        State("Нет кадров. Повторяю подключение при "+RetryHeight(CaptureHeight,attempt+1)+"p и 30 к/с…");
        await Task.Delay(attempt==0?550:1050);
        if(IsDisposed)return;
        LockCamera(false);
        if(MayResume(token,key))StartCamera(attempt+1);
    }
    async void ReleaseCamera()
    {
        if(session!=null || !recovery.Visible || recovering || changing)return;
        string key=DeviceId;
        int index=devices.SelectedIndex;
        if(index<0 || String.IsNullOrEmpty(key)){RefreshDevices();return;}
        int token=++recoveryToken;
        LockCamera(true);
        State("Перезапуск устройства Windows прервёт видео в других программах. Подтвердите действие в запросе UAC.");
        bool resume=false;
        try
        {
            await Task.Run(()=>VideoInput.RestartSelected(index,key));
            if(IsDisposed || token!=recoveryToken)return;
            State("Windows перезапустила камеру. Жду её подключения…");
            // Do not open the first available camera if the selected one has
            // moved to another index or has not yet finished re-enumerating.
            for(int i=0;i<14;i++)
            {
                await Task.Delay(500);
                if(IsDisposed || token!=recoveryToken)return;
                var ids=new System.Collections.Generic.List<string>();
                var names=await Task.Run(()=>VideoInput.Names(ids));
                if(IsDisposed || token!=recoveryToken)return;
                int selected=ids.IndexOf(key);
                if(selected<0)continue;
                deviceIds.Clear();deviceIds.AddRange(ids);
                devices.Set(names,selected);
                resume=MayResume(token,key);
                break;
            }
            if(!resume)State("Устройство перезапущено. Нажмите «Обновить» и выберите эту же камеру.");
        }
        catch(Exception ex)
        {
            var cause=ex.GetBaseException();
            var win=cause as System.ComponentModel.Win32Exception;
            if(!IsDisposed)State(win!=null && win.NativeErrorCode==1223?
                "Перезапуск камеры отменён.":cause.Message);
        }
        finally { if(!IsDisposed)LockCamera(false); }
        if(resume && MayResume(token,key))StartCamera(0);
    }
}
