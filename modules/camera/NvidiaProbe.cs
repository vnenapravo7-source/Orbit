using System;
using System.IO;
using System.Text;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Linq;
using System.Collections.Generic;

// Test the same image transfers, models and native calls used by LiveScale.
// A native driver crash must not take down the camera settings or the hub.
static class NvidiaProbe
{
    const string Marker="STOOLS-RTX ";
    static readonly Effect[] effects={Effect.NvidiaSuper,Effect.NvidiaScale,Effect.NvidiaClean};
    static readonly string[] names={"Детали","Upscale","Очистка"};

    static void Check(Effect effect,Bitmap source)
    {
        Size size=effect==Effect.NvidiaClean?source.Size:new Size(2560,1440);
        using(var pipeline=new Maxine(effect,source.Size,size,1,1,55))
        using(var frame=pipeline.Process(source))
        {
            // Flat, well-separated test fields tolerate interpolation, colour
            // conversion and denoising but reject an empty or stale buffer.
            int y=size.Height/2;
            if(frame.Size!=size || frame.GetPixel(3*size.Width/4,y).G-frame.GetPixel(size.Width/4,y).G<80)
                throw new InvalidDataException("Пустой или искажённый кадр.");
        }
    }
    internal static int Worker()
    {
        int ok=0;
        var support=NvidiaSupport.Inspect();
        using(var pipe=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)){AutoFlush=true})
        using(var source=new Bitmap(1280,720,PixelFormat.Format32bppArgb))
        {
            using(var g=Graphics.FromImage(source))
            {
                g.Clear(Color.FromArgb(32,32,32));
                g.FillRectangle(Brushes.Gainsboro,640,0,640,720);
                g.DrawEllipse(Pens.Coral,450,190,360,360);
            }
            for(int i=0;i<effects.Length;i++)
            {
                string result;
                if(!support.Supports(effects[i]))result="нет файлов";
                else
                {
                    try{Check(effects[i],source);ok++;result="OK";}
                    catch(Exception ex)
                    {
                        result=ex.Message.Replace('\r',' ').Replace('\n',' ').Trim();
                        if(result.Length>215)result=result.Substring(0,212)+"…";
                    }
                }
                pipe.WriteLine(Marker+Convert.ToBase64String(Encoding.UTF8.GetBytes(names[i]+" · "+result)));
            }
        }
        return ok==effects.Length?0:1;
    }
    internal static string Run(string exe,CancellationToken cancel)
    {
        var info=new ProcessStartInfo(exe,"--check-rtx"){
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true
        };
        var results=new List<string>();
        using(var child=new Process{StartInfo=info})
        {
            cancel.ThrowIfCancellationRequested();
            child.OutputDataReceived+=delegate(object sender,DataReceivedEventArgs e)
            {
                if(e.Data==null || e.Data.Length>1200 || !e.Data.StartsWith(Marker,StringComparison.Ordinal))return;
                try
                {
                    string line=Encoding.UTF8.GetString(Convert.FromBase64String(e.Data.Substring(Marker.Length)));
                    if(results.Count<effects.Length && line.StartsWith(names[results.Count]+" · ",StringComparison.Ordinal))
                        results.Add(line);
                }
                catch(FormatException){/* Ignore unrelated driver output. Missing lines fail the test below. */}
            };
            child.Start();
            try
            {
                child.BeginOutputReadLine();
                var time=Stopwatch.StartNew();
                while(!child.WaitForExit(150))
                {
                    cancel.ThrowIfCancellationRequested();
                    if(time.ElapsedMilliseconds>60000)
                        throw new TimeoutException("Тест RTX не завершился за минуту. Проверьте драйвер NVIDIA.");
                }
                child.WaitForExit(); // drain async pipe callbacks
                if(results.Count!=effects.Length || (child.ExitCode!=0 && child.ExitCode!=1))
                    results.Add("Проверка прервалась ("+child.ExitCode+"). Обновите драйвер и пакет Video Effects.");
                else if(child.ExitCode==0 && results.All(s=>s.EndsWith(" · OK",StringComparison.Ordinal)))
                    return "Все 3 эффекта обработали тестовый кадр. Теперь включите нужные ниже.";
                return String.Join("\n",results);
            }
            finally
            {
                if(!child.HasExited)
                {
                    try{child.Kill();child.WaitForExit(1800);}
                    catch(InvalidOperationException){if(!child.HasExited)throw;}
                }
            }
        }
    }
}
