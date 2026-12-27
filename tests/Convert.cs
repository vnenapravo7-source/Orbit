using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;

class ConvertTests
{
    static int checks;
    static void Check(bool test,string label)
    {
        if(!test) throw new Exception("Converter regression in "+label);
        checks++;
    }
    static void Reject<T>(Action action,string label) where T:Exception
    {
        try { action(); }
        catch(T) { checks++; return; }
        throw new Exception("Converter accepted "+label);
    }
    static ConvertSource[] Read(params string[] files) { return ConvertSource.Inspect(files); }
    static string[] Choices(params string[] files) { return ConvertSource.CommonTargets(Read(files)); }
    static string Run(Conversion job,string source,string target)
    {
        var items=Read(source);
        job.Run(items,target,false);
        return Conversion.Destination(items[0],target);
    }
    static byte[] Atom(string type,params byte[][] parts)
    {
        var content=parts.SelectMany(x=>x).ToArray();
        return BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(content.Length+8))
            .Concat(Encoding.ASCII.GetBytes(type)).Concat(content).ToArray();
    }
    static byte[] Track(string kind)
    {
        return Atom("trak",Atom("mdia",Atom("hdlr",new byte[8],Encoding.ASCII.GetBytes(kind))));
    }
    static byte[] Page(byte[] packet)
    {
        byte[] header=new byte[28];
        Encoding.ASCII.GetBytes("OggS").CopyTo(header,0);
        header[5]=2;header[26]=1;header[27]=(byte)packet.Length;
        return header.Concat(packet).ToArray();
    }
    static void Streams(string dir)
    {
        string path=Path.Combine(dir,"подмена.m4a");
        var file=Atom("ftyp",Encoding.ASCII.GetBytes("isom"),new byte[4]);
        var payload=Atom("mdat",Encoding.ASCII.GetBytes("hdlr....soun"),new byte[70000]);
        File.WriteAllBytes(path,file.Concat(payload).Concat(Atom("moov",Track("vide"))).ToArray());
        Check(Read(path)[0].Format=="MP4" && !Choices(path).Contains("MP3") && Choices(path).Contains("TS"),
              "movie track beyond 64 KiB, wrong extension and bogus audio tag");
        File.WriteAllBytes(path,file.Concat(payload).Concat(Atom("moov",Track("soun"))).ToArray());
        Check(Read(path)[0].Kind==ContentKind.Audio && !Choices(path).Contains("WEBM") &&
            Choices(path).Contains("OPUS") && Choices(path).Contains("AAC"),"audio-only ISO file");
        File.WriteAllBytes(path,file.Concat(payload).Concat(Atom("moov",Track("vide"),Track("soun"))).ToArray());
        Check(Choices(path).Contains("WEBM") && Choices(path).Contains("MP3"),"sound extraction from true track");
        var theora=Page(new byte[]{128}.Concat(Encoding.ASCII.GetBytes("theora")).ToArray());
        var opus=Page(Encoding.ASCII.GetBytes("OpusHead"));
        File.WriteAllBytes(path,opus.Concat(theora).ToArray());
        Check(Read(path)[0].Format=="OGV" && Choices(path).Contains("MP3"),"audio-first Theora with Opus");
        File.WriteAllBytes(path,theora.Concat(Encoding.ASCII.GetBytes("vorbis")).ToArray());
        Check(!Choices(path).Contains("WAV"),"Ogg comment is not audio");
        File.WriteAllBytes(path,opus);
        Check(Read(path)[0].Format=="OPUS" && !Choices(path).Contains("OPUS"),"Opus elementary choice");
        File.WriteAllBytes(path,new byte[]{73,68,51,4,0,0,0,4,0,0}.Concat(new byte[65536])
            .Concat(new byte[]{255,241,80,128,0,255,252}).ToArray());
        Check(Read(path)[0].Format=="AAC" && Choices(path).Contains("MP3"),"ADTS after large ID3v2 tag");
        var packets=new byte[188*3];
        for(int p=0;p<packets.Length;p+=188)
        {
            packets[p]=71;packets[p+1]=64;packets[p+3]=16;packets[p+6]=1;
            packets[p+7]=(byte)(p==0?224:192);
        }
        File.WriteAllBytes(path,packets);
        Check(Read(path)[0].Format=="TS" && Choices(path).Contains("MP3") && !Choices(path).Contains("TS"),
              "transport stream audio detection");
    }
    static void Member(ZipArchive zip,string name,string xml)
    {
        using(var writer=new StreamWriter(zip.CreateEntry(name).Open()))writer.Write(xml);
    }
    static void Office(string dir,Conversion job)
    {
        string text="Ключ;Колонка;Пусто\n00015;\"пара\nстрок\";\n=2+2;\"кавычки \"\"и\"\" & <\";значение";
        string csv=Path.Combine(dir,"таблица.csv");
        File.WriteAllText(csv,text);
        var sheet=Run(job,csv,"XLSX");
        Check(Read(sheet)[0].Format=="XLSX" && Choices(sheet).Contains("CSV") &&
            !Choices(sheet).Contains("XLSX"),"workbook choices");
        string value=File.ReadAllText(Run(job,sheet,"TSV"));
        Check(value==text.Replace(';','\t'),"multiline table and literal Excel cells");
        using(var file=File.OpenRead(sheet))
        using(var archive=new ZipArchive(file,ZipArchiveMode.Read))
        using(var reader=new StreamReader(archive.GetEntry("xl/worksheets/sheet1.xml").Open()))
        {
            string data=reader.ReadToEnd();
            Check(data.Contains("inlineStr") && data.Contains("=2+2") && !data.Contains("<f>"),"formula stays literal");
        }
        const string office="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string package="http://schemas.openxmlformats.org/package/2006/relationships";
        const string p="http://schemas.openxmlformats.org/presentationml/2006/main";
        const string drawing="http://schemas.openxmlformats.org/drawingml/2006/main";
        foreach(bool external in new[]{false,true})
        {
            string deck=Path.Combine(dir,external?"внешний.pptx":"слайды.zip");
            using(var file=File.Create(deck))
            using(var archive=new ZipArchive(file,ZipArchiveMode.Create))
            {
                Member(archive,"[Content_Types].xml","<Types/>");
                Member(archive,"ppt/presentation.xml","<presentation xmlns='"+p+"' xmlns:r='"+office+"'>"+
                    "<sldIdLst><sldId r:id='r3'/><sldId r:id='r1'/><sldId r:id='r2'/></sldIdLst></presentation>");
                var links=new StringBuilder("<Relationships xmlns='"+package+"'>");
                for(int i=1;i<=3;i++)
                {
                    string name="slides/slide"+i+".xml";
                    links.Append("<Relationship Id='r"+i+"' Type='"+office+"/slide' Target='"+name+"'"+
                        (external && i==3?" TargetMode='External'":"")+"/>");
                    Member(archive,"ppt/"+name,"<sld xmlns='"+p+"' show='"+(i==1?0:1)+"'><p xmlns='"+drawing+
                        "'><r><t>Слайд "+i+"</t></r></p></sld>");
                }
                Member(archive,"ppt/_rels/presentation.xml.rels",links.Append("</Relationships>").ToString());
            }
            if(external)Reject<InvalidDataException>(()=>Run(job,deck,"TXT"),"external slide target");
            else Check(Read(deck)[0].Format=="PPTX" && !Choices(deck).Contains("CSV") &&
                File.ReadAllText(Run(job,deck,"TXT"))=="Слайд 3\n\nСлайд 2","presentation order and hidden slides");
        }
    }
    static void Pictures(string dir,Conversion job,string archive)
    {
        Conversion.CheckImageSize(new Size(8064,6048),true);
        Conversion.CheckImageSize(new Size(8192,6144),true);
        Reject<IOException>(()=>Conversion.CheckImageSize(new Size(8064,6048),false),"large non-HEIC source");
        Reject<IOException>(()=>Conversion.CheckImageSize(new Size(8100,7100),true),"oversized HEIC");
        Reject<IOException>(()=>Conversion.CheckImageSize(new Size(int.MaxValue,int.MaxValue),true),"pixel overflow");
        string image=Path.Combine(dir,"ошибка расширения.mp4");
        using(var picture=new Bitmap(257,129))
        using(var graphics=Graphics.FromImage(picture))
        {
            graphics.Clear(Color.Red);
            graphics.FillRectangle(Brushes.Blue,24,16,101,42);
            picture.Save(image,ImageFormat.Png);
        }
        var allowed=Choices(image);
        Check(Read(image)[0].Format=="PNG" && allowed.Contains("HEIC") && !allowed.Contains("PNG") &&
            !allowed.Contains("MP4") && !allowed.Contains("TXT"),"signature takes precedence over extension");
        foreach(string format in new[]{"TGA","PGM","PPM","JPG","TIFF","BMP"})
        {
            string target=Run(job,image,format);
            Check(Read(target)[0].Format==format,"detect "+format);
            if(format=="TGA" || format=="PPM" || format=="PGM")
            {
                string renamed=Path.Combine(dir,"source-"+format+"."+format);
                File.Move(target,renamed);
                using(var converted=new Bitmap(Run(job,renamed,"PNG")))
                    Check(converted.Width==257 && converted.Height==129,"read "+format);
            }
        }
        var jpg=Path.ChangeExtension(image,"orbit.jpg");
        Check(!Choices(image,jpg).Contains("JPG") && !Choices(image,jpg).Contains("PNG"),"batch common target");
        Reject<IOException>(()=>Run(job,image,"JPG"),"overwrite");
        Reject<InvalidDataException>(()=>Run(job,image,"PNG"),"same type");
        Reject<InvalidDataException>(()=>Run(job,image,"MOV"),"wrong family");
        Reject<InvalidDataException>(()=>Run(job,image,"../../outside"),"path in output extension");
        Reject<InvalidOperationException>(()=>Run(job,image,"HEIC"),"unsolicited download");
        Reject<InvalidDataException>(()=>job.InstallArchive(image),"untrusted archive");
        Check(!job.CheckInstallation(),"no codec after rejected archive");
        string movie=Path.Combine(dir,"fake.mp4");
        File.WriteAllBytes(movie,new byte[]{0,0,0,16,102,116,121,112,105,115,111,109,0,0,0,0});
        Check(Choices(movie).Contains("WEBM") && Choices(movie).Contains("MKV") && !Choices(movie).Contains("MP3") &&
            !Choices(movie).Contains("PNG"),"silent video filtering");
        File.WriteAllBytes(movie,new byte[]{0,0,0,16,102,116,121,112,104,101,105,99,0,0,0,0});
        Check(Read(movie)[0].Format=="HEIC" && Choices(movie).Contains("PNG") && !Choices(movie).Contains("HEIC"),"HEIF brands");
        Reject<InvalidDataException>(()=>Heic.Package(movie,Path.Combine(dir,"never.heic"),3,3),"invalid HEVC movie");
        if(String.IsNullOrEmpty(archive)) return;
        // Optional offline acceptance pass with the pinned ZIP supplied by a tester.
        job.InstallArchive(archive);
        Check(job.Installed && job.CheckInstallation(),"FFmpeg ZIP installation");
        foreach(string target in new[]{"HEIC","AVIF","WEBP"})
        {
            string output=Run(job,image,target);
            Check(Read(output)[0].Format==target,"encode "+target);
            if(target!="HEIC") continue;
            Check(Heic.ExactCrop(output)==new Size(257,129),"clean aperture");
            using(var decoded=new Bitmap(Run(job,output,"PNG")))
                Check(decoded.Size==new Size(257,129) && decoded.GetPixel(70,30).B>185 &&
                    decoded.GetPixel(202,104).R>185,"odd-dimension HEIC round trip");
        }
        string program;
        using(var file=job.VerifiedEncoder())program=file.Name;
        using(var file=File.Open(program,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
        {
            int first=file.ReadByte();
            file.Position=0;file.WriteByte((byte)(first^1));
        }
        Check(job.Installed && !job.CheckInstallation(),"same-length corruption needs repair");
        Reject<InvalidDataException>(()=>{using(job.VerifiedEncoder()){}}, "corrupt program blocked");
        job.InstallArchive(archive);
        Check(job.CheckInstallation(),"approved package restores codec");
    }
    static void Text(string dir,Conversion job)
    {
        string source=Path.Combine(dir,"документ.txt");
        string text="Привет <tag> & кавычки «кириллица»\tпосле таба\nПробелы   здесь\n\n{фигурные} \\ символы\n";
        File.WriteAllText(source,text);
        var allowed=Choices(source);
        Check(allowed.Contains("RTF") && allowed.Contains("PDF") && allowed.Contains("DOCX") &&
            !allowed.Contains("HEIC") && !allowed.Contains("TXT"),"document filtering");
        foreach(string format in new[]{"DOCX","ODT","RTF","HTML","MD"})
        {
            string path=Run(job,source,format);
            Check(Documents.Read(Read(path)[0])==text,"text round trip "+format);
            if(format=="ODT")
            {
                byte[] zip=File.ReadAllBytes(path);
                Check(zip[8]==0 && zip[9]==0 && Encoding.ASCII.GetString(zip,30,8)=="mimetype","ODT stored MIME");
            }
        }
        Reject<InvalidDataException>(()=>Choices(source,Path.Combine(dir,"ошибка расширения.mp4")),"mixed file families");
        string csv=Path.Combine(dir,"quotes.csv");
        File.WriteAllText(csv,"ключ;значение\n1;\"строка; один\"\n2;\"две\nстроки\"");
        Check(File.ReadAllText(Run(job,csv,"TSV"))=="ключ\tзначение\n1\tстрока; один\n2\t\"две\nстроки\"","quoted CSV cells");
        string rtf=Path.Combine(dir,"untrusted.rtf");
        File.WriteAllText(rtf,@"{\rtf1\ansi Visible{\object secret}{\*\fldinst hidden} text}");
        Check(Documents.Read(Read(rtf)[0])=="Visible text","non-text RTF destinations");
        string malicious=Path.Combine(dir,"unsafe.docx");
        using(var file=File.Create(malicious))
        using(var zip=new ZipArchive(file,ZipArchiveMode.Create))
        {
            zip.CreateEntry("[Content_Types].xml");
            using(var writer=new StreamWriter(zip.CreateEntry("word/document.xml").Open()))
                writer.Write("<!DOCTYPE x [<!ENTITY x 'bad'>]><body>&x;</body>");
        }
        Reject<XmlException>(()=>Run(job,malicious,"TXT"),"XML DTD");
        string longText=Path.Combine(dir,"pages.txt");
        File.WriteAllText(longText,string.Join("\n",Enumerable.Repeat("Строка для проверки PDF",125))+"\n");
        string pdf=Run(job,longText,"PDF");
        string body=Encoding.ASCII.GetString(File.ReadAllBytes(pdf));
        Check(body.StartsWith("%PDF-1.4") && body.EndsWith("%%EOF\n") && !body.Contains("/Count 1 /Kids") &&
            Choices(pdf).SequenceEqual(new[]{"PNG","JPG","TIFF"}),"multipage PDF and export choices");
        string batch=Path.Combine(dir,"new.txt");
        File.WriteAllText(batch,"x");
        Reject<IOException>(()=>job.Run(Read(batch,source),"ODT",false),"partial batch overwrite");
        Check(!File.Exists(Path.ChangeExtension(batch,"orbit.odt")),"atomic preflight");
        job.Cancel();
        Reject<OperationCanceledException>(()=>Run(job,batch,"HTML"),"cancelled batch");
        Check(Directory.GetFiles(dir,".stools-*").Length==0,"temporary file cleanup");
    }

    [STAThread] static void Main(string[] args)
    {
        var root=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            using(var job=new Conversion(root))
            {
                Pictures(root,job,args.Length>0?args[0]:null);
                Streams(root);
                Office(root,job);
                Text(root,job);
            }
            Console.WriteLine("Converter checks passed: "+checks);
        }
        finally { Directory.Delete(root,true); }
    }
}
