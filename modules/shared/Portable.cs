// Download only the immutable, pinned release selected by the module. Never
// execute an installer, trust an arbitrary URL or relax certificate checks.
using System;
using System.IO;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

internal sealed class Portable : IDisposable
{
    readonly CancellationTokenSource stop = new CancellationTokenSource();
    internal bool Cancelled {get{return stop.IsCancellationRequested;}}
    public void Dispose(){stop.Cancel();}
    // A module may unload before its startup await resumes. Keep the process
    // alive while the worker stops curl and closes/removes its staging file.
    internal void CancelAndWait(Task preparation)
    {
        Dispose();
        if(preparation==null || preparation.IsCompleted)return;
        try
        {
            if(!preparation.Wait(2000))
                Console.Error.WriteLine("Подготовка компонента не завершилась за 2 секунды.");
        }
        catch(AggregateException ex)
        {
            foreach(var error in ex.Flatten().InnerExceptions)
                if(!(error is OperationCanceledException))Console.Error.WriteLine(error.Message);
        }
    }
    internal static string Hash(Stream stream)
    {
        using(var sha=SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant();
    }
    // Large cached ZIPs must also stop promptly, including while validating
    // an extracted resource. Keep the static one-shot Hash for callers that
    // have no download lifetime associated with the stream.
    internal string CheckedHash(Stream stream)
    {
        stop.Token.ThrowIfCancellationRequested();
        using(var sha=SHA256.Create())
        {
            byte[] buffer=new byte[32768];
            for(;;)
            {
                int n=stream.Read(buffer,0,buffer.Length);
                stop.Token.ThrowIfCancellationRequested();
                if(n==0)break;
                sha.TransformBlock(buffer,0,n,buffer,0);
            }
            sha.TransformFinalBlock(buffer,0,0);
            return BitConverter.ToString(sha.Hash).Replace("-","").ToLowerInvariant();
        }
    }
    internal bool Matches(string path,long size,string hash)
    {
        if(!File.Exists(path))return false;
        CheckLink(path);
        using(var f=File.OpenRead(path))return f.Length==size && CheckedHash(f)==hash;
    }
    static void CheckLink(string path)
    {
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Ссылка в папке компонента. Загрузка отменена.");
    }
    static void Replace(string temp,string dest)
    {
        if(File.Exists(dest)){CheckLink(dest);File.Replace(temp,dest,null);}
        else File.Move(temp,dest);
    }
    internal static void DirectoryFor(string path)
    {
        Directory.CreateDirectory(path);
        CheckLink(path);
    }
    internal string InstallResource(string resource,string destination)
    {
        stop.Token.ThrowIfCancellationRequested();
        DirectoryFor(Path.GetDirectoryName(destination));
        using(var input=typeof(Portable).Assembly.GetManifestResourceStream(resource))
        {
            if(input==null)throw new InvalidDataException("В сборке отсутствует ресурс "+resource+".");
            string digest=CheckedHash(input);
            if(Matches(destination,input.Length,digest))return digest;
            string temporary=destination+"."+Guid.NewGuid().ToString("N")+".new";
            try
            {
                input.Position=0;
                using(var output=File.Open(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                    Copy(input,output,input.Length);
                stop.Token.ThrowIfCancellationRequested();
                Replace(temporary,destination);
                return digest;
            }
            finally { if(File.Exists(temporary))File.Delete(temporary); }
        }
    }
    // Only the pinned r5 asset may use the GitHub API. Never allow arbitrary
    // API routes, metadata, or untrusted header values from module settings.
    internal sealed class CurlFailure : IOException
    {
        internal readonly int Code;
        internal CurlFailure(int code)
            :base("Не удалось скачать пакет (curl "+code+"). Проверьте сеть и системные сертификаты.")
        { Code=code; }
    }
    internal void Fetch(string url,long size,string digest,string path)
    {
        stop.Token.ThrowIfCancellationRequested();
        if(String.IsNullOrEmpty(url) || !(url.StartsWith("https://github.com/",StringComparison.Ordinal) ||
             url.StartsWith("https://raw.githubusercontent.com/vnenapravo7-source/Orbit/",StringComparison.Ordinal) ||
             url=="https://nodejs.org/dist/v22.20.0/win-x64/node.exe" ||
             url.StartsWith("https://cdn.jsdelivr.net/npm/@browsermt/bergamot-translator@0.4.9/",StringComparison.Ordinal) ||
             url.StartsWith("https://storage.googleapis.com/bergamot-models-sandbox/0.3.3/",StringComparison.Ordinal)) ||
            url.IndexOfAny(new[]{' ','"', '\n','\r','?','#','\\'})>=0 || size<=0 || size>256*1024*1024)
            throw new InvalidDataException("Неверная ссылка на релиз.");
        DirectoryFor(Path.GetDirectoryName(path));
        bool cached=Matches(path,size,digest);
        stop.Token.ThrowIfCancellationRequested();
        if(cached)return;
        var temp=path+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            var curl=Path.Combine(Environment.SystemDirectory,"curl.exe");
            if(File.Exists(curl))
            {
                var info=new ProcessStartInfo(curl,"-q -fsSL --proto =https --proto-redir =https --retry 2 "+
                    "--connect-timeout 12 --max-time 180 --retry-max-time 200 --max-filesize "+size+
                    " -o \""+temp+"\" \""+url+"\""){UseShellExecute=false,CreateNoWindow=true};
                stop.Token.ThrowIfCancellationRequested();
                using(var child=Process.Start(info))
                {
                    try {
                        while(!child.WaitForExit(100))
                        {
                            stop.Token.ThrowIfCancellationRequested();
                            if(File.Exists(temp) && new FileInfo(temp).Length>size)
                                throw new IOException("Размер загрузки превысил размер релиза.");
                        }
                    } finally {
                        if(!child.HasExited){child.Kill();child.WaitForExit(1000);}
                    }
                    if(child.ExitCode!=0)throw new CurlFailure(child.ExitCode);
                }
            }
            else
            {
                // Older Windows builds may lack curl. Follow secure redirects only.
                for(int hop=0;hop<6;hop++)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var request=(HttpWebRequest)WebRequest.Create(url);
                    request.Timeout=request.ReadWriteTimeout=20000;
                    request.UserAgent="sTools"; request.AllowAutoRedirect=false;
                    using(stop.Token.Register(request.Abort))
                    using(var response=(HttpWebResponse)request.GetResponse())
                    {
                        if((int)response.StatusCode>=300 && (int)response.StatusCode<400)
                        {
                            var location=response.Headers["Location"];
                            Uri target;
                            if(String.IsNullOrWhiteSpace(location)||!Uri.TryCreate(response.ResponseUri,location,out target)||target.Scheme!="https")
                                throw new IOException("Разрешены только защищённые ссылки HTTPS.");
                            url=target.AbsoluteUri;continue;
                        }
                        using(var source=response.GetResponseStream())
                        using(var output=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                            Copy(source,output,size);
                        break;
                    }
                }
            }
            stop.Token.ThrowIfCancellationRequested();
            if(!Matches(temp,size,digest))throw new InvalidDataException("Контрольная сумма SHA-256 не совпадает. Запуск отменён.");
            stop.Token.ThrowIfCancellationRequested();
            Replace(temp,path);
        }
        finally{if(File.Exists(temp))File.Delete(temp);}
    }
    void Copy(Stream source,Stream target,long limit)
    {
        byte[] buffer=new byte[65536];
        int n;
        while((n=source.Read(buffer,0,buffer.Length))>0)
        {
            stop.Token.ThrowIfCancellationRequested();
            if(target.Length>limit-n)throw new IOException("Файл больше ожидаемого.");
            target.Write(buffer,0,n);
        }
        if(target.Length!=limit)throw new InvalidDataException("Загрузка прервалась. Попробуйте ещё раз.");
    }
    // Normalize backslash entries too (Task Timer's original Windows ZIP).
    internal static string Members(string key)
    {
        string normalized=key.Replace('\\','/').TrimEnd('/');
        foreach(string part in normalized.Split('/'))
        {
            string stem=part.Split('.')[0].ToUpperInvariant();
            if(part.Length==0 || part.Length>190 || part.EndsWith(".") || part.EndsWith(" ") ||
                part.IndexOfAny(new[]{':','*','?','"','<','>','|','\0'})>=0 ||
                stem=="CON" || stem=="NUL" || stem=="AUX" || stem=="PRN" ||
                (stem.Length==4 && (stem.StartsWith("COM")||stem.StartsWith("LPT")) && Char.IsDigit(stem[3])))
                throw new InvalidDataException("Недопустимый путь внутри архива.");
        }
        return normalized;
    }
    internal void Extract(string archive,string digest,string root,long maximum,Predicate<string> include=null)
    {
        stop.Token.ThrowIfCancellationRequested();
        DirectoryFor(root);
        using(var file=File.OpenRead(archive))
        {
            if(CheckedHash(file)!=digest)throw new InvalidDataException("Архив изменился. Установка отменена.");
            file.Position=0;
            using(var zip=new ZipArchive(file,ZipArchiveMode.Read))
            {
                var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if(zip.Entries.Count>8192)throw new InvalidDataException("Слишком много файлов.");
                foreach(var entry in zip.Entries)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    string key=Members(entry.FullName);
                    if(!names.Add(key) || entry.Length>maximum)throw new InvalidDataException("Повреждённый архив.");
                    maximum-=entry.Length;
                    if(include!=null && !include(key))continue;
                    string dest=root;
                    bool dir=entry.FullName.EndsWith("/")||entry.FullName.EndsWith("\\");
                    string[] parts=key.Split('/');
                    for(int i=0;i<parts.Length;i++)
                    {
                        dest=Path.Combine(dest,parts[i]);
                        if(dir||i<parts.Length-1)DirectoryFor(dest);
                    }
                    if(dir)continue;
                    if(File.Exists(dest) && new FileInfo(dest).Length==entry.Length)
                    {
                        CheckLink(dest);
                        using(var current=File.OpenRead(dest))
                        using(var original=entry.Open())if(CheckedHash(original)==CheckedHash(current))continue;
                    }
                    string temp=dest+"."+Guid.NewGuid().ToString("N")+".new";
                    try
                    {
                        using(var source=entry.Open())
                        using(var output=File.Open(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                            Copy(source,output,entry.Length);
                        stop.Token.ThrowIfCancellationRequested();
                        Replace(temp,dest);
                    }
                    finally{if(File.Exists(temp))File.Delete(temp);}
                }
            }
        }
    }
    // Only installed, byte-identical members of a trusted archive are ours.
    // The path, extraction root and digest come from a build resource, never the UI.
    // Keep parent directories pinned and delete by handle, never by a name
    // resolved again after checking its contents. All callers target Windows.
    sealed class CleanTree : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        struct NativeInfo
        {
            public uint Attributes,CreatedLow,CreatedHigh,AccessLow,AccessHigh,WrittenLow,WrittenHigh;
            public uint Volume,LengthHigh,LengthLow,Links,IndexHigh,IndexLow;
        }
        [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
        static extern SafeFileHandle CreateFileW(string path,uint access,uint sharing,IntPtr security,uint mode,uint flags,IntPtr template);
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle file,out NativeInfo info);
        [DllImport("kernel32.dll",SetLastError=true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle file,int kind,ref byte info,uint size);
        const uint Attributes=128,Read=0x80000000,Delete=0x10000,OpenReparse=0x200000,Backup=0x02000000;
        const int Disposition=4;
        readonly string root;
        readonly Dictionary<string,SafeFileHandle> directories=new Dictionary<string,SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
        static IOException Failure(string name,int error)
        {
            return new IOException("Закройте приложение и повторите удаление. "+Path.GetFileName(name)+" · "+new System.ComponentModel.Win32Exception(error).Message);
        }
        static bool Pair(string other,NativeInfo info)
        {
            // AsciiLive can create AsciiLive.scr as a hard link to its EXE.
            // Permit exactly those two names on the same volume and file ID.
            if(other==null || info.Links!=2)return false;
            using(var h=CreateFileW(other,Attributes,7,IntPtr.Zero,3,OpenReparse,IntPtr.Zero))
            {
                NativeInfo copy;
                return !h.IsInvalid && GetFileInformationByHandle(h,out copy) && (copy.Attributes&0x410)==0
                    && copy.Links==2 && copy.Volume==info.Volume && copy.IndexLow==info.IndexLow && copy.IndexHigh==info.IndexHigh;
            }
        }
        static SafeFileHandle Open(string path,bool directory,bool erase,string other=null)
        {
            uint access=(directory?Attributes:Read)|(erase?Delete:0u);
            var handle=CreateFileW(path,access,directory?3u:1u,IntPtr.Zero,3,OpenReparse|(directory?Backup:0u),IntPtr.Zero);
            if(handle.IsInvalid)
            {
                int code=Marshal.GetLastWin32Error();
                handle.Dispose();
                if(code==2||code==3)return null;
                throw Failure(path,code);
            }
            try
            {
                NativeInfo info;
                if(!GetFileInformationByHandle(handle,out info))throw Failure(path,Marshal.GetLastWin32Error());
                if((info.Attributes&0x400)!=0 || ((info.Attributes&16)!=0)!=directory ||
                    (!directory && info.Links!=1 && !Pair(other,info)))
                    throw new IOException("Проверьте ссылку или тип файла · "+Path.GetFileName(path));
                return handle;
            }
            catch {handle.Dispose();throw;}
        }
        internal static void Erase(SafeFileHandle handle,string name)
        {
            byte yes=1;
            if(!SetFileInformationByHandle(handle,Disposition,ref yes,1))throw Failure(name,Marshal.GetLastWin32Error());
        }
        internal CleanTree(string home)
        {
            root=Path.GetFullPath(home);
            var lockRoot=Open(root,true,false);
            if(lockRoot==null)throw new DirectoryNotFoundException("Папка компонентов отсутствует.");
            directories.Add(root,lockRoot);
        }
        internal string Folder(string relative)
        {
            string path=root;
            if(String.IsNullOrEmpty(relative))return path;
            foreach(string part in Members(relative).Split('/'))
            {
                path=Path.Combine(path,part);
                if(directories.ContainsKey(path))continue;
                var dir=Open(path,true,false);
                if(dir==null)return null;
                directories.Add(path,dir);
            }
            return path;
        }
        sealed class PinnedFile : FileStream
        {
            readonly SafeFileHandle owned;
            internal PinnedFile(SafeFileHandle handle):base(handle,FileAccess.Read){owned=handle;}
            protected override void Dispose(bool disposing)
            {
                try{base.Dispose(disposing);}
                finally{if(disposing && owned!=null)owned.Dispose();}
            }
        }
        internal FileStream Stream(string relative,string pair=null)
        {
            string target=Members(relative);
            string folder=Folder(Path.GetDirectoryName(target));
            if(folder==null)return null;
            var handle=Open(Path.Combine(folder,Path.GetFileName(target)),false,true,
                pair==null?null:Path.Combine(folder,pair));
            if(handle==null)return null;
            try{return new PinnedFile(handle);}
            catch{handle.Dispose();throw;}
        }
        internal void EmptyDirectories()
        {
            var ordered=new List<string>(directories.Keys);
            ordered.Sort((a,b)=>b.Length.CompareTo(a.Length));
            foreach(string path in ordered)
            {
                if(path==root)continue;
                using(var entries=Directory.EnumerateFileSystemEntries(path).GetEnumerator())
                    if(entries.MoveNext())continue;
                directories[path].Dispose();
                directories.Remove(path);
                // The parent is still pinned. FileDispositionInfo also
                // requires the directory to remain empty.
                using(var dir=Open(path,true,true))if(dir!=null)Erase(dir,path);
            }
        }
        public void Dispose()
        {
            foreach(var dir in directories.Values)dir.Dispose();
        }
    }

    sealed class Candidate
    {
        internal string Name,Hash,Pair;
        internal long Length;
    }
    void Inspect(CleanTree tree,List<Candidate> files,string name,long length,string digest,string pair=null)
    {
        if(files.Count>=16384)throw new InvalidDataException("Слишком много файлов.");
        using(var file=tree.Stream(name,pair))
        {
            if(file==null || file.Length>length || (digest!=null && file.Length!=length))return;
            string sha=CheckedHash(file);
            if(digest!=null && sha!=digest)return;
            files.Add(new Candidate{Name=name,Length=file.Length,Hash=sha,Pair=pair});
        }
    }

    void Staging(CleanTree tree,List<Candidate> files,string name,long size)
    {
        // Only Portable.Extract / Sphynx.Write staging files for this entry.
        string relative=Path.GetDirectoryName(name),dir=tree.Folder(relative);
        if(dir==null)return;
        string prefix=Path.GetFileName(name)+".";
        foreach(string path in Directory.EnumerateFiles(dir,prefix+"*.new"))
        {
            stop.Token.ThrowIfCancellationRequested();
            string leaf=Path.GetFileName(path);
            if(leaf.Length!=prefix.Length+36 || !leaf.StartsWith(prefix,StringComparison.Ordinal) ||
                !leaf.EndsWith(".new",StringComparison.Ordinal))continue;
            Guid key;
            if(!Guid.TryParseExact(leaf.Substring(prefix.Length,32),"N",out key) ||
                leaf[prefix.Length+12]!='4' || "89ab".IndexOf(leaf[prefix.Length+16])<0)continue;
            Inspect(tree,files,Path.Combine(relative,leaf),size,null);
        }
    }

    internal void RemoveArchive(string home,string archiveName,string folder,string digest,bool cat,Predicate<string> include=null)
    {
        stop.Token.ThrowIfCancellationRequested();
        using(var tree=new CleanTree(home))
        {
            string dest=Members(folder);
            using(var file=tree.Stream(archiveName))
            {
                if(file==null)return;
                if(CheckedHash(file)!=digest)throw new InvalidDataException("Содержимое архива изменилось. Файлы сохранены.");
                file.Position=0;
                var matched=new List<Candidate>();
                var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                bool hasCat=false;
                using(var zip=new ZipArchive(file,ZipArchiveMode.Read,true))
                {
                    if(zip.Entries.Count>8192)throw new InvalidDataException("Слишком много файлов.");
                    foreach(var entry in zip.Entries)
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        string key=Members(entry.FullName);
                        if(include!=null && !include(key))continue;
                        if(entry.FullName.EndsWith("/")||entry.FullName.EndsWith("\\"))
                        {
                            if(!cat)tree.Folder(dest+"/"+key);
                            continue;
                        }
                        if(cat)
                        {
                            if(!Path.GetFileName(key).Equals("KuroCat.exe",StringComparison.OrdinalIgnoreCase))continue;
                            key="KuroCat.exe";
                            hasCat=true;
                        }
                        string name=dest+"/"+key;
                        if(!paths.Add(name))throw new InvalidDataException("Повтор пути в архиве.");
                        Staging(tree,matched,name,entry.Length);
                        string sha;
                        using(var source=entry.Open())sha=CheckedHash(source);
                        bool ascii=dest=="AsciiLive/1.7.1" && key=="AsciiLive.exe";
                        Inspect(tree,matched,name,entry.Length,sha,ascii?"AsciiLive.scr":null);
                        if(ascii)Inspect(tree,matched,dest+"/AsciiLive.scr",entry.Length,sha,"AsciiLive.exe");
                    }
                }
                if(cat&&!hasCat)throw new InvalidDataException("В архиве отсутствует KuroCat.");
                // Check all files before removing the first one. Recheck each
                // hash on the exact handle used for deletion. Leave the ZIP
                // until the end so an interrupted clean can resume offline.
                foreach(var item in matched)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    using(var current=tree.Stream(item.Name,item.Pair))
                    {
                        if(current==null || current.Length!=item.Length || CheckedHash(current)!=item.Hash)continue;
                        CleanTree.Erase(current.SafeFileHandle,item.Name);
                    }
                }
                tree.EmptyDirectories();
                stop.Token.ThrowIfCancellationRequested();
                if(include==null)CleanTree.Erase(file.SafeFileHandle,archiveName);
            }
            tree.EmptyDirectories();
        }
    }
#if CLEAN_ARCHIVE
    internal void RemoveContent(string home,string id)
    {
        using(var stream=typeof(Portable).Assembly.GetManifestResourceStream("sTools.Components.tsv"))
        using(var rows=new StreamReader(stream))
        {
            bool known=false;
            for(string line;(line=rows.ReadLine())!=null;)
            {
                string[] fields=line.Split('\t');
                if(fields.Length!=7)throw new InvalidDataException("Ошибка списка компонентов.");
                if(fields[0]!=id||fields[6]=="-")continue;
                known=true;
                RemoveArchive(home,fields[3],fields[6],fields[5],id=="cat");
            }
            if(!known)throw new InvalidOperationException("Неизвестный модуль.");
        }
    }
#endif
    internal static Process Start(ProcessStartInfo info,string digest)
    {
        using(var file=File.Open(info.FileName,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if(Hash(file)!=digest)throw new InvalidDataException("Исполняемый файл изменился. Запуск отменён.");
            return Process.Start(info);
        }
    }
}
