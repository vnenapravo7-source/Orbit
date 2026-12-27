using System;
using System.IO;
using System.IO.Compression;
using System.Text;
static class PortableTests {
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);Console.WriteLine("OK "+name);}
    static void Main(){
        string root=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).FullName;
        try{
            foreach(var bad in new[]{"../bad",@"dir\..\bad","C:/dir/file","//server/share","evil:stream","tmp//child","name.","NUL.png","dir/COM1"})
            {
                bool blocked=false;
                try{Portable.Members(bad);}
                catch(InvalidDataException){blocked=true;}
                Check(blocked,"reject "+bad);
            }
            string archive=Path.Combine(root,"verified.zip");
            using(var file=File.Create(archive))
            using(var zip=new ZipArchive(file,ZipArchiveMode.Create))
            using(var body=new StreamWriter(zip.CreateEntry(@"www\app.js").Open(),new UTF8Encoding(false)))body.Write("verified");
            string sha;
            using(var file=File.OpenRead(archive))sha=Portable.Hash(file);
            using(var package=new Portable()){
                string home=Directory.CreateDirectory(Path.Combine(root,"TaskTimer")).FullName;
                string state=Path.Combine(home,"data.json");
                File.WriteAllText(state,"local");
                package.Extract(archive,sha,home,20);
                var script=Path.Combine(home,"www","app.js");
                Check(File.ReadAllText(script)=="verified","Windows separators");
                File.WriteAllText(script,"unwanted");
                package.Extract(archive,sha,home,20);
                Check(File.ReadAllText(script)=="verified"&&File.ReadAllText(state)=="local","repair without overwriting user state");
                bool blocked=false;
                try{package.Extract(archive,sha,home,3);}
                catch(InvalidDataException){blocked=true;}
                Check(blocked,"size limit");
                blocked=false;
                try{package.Extract(archive,sha+"x",home,20);}
                catch(InvalidDataException){blocked=true;}
                Check(blocked,"archive digest");
            }
        }finally{Directory.Delete(root,true);}
    }
}
