using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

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
    static readonly string Store=Path.Combine(Root,"AsciiLive"),
        Folder=Path.Combine(Store,"1.7.1"),Archive=Path.Combine(Store,"1.7.1.zip"),
        Executable=Path.Combine(Folder,"AsciiLive.exe");

    static void CheckCancellation(Portable package)
    {
        if(package.Cancelled)throw new OperationCanceledException();
    }

    // The catalog's --download action must never launch a program. Keep the
    // verified archive for offline starts and repair of a missing resource.
    internal static void Preload(Portable package)
    {
        CheckCancellation(package);
        if(Environment.OSVersion.Platform==PlatformID.Win32NT &&
           (Root.Length<4 || !Char.IsLetter(Root[0]) || Root[1]!=':' || Root[2]!='\\' || Root.IndexOf(':',2)>=0))
            throw new IOException("Для AsciiLive нужен локальный профиль Windows.");
        Portable.DirectoryFor(Root);
        Portable.DirectoryFor(Store);
        package.Fetch(AsciiSource,Compressed,AsciiArchive,Archive);
    }

    static FileAttributes AttributesOf(string path)
    {
        var attributes=File.GetAttributes(path);
        if((attributes&FileAttributes.ReparsePoint)!=0)
            throw new InvalidDataException("Ссылка внутри папки AsciiLive. Проверьте папку модуля.");
        return attributes;
    }

    static bool VerifyCatalog(string root,Portable package)
    {
        return VerifyTree(root,package,Unpacked,427,AsciiTree,AsciiExe);
    }

    static bool VerifyTree(string root,Portable package,long bytes,int count,string digest,string exe)
    {
        CheckCancellation(package);
        if(!Directory.Exists(root))return false;
        root=Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);
        var pending=new Stack<string>();
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int entries=0;
        long total=0;
        bool saver=false;
        pending.Push(root);
        while(pending.Count>0)
        {
            string dir=pending.Pop();
            AttributesOf(dir);
            foreach(string path in Directory.EnumerateFileSystemEntries(dir))
            {
                CheckCancellation(package);
                if(++entries>900)return false;
                var attributes=AttributesOf(path);
                if((attributes&FileAttributes.Directory)!=0){pending.Push(path);continue;}
                string relative=path.Substring(root.Length+1).Replace('\\','/');
                long size=new FileInfo(path).Length;
                // The original's ScreenSaver.EnsureScr can create a hard link
                // or an exact copy beside the EXE. No arbitrary .scr is allowed.
                if(String.Equals(relative,"AsciiLive.scr",StringComparison.OrdinalIgnoreCase))
                {
                    if(saver || size>bytes)return false;
                    using(var file=File.OpenRead(path))if(package.CheckedHash(file)!=exe)return false;
                    saver=true;
                    continue;
                }
                if(size>bytes-total || !paths.Add(relative) || paths.Count>count)return false;
                total+=size;
            }
        }
        if(total!=bytes || paths.Count!=count || !paths.Contains("AsciiLive.exe"))return false;
        var manifest=new StringBuilder();
        foreach(string relative in paths.OrderBy(p=>p,StringComparer.Ordinal))
        {
            CheckCancellation(package);
            string path=Path.Combine(root,relative);
            AttributesOf(path);
            using(var file=File.OpenRead(path))
            {
                string hash=package.CheckedHash(file);
                if(relative=="AsciiLive.exe" && hash!=exe)return false;
                manifest.Append(relative).Append('\n').Append(hash).Append('\n');
            }
        }
        using(var stream=new MemoryStream(Encoding.UTF8.GetBytes(manifest.ToString())))
            return package.CheckedHash(stream)==digest;
    }

    static bool Prepare(Portable package)
    {
        Preload(package);
        if(VerifyCatalog(Folder,package))return true;
        if(Running())return false;
        package.Extract(Archive,AsciiArchive,Folder,Unpacked);
        if(!VerifyCatalog(Folder,package))
            throw new InvalidDataException("Проверьте содержимое "+Folder+
                ". В пакете AsciiLive есть лишние или изменённые файлы.");
        return true;
    }

    static ProcessStartInfo StartInfo()
    {
        // No --tray: this is the upstream gallery itself, including on first use.
        return new ProcessStartInfo(Executable){WorkingDirectory=Folder,UseShellExecute=false};
    }
}
