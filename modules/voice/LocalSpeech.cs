using System;
using System.Windows.Forms;
using System.Linq;
using System.Drawing;
using System.Text;
using System.Runtime.InteropServices;

using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

static class LocalSpeech
{
    // Keep the identity of the corrupt installed asset. A damaged shared
    // runtime affects every model, while a bad import must not invalidate an
    // otherwise healthy installation.
    internal sealed class BadCache : IOException
    {
        internal readonly Asset Item;
        internal BadCache(Asset asset,InvalidDataException cause)
            :base(cause.Message+" Откройте каталог и повторите загрузку или импорт.",cause)
        {
            Item=asset;
        }
    }
    internal sealed class Asset
    {
        public readonly string Name, Hash, Url;
        public readonly int Size;
        public bool Parakeet {get{return Name.StartsWith("ggml-parakeet-",StringComparison.Ordinal);}}
        public bool Ultra {get{return Name==ParakeetUltra.ModelName;}}
        public bool Gigaam {get{return Name==GigaamSpeech.ModelName;}}
        public string Title
        {
            get
            {
                if(Ultra)return "Parakeet Ultra · Q4_K_M";
                if(Gigaam)return "GigaAM v3 · E2E CTC INT8";
                if(Parakeet)return "Parakeet V3 · "+(Name.Contains("q4_0")?"Q4":"Q8");
                string tag=Path.GetFileNameWithoutExtension(Name).Substring(5).Replace("-q5_1"," · Q5")
                    .Replace("-q5_0"," · Q5").Replace("large-v3-turbo","Turbo V3").Replace("large-v3","Large V3");
                return "Whisper "+Char.ToUpperInvariant(tag[0])+tag.Substring(1);
            }
        }
        public string Amount
        {
            get{return Size>=1073741824?(Size/1073741824.0).ToString("F2")+" ГиБ":(Size/1048576.0).ToString("F1")+" МиБ";}
        }
        public Asset(string name, int size, string hash, string url=null) {
            Name = name; Size = size; Hash = hash;
            Url = url ?? (name.EndsWith(".zip") ? "https://github.com/ggml-org/whisper.cpp/releases/download/b5907/whisper-bin-x64.zip" :
                (Parakeet ? "https://huggingface.co/ggml-org/parakeet-GGUF/resolve/35156454d1a39de06863303dd209fd2bed6ee079/" :
                 "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/") + name);
        }
        public void Verify(Stream input,System.Threading.CancellationToken stop=default(System.Threading.CancellationToken))
        {
            stop.ThrowIfCancellationRequested();
            if(input.Length!=Size)throw new InvalidDataException("Неверный размер · "+Name);
            input.Position=0;
            using (var sha=SHA256.Create())
            {
                byte[] buffer=new byte[128*1024];
                int n;
                while((n=input.Read(buffer,0,buffer.Length))>0)
                {
                    stop.ThrowIfCancellationRequested();
                    sha.TransformBlock(buffer,0,n,buffer,0);
                }
                sha.TransformFinalBlock(buffer,0,0);
                if(BitConverter.ToString(sha.Hash).Replace("-","").ToLowerInvariant()!=Hash)
                    throw new InvalidDataException("Проверка SHA-256 не пройдена · "+Name);
            }
            input.Position = 0;
        }
        internal FileStream OpenVerified(string path,System.Threading.CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            RejectLink(path);
            var file=File.OpenRead(path);
            try
            {
                Verify(file,stop);
                return file;
            }
            catch(InvalidDataException e){file.Dispose();throw new BadCache(this,e);}
            catch {file.Dispose();throw;}
        }
        internal void CheckInstalled(string folder,System.Threading.CancellationToken stop)
        {
            RejectLink(folder);
            using(OpenVerified(Path.Combine(folder,Name),stop)){}
        }
        internal static bool Allowed(Uri uri)
        {
            if(uri.Scheme!=Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length!=0) return false;
            string host=uri.IdnHost.ToLowerInvariant();
            return host=="github.com" || host=="release-assets.githubusercontent.com" ||
                host=="objects.githubusercontent.com" || host=="huggingface.co" ||
                host.EndsWith(".hf.co",StringComparison.Ordinal) || host.EndsWith(".huggingface.co",StringComparison.Ordinal);
        }
        static System.Net.WebResponse Download(Uri uri, System.Threading.CancellationToken stop)
        {
            for(int i=0;i<6 && Allowed(uri);i++) {
                stop.ThrowIfCancellationRequested();
                var request=(System.Net.HttpWebRequest)System.Net.WebRequest.Create(uri);
                request.Timeout=request.ReadWriteTimeout=30000;
                request.UserAgent="sTools";
                request.AllowAutoRedirect=false;
                request.UseDefaultCredentials=false;
                using(stop.Register(request.Abort)) {
                    var response=(System.Net.HttpWebResponse)request.GetResponse();
                    if(response.StatusCode==System.Net.HttpStatusCode.OK) return response;
                    using(response) {
                        Uri next;
                        if((int)response.StatusCode<300 || (int)response.StatusCode>=400 ||
                            !Uri.TryCreate(uri,response.Headers["Location"],out next)) break;
                        uri=next;
                    }
                }
            }
            throw new IOException("Недопустимое перенаправление при загрузке.");
        }
        bool FetchWindows(string path,System.Threading.CancellationToken stop,Action<int> progress)
        {
            if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return false;
            var native=Path.Combine(Environment.SystemDirectory,"curl.exe");
            if(!File.Exists(native))return false;
            var uri=new Uri(Url);
            if(!Allowed(uri))throw new IOException("Недопустимый адрес пакета речи.");
            var info=new ProcessStartInfo(native,"-q -fsSL --proto =https --proto-redir =https --max-redirs 5 "+
                "--retry 2 --connect-timeout 20 --max-time 900 --max-filesize "+Size+
                " -o \""+path+"\" \""+uri.AbsoluteUri+"\"") {
                CreateNoWindow=true,UseShellExecute=false
            };
            using(var fetch=Process.Start(info))
            {
                try
                {
                    int last=-1;
                    while(!fetch.WaitForExit(150))
                    {
                        stop.ThrowIfCancellationRequested();
                        if(!File.Exists(path))continue;
                        long bytes=new FileInfo(path).Length;
                        if(bytes>Size)throw new IOException("Файл больше ожидаемого.");
                        int value=(int)(bytes*100/Size);
                        if(value!=last)progress(last=value);
                    }
                    stop.ThrowIfCancellationRequested();
                    if(fetch.ExitCode!=0)
                        throw new IOException("Не удалось скачать пакет речи. Код curl "+fetch.ExitCode+".");
                }
                finally
                {
                    if(!fetch.HasExited){fetch.Kill();fetch.WaitForExit(1000);}
                }
            }
            return true;
        }

