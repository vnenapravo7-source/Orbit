using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

enum ContentKind { Image, Video, Audio, Document, Pdf }

sealed class ConvertSource
{
    internal readonly FileInfo File;
    internal readonly ContentKind Kind;
    internal readonly string Format;
    internal readonly bool Audio;
    ConvertSource(FileInfo file,ContentKind kind,string format,bool audio=false)
    {
        File=file;
        Kind=kind;
        Format=format;
        Audio=audio;
        long maximum=kind==ContentKind.Video || kind==ContentKind.Audio ? 8L*1024*1024*1024 :
            kind==ContentKind.Image ? 48L*1024*1024 : kind==ContentKind.Pdf ? 128L*1024*1024 :
            format=="DOCX" || format=="ODT" ? 32L*1024*1024 : 4L*1024*1024;
        if(file.Length>maximum) throw new IOException("Файл больше "+(maximum/1048576)+" МиБ.");
    }

    static readonly string[] photos={"PNG","JPG","HEIC","WEBP","AVIF","PDF","ICO","TIFF","GIF","BMP","TGA","PPM","PGM"};
    static readonly string[] movies={"MP4","WEBM","MKV","MOV","AVI","WMV","GIF"};
    static readonly string[] sound={"MP3","M4A","WAV","FLAC","OGG"};
    static readonly string[] documents={"TXT","DOCX","ODT","RTF","HTML","PDF","MD"};
    static readonly string[] pages={"PNG","JPG","TIFF"};

    IEnumerable<string> Outputs()
    {
        switch(Kind)
        {
            case ContentKind.Image: return photos;
            case ContentKind.Video: return Audio ? movies.Concat(sound) : movies;
            case ContentKind.Audio: return sound;
            case ContentKind.Pdf: return pages;
            default:
                if(Format=="CSV") return documents.Concat(new[]{"TSV"});
                if(Format=="TSV") return documents.Concat(new[]{"CSV"});
                return documents;
        }
    }

