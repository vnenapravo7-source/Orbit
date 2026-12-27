using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;

// --bench compares the old GDI+ operation with the path used by FPS mode.
// Times include creating and disposing the result, excluding camera capture.
static unsafe class ResizeTests
{
    static int checks;
    static void Check(bool ok,string condition)
    {
        if(!ok)throw new Exception(condition);
        checks++;
    }

    static Bitmap Old(Bitmap input,Size size)
    {
        if(input.Size==size)return input.Clone(new Rectangle(Point.Empty,size),PixelFormat.Format32bppArgb);
        Bitmap result=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppArgb);
        try
        {
            using(var g=Graphics.FromImage(result))
            using(var attributes=new ImageAttributes())
            {
                attributes.SetWrapMode(WrapMode.TileFlipXY);
                g.CompositingMode=CompositingMode.SourceCopy;
                g.InterpolationMode=InterpolationMode.Bilinear;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                g.DrawImage(input,new Rectangle(Point.Empty,size),0,0,input.Width,input.Height,GraphicsUnit.Pixel,attributes);
            }
            return result;
        }
        catch {result.Dispose();throw;}
    }

    static void Pattern(Bitmap input,int kind)
    {
        BitmapData data=Pixels.Lock(input,ImageLockMode.WriteOnly);
        try
        {
            uint state=125603;
            for(int y=0;y<input.Height;y++)
            {
                uint* q=(uint*)((byte*)data.Scan0+y*data.Stride);
                int edge=data.Width/2+y%17;
                for(int x=0;x<data.Width;x++)
                {
                    state=unchecked(state*1664525u+1013904223u);
                    uint mask=kind==1?state>>24:kind==2?(uint)Math.Min(255,Math.Max(0,128+(edge-x)*16)):kind==3?0u:255u;
                    q[x]=(state&0xffffff)|(mask<<24);
                }
            }
        }
        finally{input.UnlockBits(data);}
    }

    static double[] Time(Func<Bitmap> method,int repeats)
    {
        var times=new double[repeats];
        using(var warm=method())Check(warm.Width>0,"warm-up image");
        var timer=new Stopwatch();
        for(int i=0;i<times.Length;i++)
        {
            timer.Restart();
            using(var result=method()){}
            timer.Stop();
            times[i]=timer.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        return times;
    }

    static void Bench(int w,int h,int width,int height,int kind)
    {
        using(var input=new Bitmap(w,h))
        {
            Pattern(input,kind);
            var target=new Size(width,height);
            double[] baseline=Time(()=>Old(input,target),5);
            double[] now=Time(()=>FrameOps.Scale(input,target,false),25);
            Console.WriteLine("{0}x{1} -> {2}x{3}, {4}: GDI+ p50 {5:F2} ms, new p50 {6:F2} ms, p90 {7:F2} ms, {8:F1}x",
                w,h,width,height,kind==0?"opaque":kind==2?"cutout":"mixed",
                baseline[2],now[12],now[22],baseline[2]/now[12]);
        }
    }

    // Independent floating-point, straight-alpha reference. A zero
    // coverage output is always all zero, even when inputs carried RGB.
    static uint Reference(uint[] src,int w,int h,Size target,int x,int y)
    {
        double sx=Math.Max(0,Math.Min(w-1,(x+.5)*w/target.Width-.5));
        double sy=Math.Max(0,Math.Min(h-1,(y+.5)*h/target.Height-.5));
        double red=0,green=0,blue=0,alpha=0;
        for(int yy=0;yy<2;yy++)
        for(int xx=0;xx<2;xx++)
        {
            int ix=(int)sx+xx,iy=(int)sy+yy;
            uint p=src[Math.Min(h-1,iy)*w+Math.Min(w-1,ix)];
            double a=(p>>24)*(1-Math.Abs(sx-ix))*(1-Math.Abs(sy-iy));
            alpha+=a;
            red+=a*((p>>16)&255);green+=a*((p>>8)&255);blue+=a*(p&255);
        }
        if(alpha+.0000001<.5)return 0;
        return ((uint)(alpha+.5000001)<<24)|((uint)(red/alpha+.5000001)<<16)|
               ((uint)(green/alpha+.5000001)<<8)|(uint)(blue/alpha+.5000001);
    }
    static uint[] Read(Bitmap image)
    {
        var result=new uint[image.Width*image.Height];
        var data=image.LockBits(new Rectangle(Point.Empty,image.Size),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try
        {
            for(int y=0;y<data.Height;y++)
            {
                uint* row=(uint*)((byte*)data.Scan0+y*data.Stride);
                for(int x=0;x<data.Width;x++)result[y*data.Width+x]=row[x];
            }
        }
        finally{image.UnlockBits(data);}
        return result;
    }
    static void Verify(Bitmap input,Size size)
    {
        var pixels=Read(input);
        using(var image=FrameOps.Scale(input,size,false))
        {
            Check(image.Size==size && image!=input && image.PixelFormat==PixelFormat.Format32bppArgb,"new 32bpp output");
            int w=input.Width,h=input.Height;
            uint[] result=Read(image);
            int peak=0;
            for(int y=0;y<size.Height;y++)
            for(int x=0;x<size.Width;x++)
            {
                uint expected=Reference(pixels,w,h,size,x,y);
                uint found=result[y*size.Width+x];
                if((found>>24)!=(expected>>24) || (expected==0 && found!=0))
                    throw new Exception("Coverage or hidden RGB at "+x+","+y+" "+found.ToString("X8")+" "+expected.ToString("X8"));
                for(int shift=0;shift<24;shift+=8)
                    peak=Math.Max(peak,Math.Abs((int)((found>>shift)&255)-(int)((expected>>shift)&255)));
            }
            Check(peak<=((size.Width==2*w && size.Height==2*h)?0:2),"colour error "+peak);
        }
        Check(Read(input).SequenceEqual(pixels),"source changed");
    }
    static void Accuracy()
    {
        foreach(Size size in new[]{new Size(1,1),new Size(1,7),new Size(8,1),new Size(11,19),new Size(32,16)})
        using(var image=new Bitmap(size.Width,size.Height))
        {
            for(int k=0;k<4;k++)
            {
                Pattern(image,k);
                Verify(image,size);
                Verify(image,new Size(2*size.Width,2*size.Height));
                Verify(image,new Size(31,47));
                Verify(image,new Size(8,5));
                Verify(image,new Size(1,1));
            }
        }
        using(var image=new Bitmap(2,1))
        {
            image.SetPixel(0,0,Color.FromArgb(0,255,0,0));
            image.SetPixel(1,0,Color.Blue);
            using(var result=FrameOps.Scale(image,new Size(4,2),false))
                Check(Read(result).SequenceEqual(new[]{0u,0x400000ffu,0xbf0000ffu,0xff0000ffu,
                    0u,0x400000ffu,0xbf0000ffu,0xff0000ffu}),"invisible red fringe");
            foreach(Size size in new[]{Size.Empty,new Size(-1,15),new Size(4000,3000)})
            {
                bool rejected=false;
                try{using(var unused=FrameOps.Scale(image,size,false)){}}
                catch(ArgumentOutOfRangeException){rejected=true;}
                Check(rejected,"invalid size");
            }
        }
        using(var rgb=new Bitmap(13,15,PixelFormat.Format24bppRgb))
        {
            using(var g=Graphics.FromImage(rgb))g.Clear(Color.DarkOrange);
            foreach(bool cubic in new[]{true,false})
                using(var fallback=FrameOps.Scale(rgb,new Size(23,37),cubic))
                    Check(fallback.GetPixel(10,12).ToArgb()==Color.DarkOrange.ToArgb(),"GDI+ fallback");
        }
        // A padded frame may start at the last scanline and walk up.
        // Guard columns must never be treated as source samples.
        const int pitch=17,w=13,h=15;
        var buffer=new uint[pitch*h];
        for(int i=0;i<buffer.Length;i++)buffer[i]=unchecked((uint)(0xff310013u*i));
        var original=(uint[])buffer.Clone();
        fixed(uint* data=buffer)
            foreach(int step in new[]{1,-1})
            using(var padded=new Bitmap(w,h,step*pitch*4,PixelFormat.Format32bppArgb,
                (IntPtr)(step==1?data:data+pitch*(h-1))))
            {
                Verify(padded,new Size(2*w,2*h));
                Verify(padded,new Size(11,17));
                Verify(padded,new Size(w,h));
            }
        Check(buffer.SequenceEqual(original),"padded input write");
    }
    static void Preview()
    {
        var size=new Size(96,72);
        var box=new Rectangle(16,12,64,48);
        using(var render=new PreviewRaster())
        using(var image=new Bitmap(192,144))
        using(var reference=new Bitmap(64,48))
        {
            using(var g=Graphics.FromImage(image))
            {
                g.Clear(Color.FromArgb(0,255,255,255));
                for(int x=0;x<192;x+=3)g.FillRectangle(Brushes.Blue,x,0,1,144);
            }
            using(var g=Graphics.FromImage(reference))g.Clear(Color.Red);
            var sample=render.Render(size,box,Color.Lime,image,reference,32);
            Check(sample.GetPixel(0,0).ToArgb()==Color.Lime.ToArgb(),"preview corner");
            Check(sample.GetPixel(16,36).ToArgb()==Color.Red.ToArgb() &&
                sample.GetPixel(47,36).ToArgb()==Color.Red.ToArgb(),"original on left");
            var blue=sample.GetPixel(48,36);
            Check(blue.R==0 && blue.G==0 && Math.Abs(blue.B-85)<=1 && blue.A==255,"anti-aliasing and alpha");
            Check(sample.GetPixel(80,34).ToArgb()==Color.Black.ToArgb(),"right bar");
            using(var g=Graphics.FromImage(image))
            {
                g.Clear(Color.FromArgb(127,0,255,0));
                g.FillRectangle(Brushes.Blue,96,0,96,144);
            }
            var next=render.Render(size,box,Color.Gray,image,null,32);
            Check(Object.ReferenceEquals(sample,next) && next.GetPixel(20,25).G==127 &&
                next.GetPixel(20,25).R==0,"reuse and clear old comparison");
            foreach(int z in new[]{2,4})
            {
                var zoom=render.Render(size,box,Color.Gray,image,null,0,z,0,0);
                Check(zoom.GetPixel(79,24).G==127,"pan left "+z);
                zoom=render.Render(size,box,Color.Gray,image,null,0,z,1,1);
                Check(zoom.GetPixel(16,53).B==255,"pan right "+z);
            }
            var smaller=new Size(64,48);
            var fit=render.Render(smaller,new Rectangle(Point.Empty,smaller),Color.Gray,reference,null,0);
            Check(fit.Size==smaller && fit.GetPixel(22,22).ToArgb()==Color.Red.ToArgb(),"window resize");
            Check(image.GetPixel(48,18).A==127 && image.Width==192,"preview must never change shot pixels");
            try{render.Render(size,new Rectangle(-1,0,5,4),Color.Black,image,null,0);Check(false,"invalid clip");}
            catch(ArgumentOutOfRangeException){}
        }
    }
    [STAThread] static void Main(string[] args)
    {
        Accuracy();Preview();
        if(args.Contains("--bench"))
        {
            Bench(1280,720,2560,1440,0);
            Bench(1920,1080,3840,2160,0);
            Bench(1280,720,1920,1080,0);
            Bench(1280,720,2560,1440,2);
            Bench(1280,720,2560,1440,1);
            Bench(1279,719,2553,1437,0);
            Bench(1920,1080,1920,1080,0);
        }
        Console.WriteLine("Resize OK "+checks+" checks");
    }
}
