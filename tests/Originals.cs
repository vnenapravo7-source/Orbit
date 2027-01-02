// Optional offline checks. Compile once per adapter with TIMER_TEST,
// DESKTOP_TEST or PETS_TEST and the same Common/Portable/module sources.
// Input: the pinned ZIP, or both Pets ZIPs' directory, respectively.
// The Pets check also takes the repository's assets directory. Nothing runs.
using System;
using System.IO;
using System.Reflection;

sealed class OriginalTests : Orbit
{
    static void Check(bool success,string name)
    {
        if(!success)throw new Exception(name);
        Console.WriteLine("OK "+name);
    }
    static string Setting(string name)
    {
        return (string)typeof(Tool).GetField(name,BindingFlags.NonPublic|BindingFlags.Static).GetValue(null);
    }
    static string Digest(string path)
    {
        using(var file=File.OpenRead(path))return Portable.Hash(file);
    }
    static void Stage(string input,string output,long length,string digest)
    {
        if(new FileInfo(input).Length!=length || Digest(input)!=Setting(digest))
            throw new InvalidDataException("Expected the pinned input for "+digest);
        Directory.CreateDirectory(Path.GetDirectoryName(output));
        File.Copy(input,output);
    }
#if PETS_TEST
    static int Manifest(string assets,string name,string path)
    {
        int n=0;
        foreach(string line in File.ReadAllLines(Path.Combine(assets,"codex-pets-"+name+".sha256")))
        {
            string key=Portable.Members(line.Substring(66));
            if(!Tool.KeepAsset(name=="app"?key:"resources/pets/"+key))continue;
            if(Digest(Path.Combine(path,key))!=line.Substring(0,64))throw new InvalidDataException(key);
            n++;
        }
        return n;
    }
#endif
    [STAThread] static void Main(string[] args)
    {
        string temporary=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Root=temporary;
            string home=Setting("Home");
            if(!home.StartsWith(temporary+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Test needs its own module directory.");
            using(var package=new Portable())
            {
#if TIMER_TEST
                Stage(args[0],Path.Combine(home,"1.0.0.zip"),298223,"ZipDigest");
                string programDigest=Tool.PrepareFork(package,home);
                Check(Digest(Path.Combine(home,"Fork","Timer.exe"))==programDigest,"Timer.exe");
                string script=Path.Combine(home,"Fork","www","app.js");
                string state=Path.Combine(home,"data.json");
                string expected=Digest(script);
                File.WriteAllText(state,"local");
                using(var file=File.OpenWrite(script))file.WriteByte(0);
                Check(Digest(script)!=expected,"corrupted script in temporary directory");
                Tool.PrepareFork(package,home);
                Check(Digest(script)==expected && File.ReadAllText(state)=="local","repair without losing tasks");
#elif DESKTOP_TEST
                Stage(args[0],Setting("Archive"),10520595,"ZipDigest");
                Tool.Preload(package);
                var executable=Setting("ProgramFile");
                Check(Digest(executable)==Setting("Digest"),"pinned widget runtime");
                Check(File.Exists(Path.Combine(Path.GetDirectoryName(executable),"WIDGETS-LICENSE.txt")),
                    "license accompanies runtime");
                File.WriteAllText(executable,"invalid");
                Tool.Preload(package);
                Check(Digest(executable)==Setting("Digest"),"cached ZIP repairs the runtime");
                Tool.Configure(home);
                string config=Path.Combine(home,"config.toml");
                string text=File.ReadAllText(config);
                Check(text.Contains("language = \"ru\"") && text.Contains("welcomed = true") &&
                    text.Contains("updates = false") && text.Contains("clipboard = false") &&
                    text.Contains("glass_spring = true"),"quiet Russian first run with animations");
                File.WriteAllText(config,"[general]\r\nwelcomed = false\r\n[look] # options\r\nshadow = false\r\n");
                Tool.Configure(home);
                Check(File.ReadAllText(config)=="[general]\r\nwelcomed = false\r\n[look] # options\r\nglass_spring = true\r\nshadow = false\r\n",
                    "existing settings preserved during migration");
                File.WriteAllText(config,"[look]\nglass_spring = false\n");
                string before=Digest(config);
                Tool.Configure(home);
                Check(Digest(config)==before,"user profile retained");
                Check(Tool.LocalProgram(@"C:\Тест\Панель\smooth.exe") &&
                      !Tool.LocalProgram(@"\\server\share\smooth.exe") &&
                      !Tool.LocalProgram(@"C:\path:file.exe"),"local executable only");
#elif PETS_TEST
                if(args[0]=="--online")
                    System.Net.ServicePointManager.SecurityProtocol=System.Net.SecurityProtocolType.SystemDefault;
                else
                    foreach(string part in new[]{"App","Themes"})
                        Stage(Path.Combine(args[0],Setting(part)),Path.Combine(home,Setting(part)),
                              part=="App"?Tool.AppSize:Tool.ThemesSize,part+"Hash");
                Tool.Preload(package);
                Tool.Unpack(package,home,args[2]);
                Check(!File.Exists(Path.Combine(home,"resources","node.exe.xz")),"discard the temporary runtime payload");
                string pets=Path.Combine(home,"resources","pets");
                Check(Digest(Path.Combine(home,"Codex Pets.exe"))==Setting("BinaryHash"),"Codex Pets.exe");
                Check(Manifest(args[1],"app",home)>0 && Manifest(args[1],"themes",pets)==4,
                    "the three selected models and runtime match both manifests");
                Check(Directory.GetFiles(pets,"pet.json",SearchOption.AllDirectories).Length==3,"three pet definitions");
                string test=Path.Combine(pets,"reze-set-plus","pet.json");
                string expected=Digest(test);
                string runtime=Path.Combine(home,"resources","node.exe");
                var runtimeTime=File.GetLastWriteTimeUtc(runtime);
                File.WriteAllText(test,"invalid");
                Tool.Unpack(package,home,args[2]);
                Check(Digest(test)==expected,"repair theme on second extraction");
                Check(File.GetLastWriteTimeUtc(runtime)==runtimeTime,"reuse the verified runtime");
#else
                throw new InvalidOperationException("Choose TIMER_TEST, DESKTOP_TEST or PETS_TEST.");
#endif
            }
        }
        finally{Directory.Delete(temporary,true);}
    }
}
