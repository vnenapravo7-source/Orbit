using System;
using System.IO;
using System.IO.Compression;
using System.Text;
static class PortableTests {
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);Console.WriteLine("OK "+name);}
    sealed class CancelStream:MemoryStream
    {
        readonly Portable package;
        public int Reads;
        public CancelStream(Portable package):base(new byte[128*1024]){this.package=package;}
        public override int Read(byte[] data,int offset,int size)
        {
            Reads++;
            int count=base.Read(data,offset,size);
            package.Dispose();
            return count;
        }
    }
    static void CheckCancelled(Action action,string name)
    {
        try { action(); }
        catch(OperationCanceledException){Check(true,name);return;}
        throw new Exception("cancellation: "+name);
    }
    static void Interrupted(string root,Portable package)
    {
        const string zipName="retry.zip",folder="installed";
        string path=Path.Combine(root,zipName),home=Path.Combine(root,folder);
        using(var file=File.Create(path))
        using(var zip=new ZipArchive(file,ZipArchiveMode.Create))
        {
            foreach(string key in new[]{"one.txt","bin/two.txt","gone/already-missing.txt"})
                using(var writer=new StreamWriter(zip.CreateEntry(key).Open()))writer.Write(key);
            zip.CreateEntry("nested/empty/");
        }
        string sha;
        using(var file=File.OpenRead(path))sha=Portable.Hash(file);
        package.Extract(path,sha,home,2048);
        string first=Path.Combine(home,"one.txt"),busy=Path.Combine(home,"bin","two.txt");
        string stage=first+"."+Guid.NewGuid().ToString("N")+".new",other=first+".mine.new";
        File.WriteAllText(stage,"a");
        File.WriteAllText(other,"mine");
        File.Delete(Path.Combine(home,"gone","already-missing.txt"));
        using(var pending=File.Open(busy,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            bool refused=false;
            try{package.RemoveArchive(root,zipName,folder,sha,false);}
            catch(IOException){refused=true;}
            Check(refused && File.Exists(first) && File.Exists(path) && File.Exists(stage),
                "busy member preserves entire archive for retry");
        }
        package.RemoveArchive(root,zipName,folder,sha,false);
        Check(!File.Exists(path) && !File.Exists(first) && !File.Exists(stage) &&
            !File.Exists(busy) && File.ReadAllText(other)=="mine","retry clears verified members and interrupted extraction");
        Check(!Directory.Exists(Path.Combine(home,"nested")) && !Directory.Exists(Path.Combine(home,"gone")),
            "retry removes known empty folders");
    }

    static void CancelPreparation(string root)
    {
        var package=new Portable();
        string stage=Path.Combine(root,"test.part");
        using(var started=new System.Threading.ManualResetEvent(false))
        {
            var worker=System.Threading.Tasks.Task.Run(delegate {
                File.WriteAllText(stage,"test");
                started.Set();
                if(!System.Threading.SpinWait.SpinUntil(()=>package.Cancelled,3000))
                    throw new Exception("package did not cancel");
                System.Threading.Thread.Sleep(60);
                File.Delete(stage);
                throw new OperationCanceledException();
            });
            Check(started.WaitOne(3000),"preparation started");
            package.CancelAndWait(worker);
            Check(worker.IsCompleted && !File.Exists(stage),"unload waits for staging cleanup");
        }
        package.CancelAndWait(null);
    }
    static void Main(){
        string root=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).FullName;
        try{
            CancelPreparation(root);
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
                foreach(int size in new[]{0,7,32768,90001})
                {
                    var data=new byte[size];
                    new Random(size).NextBytes(data);
                    using(var sample=new MemoryStream(data))
                    {
                        string reference=Portable.Hash(sample);
                        sample.Position=0;
                        Check(package.CheckedHash(sample)==reference,"streaming SHA-256 "+size);
                    }
                }
                string copy=Path.Combine(root,"copy.zip");
                File.Copy(archive,copy);
                blocked=false;
                try{package.RemoveArchive(root,"copy.zip","TaskTimer",sha+"0",false);}
                catch(InvalidDataException){blocked=true;}
                Check(blocked&&File.Exists(copy)&&File.Exists(script),"cleanup rejects mismatched archive");
                File.WriteAllText(script,"modified");
                package.RemoveArchive(root,"copy.zip","TaskTimer",sha,false);
                Check(!File.Exists(copy)&&File.ReadAllText(script)=="modified"&&File.Exists(state),"cleanup keeps edited and extra files");
                File.Copy(archive,copy);
                package.Extract(copy,sha,home,20);
                package.RemoveArchive(root,"copy.zip","TaskTimer",sha,false);
                Check(!File.Exists(copy)&&!File.Exists(script)&&File.ReadAllText(state)=="local","cleanup removes only matching payload");
                Check(!Directory.Exists(Path.Combine(home,"www")),"remove only empty directories");
                package.RemoveArchive(root,"copy.zip","TaskTimer",sha,false);
                Check(File.Exists(state),"second cleanup safe");
                Interrupted(root,package);
                using(var stream=new CancelStream(package))
                {
                    CheckCancelled(()=>package.CheckedHash(stream),"stop during cache validation");
                    Check(stream.Reads==1,"no reads after cancellation");
                }
                CheckCancelled(()=>package.Fetch("https://github.com/test/cache",new FileInfo(archive).Length,sha,archive),
                    "cancelled warm cache");
                string unused=Path.Combine(root,"cancelled");
                CheckCancelled(()=>package.Extract(archive,sha,unused,100),"cancel before extraction");
                Check(!Directory.Exists(unused),"no folder on cancelled extraction");
            }
        }finally{Directory.Delete(root,true);}
    }
}
