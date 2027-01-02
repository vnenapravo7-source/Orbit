// Entry point for the read-only preview module. No personal Explorer selection.
using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Drawing;
using System.Windows.Forms;
using System.Linq;

partial class Tool
{
    static int checks;
    static void Check(bool success,string context)
    {
        checks++;
        if(!success)throw new Exception(context);
    }
    static void Package(string path,string key,string text)
    {
        using(var file=File.Create(path))
        using(var zip=new ZipArchive(file,ZipArchiveMode.Create))
        using(var body=new StreamWriter(zip.CreateEntry(key).Open(),new UTF8Encoding(false)))body.Write(text);
    }
    static void WaitForPreview(Func<bool> done)
    {
        var clock=System.Diagnostics.Stopwatch.StartNew();
        do {
            Application.DoEvents();
            System.Threading.Thread.Sleep(10);
        }while(!done() && clock.ElapsedMilliseconds<18000);
        Check(done(),"preview ready");
    }
    // 1x1 synthetic GIF, opaque red then blue. Source delays are 10 and 120 ms.
    const string Once="R0lGODlhAQABAIAAAP8AAAAA/yH5BAABAAAALAAAAAABAAEAAAICRAEAIfkEAAwAAAAsAAAAAAEAAQAAAgJMAQA7";
    const string Loop="R0lGODlhAQABAIAAAP8AAAAA/yH/C05FVFNDQVBFMi4wAwEAAAAh+QQAAQAAACwAAAAAAQABAAACAkQBACH5BAAMAAAALAAAAAABAAEAAAICTAEAOw==";
    static void GifChecks(string path)
    {
        int plays;
        using(var reader=new BinaryReader(new MemoryStream(Convert.FromBase64String(Loop))))
            Check(GifTiming(reader,out plays).SequenceEqual(new[]{40,120}) && plays==0,"GIF repeat and rate cap");
        byte[] bytes=Convert.FromBase64String(Once);
        File.WriteAllBytes(path,bytes);
        using(var stream=new MemoryStream())
        using(var writer=new BinaryWriter(stream))
        {
            Gif(writer,path);
            stream.Position=0;
            using(var reader=new BinaryReader(stream))
            using(var red=(Bitmap)Receive(reader))
            using(var blue=(Bitmap)Receive(reader))
                Check(red.GetPixel(0,0).R>240 && blue.GetPixel(0,0).B>240 && stream.Position==stream.Length,
                    "both frames across preview pipe and no extra loop");
        }
        // Both 1x1 frame rectangles fit, but the logical canvases total 50 MP.
        bytes[6]=bytes[8]=0x88;
        bytes[7]=bytes[9]=0x13;
        using(var reader=new BinaryReader(new MemoryStream(bytes)))
        {
            try{GifTiming(reader,out plays);throw new Exception("GIF budget exceeded");}
            catch(InvalidDataException){checks++;}
        }
        using(var reader=new BinaryReader(new MemoryStream(Convert.FromBase64String(Once).Take(38).ToArray())))
        {
            try{GifTiming(reader,out plays);throw new Exception("truncated GIF accepted");}
            catch(EndOfStreamException){checks++;}
        }
        File.WriteAllBytes(path,Convert.FromBase64String(Loop));
    }
    static void TestGifWindow(string path)
    {
        using(var app=new Tool())
        using(var other=new Form())
        {
            app.StartModule();
            app.files=new[]{path};
            app.LoadFile(path);
            WaitForPreview(()=>app.picture.Visible && app.picture.Image!=null);
            var first=app.picture.Image;
            WaitForPreview(()=>app.picture.Image!=first);
            Check(app.decoder!=null && !app.decoder.HasExited,"looping decoder active");
            Message repeat=System.Windows.Forms.Message.Create(app.Handle,0x100,(IntPtr)32,(IntPtr)0x40000000);
            Check(app.ProcessCmdKey(ref repeat,Keys.Space) && app.Visible,"opening key repeat");
            other.Show();
            other.Activate();
            WaitForPreview(()=>!app.Visible);
            app.ShouldOpen(false,false,false,0);
            Check(app.decoder==null && app.picture.Image==null && app.files.Length==0 &&
                !app.CanPreview(other.Handle),"focus change clears the preview and limits opening to Explorer");
            Check(app.ShouldOpen(true,true,false,0),"recognize a fresh key press before checking the source window");
            Check(!app.ShouldOpen(true,true,false,0),"held Space cannot reopen");
            Message late=System.Windows.Forms.Message.Create(app.Handle,0x100,(IntPtr)32,IntPtr.Zero);
            app.ProcessCmdKey(ref late,Keys.Space);
            Check(!app.ShouldOpen(true,true,false,0),"late command cannot reopen");
            app.ShouldOpen(false,false,false,0);
            Check(app.ShouldOpen(true,true,false,0),"new press accepted");
            app.LoadFile(path);
            Check(!app.ShouldOpen(false,false,true,0) && !app.Visible,"Escape during decoder startup");
            WaitForPreview(()=>!app.Visible && app.picture.Image==null && app.decoder==null);
            app.StopModule();
        }
    }
    static void TestWindow(string file,string phrase,bool wait)
    {
        using(var app=new Tool())
        {
            app.StartModule();
            app.files=new[]{file};
            app.LoadFile(file);
            WaitForPreview(()=>app.text.Visible && app.text.Text.Length>0);
            Check(app.text.Text.Contains(phrase), "decoder delivered text "+app.text.Text.Substring(0,Math.Min(120,app.text.TextLength)));
            Check(app.TopMost && app.FormBorderStyle==FormBorderStyle.None && !app.ShowInTaskbar,"frameless topmost");
            Check(!app.hint.Visible && !app.picture.Visible,"content only");
            Check(app.Height<400 && app.Width<850 && (app.Region!=null || Orbit.NativeCorners(app,true)),"short note stays compact");
            if(wait)
            {
                var timer=app.Every(120000,Application.ExitThread);
                app.VisibleChanged+=delegate{if(!app.Visible)Application.ExitThread();};
                Application.Run();
                timer.Dispose();
            }
            Message key=System.Windows.Forms.Message.Create(app.Handle,0x100,(IntPtr)32,IntPtr.Zero);
            Check(app.ProcessCmdKey(ref key,Keys.Space),"Space handled");
            Check(!app.Visible && app.decoder==null && app.files.Length==0,"dismiss discards frame and exits decoder");
            Check(!app.ShouldOpen(true,true,false,0),"command before polling cannot reopen");
            app.StopModule();
        }
    }
    internal static void PreviewTest(string[] args)
    {
        Check(ExplorerView.Select(new[]{-1,1,-1})==1,"focused Explorer tab");
        Check(ExplorerView.Select(new[]{1,0})==0,"prefer identified tab");
        Check(ExplorerView.Select(new[]{0})==0,"legacy view");
        Check(ExplorerView.Select(new[]{-1})==-1,"reject hidden tab");
        Check(ExplorerView.Select(new[]{1,1})==-1 && ExplorerView.Select(new[]{0,0})==-1,"ambiguous tabs");
        Check(ExplorerView.Supported("Progman") && ExplorerView.Supported("WorkerW") && !ExplorerView.Supported("Notepad"),"desktop host");
        string dir=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string word=Path.Combine(dir,"План проекта.docx");
            Package(word,"word/document.xml",@"<w:document xmlns:w=""http://schemas.openxmlformats.org/wordprocessingml/2006/main""><w:body><w:p><w:r><w:t>План проекта</w:t></w:r></w:p><w:p><w:r><w:t>Встреча в понедельник</w:t></w:r></w:p></w:body></w:document>");
            string office=(string)Read(word);
            Check(office.Contains("План проекта") && office.Contains("\r\n") && office.Contains("понедельник"),"word text");
            string bad=Path.Combine(dir,"неверный.docx");
            Package(bad,"word/document.xml","<!DOCTYPE test><test/>");
            try{Read(bad);throw new Exception("DTD accepted");}
            catch(System.Xml.XmlException){checks++;}
            string zip=Path.Combine(dir,"Ресурсы.zip");
            Package(zip,"Фото/снимок.png","test");
            string list=(string)Read(zip);
            Check(list.Contains("Фото/снимок.png") && list.Contains("4 Б"),"names and sizes only");
            Check(!Directory.Exists(Path.Combine(dir,"Фото")),"no extraction");
            Check(NameForDisplay("foo\n\u202ebar")=="foo  bar","neutralize display control characters");
            string inner=Directory.CreateDirectory(Path.Combine(dir,"Архив")).FullName;
            File.WriteAllText(Path.Combine(inner,"inside.txt"),"do not list");
            string folder=(string)Read(dir);
            Check(folder.Contains("Ресурсы.zip") && folder.Contains("Архив") && !folder.Contains("inside.txt"),"one-level folder");
            string legacy=Path.Combine(dir,"Заметки.txt");
            File.WriteAllText(legacy,"Система",Encoding.GetEncoding(1251));
            Check((string)Read(legacy)=="Система","Windows Cyrillic");
            File.WriteAllText(legacy,new string('X',140000),new UTF8Encoding(false));
            Check(((string)Read(legacy)).Length==131072,"plain text cap");
            File.WriteAllBytes(legacy,new byte[]{1,0,3,7});
            try{Read(legacy);throw new Exception("binary shown as text");}catch(InvalidDataException){checks++;}
            string image=Path.Combine(dir,"image.png");
            using(var src=new Bitmap(41,32))src.Save(image,System.Drawing.Imaging.ImageFormat.Png);
            using(var result=(Bitmap)Read(image))Check(result.Size==new Size(41,32),"normal image size");
            File.Move(image,image+".old");
            string gif=Path.Combine(dir,"frames.gif");
            GifChecks(gif);
            if(args.Contains("--ui"))TestGifWindow(gif);
            if(args.Contains("--ui") || args.Contains("--show"))TestWindow(word,"План проекта",args.Contains("--show"));
            if(args.Contains("--office"))
            {
                string sample=args[Array.IndexOf(args,"--office")+1];
                foreach(var f in new[]{"счёт.xlsx","shared.xlsx","лекция.pptx","внешний.docx"})
                {
                    string plain=(string)Read(Path.Combine(sample,f));
                    Check(plain.Length>2 && !plain.Contains("SECRET"),"office preview "+f);
                    if(f=="счёт.xlsx")Check(plain.Contains("Молоко"),"visible sheet only");
                }
            }
        }
        finally {Directory.Delete(dir,true);}
        Console.WriteLine("Preview checks "+checks);
    }
}
class PreviewTests
{
    [STAThread] static int Main(string[] args)
    {
        try {
            if(Tool.RunDecoder(args))return 0;
            Application.EnableVisualStyles();
            Tool.PreviewTest(args);
            return 0;
        }catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
}