        public void Install(string folder, string source, System.Threading.CancellationToken stop, Action<int> progress)
        {
            stop.ThrowIfCancellationRequested();
            Directory.CreateDirectory(folder);
            RejectLink(folder);
            string path = Path.Combine(folder, Name), temp = path + "." + Guid.NewGuid().ToString("N");
            if(File.Exists(path))RejectLink(path);
            if(source==null && File.Exists(path)) {
                using(var existing=File.OpenRead(path)) {
                    try { Verify(existing,stop); return; }
                    catch(InvalidDataException) { progress(0); } // Replace a damaged copy only after verification.
                }
            }
            try {
                if(source==null && FetchWindows(temp,stop,progress)) {
                    using(var downloaded=File.OpenRead(temp))Verify(downloaded,stop);
                }
                else using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) {
                    using (var response = source==null ? Download(new Uri(Url),stop) : null)
                    using (var registration = stop.Register(delegate { if (response!=null) response.Close(); }))
                    using (var input = response == null ? File.OpenRead(source) : response.GetResponseStream()) {
                        var buffer = new byte[65536];
                        int n, percent = -1;
                        while ((n = input.Read(buffer,0,buffer.Length)) != 0) {
                            stop.ThrowIfCancellationRequested();
                            if (output.Length + n > Size) throw new InvalidDataException("Файл больше ожидаемого.");
                            output.Write(buffer,0,n);
                            int next = (int)(output.Length*100/Size);
                            if (next != percent) progress(percent=next);
                        }
                    }
                    output.Position=0;
                    Verify(output,stop);
                }
                stop.ThrowIfCancellationRequested();
                if (File.Exists(path)){RejectLink(path);File.Replace(temp,path,null);}
                else File.Move(temp,path);
            } finally { File.Delete(temp); }
        }
    }
    internal static readonly Asset Engine = new Asset("whisper-b5907.zip",9168428,"ecca07b277d943e9b9f4712856a144b857271a6b333104e511e1988e80db582b");
    internal static readonly Asset[] Models = {
        new Asset("ggml-tiny-q5_1.bin",32152673,"818710568da3ca15689e31a743197b520007872ff9576237bda97bd1b469c3d7"),
        new Asset("ggml-base-q5_1.bin",59707625,"422f1ae452ade6f30a004d7e5c6a43195e4433bc370bf23fac9cc591f01a8898"),
        new Asset("ggml-tiny.bin",77691713,"be07e048e1e599ad46341c8d2a135645097a538221678b7acdd1b1919c6e1b21"),
        new Asset("ggml-base.bin",147951465,"60ed5bc3dd14eea856493d334349b405782ddcaf0028d4b5df4088345fba2efe"),
        GigaamSpeech.Model,
        new Asset("ggml-small-q5_1.bin",190085487,"ae85e4a935d7a567bd102fe55afc16bb595bdb618e11b2fc7591bc08120411bb"),
        new Asset("ggml-parakeet-tdt-0.6b-v3-q4_0.bin",355615679,"aa7fe2f5fb47d863ca23e8b1d490632d63a2599f515268b6d6bd656158dad45e"),
        ParakeetUltra.Model,
        new Asset("ggml-small.bin",487601967,"1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b"),
        new Asset("ggml-medium-q5_0.bin",539212467,"19fea4b380c3a618ec4723c3eef2eb785ffba0d0538cf43f8f235e7b3b34220f"),
        new Asset("ggml-large-v3-turbo-q5_0.bin",574041195,"394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2"),
        new Asset("ggml-parakeet-tdt-0.6b-v3-q8_0.bin",668757119,"4d64e9e96c2792186d072fde0034df0ad670cf680a2f53069052ead827fd600e"),
        new Asset("ggml-large-v3-q5_0.bin",1081140203,"d75795ecff3f83b5faa89d1900604ad8c780abd5739fae406de19f23ecd98ad1")
    };
    internal static Asset EngineFor(Asset model)
    {
        if(model!=null && model.Ultra)return ParakeetUltra.Engine;
        return model!=null && model.Gigaam ? GigaamSpeech.Engine : Engine;
    }
    internal static void RejectLink(string path)
    {
        if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)
            throw new InvalidDataException("Ссылка в папке моделей. Подключение отклонено.");
    }
    internal static void Extract(string archive, string work,bool parakeet=false,
        System.Threading.CancellationToken stop=default(System.Threading.CancellationToken))
    {
        using (var input = Engine.OpenVerified(archive,stop)) {
            using (var zip = new System.IO.Compression.ZipArchive(input)) {
                foreach (var entry in zip.Entries) {
                    stop.ThrowIfCancellationRequested();
                    if (entry.FullName != "Release/" + entry.Name ||
                        !(entry.Name == (parakeet?"parakeet-cli.exe":"whisper-cli.exe") || entry.Name == (parakeet?"parakeet.dll":"whisper.dll") || entry.Name == "ggml.dll" ||
                          entry.Name == "ggml-base.dll" || System.Text.RegularExpressions.Regex.IsMatch(entry.Name, @"^ggml-cpu-[a-z0-9]+\.dll$"))) continue;
                    using (var src = entry.Open())
                    using (var dest = new FileStream(Path.Combine(work,entry.Name),FileMode.CreateNew,FileAccess.Write))
                        src.CopyTo(dest);
                }
            }
        }
    }
    // Polyphase conversion avoids folding high frequency microphone noise into
    // speech. Compute coefficients once per fractional offset, never per sample.
    static double[][] Filters(int rate,int phases,int radius)
    {
        var result=new double[phases][];
        double cutoff=Math.Min(1,16000.0/rate)*.91;
        for(int p=0;p<phases;p++)
        {
            double sum=0;
            var weights=result[p]=new double[2*radius+1];
            for(int j=-radius;j<=radius;j++)
            {
                double x=j-p/(double)phases;
                if(Math.Abs(x)>=radius)continue;
                double sinc=x==0?cutoff:Math.Sin(Math.PI*x*cutoff)/(Math.PI*x);
                double window=.5+.5*Math.Cos(Math.PI*x/radius);
                sum+=(weights[radius+j]=sinc*window);
            }
            for(int j=0;j<weights.Length;j++)weights[j]/=sum;
        }
        return result;
    }
    internal static byte[] Wave(byte[] pcm,int count,int rate=48000,
        System.Threading.CancellationToken stop=default(System.Threading.CancellationToken))
    {
        stop.ThrowIfCancellationRequested();
        if(rate<8000 || rate>96000 || pcm==null || count<0 || count>pcm.Length || (count&1)!=0 ||
            count>240*rate)throw new InvalidDataException("Неполная запись.");
        int samples=count/2,length=(int)((long)samples*16000/rate)*2;
        var output=new byte[44+length];
        using (var ms=new MemoryStream(output,true))
        using (var writer=new BinaryWriter(ms)) {
            writer.Write(Encoding.ASCII.GetBytes("RIFF")); writer.Write(length+36);
            writer.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); writer.Write(16); writer.Write((short)1); writer.Write((short)1);
            writer.Write(16000); writer.Write(32000); writer.Write((short)2); writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data")); writer.Write(length);
        }
        if(rate==16000){Buffer.BlockCopy(pcm,0,output,44,length);return output;}
        int gcd=rate,d=16000;
        while(d!=0){int rest=gcd%d;gcd=d;d=rest;}
        int phases=Math.Min(640,16000/gcd);
        int radius=Math.Max(8,(rate*8+15999)/16000);
        var filters=Filters(rate,phases,radius);
        try
        {
            long position=0;
            for(int i=44;i<output.Length;i+=2,position+=rate)
            {
                if((i&4095)==44)stop.ThrowIfCancellationRequested();
                int centre=(int)(position/16000);
                double[] weights=filters[(int)(position%16000)*phases/16000];
                double value=0;
                for(int j=0;j<weights.Length;j++)
                {
                    int k=centre+j-radius;
                    if(k<0)k=0;else if(k>=samples)k=samples-1;
                    k*=2;
                    value+=weights[j]*unchecked((short)(pcm[k]|pcm[k+1]<<8));
                }
                int sample=(int)Math.Max(short.MinValue,Math.Min(short.MaxValue,Math.Round(value)));
                output[i]=unchecked((byte)sample);output[i+1]=unchecked((byte)(sample>>8));
            }
            return output;
        }
        catch{Array.Clear(output,0,output.Length);throw;}
    }
    internal static string Arguments(Asset model,string lang)
    {
        if(!Models.Contains(model) || model.Gigaam || model.Ultra || !Languages.Contains(lang))throw new InvalidDataException("Выберите модель и язык.");
        // In b5907, stdin also sets output-file to "-". Without -otxt this
        // exits successfully but prints no transcript to stdout.
        return "-m ..\\"+model.Name+" -f - -np"+(model.Parakeet?"":" -l "+lang+" -nt -otxt -of -");
    }
    internal static readonly string[] Languages={"ru","auto","en","uk","de","fr","es","it","pl","pt","tr","ja","zh","ko","nl","cs","fi","sv"};
    internal static string Run(string folder, Asset model, string lang, byte[] wav, System.Threading.CancellationToken stop)
    {
        stop.ThrowIfCancellationRequested();
        if(model!=null && model.Ultra) return ParakeetUltra.Run(folder,wav,stop);
        if(model!=null && model.Gigaam) return GigaamSpeech.Run(folder,wav,stop);
        string arguments=Arguments(model,lang);
        RejectLink(folder);
        string work=Path.Combine(folder,Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try {
            string path=Path.Combine(folder, model.Name);
            using (var input=model.OpenVerified(path,stop)) {
                stop.ThrowIfCancellationRequested();
                Extract(Path.Combine(folder,Engine.Name),work,model.Parakeet,stop);
                string exe=model.Parakeet?"parakeet-cli.exe":"whisper-cli.exe";
                var info=new ProcessStartInfo(Path.Combine(work,exe),arguments){
                    WorkingDirectory=work, UseShellExecute=false, CreateNoWindow=true,
                    RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true, StandardOutputEncoding=Encoding.UTF8
                };
                info.EnvironmentVariables["PATH"]=Environment.SystemDirectory;
                info.EnvironmentVariables.Remove("GGML_BACKEND_PATH");
                info.EnvironmentVariables.Remove("WHISPER_ARG_DEVICE");
                info.EnvironmentVariables.Remove("PARAKEET_ARG_DEVICE");
                stop.ThrowIfCancellationRequested();
                using (var process=Process.Start(info))
                using (var timer=System.Threading.CancellationTokenSource.CreateLinkedTokenSource(stop)) {
                    timer.CancelAfter(180000);
                    using (timer.Token.Register(delegate { try { if(!process.HasExited) process.Kill(); } catch(InvalidOperationException) {} catch(System.ComponentModel.Win32Exception e) { Trace.TraceError("Whisper stop: "+e.NativeErrorCode); } })) {
                        try {
                            var output=process.StandardOutput.ReadToEndAsync();
                            var errors=process.StandardError.ReadToEndAsync();
                            process.StandardInput.BaseStream.Write(wav,0,wav.Length);
                            process.StandardInput.Close();
                            process.WaitForExit();
                            stop.ThrowIfCancellationRequested();
                            if (timer.IsCancellationRequested) throw new TimeoutException("Время распознавания истекло.");
                            string log=errors.GetAwaiter().GetResult();
                            if(process.ExitCode!=0 || log.IndexOf("error:",StringComparison.OrdinalIgnoreCase)>=0)
                                throw new IOException("Сбой "+model.Title+". Проверьте пакет Visual C++ x64 и доступную память.");
                            return output.GetAwaiter().GetResult().Trim();
                        } finally {
                            if (!process.HasExited) { process.Kill(); process.WaitForExit(1000); }
                        }
                    }
                }
            }
        } finally { Directory.Delete(work,true); }
    }
}
