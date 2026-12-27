using System;
using System.IO;
using System.IO.Compression;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

// No camera, microphone, downloads, display or driver operations.
// With an explicit model folder the same suite compares the two real tables,
// pure managed and runtime-dispatched backends. --bench adds a timing sample.
static class RaisrTests
{
    static int checks;
    static string samples;
    static void Check(bool success,string label)
    {
        if(!success)throw new InvalidOperationException("RAISR: "+label);
        checks++;
    }
    static void Throws<T>(Action operation,string label) where T:Exception
    {
        try { operation(); }
        catch(T) { checks++;return; }
        throw new InvalidOperationException("RAISR: "+label);
    }
    static void Geometry()
    {
        Check(Raisr.OutputSize(new Size(3,5),3)==new Size(4,7),"truncation for odd inputs");
        Check(Raisr.OutputSize(new Size(1920,1080),4)==new Size(3840,2160),"Full HD to 4K");
        Throws<ArgumentException>(()=>Raisr.OutputSize(new Size(3840,2160),3),"cap output pixels");
        Throws<ArgumentException>(()=>Raisr.OutputSize(new Size(8192,1),4),"cap width");
        Throws<ArgumentOutOfRangeException>(()=>Raisr.OutputSize(Size.Empty,3),"zero input");
        Throws<ArgumentOutOfRangeException>(()=>Raisr.OutputSize(new Size(8,8),2),"unsupported ratio");
        Check(Raisr.Angle(0,0)==0 && Raisr.Angle(0,1)==0,"axis convention");
        Check(Raisr.Angle(-1,1)==18 && Raisr.Angle(1,1)==6,"diagonal boundary");
        for(int i=0;i<24;i++)
        {
            double theta=(i+.5)*Math.PI/24;
            if(theta>Math.PI*.5)theta-=Math.PI;
            Check(Raisr.Angle((float)Math.Sin(theta),(float)Math.Cos(theta))==i,"orientation "+i);
        }
    }
    static void Tables(string temporary)
    {
        var tables=Raisr.Models;
        Check(tables.Length==2 && tables[0].SizeBytes==104560 && tables[1].SizeBytes==418192,"table lengths");
        for(int i=0;i<2;i++)
        {
            string file=Path.Combine(temporary,tables[i].FileName);
            Check(!tables[i].Installed(temporary),"no implicit download");
            int ratio=i+3;
            Throws<FileNotFoundException>(()=>new Raisr(temporary,new Size(32,32),ratio),"require requested table");
            File.WriteAllBytes(file,new byte[tables[i].SizeBytes]);
            Check(!tables[i].Installed(temporary),"fake table rejected");
            Throws<InvalidDataException>(()=>new Raisr(temporary,new Size(32,32),ratio),"same-size substitution");
            File.Delete(file);
        }
    }
    static byte[] Pack(byte[] data)
    {
        using(var buffer=new MemoryStream())
        {
            using(var sha=SHA256.Create())buffer.Write(sha.ComputeHash(data),0,32);
            using(var zip=new GZipStream(buffer,CompressionMode.Compress,true))zip.Write(data,0,data.Length);
            return buffer.ToArray();
        }
    }
    static void Resource()
    {
        Check(Marshal.SizeOf(typeof(RaisrNative.Stripe))==96 && Marshal.SizeOf(typeof(RaisrNative.Resize))==88,"native ABI");
        byte[] hash;
        var sample=new byte[4096];
        new Random(514).NextBytes(sample);
        var packed=Pack(sample);
        var unpacked=RaisrNative.Unpack(new MemoryStream(packed),out hash);
        Check(unpacked.Length==sample.Length && hash.Length==32 && unpacked[123]==sample[123],"verified resource");
        packed[5]^=1;
        Throws<InvalidDataException>(()=>RaisrNative.Unpack(new MemoryStream(packed),out hash),"checksum before load");
        Throws<InvalidDataException>(()=>RaisrNative.Unpack(new MemoryStream(new byte[201*1024]),out hash),"compressed size");
        Throws<InvalidDataException>(()=>RaisrNative.Unpack(new MemoryStream(Pack(new byte[513*1024])),out hash),"decompression limit");
        using(var embedded=Assembly.GetExecutingAssembly().GetManifestResourceStream(RaisrNative.Resource))
        {
            if(embedded==null)return;
            var data=RaisrNative.Unpack(embedded,out hash);
            Check(data[0]=='M' && data[1]=='Z',"built DLL payload");
            using(var native=RaisrNative.TryOpen(new float[216*121]))
            {
                if(native!=null)Check(native.Filters.Length==216*11*12,"native row padding");
                Console.WriteLine("RAISR backend: "+(native!=null?"AVX2 + FMA":"managed"));
            }
        }
    }
    static int[] Snapshot(Bitmap image)
    {
        var data=Pixels.Lock(image,ImageLockMode.ReadOnly);
        try {var pixels=new int[image.Width*image.Height];Pixels.Copy(data,pixels);return pixels;}
        finally {image.UnlockBits(data);}
    }
    static Bitmap Pattern(int width,int height,bool transparent)
    {
        var bitmap=new Bitmap(width,height,PixelFormat.Format32bppArgb);
        var values=new int[width*height];
        var random=new Random(345);
        for(int i=0;i<values.Length;i++)
        {
            int v=random.Next(12,245);
            values[i]=unchecked((int)0xff000000)|v*65793;
            if(!transparent)continue;
            int x=i%width;
            if(x<width/4)values[i]=0x00ff0011;
            else if(x<width/3)values[i]=0x4e00c0ff;
            else if(x>width*3/4)values[i]=0;
            else values[i]=unchecked((int)0xff000000)|(255-v)<<16|v<<8|v/2;
        }
        var data=Pixels.Lock(bitmap,ImageLockMode.WriteOnly);
        try {for(int y=0;y<height;y++)Marshal.Copy(values,y*width,IntPtr.Add(data.Scan0,y*data.Stride),width);}
        finally {bitmap.UnlockBits(data);}
        return bitmap;
    }
    static void Compare(int[] a,int[] b)
    {
        int differences=0,worst=0;
        Check(a.Length==b.Length,"same pixel count");
        for(int i=0;i<a.Length;i++)
        {
            if(a[i]==b[i])continue;
            differences++;
            if((a[i]>>24)!=(b[i]>>24))throw new Exception("RAISR alpha difference");
            for(int c=0;c<=16;c+=8)worst=Math.Max(worst,Math.Abs(((a[i]>>c)&255)-((b[i]>>c)&255)));
        }
        Check(worst<=1 && differences<=1+a.Length/1000,"float accuracy of accelerated path");
    }
    static void Exercise(string folder,int ratio,int w,int h,bool transparent)
    {
        using(var input=Pattern(w,h,transparent))
        using(var managed=new Raisr(folder,input.Size,ratio,false))
        using(var fast=new Raisr(folder,input.Size,ratio))
        {
            Check(!managed.Accelerated,"reference path");
            var before=Snapshot(input);
            using(var basis=managed.ScaleReference(input,0,null))
            using(var scaled=managed.ScaleReference(input,100,null))
            using(var vector=fast.ScaleReference(input,100,null))
            {
                Check(vector.Size==Raisr.OutputSize(input.Size,ratio),"dimensions");
                var original=Snapshot(basis);
                var pixels=Snapshot(scaled);
                Compare(pixels,Snapshot(vector));
                int changes=0,hidden=0;
                for(int p=0;p<pixels.Length;p++)
                {
                    if((pixels[p]>>24)!=(original[p]>>24))throw new Exception("RAISR alpha");
                    if((pixels[p]>>24)==0 && pixels[p]!=0)hidden++;
                    if(pixels[p]==original[p])continue;
                    changes++;
                    int x=p%vector.Width,y=p/vector.Width;
                    if(x<6 || x>=vector.Width-6 || y<6 || y>=vector.Height-6)
                        throw new Exception("RAISR changed pixels outside valid stencil");
                    if(transparent)for(int dy=-6;dy<=6;dy++)for(int dx=-6;dx<=6;dx++)
                        if(((uint)original[p+dy*vector.Width+dx]>>24)!=255)throw new Exception("RAISR crossed alpha boundary");
                }
                Check(hidden==0,"hidden RGB");
                if(w==201 && !transparent)
                {
                    if(samples!=null)
                    {
                        basis.Save(Path.Combine(samples,ratio+"-base.png"),ImageFormat.Png);
                        vector.Save(Path.Combine(samples,ratio+"-full.png"),ImageFormat.Png);
                    }
                    // Independent double precision reference in tools/raisr/reference.py.
                    int[] anchors=ratio==3?new[]{189,104,47,54,59,133,75,69}:new[]{209,230,115,104,180,189,172,154};
                    for(int i=0;i<anchors.Length;i++)
                        Check(Math.Abs((pixels[(54+i/4)*scaled.Width+84+i%4]&255)-anchors[i])<=1,"reference tap "+i);
                    Check(Math.Abs(changes-(ratio==3?33645:69374))<8,"true trained filter response");
                }
                if(w<6)Check(changes==0,"subpatch image");
                if(w>100 && h>60)Check(changes>100,"filter changes the valid region");
                using(var rawReduced=fast.ScaleReference(input,35,null))
                using(var baseOutput=managed.Scale(input,0,null))
                using(var steady=managed.Scale(input,100,null))
                using(var adapted=fast.Scale(input,100,null))
                using(var reduced=fast.Scale(input,35,null))
                {
                    var q=Snapshot(reduced);var actual=Snapshot(adapted);
                    var partial=Snapshot(rawReduced);var baseline=Snapshot(baseOutput);
                    Compare(Snapshot(steady),actual);
                    if(ratio==4)
                    {
                        using(var trueLinear=FrameOps.Scale(input,baseOutput.Size,false))
                            Check(System.Linq.Enumerable.SequenceEqual(baseline,Snapshot(trueLinear)),"single rounding x2");
                    }
                    else Compare(original,baseline);
                    for(int p=0;p<q.Length;p++)
                    {
                        if((actual[p]>>24)!=(original[p]>>24) || ((actual[p]>>24)==0 && actual[p]!=0))
                            throw new Exception("RAISR adapted alpha");
                        for(int channel=0;channel<=16;channel+=8)
                        {
                            int initial=(original[p]>>channel)&255;
                            int expected=Math.Abs(((pixels[p]>>channel)&255)-initial);
                            if(Math.Abs(((partial[p]>>channel)&255)-initial)>expected+1)
                                throw new Exception("RAISR reference strength");
                            int ground=(baseline[p]>>channel)&255;
                            int full=Math.Abs(((actual[p]>>channel)&255)-ground);
                            if((ratio==3 && full>expected+1) || Math.Abs(((q[p]>>channel)&255)-ground)>1+full)
                                throw new Exception("RAISR strength exceeds the full result");
                        }
                    }
                    Check(true,"bounded strength");
                }
            }
            Check(System.Linq.Enumerable.SequenceEqual(before,Snapshot(input)),"caller owns input");
        }
    }
    // A continuous, multi-directional pattern sampled onto a known sensor
    // grid. Downsampling integrates square cells, independently of GDI+.
    static void Reconstruction(string folder,int ratio)
    {
        const int w=192,h=144;
        var target=new int[w*h];
        for(int y=0;y<h;y++)
        for(int x=0;x<w;x++)
        {
            double radius=Math.Sqrt((x-86)*(x-86)+(y-82)*(y-82));
            target[y*w+x]=(int)Math.Round(124+28*Math.Sin(.75*x+.22*y)+31*Math.Cos(.42*x-.58*y)
                +34*Math.Sin(.84*radius)+(x*3+y*2>401?26:-26));
        }
        using(var sensor=new Bitmap(2*w/ratio,2*h/ratio))
        using(var filter=new Raisr(folder,sensor.Size,ratio))
        {
            for(int y=0;y<sensor.Height;y++)
            for(int x=0;x<sensor.Width;x++)
            {
                int sum=0;
                for(int j=0;j<ratio;j++)for(int i=0;i<ratio;i++)
                    sum+=target[(y*ratio+j)/2*w+(x*ratio+i)/2];
                int c=(int)Math.Round(sum/(double)(ratio*ratio));
                sensor.SetPixel(x,y,Color.FromArgb(c,c,c));
            }
            using(var basis=FrameOps.Scale(sensor,new Size(w,h),false))
            using(var raw=filter.ScaleReference(sensor,100,null))
            using(var output=filter.Scale(sensor,100,null))
            using(var repeated=filter.Scale(sensor,100,null))
            {
                var inputs=new[]{Snapshot(basis),Snapshot(raw),Snapshot(output)};
                Check(System.Linq.Enumerable.SequenceEqual(inputs[2],Snapshot(repeated)),"repeatable gain");
                var error=new double[3];
                int n=0;
                for(int y=8;y<h-8;y++)for(int x=8;x<w-8;x++)
                {
                    int p=y*w+x;
                    for(int i=0;i<inputs.Length;i++)
                    {
                        int delta=(inputs[i][p]&255)-target[p];
                        error[i]+=delta*delta;
                    }
                    n++;
                }
                Console.WriteLine("RAISR x{0} cell average Y RMSE: bilinear {1:F3}, reference {2:F3}, output {3:F3}",
                    ratio*.5,Math.Sqrt(error[0]/n),Math.Sqrt(error[1]/n),Math.Sqrt(error[2]/n));
                Check(error[2]<error[0],"lower error than bilinear");
                Check(error[2]<error[1],"less ringing than the raw table");
            }
        }
    }
    // Low-amplitude, slowly varying luminance should not turn into a
    // checkerboard at the four phase positions. Include both backends.
    static void LowContrast(string folder)
    {
        const int w=128,h=76;
        using(var sensor=new Bitmap(w,h))
        using(var managed=new Raisr(folder,sensor.Size,4,false))
        using(var simd=new Raisr(folder,sensor.Size,4))
        {
            var target=new int[w*h*4];
            for(int y=0;y<2*h;y++)
            for(int x=0;x<2*w;x++)
                target[y*2*w+x]=(int)Math.Round(113+2*Math.Sin(x*.07)+3*Math.Cos(y*.11));
            for(int y=0;y<h;y++)
            for(int x=0;x<w;x++)
            {
                int p=4*w*y+2*x;
                int luma=(target[p]+target[p+1]+target[p+2*w]+target[p+2*w+1]+2)/4;
                sensor.SetPixel(x,y,Color.FromArgb(luma,luma,luma));
            }
            using(var reference=simd.ScaleReference(sensor,100,null))
            using(var baseline=FrameOps.Scale(sensor,reference.Size,false))
            using(var cpu=managed.Scale(sensor,100,null))
            using(var output=simd.Scale(sensor,100,null))
            {
                var previous=Snapshot(reference);var linear=Snapshot(baseline);var current=Snapshot(output);
                Compare(Snapshot(cpu),current);
                long raw=0,basis=0,actual=0;
                for(int p=0;p<target.Length;p++)
                {
                    int a=(previous[p]&255)-target[p],b=(linear[p]&255)-target[p],c=(current[p]&255)-target[p];
                    raw+=a*a;basis+=b*b;actual+=c*c;
                }
                Console.WriteLine("RAISR x2 low contrast Y RMSE: bilinear {0:F3}, reference {1:F3}, output {2:F3}",
                    Math.Sqrt(basis/(double)target.Length),Math.Sqrt(raw/(double)target.Length),Math.Sqrt(actual/(double)target.Length));
                Check(actual<=basis && actual<raw,"2x quantisation noise");
            }
        }
    }
    static void Recovery(string folder,int ratio)
    {
        using(var bitmap=Pattern(203,105,false))
        using(var other=Pattern(202,105,true))
        using(var filter=new Raisr(folder,bitmap.Size,ratio))
        {
            Throws<ArgumentOutOfRangeException>(()=>filter.Scale(bitmap,-1,null),"negative strength");
            Throws<ArgumentOutOfRangeException>(()=>filter.Scale(bitmap,101,null),"excessive strength");
            Throws<ArgumentException>(()=>filter.Scale(other,0,null),"resized input");
            Throws<OperationCanceledException>(()=>filter.Scale(bitmap,100,()=>true),"cancel before lock");
            int calls=0;
            Throws<OperationCanceledException>(()=>filter.Scale(bitmap,100,()=>++calls>=4),"cancel inside operation");
            using(var result=filter.Scale(bitmap,100,null))Check(result.Width>bitmap.Width,"unlock and reuse");
            using(var g=Graphics.FromImage(bitmap))g.Clear(Color.Transparent);
            using(var result=filter.Scale(bitmap,100,null))Check(Array.TrueForAll(Snapshot(result),v=>v==0),"no stale foreground");
            filter.Dispose();
            Throws<ObjectDisposedException>(()=>filter.Scale(bitmap,0,null),"disposed engine");
        }
    }
    static void Timing(string folder,int ratio,bool vector)
    {
        foreach(int width in new[]{320,640,960})
        using(var frame=Pattern(width,width*9/16,false))
        using(var filter=new Raisr(folder,frame.Size,ratio,vector))
        {
            var times=new double[7];
            for(int i=-1;i<times.Length;i++)
            {
                var timer=Stopwatch.StartNew();
                using(var output=filter.Scale(frame,100,null))
                    if(i>=0)times[i]=timer.Elapsed.TotalMilliseconds;
            }
            Array.Sort(times);
            Console.WriteLine("RAISR x{0} {1}x{2} {3} median {4:F2} ms",ratio*.5,
                width,frame.Height,filter.Accelerated?"AVX2/FMA":"managed",times[3]);
        }
    }
    public static void Main(string[] args)
    {
        var folder=Path.Combine(Path.GetTempPath(),"sTools-RaisrTests-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try {Geometry();Tables(folder);Resource();}
        finally {Directory.Delete(folder,true);}
        if(args.Length>0)
        {
            if(Array.IndexOf(args,"--samples")>=0)
            {
                samples=Path.Combine(Path.GetTempPath(),"sTools-RaisrSamples-"+Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(samples);
                Console.WriteLine("RAISR samples: "+samples);
            }
            LowContrast(args[0]);
            foreach(int ratio in new[]{3,4})
            {
                Exercise(args[0],ratio,201,117,false);
                Exercise(args[0],ratio,147,97,true);
                Exercise(args[0],ratio,14,9,false);
                Exercise(args[0],ratio,1,1,true);
                Recovery(args[0],ratio);
                Reconstruction(args[0],ratio);
                if(Array.IndexOf(args,"--bench")>=0){Timing(args[0],ratio,false);Timing(args[0],ratio,true);}
            }
        }
        Console.WriteLine("RAISR: {0} checks passed.",checks);
    }
}
