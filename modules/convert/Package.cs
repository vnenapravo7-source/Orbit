using System;
using System.IO;
using System.IO.Compression;
using System.Threading;

// One pinned download, install location and integrity policy for the
// converter and the optional camera file processor.
sealed partial class Conversion : IDisposable
{
    const string Release="https://github.com/GyanD/codexffmpeg/releases/download/9.1/ffmpeg-9.1-essentials_build.zip";
    const string ZipDigest="b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd";
    const string Digest="ed8f66cb877087a96f5bbb40a2944f0e764f2ad8870d5cb647360d912e62bc07";
    const string LicenseDigest="8ceb4b9ee5adedde47b31e975c1d90c73ad27b6b165a1dcd80c7c545eb65b903";
    const long ArchiveBytes=119467219, ProgramBytes=110590976, LicenseBytes=35147;
    readonly Portable package=new Portable();
    readonly CancellationTokenSource cancellation=new CancellationTokenSource();
    readonly string home,encoder;
    internal Action<string> Progress;
    internal bool Installed
    {
        get
        {
            var program=new FileInfo(encoder);
            var license=new FileInfo(Path.Combine(home,"LICENSE"));
            return program.Exists && program.Length==ProgramBytes &&
                license.Exists && license.Length==LicenseBytes &&
                ((program.Attributes|license.Attributes)&FileAttributes.ReparsePoint)==0;
        }
    }
    internal Conversion(string root)
    {
        home=Path.Combine(root,"convert","ffmpeg-9.1");
        encoder=Path.Combine(home,"ffmpeg.exe");
    }
    internal void Cancel() { cancellation.Cancel(); package.Dispose(); }
    public void Dispose() { Cancel(); cancellation.Dispose(); }
    internal void Check() { cancellation.Token.ThrowIfCancellationRequested(); }
    // Called on a worker before asking for consent. A same-length damaged
    // executable must also be repairable. This never permits execution:
    // the launch site still hashes the opened binary with an exclusive write lock.
    internal bool CheckInstallation()
    {
        Check();
        if(!Installed)return false;
        try
        {
            using(var file=File.OpenRead(Path.Combine(home,"LICENSE")))
                if(file.Length!=LicenseBytes || Portable.Hash(file)!=LicenseDigest)return false;
            using(var file=VerifiedEncoder())Check();
            return true;
        }
        catch(InvalidDataException){return false;}
        catch(FileNotFoundException){return false;}
        catch(DirectoryNotFoundException){return false;}
    }
    internal void Status(string text) { Check(); if(Progress!=null) Progress(text); }
    internal void Install()
    {
        Status("Загрузка кодеков · 114 МиБ");
        string archive=Path.Combine(home,Guid.NewGuid().ToString("N")+".zip");
        try
        {
            package.Fetch(Release,ArchiveBytes,ZipDigest,archive);
            Status("Проверка кодеков");
            InstallArchive(archive);
        }
        finally { if(File.Exists(archive)) File.Delete(archive); }
    }
    internal void InstallArchive(string archive)
    {
        Portable.DirectoryFor(home);
        using(var file=File.OpenRead(archive))
        {
            if(file.Length!=ArchiveBytes || Portable.Hash(file)!=ZipDigest)
                throw new InvalidDataException("Проверка SHA-256 архива FFmpeg не пройдена.");
            file.Position=0;
            using(var zip=new ZipArchive(file,ZipArchiveMode.Read))
            {
                Extract(zip,"LICENSE","LICENSE",LicenseBytes,LicenseDigest);
                Extract(zip,"bin/ffmpeg.exe","ffmpeg.exe",ProgramBytes,Digest);
            }
        }
    }
    void Extract(ZipArchive zip,string member,string name,long size,string digest)
    {
        ZipArchiveEntry entry=zip.GetEntry("ffmpeg-9.1-essentials_build/"+member);
        if(entry==null || entry.Length!=size) throw new InvalidDataException("Некорректный архив FFmpeg.");
        string dest=Path.Combine(home,name),temp=dest+"."+Guid.NewGuid().ToString("N")+".part";
        try
        {
            using(var source=entry.Open())
            using(var file=File.Open(temp,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
            {
                byte[] bytes=new byte[65536];
                int n;
                while((n=source.Read(bytes,0,bytes.Length))>0)
                {
                    Check();
                    if(file.Length>size-n) throw new InvalidDataException("Недопустимый размер файла FFmpeg.");
                    file.Write(bytes,0,n);
                }
                file.Position=0;
                if(file.Length!=size || Portable.Hash(file)!=digest)
                    throw new InvalidDataException("Проверка SHA-256 файла FFmpeg не пройдена.");
            }
            if(File.Exists(dest))
            {
                if((File.GetAttributes(dest)&FileAttributes.ReparsePoint)!=0)
                    throw new IOException("Ссылка в папке FFmpeg.");
                File.Replace(temp,dest,null);
            }
            else File.Move(temp,dest);
        }
        finally { if(File.Exists(temp)) File.Delete(temp); }
    }
    static string Quoted(string path)
    {
        if(path.IndexOfAny(new[]{'"','\r','\n'})>=0) throw new InvalidDataException("Некорректный путь.");
        return "\""+path+"\"";
    }
    internal FileStream VerifiedEncoder()
    {
        if(!Installed)throw new FileNotFoundException("Установите кодеки FFmpeg.");
        var file=File.Open(encoder,FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            if(file.Length!=ProgramBytes || Portable.Hash(file)!=Digest)
                throw new InvalidDataException("Проверка FFmpeg не пройдена. Переустановите кодеки в конвертере.");
            return file;
        }
        catch{file.Dispose();throw;}
    }
}
