using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

static class ProTests
{
    static int checks;
    static void Check(bool test,string why)
    {
        checks++;
        if(!test)throw new Exception(why);
    }
    static void Nvidia()
    {
        var target=RtxPackage.Match("NVIDIA GeForce RTX 5080");
        Check(target!=null && target.Series=="50" && target.Url.EndsWith("_blackwell.exe") &&
            target.Bytes==783058432L,"RTX 5080 Blackwell installer");
        foreach(string value in new[]{"RTX 5090 Laptop GPU","RTX 5060 Ti","RTX5070Ti","RTX 5050"})
            Check(RtxPackage.Match(value)==target,"RTX 50 Series "+value);
        foreach(string value in new[]{"RTX 4080 SUPER","RTX 3070","RTX 2080 Ti"})
            Check(RtxPackage.Match(value).Series==value.Substring(4,2),"RTX series "+value);
        foreach(string value in new[]{"RTX 5000 Ada","NVIDIA RTX PRO 5000","RTX A5000","GTX 1080",
            "Intel UHD Graphics","RTX 50809","RTX 6090",null})
            Check(RtxPackage.Match(value)==null,"no invented package "+value);
        foreach(var package in RtxPackage.Packages)
            Check(new Uri(package.Url).Host=="international.download.nvidia.com" && package.Url.StartsWith("https://"),
                "official NVIDIA host "+package.Series);
        foreach(string path in new[]{@"\\share\SDK",@"\\?\C:\SDK",@"C:\",@"C:\Windows\..\SDK","C:relative",
            "relative","/tmp/mock",@"C:\SDK:other","",null})
            Check(!NvidiaSupport.LocalPath(path),"invalid driver path "+path);
        Check(NvidiaSupport.LocalPath(@"D:\NVIDIA Corporation\NVIDIA Video Effects\"),"local drive with spaces");
        Check(NvidiaSupport.Cause(-19).Contains("драйвер") && NvidiaSupport.Cause(-10).Contains("пакет") &&
            NvidiaSupport.Cause(-102).Contains("памяти"),"distinguish CUDA driver, models and VRAM");
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return;
        string root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        string models=Path.Combine(root,"models");
        Directory.CreateDirectory(models);
        try
        {
            Func<NvidiaSupport> check=()=>NvidiaSupport.Inspect(new[]{null,".",root});
            Check(check().Ready==Effect.None,"empty runtime");
            File.WriteAllText(Path.Combine(root,NvidiaSupport.Images),"fixture");
            Check(check().Hint.Contains(NvidiaSupport.Video),"report first missing DLL");
            File.WriteAllText(Path.Combine(root,NvidiaSupport.Video),"fixture");
            Check(check().Ready==Effect.NvidiaScale,"upscale alone does not require the SR and AR models");
            File.WriteAllText(Path.Combine(models,"SR_fake.txt"),"wrong file type");
            File.WriteAllText(Path.Combine(models,"AR-agg-100.engine.trtpkg"),"");
            Check(check().Ready==Effect.NvidiaScale,"reject placeholders");
            File.WriteAllText(Path.Combine(models,"SR_2x_agg_100.engine.trtpkg"),"test only");
            Check(check().Supports(Effect.NvidiaSuper) && !check().Supports(Effect.NvidiaClean),"one model installed");
            File.WriteAllText(Path.Combine(models,"AR-agg-100.engine.trtpkg"),"test only");
            var ready=NvidiaSupport.Inspect(new[]{models,root+"\\",root});
            Check(ready.Supports(CameraAssets.Maxine) && ready.Folder==root,"non-standard installation in HKLM");
            File.WriteAllText(Path.Combine(root,NvidiaSupport.Images),"");
            Check(check().Ready==Effect.None,"incomplete DLL");
        }
        finally{Directory.Delete(root,true);}
    }
    static void Basic()
    {
        Nvidia();
        var hd=new Size(1280,720);var fhd=new Size(1920,1080);
        var qhd=new Size(2560,1440);var uhd=new Size(3840,2160);
        Check(Maxine.Output(Effect.NvidiaSuper,hd,qhd)==qhd,"720 to 2K");
        Check(Maxine.Output(Effect.NvidiaSuper,fhd,uhd)==uhd,"1080 to 4K");
        Check(Maxine.Output(Effect.NvidiaClean|Effect.NvidiaSuper,hd,fhd)==fhd,"AR and SR");
        Check(Maxine.Output(Effect.NvidiaScale,fhd,qhd)==qhd,"arbitrary scale");
        bool caught=false;
        try{Maxine.Output(Effect.NvidiaClean,qhd,qhd);}catch(NotSupportedException){caught=true;}
        Check(caught,"unsupported RTX input must be reported");
        foreach(var mode in new[]{Effect.EspcnFast,Effect.NvidiaScale,Effect.Raisr,Effect.Upscale})
            Check(CameraAssets.Toggle(CameraAssets.LiveScale|Effect.Framing,mode,true)==(mode|Effect.Framing),"one live scale");
        Check(FrameProbe.Changed(new byte[15],new byte[15])==0,"equal frames");
    }
    static Bitmap Synthetic(int seed)
    {
        var image=new Bitmap(84,58);
        var rand=new Random(seed);
        for(int y=0;y<image.Height;y++)
        for(int x=0;x<image.Width;x++)
        {
            int v=62+(x>=42?67:0)+(y/12)*7;
            int value=v+(seed==0?0:rand.Next(-30,31));
            image.SetPixel(x,y,Color.FromArgb(value+3,value,value-8));
        }
        return image;
    }
    static double Error(Bitmap a,Bitmap b)
    {
        double n=0;
        for(int y=0;y<a.Height;y++)
        for(int x=0;x<a.Width;x++)n+=Math.Abs(a.GetPixel(x,y).G-b.GetPixel(x,y).G);
        return n/a.Width/a.Height;
    }
    static int Diff(Bitmap a,Bitmap b)
    {
        int result=0;
        for(int y=0;y<a.Height;y++)
        for(int x=0;x<a.Width;x++)
            if(a.GetPixel(x,y).ToArgb()!=b.GetPixel(x,y).ToArgb())result++;
        return result;
    }
    static void Video(string dir)
    {
        var frames=Enumerable.Range(1,5).Select(Synthetic).ToArray();
        try
        {
            using(var expected=Synthetic(0))
            using(var clean=new TemporalNet(dir,false,Console.WriteLine))
            using(var result=clean.Apply(frames,100,18,()=>false))
            {
                double old=Error(frames[2],expected),now=Error(result,expected);
                Console.WriteLine("FastDVDnet MAE {0:0.00} -> {1:0.00}",old,now);
                Check(now<old*.72 && result.Size==expected.Size,"denoise on 5 CPU frames");
                bool aborted=false;
                try{using(clean.Apply(frames,100,18,()=>true)){}}
                catch(OperationCanceledException){aborted=true;}
                Check(aborted,"temporal cancellation");
            }
        }
        finally{foreach(var frame in frames)frame.Dispose();}
        using(var engine=new SuperResolution(Console.WriteLine))
        using(var synthetic=Synthetic(0))
        using(var clean=FrameOps.Scale(synthetic,new Size(320,180),false))
        {
            var config=new CameraOptions{ModelFolder=dir,Features=Effect.Dvd,Strength=100,Report=new QualityReport(),
                FrameBudgetMs=0,QualityTier=2};
            for(int i=0;i<5;i++)
            {
                Bitmap shot=(Bitmap)clean.Clone();
                try
                {
                    if(i==4)using(var g=Graphics.FromImage(shot))g.Clear(Color.Black);
                    engine.Process(ref shot,config);
                    var q=config.Report.Current;
                    if(i<4)Check(q.Waiting==Effect.Dvd,"waiting for temporal context");
                    else Check(q.Reduced==Effect.Dvd && q.Applied==Effect.Dvd && q.Failed==0 && q.Paused==0 &&
                        shot.GetPixel(220,100).R==0,"fast mode runs temporal model without replaying prior scene");
                }
                finally{shot.Dispose();}
            }
        }
    }
    static void Effects(string dir)
    {
        foreach(var id in new[]{Effect.Noise,Effect.Detail,Effect.Deblock,Effect.Motion,Effect.Night,
                                Effect.Upscale,Effect.EspcnFast,Effect.EspcnFine,Effect.Raisr,Effect.None})
        using(var pass=new SuperResolution(Console.WriteLine))
        using(var original=Synthetic(7))
        {
            var o=new CameraOptions{ModelFolder=dir,Features=id,PrioritizeQuality=true,
                TargetHeight=CameraAssets.Has(CameraAssets.LiveScale,id)?1080:0,Strength=100,Report=new QualityReport()};
            var frame=(Bitmap)original.Clone();
            try
            {
                pass.Process(ref frame,o);
                var actual=o.Report.Current;
                Check(actual!=null && actual.Failed==0 && actual.Paused==0 && actual.Waiting==0 && actual.Applied==id,"applied "+id);
                if(id==Effect.None){Check(Diff(original,frame)==0,"disabled identical");continue;}
                int changes=actual.Changes[id];
                Console.WriteLine("{0}: {1}% sample points changed, CPU {2:0.0} ms cold",id,changes,actual.Ms);
                Check(changes>0,"pixel change "+id);
                Check(frame.Size==FrameOps.Fit(original.Size,o.TargetHeight),"target "+id);
            }
            finally{frame.Dispose();}
        }
    }
    static int Luma(Bitmap source,int x,int y)
    {
        var pixel=source.GetPixel(x,y);
        return (77*pixel.R+150*pixel.G+29*pixel.B+128)>>8;
    }
    static double Mse(Bitmap source,Bitmap target)
    {
        Check(source.Size==target.Size,"same size for reference and test");
        long total=0,n=0;
        for(int y=8;y<source.Height-8;y++)
        for(int x=8;x<source.Width-8;x++)
        {
            long delta=Luma(source,x,y)-Luma(target,x,y);
            total+=delta*delta;n++;
        }
        return total/(double)n;
    }
    static Bitmap Degrade(Bitmap original,Effect id)
    {
        if(id==Effect.Deblock)
        {
            using(var bytes=new MemoryStream())
            using(var options=new EncoderParameters(1))
            {
                options.Param[0]=new EncoderParameter(System.Drawing.Imaging.Encoder.Quality,26L);
                original.Save(bytes,ImageCodecInfo.GetImageEncoders().Single(c=>c.MimeType=="image/jpeg"),options);
                bytes.Position=0;
                using(var loaded=new Bitmap(bytes))return FrameOps.Scale(loaded,original.Size,false);
            }
        }
        var rng=new Random(8453);
        int w=original.Width,h=original.Height;
        var bitmap=new Bitmap(w,h);
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            int v=Luma(original,x,y);
            if(id==Effect.Noise)v+=rng.Next(-21,22);
            if(id==Effect.Night)v=(int)(.76*v*v/255+.5);
            if(id==Effect.Motion || id==Effect.Detail)
            {
                int z=id==Effect.Motion?2:1,rows=id==Effect.Motion?0:1;
                int sum=0,count=0;
                for(int j=-rows;j<=rows;j++)
                for(int i=-z;i<=z;i++)
                {
                    sum+=Luma(original,FrameOps.Clamp(x+i,w-1),FrameOps.Clamp(y+j,h-1));
                    count++;
                }
                double mix=id==Effect.Motion?.9:.72;
                v=(int)Math.Round((1-mix)*v+mix*sum/count);
            }
            v=FrameOps.Clamp(v,255);
            bitmap.SetPixel(x,y,Color.FromArgb(v,v,v));
        }
        return bitmap;
    }
    // Compare with the clean reference. Mere pixel changes, or extra pixels
    // from a regular resize, do not demonstrate improved restoration.
    static void Accuracy(string dir)
    {
        var regressions=new List<string>();
        using(var input=new Bitmap(Path.Combine(dir,"astronaut.png")))
        using(var clean=input.Clone(new Rectangle(118,20,288,240),PixelFormat.Format32bppArgb))
        {
            foreach(var id in new[]{Effect.Noise,Effect.Detail,Effect.Deblock,Effect.Motion,Effect.Night})
            using(var degraded=Degrade(clean,id))
            using(var model=new ResolutionKernel(id,2,degraded.Width,degraded.Height,dir,false))
            using(var recovered=model.Apply(degraded,100,()=>false))
            {
                double baseline=Mse(clean,degraded),final=Mse(clean,recovered);
                Console.WriteLine("{0} Y RMSE {1:0.000} -> {2:0.000}",id,Math.Sqrt(baseline),Math.Sqrt(final));
                Check(final<baseline,"reconstruction must improve "+id);
            }
            foreach(int k in new[]{3,4})
            using(var low=FrameOps.Scale(clean,new Size(clean.Width*2/k,clean.Height*2/k),true))
            using(var baseline=FrameOps.Scale(low,clean.Size,false))
            foreach(var id in k==3?new[]{Effect.Upscale,Effect.Raisr}:
                new[]{Effect.Upscale,Effect.EspcnFast,Effect.EspcnFine,Effect.Raisr})
            {
                Bitmap result;
                if(id==Effect.Upscale)
                    using(var model=new ResolutionKernel(id,k,low.Width,low.Height,dir,false))
                        result=model.Apply(low,100,()=>false);
                else if(id==Effect.Raisr)
                    using(var model=new Raisr(dir,low.Size,k))result=model.Scale(low,100,()=>false);
                else using(var model=new Espcn(dir,id,false,low.Size))result=model.Scale(low,100,()=>false);
                using(result)
                {
                    double before=Mse(clean,baseline),after=Mse(clean,result);
                    Console.WriteLine("{0} x{1} Y RMSE {2:0.000} -> {3:0.000}",id,k*.5,Math.Sqrt(before),Math.Sqrt(after));
                    if(!(after<before))regressions.Add(id+" x"+(k*.5));
                }
            }
        }
        Check(regressions.Count==0,"scaling must improve on bilinear at the same size, failed "+String.Join(", ",regressions));
    }
    static void Benchmark(string dir)
    {
        using(var input=new Bitmap(Path.Combine(dir,"astronaut.png")))
        foreach(int h in new[]{720,1080})
        using(var hd=FrameOps.Scale(input,new Size(h*16/9,h),true))
        foreach(var mode in new[]{Effect.Noise,Effect.Detail,Effect.Upscale,Effect.EspcnFast,Effect.Raisr})
        using(var engine=new SuperResolution(Console.WriteLine))
        {
            var o=new CameraOptions{ModelFolder=dir,Features=mode,Strength=85,Report=new QualityReport(),
                TargetHeight=CameraAssets.Has(CameraAssets.LiveScale,mode)?2*h:0,FrameBudgetMs=18};
            byte[] baseline=FrameProbe.Reference(hd,FrameOps.Fit(hd.Size,o.TargetHeight));
            int live=0;
            for(int i=0;i<6;i++)
            {
                if(i==3)
                {
                    o=new CameraOptions{ModelFolder=dir,Features=mode,Strength=o.Strength,Report=o.Report,
                        TargetHeight=o.TargetHeight,FrameBudgetMs=18,PrioritizeQuality=true};
                }
                var frame=(Bitmap)hd.Clone();
                try
                {
                    engine.Process(ref frame,o);
                    var q=o.Report.Current;
                    int changed=FrameProbe.Changed(baseline,FrameProbe.Read(frame));
                    Console.WriteLine("{0} {1} {2} {3:0.0}ms applied {4} paused {5} | {6}x{7} changed {8}%",
                        mode,o.PrioritizeQuality?"full":"fps",i,q.Ms,q.Applied,q.Paused,q.Width,q.Height,changed);
                    Check(q.Failed==0 && frame.Size==FrameOps.Fit(hd.Size,o.TargetHeight),"live HD dimensions");
                    if((q.Applied&mode)!=0)Check(changed>0,"reported but no output change at "+h+"p for "+mode);
                    if(o.PrioritizeQuality)Check(q.Applied==mode && q.Paused==0,"quality always processes "+mode);
                    if(!o.PrioritizeQuality && (q.Applied&mode)!=0)live++;
                }
                finally{frame.Dispose();}
            }
            Check(live>0,"FPS mode never executed "+mode);
        }
    }
    static void Live(string dir)
    {
        using(var input=new Bitmap(Path.Combine(dir,"astronaut.png")))
        using(var source=FrameOps.Scale(input,input.Size,true))
        using(var engine=new SuperResolution(Console.WriteLine))
        {
            var o=new CameraOptions{ModelFolder=dir,Strength=90,PrioritizeQuality=true,LightPerson=true,
                Features=Effect.Framing|Effect.VideoMatte|Effect.Relight,Report=new QualityReport()};
            var watch=Stopwatch.StartNew();
            int withMask=0,withFace=0,litPortraits=0;
            int count=0;
            while(watch.ElapsedMilliseconds<44000 && litPortraits<5)
            {
                var frame=(Bitmap)source.Clone();
                try
                {
                    o.Mask=engine.RefineMask(frame,o,null);
                    if(o.Mask!=null)withMask++;
                    engine.Process(ref frame,o);
                    count++;
                    var q=o.Report.Current;
                    Check(q!=null && q.Failed==0 && q.Paused==0,"live pipeline");
                    if(!q.Face.IsEmpty)withFace++;
                    if(CameraAssets.Has(q.Applied,Effect.Relight) &&
                        CameraAssets.Has(q.Applied,Effect.Framing) && o.Mask!=null)
                    {
                        litPortraits++;
                        Check(FrameProbe.Changed(FrameProbe.Read(frame),FrameProbe.Read(source))>1,"real portrait output");
                    }
                }
                finally{frame.Dispose();}
                Thread.Sleep(29);
            }
            Console.WriteLine("Live: {0} frames; {1} mattes, {2} faces, {3} full combinations; {4} ms",
                count,withMask,withFace,litPortraits,watch.ElapsedMilliseconds);
            Check(withMask>0 && withFace>0 && litPortraits==5,"simultaneous face, RVM, configurable light");
            o.Hidden=true;
            var closing=(Bitmap)source.Clone();
            try{engine.Process(ref closing,o);Check(o.Report.Current==null,"hidden clears portrait data");}
            finally{closing.Dispose();}
        }
    }
    [STAThread] static void Main(string[] args)
    {
        if(args.SequenceEqual(new[]{"--check-rtx"})){Environment.ExitCode=NvidiaProbe.Worker();return;}
        Basic();
        if(args.SequenceEqual(new[]{"--rtx"}))
        {
            string message=NvidiaProbe.Run(System.Windows.Forms.Application.ExecutablePath,CancellationToken.None);
            Check(message.StartsWith("Все 3"),message);
        }
        if(args.Length>=2 && args[0]=="--models")
        {
            var folder=args[1];
            if(args.Length<3 || args[2]=="effects")Effects(folder);
            if(args.Length<3 || args[2]=="video")Video(folder);
            if(args.Length<3 || args[2]=="live")Live(folder);
            if(args.Length==3 && args[2]=="bench")Benchmark(folder);
            if(args.Length<3 || args[2]=="accuracy")Accuracy(folder);
        }
        Console.WriteLine("Professional camera checks: "+checks);
    }
}
