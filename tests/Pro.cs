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
    static void Basic()
    {
        foreach(var feature in new[]{Effect.Motion,Effect.Detail})
        {
            Check(CameraAssets.For(feature).Single()==CameraAssets.Model(feature,2),"kernel identity");
            foreach(int k in new[]{0,1,3,4})
            {
                bool bad=false;
                try{CameraAssets.Model(feature,k);}catch(ArgumentOutOfRangeException){bad=true;}
                Check(bad,"no download for unsupported format");
            }
        }
        foreach(var mode in new[]{Effect.Motion,Effect.Detail,Effect.Framing,Effect.VideoMatte})
            Check(CameraAssets.Toggle(Effect.Stabilize,mode,true)==(mode|Effect.Stabilize),"effect combination "+mode);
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
    static void Effects(string dir)
    {
        foreach(var id in new[]{Effect.Detail,Effect.Motion,Effect.None})
        using(var pass=new SuperResolution(Console.WriteLine))
        using(var original=Synthetic(7))
        {
            var o=new CameraOptions{ModelFolder=dir,Features=id,PrioritizeQuality=true,
                TargetHeight=0,Strength=100,Report=new QualityReport()};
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
        int w=original.Width,h=original.Height;
        var bitmap=new Bitmap(w,h);
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            int v=Luma(original,x,y);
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
        using(var input=new Bitmap(Path.Combine(dir,"astronaut.png")))
        using(var clean=input.Clone(new Rectangle(118,20,288,240),PixelFormat.Format32bppArgb))
        {
            foreach(var id in new[]{Effect.Detail,Effect.Motion})
            using(var degraded=Degrade(clean,id))
            using(var model=new ResolutionKernel(id,2,degraded.Width,degraded.Height,dir,false))
            using(var recovered=model.Apply(degraded,100,()=>false))
            {
                double baseline=Mse(clean,degraded),final=Mse(clean,recovered);
                Console.WriteLine("{0} Y RMSE {1:0.000} -> {2:0.000}",id,Math.Sqrt(baseline),Math.Sqrt(final));
                Check(final<baseline,"reconstruction must improve "+id);
            }
        }
    }
    static void Benchmark(string dir)
    {
        using(var input=new Bitmap(Path.Combine(dir,"astronaut.png")))
        foreach(int h in new[]{720,1080})
        using(var hd=FrameOps.Scale(input,new Size(h*16/9,h),true))
        foreach(var mode in new[]{Effect.Detail,Effect.Motion})
        using(var engine=new SuperResolution(Console.WriteLine))
        {
            var o=new CameraOptions{ModelFolder=dir,Features=mode,Strength=85,Report=new QualityReport(),
                TargetHeight=0,FrameBudgetMs=18};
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
            var o=new CameraOptions{ModelFolder=dir,Strength=90,PrioritizeQuality=true,Background=Backdrop.Blur,
                Features=Effect.Framing|Effect.VideoMatte,Report=new QualityReport()};
            var watch=Stopwatch.StartNew();
            int withMask=0,withFace=0,framedPortraits=0;
            int count=0;
            while(watch.ElapsedMilliseconds<44000 && framedPortraits<5)
            {
                var frame=(Bitmap)source.Clone();
                try
                {
                    var currentMask=engine.RefineMask(frame,o,null);
                    if(currentMask!=null)withMask++;
                    engine.Process(ref frame,o);
                    count++;
                    var q=o.Report.Current;
                    Check(q!=null && q.Failed==0 && q.Paused==0,"live pipeline");
                    if(!q.Face.IsEmpty)withFace++;
                    if(CameraAssets.Has(q.Applied,Effect.VideoMatte) &&
                        CameraAssets.Has(q.Applied,Effect.Framing) && currentMask!=null)
                    {
                        framedPortraits++;
                        Check(FrameProbe.Changed(FrameProbe.Read(frame),FrameProbe.Read(source))>1,"real portrait output");
                    }
                }
                finally{frame.Dispose();}
                Thread.Sleep(29);
            }
            Console.WriteLine("Live: {0} frames; {1} mattes, {2} faces, {3} full combinations; {4} ms",
                count,withMask,withFace,framedPortraits,watch.ElapsedMilliseconds);
            Check(withMask>0 && withFace>0 && framedPortraits==5,"simultaneous face framing and RVM");
            o.Hidden=true;
            var closing=(Bitmap)source.Clone();
            try{engine.Process(ref closing,o);Check(o.Report.Current==null,"hidden clears portrait data");}
            finally{closing.Dispose();}
        }
    }
    [STAThread] static void Main(string[] args)
    {
        Basic();
        if(args.Length>=2 && args[0]=="--models")
        {
            var folder=args[1];
            if(args.Length<3 || args[2]=="effects")Effects(folder);
            if(args.Length<3 || args[2]=="live")Live(folder);
            if(args.Length==3 && args[2]=="bench")Benchmark(folder);
            if(args.Length<3 || args[2]=="accuracy")Accuracy(folder);
        }
        Console.WriteLine("Professional camera checks: "+checks);
    }
}
