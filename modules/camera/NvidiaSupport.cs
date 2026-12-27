using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

// The board describes the installer, not whether an effect runs. Windows
// may render the desktop on an iGPU while Maxine uses a second adapter.
sealed class RtxPackage
{
    internal const string Resources="https://www.nvidia.com/en-us/geforce/broadcasting/broadcast-sdk/resources/";
    const string Official="https://international.download.nvidia.com/Windows/broadcast/sdk/VFX/nvidia_video_effects_sdk_installer_v0.7.6_";
    internal readonly string Series,Url;
    internal readonly long Bytes;
    internal static readonly RtxPackage[] Packages={
        new RtxPackage("50","blackwell",783058432),
        new RtxPackage("40","ada",767555072),
        new RtxPackage("30","ampere",775486112),
        new RtxPackage("20","turing",759745272)
    };
    RtxPackage(string series,string suffix,long bytes)
    {
        Series=series;Url=Official+suffix+".exe";Bytes=bytes;
    }
    internal static RtxPackage Match(string name)
    {
        // Exclude workstation names such as RTX 5000 Ada, RTX A5000 and
        // RTX PRO 5000. NVIDIA's GeForce download is not inferred for them.
        var m=Regex.Match(name??"", @"\bRTX\s*([2345]0)[5-9][0-9](?=\b|Ti\b|SUPER\b)",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
        return m.Success?Packages.First(p=>p.Series==m.Groups[1].Value):null;
    }
    public override string ToString(){return "GeForce RTX "+Series+" · "+Math.Round(Bytes/1048576d)+" МиБ";}
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=128)] public string Key;
    }
    [DllImport("user32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern bool EnumDisplayDevicesW(string name,int index,ref DisplayDevice details,int flags);
    internal static string[] Boards()
    {
        var devices=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return new string[0];
        for(int i=0;i<64;i++)
        {
            var adapter=new DisplayDevice{Size=Marshal.SizeOf(typeof(DisplayDevice))};
            if(!EnumDisplayDevicesW(null,i,ref adapter,0))break;
            if((adapter.Flags&8)==0 && Match(adapter.Description)!=null)devices.Add(adapter.Description.Trim());
        }
        // Optimus and headless NVIDIA adapters need not be display devices.
        if(devices.Count==0)
        {
            using(var query=new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController"))
            {
                query.Options.Timeout=TimeSpan.FromSeconds(2);
                using(var list=query.Get())foreach(ManagementObject device in list)using(device)
                {
                    string name=device["Name"] as string;
                    if(Match(name)!=null)devices.Add(name.Trim());
                }
            }
        }
        return devices.OrderBy(x=>x).ToArray();
    }
}

sealed class NvidiaSupport
{
    internal const string Video="NVVideoEffects.dll",Images="NVCVImage.dll";
    internal const string Key=@"SOFTWARE\NVIDIA Corporation\NVIDIA Video Effects";
    internal readonly string Folder,Hint;
    internal readonly Effect Ready;
    NvidiaSupport(string folder,Effect ready,string hint)
    {
        Folder=folder;Ready=ready;Hint=hint;
    }
    internal bool Supports(Effect id){return id!=Effect.None && (Ready&id)==id;}
    // nvCVStatus.h. Preserve the native code at the call site for unrecognised values.
    internal static string Cause(int code)
    {
        switch(code)
        {
            case -10:case -20:case -29:case -30:case -32:case -309:
                return "Проверьте пакет Video Effects для своей серии RTX.";
            case -11:case -13:case -14:return "Восстановите установку NVIDIA Video Effects.";
            case -16:case -35:return "Попробуйте 720p → 1440p или 1080p → 2160p.";
            case -17:case -18:return "В параметрах графики Windows выберите RTX для camera.exe.";
            case -19:case -127:case -135:return "Обновите драйвер NVIDIA и перезапустите модуль.";
            case -3:case -102:return "Недостаточно памяти. Уменьшите разрешение или отключите другие эффекты.";
            default:return "Проверьте драйвер, пакет Video Effects и размер кадра.";
        }
    }
    internal static bool LocalPath(string path)
    {
        if(String.IsNullOrEmpty(path) || path.Length<4 || !Char.IsLetter(path[0]) ||
            path[1]!=':' || path[2]!='\\' || path.IndexOf(':',2)>=0 || path.IndexOfAny(Path.GetInvalidPathChars())>=0)
            return false;
        string stem=path.TrimEnd('\\');
        return stem.Length>3 && !stem.Substring(3).Split('\\').Any(part=>part=="." || part==".." || part.Length==0) &&
            stem.IndexOf('/')<0;
    }
    static string ReadFolder(RegistryView view)
    {
        try
        {
            // The NVIDIA 0.7.6 installer records Install_Dir under HKLM.
            // Never read a per-user registry key, PATH or the working folder.
            using(var machine=RegistryKey.OpenBaseKey(RegistryHive.LocalMachine,view))
            using(var info=machine.OpenSubKey(Key))
                return info==null?null:info.GetValue("Install_Dir",null,RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        }
        catch(UnauthorizedAccessException){return null;}
        catch(System.Security.SecurityException){return null;}
        catch(IOException){return null;}
    }
    internal static NvidiaSupport Inspect()
    {
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return Inspect(new string[0]);
        var folders=new List<string>();
        string root=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if(!String.IsNullOrEmpty(root))folders.Add(Path.Combine(root,"NVIDIA Corporation","NVIDIA Video Effects"));
        folders.Add(ReadFolder(RegistryView.Registry64));
        folders.Add(ReadFolder(RegistryView.Registry32));
        return Inspect(folders);
    }
    internal static NvidiaSupport Inspect(IEnumerable<string> folders)
    {
        var best=new NvidiaSupport(null,Effect.None,"Нужен пакет NVIDIA Video Effects. Установите его и нажмите «Проверить».");
        foreach(string value in folders.Where(LocalPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string folder=value.TrimEnd('\\');
            try
            {
                if(new DriveInfo(folder.Substring(0,3)).DriveType!=DriveType.Fixed || !Directory.Exists(folder))continue;
                if((File.GetAttributes(folder)&FileAttributes.ReparsePoint)!=0)continue;
                string missing=new[]{Video,Images}.FirstOrDefault(name=>{
                    string path=Path.Combine(folder,name);
                    return !File.Exists(path) || new FileInfo(path).Length==0 ||
                        (File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0;
                });
                if(missing!=null)
                {
                    if(best.Folder==null)best=new NvidiaSupport(null,Effect.None,"В NVIDIA Video Effects отсутствует "+missing+". Повторите установку.");
                    continue;
                }
                var supported=Effect.NvidiaScale;
                string models=Path.Combine(folder,"models");
                if(Directory.Exists(models) && (File.GetAttributes(models)&FileAttributes.ReparsePoint)==0)
                {
                    if(HasModel(models,"SR_*"))supported|=Effect.NvidiaSuper;
                    if(HasModel(models,"AR-*"))supported|=Effect.NvidiaClean;
                }
                if(supported==CameraAssets.Maxine)
                    return new NvidiaSupport(folder,supported,"Пакет NVIDIA Video Effects найден.");
                if(best.Folder==null || best.Ready==Effect.NvidiaScale)
                    best=new NvidiaSupport(folder,supported,"Нет части моделей NVIDIA Video Effects. Повторите установку для своей серии RTX.");
            }
            catch(Exception e)
            {
                if(!(e is IOException || e is UnauthorizedAccessException || e is ArgumentException ||
                     e is System.Security.SecurityException || e is NotSupportedException))throw;
                if(best.Folder==null)best=new NvidiaSupport(null,Effect.None,"Не удалось проверить NVIDIA Video Effects. "+e.Message);
            }
        }
        return best;
    }
    static bool HasModel(string directory,string pattern)
    {
        return new DirectoryInfo(directory).EnumerateFiles(pattern).Any(f=>
            (f.Attributes&FileAttributes.ReparsePoint)==0 && f.Length>0 &&
            (f.Extension.Equals(".trtpkg",StringComparison.OrdinalIgnoreCase) ||
             f.Extension.Equals(".trt",StringComparison.OrdinalIgnoreCase) ||
             f.Extension.Equals(".engine",StringComparison.OrdinalIgnoreCase)));
    }
}
