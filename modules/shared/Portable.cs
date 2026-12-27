// Download only the immutable, pinned release selected by the module. Never
// execute an installer, trust an arbitrary URL or relax certificate checks.
using System;
using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Collections.Generic;

internal sealed class Portable : IDisposable
{
    readonly CancellationTokenSource stop = new CancellationTokenSource();
    internal bool Cancelled {get{return stop.IsCancellationRequested;}}
    public void Dispose(){stop.Cancel();}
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
    bool Matches(string path,long size,string hash)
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
    internal void Fetch(string url,long size,string digest,string path)
    {
        stop.Token.ThrowIfCancellationRequested();
        if(!(url.StartsWith("https://github.com/",StringComparison.Ordinal) ||
             url.StartsWith("https://raw.githubusercontent.com/vnenapravo7-source/Orbit/",StringComparison.Ordinal)) ||
            url.IndexOfAny(new[]{' ','"', '\n','\r'})>=0 || size<=0 || size>256*1024*1024)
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
                    if(child.ExitCode!=0)
                        throw new IOException("Не удалось загрузить релиз с GitHub (curl "+child.ExitCode+"). Проверьте сеть и системные сертификаты.");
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
    internal void Extract(string archive,string digest,string root,long maximum)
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
    internal static Process Start(ProcessStartInfo info,string digest)
    {
        using(var file=File.Open(info.FileName,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if(Hash(file)!=digest)throw new InvalidDataException("Исполняемый файл изменился. Запуск отменён.");
            return Process.Start(info);
        }
    }
}
