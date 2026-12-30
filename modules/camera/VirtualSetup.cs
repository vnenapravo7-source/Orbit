using System;
using System.IO;
using System.Reflection;
using System.Diagnostics;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Runtime.InteropServices;
using Microsoft.Win32;

// The elevated helper accepts three fixed verbs and contains its own DLL.
// No elevated code accepts an installation path, binary or registry key
// from the user profile. The camera module itself remains unprivileged.
static class VirtualSetup
{
    internal const string SourceId="{8073F0CF-C152-4FF2-B4B5-176F0CB289A4}";
    internal const string Resource="sTools.CameraSetup.exe",Digest="sTools.CameraSource.sha256";
    internal enum Availability { Unsupported,Missing,Ready,Outdated,Conflict,Unavailable }
    internal enum Action { Install,Update,Remove }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr LoadLibraryEx(string name,IntPtr file,int flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true)]
    static extern IntPtr GetProcAddress(IntPtr library,string function);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr library);
    [DllImport("shell32.dll")] static extern int SHGetKnownFolderPath(ref Guid key,uint flags,IntPtr token,out IntPtr path);
    internal static string Destination()
    {
        Guid key=new Guid("6D809377-6AF0-444B-8957-A3773F02200E");
        IntPtr path;
        VirtualMedia.Check(SHGetKnownFolderPath(ref key,0,IntPtr.Zero,out path),"Расположение Program Files");
        try
        {
            string root=Marshal.PtrToStringUni(path);
            if(String.IsNullOrEmpty(root) || root.Length<4 || root[1]!=':' || root[2]!='\\' ||
                (File.GetAttributes(root)&FileAttributes.ReparsePoint)!=0)
                throw new IOException("Недоступен системный каталог Program Files.");
            return Path.Combine(root,"sTools Camera","sTools.CameraSource.dll");
        }
        finally{Marshal.FreeCoTaskMem(path);}
    }
    internal static bool IsSource(string registered,string primary)
    {
        if(String.IsNullOrEmpty(registered) || String.IsNullOrEmpty(primary))return false;
        if(String.Equals(registered,primary,StringComparison.Ordinal))return true;
        string dir=Path.GetDirectoryName(primary);
        if(String.IsNullOrEmpty(dir))return false;
        for(char name='B';name<='H';name++)
            if(String.Equals(registered,Path.Combine(dir,"sTools.CameraSource."+name+".dll"),StringComparison.Ordinal))
                return true;
        return false;
    }
    static bool Supported()
    {
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT || !Environment.Is64BitProcess)return false;
        IntPtr group=LoadLibraryEx("mfsensorgroup.dll",IntPtr.Zero,0x800);
        if(group==IntPtr.Zero)return false;
        try{return GetProcAddress(group,"MFCreateVirtualCamera")!=IntPtr.Zero;}
        finally{FreeLibrary(group);}
    }
    static string Hash(Stream stream)
    {
        using(var sha=SHA256.Create())return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
    }
    internal static string ReadHash()
    {
        var assembly=Assembly.GetExecutingAssembly();
        using(var content=assembly.GetManifestResourceStream(Digest))
        {
            if(content==null || content.Length>80)return "";
            using(var reader=new StreamReader(content,Encoding.ASCII))
            {
                string value=reader.ReadToEnd().Trim();
                return value.Length==64 && value.All(Uri.IsHexDigit)?value.ToLowerInvariant():"";
            }
        }
    }
    internal static Availability Status()
    {
        string path;
        return Status(out path);
    }
    internal static Availability Status(out string verifiedPath)
    {
        verifiedPath=null;
        if(!Supported())return Availability.Unsupported;
        string digest=ReadHash();
        if(digest.Length==0 || !Assembly.GetExecutingAssembly().GetManifestResourceNames().Contains(Resource))
            return Availability.Unavailable;
        using(var user=RegistryKey.OpenBaseKey(RegistryHive.CurrentUser,RegistryView.Registry64))
        using(var local=user.OpenSubKey(@"SOFTWARE\Classes\CLSID\"+SourceId))
            if(local!=null)return Availability.Conflict;
        using(var machine=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,RegistryView.Registry64))
        using(var parent=machine.OpenSubKey(@"SOFTWARE\Classes\CLSID\"+SourceId))
        {
            if(parent==null)return Availability.Missing;
            string file=Destination();
            using(var child=parent.OpenSubKey("InprocServer32"))
            {
                if(child==null || parent.SubKeyCount!=1 || parent.ValueCount!=1 ||
                    child.SubKeyCount!=0 || child.ValueCount!=2 ||
                    !Object.Equals(parent.GetValue(""),"sTools Camera Source 1") ||
                    parent.GetValueKind("")!=RegistryValueKind.String ||
                    !Object.Equals(child.GetValue("ThreadingModel"),"Both") ||
                    child.GetValueKind("ThreadingModel")!=RegistryValueKind.String ||
                    !(child.GetValue("") is string) || child.GetValueKind("")!=RegistryValueKind.String)
                    return Availability.Conflict;
                var registered=child.GetValue("") as string;
                if(!IsSource(registered,file))return Availability.Conflict;
                file=registered;
            }
            if(!File.Exists(file))return Availability.Outdated;
            if((File.GetAttributes(Path.GetDirectoryName(file))&FileAttributes.ReparsePoint)!=0 ||
               (File.GetAttributes(file)&FileAttributes.ReparsePoint)!=0)return Availability.Conflict;
            using(var input=File.OpenRead(file))
                if(input.Length>2*1024*1024 || Hash(input)!=digest)return Availability.Outdated;
            verifiedPath=file;
            return Availability.Ready;
        }
    }
    internal static string Explain(int code)
    {
        switch(code)
        {
            case 0x5301:return "Не удалось подтвердить регистрацию sTools Camera в Windows. Код 5301.";
            case 0x5302:return "Windows отклонила проверку владельца или прав папки sTools Camera в Program Files. Код 5302.";
            case 0x5303:return "Содержимое или права файлов sTools Camera изменились. Посторонние файлы оставлены на месте. Код 5303.";
            case 0x5304:return "Windows отказала в удалении файла sTools Camera. После перезагрузки Windows повторите удаление. Код 5304.";
            case 0x5305:return "Windows запретила запись или проверку нового источника в Program Files. Код 5305.";
            case 0x5306:return "Не удалось изменить регистрацию источника в Windows. Код 5306.";
            case 0x5307:return "Windows отказала в подготовке нового файла sTools Camera. Код 5307.";
            case 0x5308:return "Источник обновлён. Не удалось завершить очистку старых файлов. Код 5308.";
        }
        int error=code&65535;
        if(error==32 || error==33 || error==1224)return "Файлы источника заняты. Их может удерживать служба Windows. Перезагрузите Windows и повторите операцию.";
        if(error==170)return "Установщик камеры уже работает. Дождитесь завершения операции.";
        if(error==183 || error==80)return "Папка или регистрация sTools Camera уже существует. Проверьте прежнюю установку в Program Files.";
        if(error==1307 || error==1308)return "Windows отклонила назначение владельца sTools Camera. Нужна учётная запись администратора. Код "+error+".";
        if(error==1314)return "Для изменения прав sTools Camera требуются полномочия администратора Windows. Код 1314.";
        if(error==5)return "Windows отказала в доступе при установке источника. Код 0x80070005.";
        return "Не удалось изменить источник. Код 0x"+code.ToString("X8")+".";
    }
    internal static string Verb(Availability current,Action action)
    {
        if(action==Action.Install && current==Availability.Missing)return "--install";
        if(action==Action.Update && current==Availability.Outdated)return "--update";
        if(action==Action.Remove && (current==Availability.Ready || current==Availability.Outdated))return "--remove";
        throw new InvalidOperationException("Состояние компонента изменилось. Проверьте источник ещё раз.");
    }
    // Called only by the explicit confirmation button. No installation from
    // startup, preview, session management, or gesture handlers.
    internal static void RemoveForUninstall(Availability state, System.Action<Action> run)
    {
        if(state==Availability.Missing)return;
        if(state!=Availability.Ready && state!=Availability.Outdated)
            throw new InvalidOperationException("Не удалось подтвердить установку sTools Camera. Проверьте источник в разделе «Передача видео».");
        run(Action.Remove);
    }
    internal static void Change(Action action)
    {
        string verb=Verb(Status(),action);
        string basePath=Path.GetTempPath();
        if(!Path.IsPathRooted(basePath) || basePath.StartsWith(@"\\") ||
           (File.GetAttributes(basePath)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Для установки нужна локальная временная папка.");
        string dir=Path.Combine(basePath,"sTools-camera-"+Guid.NewGuid().ToString("N"));
        string exe=Path.Combine(dir,"stools-camera-setup.exe");
        var acl=new DirectorySecurity();
        acl.SetAccessRuleProtection(true,false);
        using(var currentUser=WindowsIdentity.GetCurrent())
        {
            foreach(var sid in new[]{currentUser.User,new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid,null),
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null)})
                acl.AddAccessRule(new FileSystemAccessRule(sid,FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit|InheritanceFlags.ObjectInherit,PropagationFlags.None,AccessControlType.Allow));
        }
        Directory.CreateDirectory(dir,acl);
        try
        {
            using(var resource=Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource))
            {
                if(resource==null || resource.Length<4096 || resource.Length>2*1024*1024)
                    throw new InvalidDataException("Проверьте сборку модуля камеры.");
                string digest=Hash(resource);
                resource.Position=0;
                using(var output=File.Open(exe,FileMode.CreateNew,FileAccess.Write,FileShare.None))resource.CopyTo(output);
                using(var locked=File.Open(exe,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    if(Hash(locked)!=digest)throw new IOException("Файлы установки изменились.");
                    var info=new ProcessStartInfo(exe,verb){
                        Verb="runas",UseShellExecute=true,WorkingDirectory=Environment.SystemDirectory};
                    using(var process=Process.Start(info))
                    {
                        if(process==null)throw new IOException("Не удалось запустить изменение камеры.");
                        // This runs on a worker. Retain the lock and keep
                        // competing actions disabled until this local
                        // transaction has committed or rolled back.
                        process.WaitForExit();
                        if(process.ExitCode!=0)throw new IOException(Explain(process.ExitCode));
                    }
                }
            }
            if(Status()!=(action==Action.Remove?Availability.Missing:Availability.Ready))
                throw new IOException("Windows не подтвердила состояние источника. Закройте программы для звонков и проверьте снова.");
        }
        catch(System.ComponentModel.Win32Exception e)
        {
            if(e.NativeErrorCode!=1223)throw;
            throw new OperationCanceledException("Подтверждение в Windows отменено.");
        }
        finally
        {
            if(File.Exists(exe))File.Delete(exe);
            Directory.Delete(dir,false);
        }
    }
}
