using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

// No webcam, ONNX files, GPU or network needed. --gpu explicitly enables
// D3D11 validation on Windows. The video frames and photo are synthetic.
static class BackgroundMotionTests
{
    static int checks;
    static void Check(bool success,string label)
    {
        if(!success)throw new Exception(label);
        checks++;
    }

    static Bitmap Image(int w,int h,Func<int,int,int> color)
    {
        var bitmap=new Bitmap(w,h,PixelFormat.Format32bppArgb);
        var bits=Pixels.Lock(bitmap,ImageLockMode.WriteOnly);
        try
        {
            var row=new int[w];
            for(int y=0;y<h;y++)
            {
                for(int x=0;x<w;x++)row[x]=unchecked((int)0xff000000)|color(x,y);
                Marshal.Copy(row,0,IntPtr.Add(bits.Scan0,y*bits.Stride),w);
            }
        }
        finally{bitmap.UnlockBits(bits);}
        return bitmap;
    }

    static PersonMask Mask(Bitmap old,int n,Func<int,int,int> alpha)
    {
        var mask=new PersonMask(47){HighSize=n,HighRes=new byte[n*n]};
        for(int y=0,p=0;y<n;y++)
        for(int x=0;x<n;x++,p++)mask.HighRes[p]=(byte)alpha(x,y);
        PortraitInference.RefreshAlpha(mask);
        var bits=Pixels.Lock(old,ImageLockMode.ReadOnly);
        try{mask.Reference=new BackgroundMotion.Reference(bits);}
        finally{old.UnlockBits(bits);}
        return mask;
    }

    // Opposite motion of the face and the hand. The thin tufts extend
    // above the ellipse so a global translation cannot pass this check.
    static int Part(double x,double y,double shift)
    {
        double u=x-.40-shift,v=y-.38+shift*.4;
        bool head=u*u/.0169+v*v/.04<=1;
        double px=x-.745+shift*1.15,py=y-.43+shift*.30;
        bool hand=px*px/.0025+py*py/.0064<=1;
        bool hair=Math.Abs(u)<.112 && v>-.255 && v<-.075 &&
                  Math.Abs(u+.002*Math.Cos(v*37))%.023<.006;
        return hair || (head && v<-.11)?2:hand?3:head?1:0;
    }
    static Bitmap Scene(int width,int height,double shift)
    {
        return Image(width,height,(x,y)=>{
            int part=Part((x+.5)/width,(y+.5)/height,shift);
            return part==0?0x305491:part==2?0x261d1b:0xde875d;
        });
    }

    static void Movement(int side)
    {
        const int w=641,h=363;
        var motion=new BackgroundMotion();
        var mixer=new BackdropMixer();
        using(var reference=Scene(w,h,0))
        {
            var old=Mask(reference,side,(x,y)=>Part((x+.5)/side,(y+.5)/side,0)>0?255:0);
            var original=(byte[])old.Matte.Clone();
            foreach(double step in new[]{.057,-.083,.022})
            using(var target=Scene(w,h,step))
            {
                var tracked=motion.Follow(target,old);
                Check(tracked!=null && tracked.Time==old.Time && tracked.Side==side,"age and geometry");
                long before=0,after=0,gone=0,trail=0,fingers=0,hand=0,strands=0,hair=0;
                for(int y=0,p=0;y<side;y++)
                for(int x=0;x<side;x++,p++)
                {
                    if(original[p]!=old.Matte[p])throw new Exception("inference buffer mutated");
                    int region=Part((x+.5)/side,(y+.5)/side,step);
                    int a=tracked.Matte[p],truth=region==0?0:255;
                    before+=Math.Abs(truth-original[p]);after+=Math.Abs(truth-a);
                    if(truth==0 && original[p]==255){gone+=255;trail+=a;}
                    if(region==3){fingers+=255;hand+=a;}
                    if(region==2){strands+=255;hair+=a;}
                }
                Console.WriteLine("Matte {0}, shift {1:P1}, error {2:P1} of baseline, trail {3:P1}, hand {4:P1}, hair {5:P1}",
                    side,step,(double)after/before,(double)trail/gone,(double)hand/fingers,(double)hair/strands);
                Check(before>0 && after<before*.28,"motion improves current-frame opacity");
                Check(gone>0 && trail<gone*.12,"no stale outline");
                Check(fingers>0 && hand>fingers*.84,"independently moving hand");
                Check(strands>0 && hair>strands*.72,"hair supported by colour evidence");
                mixer.Apply(target,Backdrop.Remove,tracked,null,0);
                Check(target.GetPixel(0,0).ToArgb()==0,"no hidden RGB");
                Check(target.GetPixel((int)((.745-step*1.15)*w),(int)((.43-step*.3)*h)).A>230,
                    "row cache follows every frame, including direction changes");
            }
        }
    }

