using System;
using System.IO;
using System.Drawing;
using System.Reflection;
class Checks {
    static object Call(string module,string method,params object[] args){
        var path=Path.GetFullPath("dist/packages/"+module+".exe");
        var type=Assembly.LoadFile(path).GetType("Tool");
        return type.GetMethod(method,BindingFlags.Static|BindingFlags.NonPublic).Invoke(null,args);
    }
    static void Check(bool ok,string name){
        if(!ok)throw new Exception(name);
        Console.WriteLine("OK "+name);
    }
    static void CheckUtilities(string dir){
        Check((string)Call("layout","Swap","{}<>~")=="ХЪБЮЁ","layout Shift punctuation");
        Check((string)Call("layout","Swap","ХЪБЮЁ")=="{}<>~","layout Shift round trip");
        var markdown=Path.Combine(dir,"a.md");
        File.WriteAllText(markdown,"<script>alert(1)</script>"+new string('a',140000));
        string plain=(string)Call("preview","Read",markdown);
        Check(plain.Length==131072 && plain.StartsWith("<script>"),"preview plain text limit");
        File.Move(markdown,Path.Combine(dir,"renamed.md"));
        var region=(Rectangle)Call("capture","Selection",new Rectangle(0,0,500,500),
                                   new Point(230,110),new Point(-70,10));
        Check(region==new Rectangle(0,10,230,100),"capture reverse drag and clip");
        Check((bool)Call("desktop","LocalProgram",@"C:\Tool.exe") &&
              !(bool)Call("desktop","LocalProgram",@"\\host\share\Tool.exe") &&
              !(bool)Call("desktop","LocalProgram",@"C:\a:b.exe"),"desktop program paths");
        byte[] v4={127,0,0,1,1,187,0,0};
        var v6=new byte[24];v6[15]=1;v6[20]=31;v6[21]=144;
        Check((string)Call("tasks","Endpoint",v4,0,false)=="127.0.0.1:443" &&
              (string)Call("tasks","Endpoint",v6,0,true)=="[::1]:8080","tasks TCP/UDP endpoints");
        Check(Call("history","Parse","20260415125959\tПик\t42\t753\tApp\t15.2\t18").ToString().Contains("PID 42") &&
              Call("history","Parse","truncated")==null,"history records");
        foreach(string id in new[]{"cat","wall","timer","pets","desktop","trace","cooling"})
        {
            var app=Assembly.LoadFile(Path.GetFullPath("dist/packages/"+id+".exe"));
            var tool=app.GetType("Tool",true);
            const BindingFlags flags=BindingFlags.NonPublic|BindingFlags.Static;
            if(id!="trace" && id!="cooling")
                Check(tool.GetMethod("Preload",flags)!=null,id+" supplies catalog download");
            if(id!="desktop")
            using(var table=app.GetManifestResourceStream("sTools.Components.tsv"))
            {
                Check(table!=null,id+" embeds the cleanup manifest");
                using(var data=new StreamReader(table))
                {
                    bool owns=false;
                    string line;
                    while((line=data.ReadLine())!=null)
                    {
                        var cells=line.Split('\t');
                        if(cells[0]!=id)continue;
                        Check(cells.Length==7 && cells[6]!="-" && cells[5].Length==64,id+" package metadata");
                        if(id=="wall" || id=="cat")
                        {
                            var owner=id=="cat"?app.GetType("Sphynx",true):tool;
                            string name=id=="cat"?"Digest":"AsciiArchive";
                            string size=id=="cat"?"Size":"Compressed";
                            Check(cells[5]==(string)owner.GetField(name,flags).GetRawConstantValue() &&
                                Int64.Parse(cells[4])==(long)owner.GetField(size,flags).GetRawConstantValue(),
                                id+" catalog download matches exact removal allowlist");
                        }
                        owns=true;
                    }
                    Check(owns,id+" owns downloadable files");
                }
            }
        }
    }
    [STAThread] static void Main(){
        string dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString())).FullName;
        try{
            Check((string)Call("layout","Swap","Ghbdtn!")=="Привет!","layout RU");
            Check((string)Call("layout","Swap","руддщ")=="hello","layout EN");
            var text=Path.Combine(dir,"a.txt");File.WriteAllText(text,"тест");
            Check((string)Call("preview","Read",text)=="тест","preview UTF-8");
            var csv=Path.Combine(dir,"x.csv");
            File.WriteAllText(csv,"Application,ProcessID,FrameTime\na,1,16\na,1,16\na,1,17\na,1,99\n");
            var trace=Assembly.LoadFile(Path.GetFullPath("dist/packages/trace.exe")).GetType("Recording");
            var recording=Activator.CreateInstance(trace,BindingFlags.NonPublic|BindingFlags.Instance,null,new object[]{csv},null);
            var report=(string[])trace.GetMethod("Read",BindingFlags.NonPublic|BindingFlags.Instance)
                .Invoke(recording,new object[]{false});
            Check(report.Length==3 && report[2].Contains("Строка 5"),"frame spike");
            CheckUtilities(dir);
            var p=Path.Combine(dir,"sample.png");
            using(var bmp=new Bitmap(24,16))bmp.Save(p,System.Drawing.Imaging.ImageFormat.Png);
            var export=Path.Combine(dir,"capture.png");
            var pixels=File.ReadAllBytes(p);
            Call("capture","WritePng",pixels,export);
            try{Call("capture","WritePng",new byte[]{0},export);throw new Exception("overwrite capture");}
            catch(TargetInvocationException ex){Check(ex.InnerException is IOException &&
                Directory.GetFiles(dir,"*.part").Length==0 && File.ReadAllBytes(export).Length==pixels.Length,
                "capture atomic PNG without overwrite");}
            using(var view=(Bitmap)Call("preview","Read",p))Check(view.Height==16,"preview PNG");
            Call("convert","ConvertFiles",new[]{p},"JPG");
            using(var jpg=Image.FromFile(Path.ChangeExtension(p,"orbit.jpg")))Check(jpg.Width==24,"convert JPEG");
            Call("convert","ConvertFiles",new[]{p},"TIFF");
            using(var tiff=(Bitmap)Call("preview","Read",Path.ChangeExtension(p,"orbit.tiff")))
                Check(tiff.Size==new Size(24,16),"convert and preview TIFF");
            Call("convert","ConvertFiles",new[]{p},"ICO");
            var ico=File.ReadAllBytes(Path.ChangeExtension(p,"orbit.ico"));
            Check(ico[2]==1 && ico[4]==1 && BitConverter.ToInt32(ico,14)==ico.Length-22 &&
                  BitConverter.ToInt32(ico,18)==22 && ico[22]==137,"ICO directory and PNG payload");
            try{Call("convert","ConvertFiles",new[]{p},"JPG");throw new Exception("overwrite");}
            catch(TargetInvocationException ex){Check(ex.InnerException is IOException,"no overwrite");}
        }finally{Directory.Delete(dir,true);}
    }
}
