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
    static IEnumerable<Bitmap> Frames(int n)
    {
        using(var image=new Bitmap(4,4))
        for(int i=1;i<=n;i++)
        {
            image.SetPixel(0,0,Color.FromArgb(i,0,0));yield return image;
        }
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
        foreach(int r in new[]{1,2})
        for(int n=0;n<12;n++)
        {
            int read=0,outIndex=0;
            foreach(var frame in TemporalSequence.Window(Frames(n),r,a=>{
                read++;
                Check(a.Length==2*r+1,"window shape");
                for(int j=-r;j<=r;j++)
                    Check(a[j+r].GetPixel(0,0).R==Math.Min(n,Math.Max(1,read+j)),"replicate frames");
                return (Bitmap)a[r].Clone();
            }))Check(frame.GetPixel(0,0).R==++outIndex,"center order");
            Check(read==n && outIndex==n,"clip duration");
        }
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
        Check(CameraAssets.Toggle(Effect.Beauty,Effect.BeautyFine,true)==Effect.BeautyFine,"one retouch");
        var p=new PortraitRecipe(new[]{-5,200},true);
        Check(p.Side==512 && p.Values[0]==0 && p.Values[1]==100 && p.Values.Length==14,"profile bounds");
        var roi=new FaceRegion(hd,new RectangleF(.2f,.2f,.3f,.4f),new[]{new PointF(.2f,.3f),new PointF(.4f,.42f)});
        var center=roi.Project(new[]{.5f,.5f,0f},hd);
        Check(Math.Abs(center[0]-.35)<.0001 && Math.Abs(center[1]-.392)<.0001,"normalized projection");
        Check(!roi.Fits(new FaceRegion(hd,new RectangleF(.75f,.6f,.2f,.3f),null)),"old face rejected");
        Check(FrameProbe.Changed(new byte[15],new byte[15])==0,"equal frames");
        using(var src=new Bitmap(16,16))
        {
            using(var g=Graphics.FromImage(src))g.Clear(Color.FromArgb(224,78,144));
            var buf=roi.Read(src,128);
            Check(buf[0]==224 && buf[1]==78 && buf[2]==144,"crop RGB + edge padding");
            var rgb=FaceAnalysis.Tensor(buf,128,64,true);
            Check(Math.Abs(rgb[0]-(224/127.5-1))<.0001 && Math.Abs(rgb[4096]-(78/127.5-1))<.0001,"NCHW");
        }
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
            using(var clean=new TemporalNet(dir,false,false,Console.WriteLine))
            using(var result=clean.Apply(frames,100,18,0,()=>false))
            {
                double old=Error(frames[2],expected),now=Error(result,expected);
                Console.WriteLine("FastDVDnet MAE {0:0.00} -> {1:0.00}",old,now);
                Check(now<old*.72 && result.Size==expected.Size,"denoise on 5 CPU frames");
                bool aborted=false;
                try{using(clean.Apply(frames,100,18,0,()=>true)){}}
                catch(OperationCanceledException){aborted=true;}
                Check(aborted,"temporal cancellation");
            }
            using(var model=new TemporalNet(dir,false,true,Console.WriteLine))
            using(var result=model.Apply(frames.Skip(1).Take(3).ToArray(),100,0,0,()=>false))
            using(var ordinary=FrameOps.Scale(frames[2],result.Size,true))
            {
                double diff=Error(result,ordinary);
                Console.WriteLine("RealBasicVSR {0} px, change vs interpolation {1:0.00}",result.Size,diff);
                Check(result.Size==new Size(336,232) && diff>.4 && diff<64,"three pictures to 4x");
            }
        }
        finally{foreach(var frame in frames)frame.Dispose();}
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
    static void Face(string dir)
    {
        using(var input=new Bitmap(Path.Combine(dir,"astronaut.png")))
        using(var source=FrameOps.Scale(input,input.Size,true))
        {
            var face=PortraitEngine.DetectFile(source,dir,false);
            Check(!face.IsEmpty,"YuNet portrait");
            var region=new FaceRegion(source.Size,face,null);
            Console.WriteLine("Detected face {0}",face);
            foreach(bool fine in new[]{false,true})
            using(var engine=new FaceAnalysis(dir,false,fine))
            {
                var look=new PortraitRecipe(PortraitRecipe.Presets[2],fine);
                var pixels=region.Read(source,look.Side);
                var sw=Stopwatch.StartNew();
                var map=engine.Analyze(region,pixels,look,()=>false);
                Check(map!=null && map.Mesh.Length==1434,"478 landmarks");
                Console.WriteLine("Retouch {0}px: {1} irises, {2} ms cold",look.Side,map.IrisCount,sw.ElapsedMilliseconds);
                Check(map.IrisCount==2,"eye analysis");
                using(var output=(Bitmap)source.Clone())
                {
                    map.Render(output,region,0);
                    Check(Diff(output,source)==0,"zero strength");
                    map.Render(output,region,1);
                    int n=Diff(output,source);
                    Console.WriteLine("Retouch changed pixels: "+n);
                    Check(n>300 && n<face.Width*face.Height*output.Width*output.Height*1.35,"localized retouch");
                    Check(output.GetPixel(0,0)==source.GetPixel(0,0),"background unchanged");
                }
                if(fine)continue;
                for(int i=0;i<6;i++)
                {
                    int[] values=(int[])PortraitRecipe.Presets[2].Clone();
                    for(int j=0;j<6;j++)values[j]=j==i?100:0;
                    var changed=engine.Analyze(region,pixels,new PortraitRecipe(values,false),()=>false);
                    using(var output=(Bitmap)source.Clone())
                    {
                        changed.Render(output,region,1);
                        int n=Diff(output,source);
                        Console.WriteLine("Isolated retouch channel {0}: {1} pixels",i,n);
                        Check(n>4,"channel "+i);
                    }
                }
            }
        }
    }
    static void Live(string dir)
    {
        using(var input=new Bitmap(Path.Combine(dir,"astronaut.png")))
        using(var source=FrameOps.Scale(input,input.Size,true))
        using(var engine=new SuperResolution(Console.WriteLine))
        {
            var o=new CameraOptions{ModelFolder=dir,Strength=90,PrioritizeQuality=true,LightPerson=true,
                Features=Effect.Framing|Effect.VideoMatte|Effect.Relight|Effect.Beauty,Report=new QualityReport()};
            var watch=Stopwatch.StartNew();
            int withMask=0,withFace=0,withSkin=0;
            int count=0;
            while(watch.ElapsedMilliseconds<44000 && withSkin<5)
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
                    if(CameraAssets.Has(q.Applied,Effect.Beauty) && CameraAssets.Has(q.Applied,Effect.Relight) &&
                        CameraAssets.Has(q.Applied,Effect.Framing) && o.Mask!=null)
                    {
                        withSkin++;
                        Check(FrameProbe.Changed(FrameProbe.Read(frame),FrameProbe.Read(source))>1,"real portrait output");
                    }
                }
                finally{frame.Dispose();}
                Thread.Sleep(29);
            }
            Console.WriteLine("Live: {0} frames; {1} mattes, {2} faces, {3} full combinations; {4} ms",
                count,withMask,withFace,withSkin,watch.ElapsedMilliseconds);
            Check(withMask>0 && withFace>0 && withSkin==5,"simultaneous face, RVM, configurable light, retouch");
            o.Hidden=true;
            var closing=(Bitmap)source.Clone();
            try{engine.Process(ref closing,o);Check(o.Report.Current==null,"hidden clears portrait data");}
            finally{closing.Dispose();}
        }
    }
    static void Clip(string dir,string root)
    {
        using(var codec=new Conversion(root))
        {
            if(!codec.Installed)codec.InstallArchive(Path.Combine(root,"ffmpeg.zip"));
            string input=Path.Combine(root,"shot.mp4"),dest=Path.Combine(root,"temporal-result.mp4");
            var o=new CameraOptions{ModelFolder=dir,Strength=100,Features=Effect.Dvd|Effect.RealVideo};
            Console.WriteLine(FileQuality.Save(input,dest,true,o,Console.WriteLine,codec,CancellationToken.None));
            Check(File.Exists(dest) && new FileInfo(dest).Length>1000,"temporal clip produced");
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
            if(args.Length<3 || args[2]=="face")Face(folder);
            if(args.Length<3 || args[2]=="live")Live(folder);
            if(args.Length==4 && args[2]=="clip")Clip(folder,args[3]);
        }
        Console.WriteLine("Professional camera checks: "+checks);
    }
}