    static void Fallback()
    {
        var tracking=new BackgroundMotion();
        using(var original=Image(384,384,(x,y)=>x>=96 && x<172?0x767676:0x6a6a6a))
        using(var moved=Image(384,384,(x,y)=>x>=135 && x<211?0x767676:0x6a6a6a))
        {
            var source=Mask(original,384,(x,y)=>x>=96 && x<172?255:0);
            var fresh=Mask(moved,384,(x,y)=>x>=135 && x<211?255:0);
            var only=tracking.Follow(moved,source);
            Check(only.Matte[115]==255 && only.Matte[194]==0,"colour ambiguity preserves the model");
            fresh.Reference.Tick=Environment.TickCount;
            source.Reference.Tick=unchecked(fresh.Reference.Tick-110);
            var better=tracking.Follow(moved,source,fresh);
            Check(better.Matte[115]==0 && better.Matte[194]==255,"fresh semantic support for low contrast");
            fresh.Reference.Tick=unchecked(source.Reference.Tick-10);
            Check(tracking.Follow(moved,source,fresh).Matte[115]==255,"older prior cannot overwrite the mask");
            using(var other=new Bitmap(384,383))
                Check(tracking.Follow(other,source)==null,"reject old format");
            using(var cut=Image(384,384,(x,y)=>0xffffff))
            {
                // Use a deep black -> white cut, not a modest lighting change.
                using(var dark=Image(384,384,(x,y)=>0))
                    Check(tracking.Follow(cut,Mask(dark,384,(x,y)=>255))==null,"skip severe scene cut");
            }
            Check(tracking.Follow(moved,null)==null,"no invented foreground");
        }
        foreach(var size in new[]{new Size(1,1),new Size(63,79),new Size(105,287)})
        using(var image=Image(size.Width,size.Height,(x,y)=>0x526372))
        {
            var steady=Mask(image,512,(x,y)=>128);
            Check(Array.TrueForAll(tracking.Follow(image,steady).Matte,a=>a==128),"constant fractional mask on "+size);
        }
    }

    sealed class Fake : PortraitEngine.IEvaluator
    {
        public float[][] Evaluate(float[] input){return new[]{new float[input.Length/3]};}
        public void Dispose(){}
    }
    static void Anchors()
    {
        using(var red=Image(177,95,(x,y)=>0xff0000))
        using(var blue=Image(177,95,(x,y)=>0x0000ff))
        {
            var pp=new VisionImage(red).Segment(new float[192*192*2],0,null);
            Check(pp.Reference!=null && pp.Reference.Rgb[0]==0xff0000,"PP-HumanSeg reference");
            foreach(bool video in new[]{false,true})
            using(var engine=new PortraitEngine(null,delegate(VisionModel model,bool gpu){return new Fake();}))
            {
                engine.Update(false,!video,false,false,0,false,video);
                engine.Submit(red);
                PersonMask first=null,second=null;
                Check(SpinWait.SpinUntil(()=>(first=engine.Refine(null))!=null,2000),"publish first matte");
                Check(first.Reference!=null && first.Reference.Rgb[0]==0xff0000,"RGB reference");
                Check(SpinWait.SpinUntil(()=>{
                    engine.Submit(blue);
                    second=engine.Refine(null);
                    return second!=null && second!=first;
                },2000),"publish second matte");
                Check(second.Reference.Rgb[0]==0x0000ff && first.Reference.Rgb[0]==0xff0000,
                      "mutating a reused capture slot cannot affect "+(video?"RVM":"MODNet"));
            }
        }
    }