    internal static string[] CommonTargets(ConvertSource[] sources)
    {
        if(sources==null || sources.Length==0) throw new ArgumentException("Выберите файл.");
        if(sources.Any(s=>s.Kind!=sources[0].Kind))
            throw new InvalidDataException("Выбирайте файлы одного типа за раз.");
        var allowed=sources[0].Outputs().ToList();
        foreach(var item in sources)
            allowed.RemoveAll(t=>t==item.Format || !item.Outputs().Contains(t));
        if(allowed.Count==0) throw new InvalidDataException("Нет общего формата для этой группы файлов.");
        return allowed.ToArray();
    }
    internal bool NeedsCodec(string target)
    {
        if(Kind==ContentKind.Video) return target!="MP4" && target!="WMV";
        if(Kind==ContentKind.Audio) return true;
        return Kind==ContentKind.Image && (Format=="HEIC" || Format=="AVIF" ||
            target=="HEIC" || target=="AVIF" || target=="WEBP");
    }
    internal static ConvertSource[] Inspect(string[] paths)
    {
        if(paths==null || paths.Length==0 || paths.Length>100)
            throw new ArgumentException("Выберите от 1 до 100 локальных файлов.");
        return paths.Select(Read).ToArray();
    }
    static string Tag(byte[] data,int at,int length)
    {
        return at<0 || at>data.Length-length ? "" : Encoding.ASCII.GetString(data,at,length);
    }
    static bool Starts(byte[] data,params byte[] value)
    {
        if(data.Length<value.Length) return false;
        for(int i=0;i<value.Length;i++) if(data[i]!=value[i]) return false;
        return true;
    }
    // Read bounded ISO BMFF headers only. A video can be many GiB and its
    // moov box may follow the entire media payload.
    static bool HasAudio(Stream stream)
    {
        using(var reader=new BinaryReader(stream,Encoding.ASCII,true))
        {
            stream.Position=0;
            for(int i=0;i<128 && stream.Position<=stream.Length-8;i++)
            {
                long start=stream.Position;
                var box=reader.ReadBytes(8);
                long length=0;
                for(int j=0;j<4;j++) length=(length<<8)|box[j];
                if(length==1)
                {
                    if(stream.Position>stream.Length-8) return false;
                    length=0;
                    foreach(byte b in reader.ReadBytes(8)) length=(length<<8)|b;
                }
                if(length<stream.Position-start || length>stream.Length-start) break;
                if(Tag(box,4,4)=="moov")
                {
                    int size=(int)Math.Min(start+length-stream.Position,2*1024*1024);
                    string body=Encoding.ASCII.GetString(reader.ReadBytes(size));
                    int p=0;
                    while((p=body.IndexOf("hdlr",p,StringComparison.Ordinal))>=0)
                    {
                        if(p+16<=body.Length && body.Substring(p+12,4)=="soun") return true;
                        p+=4;
                    }
                    break;
                }
                stream.Position=start+length;
            }
        }
        return false;
    }
    static ConvertSource Read(string path)
    {
        if(String.IsNullOrWhiteSpace(path)) throw new InvalidDataException("Пустой путь к файлу.");
        var file=new FileInfo(path);
        string full=file.FullName;
        if(full.StartsWith(@"\\") || (Environment.OSVersion.Platform==PlatformID.Win32NT &&
            (full.IndexOf(':',2)>=0 || new DriveInfo(file.Directory.Root.FullName).DriveType==DriveType.Network)) ||
            !file.Exists || (file.Attributes&(FileAttributes.Directory|FileAttributes.Offline|FileAttributes.ReparsePoint))!=0)
            throw new IOException("Выберите доступный локальный файл.");
        string ext=file.Extension.TrimStart('.').ToUpperInvariant();
        using(var input=file.OpenRead())
        using(var reader=new BinaryReader(input,Encoding.UTF8,true))
        {
            byte[] data=reader.ReadBytes(65536);
            string start=Tag(data,0,4),kind=Tag(data,8,4);
            if(Starts(data,0x89,80,78,71,13,10,26,10)) return new ConvertSource(file,ContentKind.Image,"PNG");
            if(Starts(data,255,216,255)) return new ConvertSource(file,ContentKind.Image,"JPG");
            if(Starts(data,0,0,1,0) && data.Length>=22) return new ConvertSource(file,ContentKind.Image,"ICO");
            if(Tag(data,0,3)=="GIF") return new ConvertSource(file,ContentKind.Image,"GIF");
            if(Tag(data,0,2)=="BM") return new ConvertSource(file,ContentKind.Image,"BMP");
            if(Starts(data,73,73,42,0) || Starts(data,77,77,0,42)) return new ConvertSource(file,ContentKind.Image,"TIFF");
            if(Tag(data,0,2)=="P6" && ext=="PPM" || Tag(data,0,2)=="P5" && ext=="PGM")
                return new ConvertSource(file,ContentKind.Image,ext);
            if(ext=="TGA" && data.Length>=18 && data[1]==0 && data[2]==2)
                return new ConvertSource(file,ContentKind.Image,"TGA");
            if(start=="RIFF")
            {
                if(kind=="WEBP") return new ConvertSource(file,ContentKind.Image,"WEBP");
                if(kind=="WAVE") return new ConvertSource(file,ContentKind.Audio,"WAV");
                if(kind=="AVI ") return new ConvertSource(file,ContentKind.Video,"AVI",
                    Encoding.ASCII.GetString(data).Contains("auds"));
            }
            if(Tag(data,4,4)=="ftyp" && data.Length>=16)
            {
                var brands=new List<string>();
                int length=(data[0]<<24)|(data[1]<<16)|(data[2]<<8)|data[3];
                if(length<16 || length>input.Length || length%4!=0) throw new InvalidDataException("Повреждён заголовок ftyp.");
                for(int at=8;at<Math.Min(length,256);at+=4) if(at!=12) brands.Add(Tag(data,at,4));
                if(brands.Any(x=>x=="avif" || x=="avis")) return new ConvertSource(file,ContentKind.Image,"AVIF");
                if(brands.Any(x=>x=="heic" || x=="heix" || x=="hevc" || x=="hevx" || x=="mif1"))
                    return new ConvertSource(file,ContentKind.Image,"HEIC");
                if(kind=="M4A " || kind=="M4B " || ext=="M4A") return new ConvertSource(file,ContentKind.Audio,"M4A");
                return new ConvertSource(file,ContentKind.Video,kind=="qt  "?"MOV":kind.StartsWith("M4V")?"M4V":"MP4",HasAudio(input));
            }
            if(Starts(data,0x1a,0x45,0xdf,0xa3))
            {
                string header=Encoding.GetEncoding(28591).GetString(data);
                return new ConvertSource(file,ContentKind.Video,header.Contains("webm")?"WEBM":"MKV",
                    header.Contains("\u0083\u0081\u0002"));
            }
            if(Starts(data,0x30,0x26,0xb2,0x75,0x8e,0x66,0xcf,0x11))
                return new ConvertSource(file,ContentKind.Video,"WMV",Encoding.GetEncoding(28591).GetString(data)
                    .Contains("\u0040\u009e\u0069\u00f8\u004d\u005b\u00cf\u0011"));
            if(start=="fLaC") return new ConvertSource(file,ContentKind.Audio,"FLAC");
            if(start=="OggS") return new ConvertSource(file,ContentKind.Audio,"OGG");
            if(Tag(data,0,3)=="ID3" || (data.Length>=3 && data[0]==255 && (data[1]&0xe6)==0xe2))
                return new ConvertSource(file,ContentKind.Audio,"MP3");
            if(Tag(data,0,5)=="%PDF-") return new ConvertSource(file,ContentKind.Pdf,"PDF");
            if(Starts(data,80,75,3,4))
            {
                input.Position=0;
                if(file.Length>32*1024*1024) throw new InvalidDataException("Документ больше 32 МиБ.");
                using(var zip=new ZipArchive(input,ZipArchiveMode.Read,true))
                {
                    if(zip.Entries.Count>4096) throw new InvalidDataException("Слишком много вложений.");
                    if(zip.GetEntry("word/document.xml")!=null && zip.GetEntry("[Content_Types].xml")!=null)
                        return new ConvertSource(file,ContentKind.Document,"DOCX");
                    var mime=zip.GetEntry("mimetype");
                    if(mime!=null && mime.Length<128 && zip.GetEntry("content.xml")!=null)
                        using(var sr=new BinaryReader(mime.Open()))
                            if(Encoding.ASCII.GetString(sr.ReadBytes(128))=="application/vnd.oasis.opendocument.text")
                                return new ConvertSource(file,ContentKind.Document,"ODT");
                }
            }
            if(Tag(data,0,5)=="{\\rtf") return new ConvertSource(file,ContentKind.Document,"RTF");
            if(new[]{"TXT","LOG","MD","MARKDOWN","CSV","TSV","HTML","HTM","XML","JSON"}.Contains(ext) &&
                (Array.IndexOf(data,(byte)0)<0 || Starts(data,255,254) || Starts(data,254,255)))
            {
                if(ext=="MARKDOWN") ext="MD";
                if(ext=="HTM") ext="HTML";
                return new ConvertSource(file,ContentKind.Document,ext);
            }
            throw new InvalidDataException("Формат файла не поддерживается. "+file.Name);
        }
    }
}
