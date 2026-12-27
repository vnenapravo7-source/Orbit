using System;
using System.IO;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Collections.Generic;
using System.Threading;
using Map = System.Collections.Generic.Dictionary<string, object>;

partial class Tool
{
    // One bounded exchange at a time; the previous costume stays visible
    // until every layer has arrived. Run only on a background worker.
    void ReadLayers(Map source,Dictionary<string,Bitmap> images)
    {
        long pixels=0;
        var webp=new List<KeyValuePair<string,string>>();
        foreach(var entry in source)
        {
            if(stopping)throw new OperationCanceledException();
            string uri=(string)((Map)entry.Value)["dataUrl"];
            if(uri.StartsWith("data:image/webp;",StringComparison.OrdinalIgnoreCase))
            {
                webp.Add(new KeyValuePair<string,string>(entry.Key,uri));
                continue;
            }
            AddLayer(images,entry.Key,DecodeLayer(uri),ref pixels);
        }
        if(webp.Count==0)return;
        int pid;
        if(!Int32.TryParse(Environment.GetCommandLineArgs().ElementAtOrDefault(1),out pid))
            throw new InvalidOperationException("Для WebP включите модуль из каталога sTools.");
        var start=new ProcessStartInfo(HostPath(pid),"--decode-webp-layers") {
            UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardInput=true
        };
        using(var process=Process.Start(start))
        {
            int expired=0;
            var clock=Stopwatch.StartNew();
            using(var watchdog=new System.Threading.Timer(delegate {
                if(!stopping && clock.ElapsedMilliseconds<20000)return;
                Interlocked.Exchange(ref expired,1);
                try {if(!process.HasExited)process.Kill();}
                catch(InvalidOperationException) { /* Already exited or disposed. */ }
                catch(System.ComponentModel.Win32Exception e) {Trace.TraceError(e.Message);}
            },null,150,150))
            {
                try
                {
                    using(var output=new BinaryWriter(process.StandardInput.BaseStream))
                    using(var input=new BinaryReader(process.StandardOutput.BaseStream))
                    {
                        output.Write(webp.Count);
                        foreach(var entry in webp)
                        {
                            if(stopping)throw new OperationCanceledException();
                            byte[] bytes=Inline(entry.Value);
                            output.Write(bytes.Length);
                            output.Write(bytes);
                            output.Flush();
                            AddLayer(images,entry.Key,ReadWebPPixels(input),ref pixels);
                        }
                    }
                    if(!process.WaitForExit(2000) || process.ExitCode!=0)
                        throw new IOException("Не удалось загрузить слои модели.");
                }
                catch(IOException)
                {
                    if(stopping)throw new OperationCanceledException();
                    if(Volatile.Read(ref expired)!=0)throw new TimeoutException("Превышено время загрузки модели.");
                    throw;
                }
                finally
                {
                    if(!process.WaitForExit(200))
                    {
                        try {process.Kill();}
                        catch(InvalidOperationException){ /* Already exited. */ }
                    }
                }
            }
        }
    }
    static void AddLayer(Dictionary<string,Bitmap> images,string key,Bitmap frame,ref long pixels)
    {
        images.Add(key,frame);
        pixels+=(long)frame.Width*frame.Height;
        if(frame.Width>2048 || frame.Height>2048 || pixels>24000000)
            throw new IOException("Слишком большие слои");
    }
}