    static void Apply(GpuEnhance gpu,BackdropMixer cpu,Bitmap frame,Backdrop mode,PersonMask mask,string file)
    {
        if(gpu==null)cpu.Apply(frame,mode,mask,file,100);
        else gpu.Apply(frame,null,0,mode,mask,file,100);
    }
    static int Gradient(int x){return Math.Max(0,Math.Min(255,(x-188)*32));}
    static void Compositing(GpuEnhance gpu)
    {
        var mixer=new BackdropMixer();
        // Six columns of red foreground are labelled as uncertain by the
        // synthetic model. Check the original wall outside that band.
        using(var scene=Image(512,288,(x,y)=>x>=256?0xff0000:0x0000ff))
        {
            var mask=Mask(scene,512,(x,y)=>x<256?0:x<262?95:255);
            Apply(gpu,mixer,scene,Backdrop.Blur,mask,null);
            int spill=0;
            for(int x=228;x<253;x++)spill=Math.Max(spill,(int)scene.GetPixel(x,144).R);
            Console.WriteLine("{0} maximum uncertain-edge red spill {1}/255",gpu==null?"CPU":"D3D11",spill);
            Check(spill<=3 && scene.GetPixel(240,144).B>250,"background-only blur");
            Check(scene.GetPixel(320,144).R==255,"solid foreground remains intact");
        }
        using(var bars=Image(513,279,(x,y)=>((x+y)&1)==0?0xffffff:0))
        {
            var mask=Mask(bars,384,(x,y)=>0);
            Apply(gpu,mixer,bars,Backdrop.Blur,mask,null);
            Check(Math.Abs(bars.GetPixel(257,145).G-128)<8,"reject periodic sampling aliases");
        }
        string name=Path.Combine(Path.GetTempPath(),"sTools-motion-"+Guid.NewGuid().ToString("N")+".png");
        bool created=false;
        try
        {
            using(var bg=Image(20,25,(x,y)=>0x0000ff))
            using(var file=new FileStream(name,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {created=true;bg.Save(file,ImageFormat.Png);}
            using(var input=Image(384,384,(x,y)=>(Gradient(x)<<16)|((255-Gradient(x))<<8)))
            using(var baseline=(Bitmap)input.Clone())
            {
                var mask=Mask(input,384,(x,y)=>Gradient(x));
                var adjusted=new BackgroundMotion().Follow(input,mask);
                Apply(gpu,mixer,baseline,Backdrop.Picture,mask,name);
                Apply(gpu,mixer,input,Backdrop.Picture,adjusted,name);
                var edge=input.GetPixel(192,190);
                int prior=baseline.GetPixel(192,190).G;
                Console.WriteLine("Old wall in transition {0}/255 -> {1}/255",prior,edge.G);
                Check(prior>40 && edge.G<prior*.55 && edge.R>88,"suppress original wall on replacement");
                Check(input.GetPixel(350,190).R==255 && input.GetPixel(40,190).B>250,
                      "new picture and foreground are not recoloured");
            }
        }
        finally{if(created)File.Delete(name);}
    }

    static void Benchmark()
    {
        using(var original=Scene(1280,720,0))
        using(var next=Scene(1280,720,.06))
        {
            var source=Mask(original,512,(x,y)=>Part((x+.5)/512,(y+.5)/512,0)>0?255:0);
            var motion=new BackgroundMotion();
            var timer=new Stopwatch();
            for(int i=0;i<34;i++)
            using(var input=(Bitmap)next.Clone())
            {
                if(i>=4)timer.Start();
                motion.Follow(input,source);
                timer.Stop();
            }
            Console.WriteLine("Motion 720p mean {0:F2} ms",timer.Elapsed.TotalMilliseconds/30);
        }
    }

    public static void Main(string[] args)
    {
        Movement(384);Movement(512);Fallback();Anchors();Compositing(null);
        if(Array.IndexOf(args,"--gpu")>=0)using(var gpu=new GpuEnhance())Compositing(gpu);
        if(Array.IndexOf(args,"--bench")>=0)Benchmark();
        Console.WriteLine("BackgroundMotion: "+checks+" checks passed");
    }
}
