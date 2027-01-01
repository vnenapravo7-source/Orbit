using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

sealed class LocalTranslator
{
    const string Folder="translation-models/bergamot-0.4.9/";
    const string Registry="https://storage.googleapis.com/bergamot-models-sandbox/0.3.3/";
    const string Runtime="https://cdn.jsdelivr.net/npm/@browsermt/bergamot-translator@0.4.9/";
    const string Resource="sTools.Bergamot.";
    readonly string root;
    readonly Portable package=new Portable();

    sealed class Asset
    {
        internal readonly string Name,Hash;
        internal readonly long Size;
        internal Asset(string name,string size,string hash)
        {
            Name=Portable.Members(name);
            Size=Int64.Parse(size,CultureInfo.InvariantCulture);
            Hash=hash;
        }
    }

    static readonly Lazy<Asset[]> Files=new Lazy<Asset[]>(ReadIndex);
    static Asset[] ReadIndex()
    {
        var entries=new List<Asset>();
        var stream=typeof(LocalTranslator).Assembly.GetManifestResourceStream("sTools.Components.tsv");
        if(stream==null)throw new InvalidDataException("В сборке отсутствует список файлов перевода.");
        using(var index=new StreamReader(stream))
        {
            for(string row;(row=index.ReadLine())!=null;)
            {
                string[] fields=row.Split('\t');
                if(fields.Length==7 && fields[0]=="voice" && fields[1]=="translation-ru-en" &&
                   fields[3].StartsWith(Folder,StringComparison.Ordinal))
                    entries.Add(new Asset(fields[3].Substring(Folder.Length),fields[4],fields[5]));
            }
        }
        if(entries.Count!=13)throw new InvalidDataException("Неполный список файлов перевода.");
        return entries.ToArray();
    }

    internal LocalTranslator(string root){this.root=root;}

    string Location(string name)
    {
        return Path.Combine(root,(Folder+name).Replace('/',Path.DirectorySeparatorChar));
    }

    internal bool Installed
    {
        get {
            return Files.Value.All(asset=> {
                var file=new FileInfo(Location(asset.Name));
                return file.Exists && file.Length==asset.Size;
            });
        }
    }

    internal static long DownloadBytes
    {
        get {return Files.Value.Where(a=>DownloadUrl(a.Name)!=null).Sum(a=>a.Size);}
    }

    static string DownloadUrl(string name)
    {
        switch(name)
        {
            case "node.exe":return "https://nodejs.org/dist/v22.20.0/win-x64/node.exe";
            case "translator.mjs":return Runtime+"translator.js";
            case "worker/bergamot-translator-worker.js":
            case "worker/bergamot-translator-worker.wasm":return Runtime+name;
            case "run.mjs":
            case "LICENSE-Bergamot":
            case "worker/translator-worker.js":return null;
        }
        string[] fields=name.Split('.');
        string pair=fields[0]=="lex" && fields.Length==6?fields[3]:fields.Length>=3?fields[1]:"";
        if(pair!="ruen" && pair!="enru")throw new InvalidDataException("Неизвестный файл модели перевода.");
        return Registry+pair+"/"+name;
    }

    internal void Install(Action<int,int> progress)
    {
        Portable.DirectoryFor(root);
        Portable.DirectoryFor(Path.Combine(root,"translation-models"));
        Portable.DirectoryFor(Location(""));
        var files=Files.Value;
        for(int i=0;i<files.Length;i++)
        {
            if(package.Cancelled)throw new OperationCanceledException();
            var asset=files[i];
            string url=DownloadUrl(asset.Name),path=Location(asset.Name);
            if(url==null)
            {
                if(package.InstallResource(Resource+Path.GetFileName(asset.Name),path)!=asset.Hash)
                    throw new InvalidDataException("Ресурс перевода не совпадает с манифестом.");
            }
            else package.Fetch(url,asset.Size,asset.Hash,path);
            progress(i+1,files.Length);
        }
    }

    internal void Stop(System.Threading.Tasks.Task install){package.CancelAndWait(install);}

    internal string Translate(string text,string language,string source)
    {
        if(language!="en" && language!="ru")
            throw new FormatException("Для локального перевода выберите auto, ru или en.");
        if(language==source)return text;
        if(!Installed)
            throw new IOException("Скачайте модель RU ↔ EN во вкладке «Перевод».");
        Portable.DirectoryFor(root);
        Portable.DirectoryFor(Path.Combine(root,"translation-models"));
        Portable.DirectoryFor(Location(""));
        Portable.DirectoryFor(Location("worker"));
        foreach(var asset in Files.Value)
            if(!package.Matches(Location(asset.Name),asset.Size,asset.Hash))
                throw new IOException("Файлы локального перевода изменились. Нажмите «Проверить файлы».");
        var exe=Files.Value.First(asset=>asset.Name=="node.exe");
        var info=new ProcessStartInfo(Location(exe.Name),"run.mjs") {
            WorkingDirectory=Location(""),UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,
            StandardOutputEncoding=Encoding.UTF8
        };
        info.EnvironmentVariables["PATH"]=Environment.SystemDirectory;
        info.EnvironmentVariables.Remove("NODE_OPTIONS");
        info.EnvironmentVariables.Remove("NODE_PATH");
        info.EnvironmentVariables.Remove("NODE_V8_COVERAGE");
        var request=new JavaScriptSerializer().Serialize(new {from=source,to=language,text});
        using(var process=Portable.Start(info,exe.Hash))
        {
            try
            {
                var output=process.StandardOutput.ReadToEndAsync();
                var errors=process.StandardError.ReadToEndAsync();
                var bytes=Encoding.UTF8.GetBytes(request);
                process.StandardInput.BaseStream.Write(bytes,0,bytes.Length);
                process.StandardInput.Close();
                var time=Stopwatch.StartNew();
                while(!process.WaitForExit(100))
                {
                    if(package.Cancelled)throw new OperationCanceledException();
                    if(time.ElapsedMilliseconds>=30000)throw new TimeoutException("Время локального перевода истекло.");
                }
                errors.GetAwaiter().GetResult();
                string result=output.GetAwaiter().GetResult();
                if(process.ExitCode!=0 || String.IsNullOrWhiteSpace(result) || result.Length>64000)
                    throw new IOException("Локальная модель не вернула перевод.");
                return result;
            }
            finally
            {
                if(!process.HasExited){process.Kill();process.WaitForExit(1000);}
            }
        }
    }
}
