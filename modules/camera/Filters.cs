using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

// Settings are copied when a control changes. An entire frame always sees the
// same settings even as another thread changes the live preview.
sealed class Adjustment
{
    internal int Exposure, Temperature, Contrast, Saturation, Shadows, Highlights, Noise, Detail, Temporal;
    internal bool Auto,AutoWhite,Protect,ProtectSkin;
    internal float[] Parameters(int compensation)
    {
        return new[]{
            (float)Math.Pow(2,(Exposure+compensation)/20.0),1+Contrast*.01f,1+Saturation*.01f,Temperature*.003f,
            Shadows*.01f,Highlights*.01f,Noise*.01f,Detail*.01f
        };
    }
}

static class Pixels
{
    internal static readonly ParallelOptions Options = new ParallelOptions{
        MaxDegreeOfParallelism=Math.Min(4,Math.Max(1,Environment.ProcessorCount-1)) };
    internal static BitmapData Lock(Bitmap bitmap,ImageLockMode mode)
    {
        int w=bitmap.Width,h=bitmap.Height;
        if (w<1 || h<1 || w>8192 || h>8192 || (long)w*h>9000000) throw new ArgumentOutOfRangeException();
        var data=bitmap.LockBits(new Rectangle(0,0,w,h),mode,PixelFormat.Format32bppArgb);
        if (data.Scan0==IntPtr.Zero || data.Stride<4*w || (long)h*data.Stride>Int32.MaxValue)
        {
            bitmap.UnlockBits(data);
            throw new InvalidDataException("Недоступный формат кадра.");
        }
        return data;
    }
    internal static void Copy(BitmapData data,int[] pixels)
    {
        if ((long)data.Width*data.Height!=pixels.Length) throw new ArgumentException();
        if (4*data.Width==data.Stride) Marshal.Copy(data.Scan0,pixels,0,pixels.Length);
        else for (int row=0;row<data.Height;row++)
            Marshal.Copy(IntPtr.Add(data.Scan0,row*data.Stride),pixels,row*data.Width,data.Width);
    }
}

// Only the raw temporal accumulator persists between frames. Output colours,
// foreground masks and sharpened pixels never feed back into the denoiser.
sealed class CpuEnhance
{
    readonly int[] red=new int[256],green=new int[256],blue=new int[256],filter=new int[511];
    readonly int[] blend=new int[256],softRed=new int[256],softGreen=new int[256],softBlue=new int[256];
    int saturation,softSaturation,width,height;
    byte[] luminance;
    int[] history;
    bool valid;
    Adjustment previous;
    FrameTone oldTone;
    void Configure(Adjustment a,FrameTone tone)
    {
        if(a==previous && oldTone.Compensation==tone.Compensation && oldTone.Blue==tone.Blue &&
           oldTone.Green==tone.Green && oldTone.Red==tone.Red && oldTone.Sigma==tone.Sigma &&
           oldTone.Quality==tone.Quality)return;
        var k=a.Parameters(tone.Compensation);
        saturation=(int)Math.Round(256*k[1]*k[2]);
        softSaturation=Math.Min(saturation,269);
        for(int i=0;i<256;i++)
        {
            double y=i/255.0;
            double mapped=k[0]*y/(1+(k[0]-1)*y);
            mapped+=2*mapped*(1-mapped)*(k[4]*(1-y)+k[5]*y);
            double l=(mapped-.5)*k[1]+.5, warmth=k[3]*mapped;
            if(a.Protect && l>.76)
            {
                double d=l-.76;
                l=.76+d/(1+d*.65);
            }
            int baseTone=(int)Math.Round(255*l)-((i*saturation)>>8);
            int skinTone=(int)Math.Round(255*l)-((i*softSaturation)>>8);
            red[i]=baseTone+(int)Math.Round(255*warmth+i*tone.Red/256.0);
            blue[i]=baseTone+(int)Math.Round(-255*warmth+i*tone.Blue/256.0);
            green[i]=baseTone+(int)Math.Round(i*tone.Green/256.0);
            softRed[i]=skinTone+(int)Math.Round(255*warmth+i*tone.Red/812.0);
            softBlue[i]=skinTone+(int)Math.Round(-255*warmth+i*tone.Blue/812.0);
            softGreen[i]=skinTone+(int)Math.Round(i*tone.Green/812.0);
            double t=Math.Max(0,Math.Min(1,2.0*i/tone.MotionLimit-1));
            // An abrupt change invalidates this pixel immediately. The lower
            // plateau retains detail in still scenes even with chroma noise.
            blend[i]=(int)Math.Round(2.2*a.Temporal*(1-t*t*(3-2*t)));
        }
        for(int i=-255;i<=255;i++)
        {
            int m=Math.Abs(i);
            double support=Math.Max(0,Math.Min(1,(40-m)/22.0));
            double texture=Math.Max(0,m-tone.DetailFloor)*support;
            double smooth=(k[6]*i)/(1.0+i*i/(double)Math.Max(100,tone.Sigma*tone.Sigma*9));
            double boost=Math.Min(9,k[7]*texture*1.3);
            filter[i+255]=(int)Math.Round((i<0?-boost:boost)-smooth);
        }
        previous=a;oldTone=tone;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Clip(int value){return value<0?0:value>255?255:value;}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Y(int p){return ((p&255)*19+((p>>8)&255)*183+((p>>16)&255)*54)>>8;}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Accumulate(int pixel,int prev,int t)
    {
        if(t<=0)return pixel;
        int rb=unchecked((((pixel&0xff00ff)*(256-t)+(prev&0xff00ff)*t+0x800080)>>8)&0xff00ff);
        int g=(((pixel&0xff00)*(256-t)+(prev&0xff00)*t+0x8000)>>8)&0xff00;
        return unchecked((int)0xff000000)|rb|g;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Magnitude(int d)
    {
        // Pixel differences are bounded to -255..255.
        return (d^(d>>31))-(d>>31);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    int Temporal(int pixel,int last)
    {
        int db=Magnitude((pixel&255)-(last&255)),dg=Magnitude(((pixel>>8)&255)-((last>>8)&255));
        int dr=Magnitude(((pixel>>16)&255)-((last>>16)&255));
        int change=db>dg?db:dg;
        return Accumulate(pixel,last,blend[change>dr?change:dr]);
    }
    public void Apply(Bitmap image,Adjustment options,int compensation)
    {
        Apply(image,options,new FrameTone{Compensation=compensation});
    }
    public unsafe void Apply(Bitmap image,Adjustment options,FrameTone tone)
    {
        Configure(options,tone);
        int w=image.Width,h=image.Height;
        var data=Pixels.Lock(image,ImageLockMode.ReadWrite);
        try
        {
            bool temporal=options.Temporal>0;
            bool edges=(options.Noise!=0 || options.Detail!=0) && tone.Quality<2;
            if(w!=width || h!=height){width=w;height=h;history=null;luminance=null;valid=false;}
            if(temporal && history==null)history=new int[w*h];
            if(!temporal)history=null;
            bool mix=temporal && valid && !tone.Reset;
            valid=temporal;
            if(edges)
            {
                if(luminance==null)luminance=new byte[w*h];
                Parallel.For(0,h,Pixels.Options,y=>{
                    int* row=(int*)((byte*)data.Scan0+y*data.Stride);
                    int start=y*w;
                    for(int x=0;x<w;x++)
                    {
                        int c=row[x],i=start+x;
                        if(temporal)
                        {
                            if(mix)
                            {
                                c=Temporal(c,history[i]);
                                row[x]=c;
                            }
                            history[i]=c;
                        }
                        luminance[i]=(byte)Y(c);
                    }
                });
            }
            bool skin=options.ProtectSkin && (saturation>269 || tone.Red!=0 || tone.Blue!=0 || tone.Green!=0);
            Parallel.For(0,h,Pixels.Options,y=>{
                int* p=(int*)((byte*)data.Scan0+y*data.Stride);
                int start=y*w,below=y+1<h?w:0, above=y>0?w:0;
                for(int x=0;x<w;x++)
                {
                    int c=p[x],lum,d=0;
                    if(edges)
                    {
                        int i=start+x;
                        lum=luminance[i];
                        int up=luminance[i-above],down=luminance[i+below];
                        int left=luminance[x>0?i-1:i],right=luminance[x+1<w?i+1:i];
                        int mean=(up+down+left+right+2)>>2;
                        // Reject edges with a high local contrast rather than
                        // overshooting onto the bright side of a silhouette.
                        if(Magnitude(left-right)<48 && Magnitude(up-down)<48)
                            d=filter[255+lum-mean];
                    }
                    else
                    {
                        if(temporal)
                        {
                            if(mix)c=Temporal(c,history[start+x]);
                            history[start+x]=c;
                        }
                        lum=Y(c);
                    }
                    int b=c&255,g=(c>>8)&255,r=(c>>16)&255;
                    int warmth=r-b+((tone.Red-tone.Blue)*lum>>8);
                    if(skin && r>g+6 && g>b && warmth>20 && warmth<155 && b>12)
                    {
                        b=Clip(((b*softSaturation)>>8)+softBlue[lum]+d);
                        g=Clip(((g*softSaturation)>>8)+softGreen[lum]+d);
                        r=Clip(((r*softSaturation)>>8)+softRed[lum]+d);
                    }
                    else
                    {
                        b=Clip(((b*saturation)>>8)+blue[lum]+d);
                        g=Clip(((g*saturation)>>8)+green[lum]+d);
                        r=Clip(((r*saturation)>>8)+red[lum]+d);
                    }
                    p[x]=unchecked((int)0xff000000)|b|g<<8|r<<16;
                }
            });
        }
        finally{image.UnlockBits(data);}
    }
}

enum Backdrop { Off, Remove, Blur, Picture }

// Only the camera thread owns this slot. Decode at most one photo at a time
// and never wait for disk or bicubic scaling on a live frame. Superseded
// requests cannot replace a newer scene, even after an A -> B -> A switch.
sealed class BackdropPhoto
{
    readonly Func<string,int,int,int[]> decode;
    sealed class Result
    {
        internal int[] Pixels;
        internal string Error;
    }
    Task<Result> reading;
    int[] pixels;
    int width,height;
    string path;

    internal BackdropPhoto():this(BackdropMixer.Decode) {}
    internal BackdropPhoto(Func<string,int,int,int[]> load){decode=load;}
    internal void Clear()
    {
        path=null;pixels=null;
        if(reading!=null && reading.IsCompleted)reading=null;
    }
    internal int[] Read(string file,int w,int h,Action<string> message)
    {
        if(path!=file || width!=w || height!=h)
        {
            Clear();
            if(reading!=null)return null;
            path=file;width=w;height=h;
            reading=Task.Run(()=>{
                try{return new Result{Pixels=decode(file,w,h)};}
                catch(Exception e){return new Result{Error=e.GetBaseException().Message};}
            });
        }
        if(reading!=null && reading.IsCompleted)
        {
            var result=reading.GetAwaiter().GetResult();
            reading=null;
            pixels=result.Pixels;
            if(result.Error!=null)message("Не удалось прочитать фон. Пока он скрыт. "+result.Error);
        }
        return pixels;
    }
}

sealed class BackdropMixer
{
    int[] scene,small;
    int width,height,side;
    string cached;
    int[] dx,dy;
    byte[] rows;
    PersonMask mask;

    // Avoid network paths and loading unbounded images when restoring settings.
    public static bool Local(string path)
    {
        return !String.IsNullOrWhiteSpace(path) && path.Length>2 && path.Length<1024 && Path.IsPathRooted(path) &&
            !path.StartsWith(@"\\",StringComparison.Ordinal) && !path.StartsWith("//",StringComparison.Ordinal) &&
            path.IndexOf(':',2)<0;
    }
    public static Bitmap Load(string path,int w,int h)
    {
        if (!Local(path)) throw new IOException("Выберите локальное изображение.");
        using (var stream=File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read))
        {
            if (stream.Length>32*1024*1024 || stream.Length<24) throw new InvalidDataException("Фон до 32 МБ.");
            using (var img=Image.FromStream(stream,false,false))
            {
                if (img.Width>12000 || img.Height>12000 || (long)img.Width*img.Height>40000000 ||
                    (img.RawFormat.Guid!=ImageFormat.Jpeg.Guid && img.RawFormat.Guid!=ImageFormat.Png.Guid &&
                     img.RawFormat.Guid!=ImageFormat.Bmp.Guid))
                    throw new InvalidDataException("Выберите JPG, PNG или BMP до 40 Мп.");
                double scale=Math.Max((double)w/img.Width,(double)h/img.Height);
                var result=new Bitmap(w,h,PixelFormat.Format32bppArgb);
                try
                {
                    using (var g=Graphics.FromImage(result))
                    {
                        g.Clear(Color.Black);
                        g.InterpolationMode=InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode=PixelOffsetMode.HighQuality;
                        float sw=(float)(w/scale),sh=(float)(h/scale);
                        using(var edges=new ImageAttributes())
                        {
                            // Clamp the reconstruction kernel to the user's
                            // picture, not to the black cleared canvas.
                            edges.SetWrapMode(WrapMode.TileFlipXY);
                            g.DrawImage(img,new Rectangle(0,0,w,h),(img.Width-sw)/2,(img.Height-sh)/2,
                                sw,sh,GraphicsUnit.Pixel,edges);
                        }
                    }
                    return result;
                }
                catch { result.Dispose(); throw; }
            }
        }
    }
    void Size(int w,int h,int matteSide)
    {
        if(w==width && h==height && side==matteSide)return;
        if(w!=width || h!=height){cached=null;scene=null;}
        width=w;height=h;side=matteSide;
        dx=new int[w];dy=new int[h];
        for(int i=0;i<w;i++) dx[i]=Math.Max(0,Math.Min((side-1)*256,(int)(((long)i*2+1)*side*128/w)-128));
        for(int j=0;j<h;j++) dy[j]=Math.Max(0,Math.Min((side-1)*256,(int)(((long)j*2+1)*side*128/h)-128));
        rows=new byte[w*side]; mask=null;
    }
    void Upsample(PersonMask next)
    {
        if (next==mask) return;
        byte[] source=next.Matte;
        Parallel.For(0,side,Pixels.Options,y=>{
            int offset=y*side;
            for(int x=0;x<width;x++)
            {
                int i=dx[x]>>8,t=dx[x]&255;
                int a=source[offset+i],b=source[offset+Math.Min(side-1,i+1)];
                rows[y*width+x]=(byte)(a+(((b-a)*t+128)>>8));
            }
        });
        mask=next;
    }
    internal static int[] Decode(string path,int width,int height)
    {
        using (var photo=Load(path,width,height))
        {
            var bits=Pixels.Lock(photo,ImageLockMode.ReadOnly);
            try
            {
                var scene=new int[width*height];
                Pixels.Copy(bits,scene);
                return scene;
            }
            finally { photo.UnlockBits(bits); }
        }
    }
    struct Weighted
    {
        // A matte can leave a fraction of a single background sample
        // under a moving edge. Keep its weight through all six passes.
        internal float B,G,R,W;
        internal static int Weight(int alpha)
        {
            // Exclude the foreground and strongly reject mixed pixels.
            // One unit of support keeps isolated wisps from turning black
            // when the entire neighbourhood is partially transparent.
            int visible=Math.Max(0,255-alpha*3);
            return alpha==255?0:1+((visible*visible+2)>>2);
        }
        internal void Pixel(int pixel,int alpha)
        {
            int weight=Weight(alpha);
            B+=(pixel&255)*weight;G+=((pixel>>8)&255)*weight;R+=((pixel>>16)&255)*weight;W+=weight;
        }
        // The small non-zero floor in Weight guards arithmetic near mixed
        // edges; by itself that floor is not a trusted background sample.
        internal const float MinimumSupport=48f;
        internal int Color()
        {
            if(W<=0)return -1;
            float gain=1f/W;
            return Math.Min(255,(int)(B*gain+.5f))|(Math.Min(255,(int)(G*gain+.5f))<<8)|
                   (Math.Min(255,(int)(R*gain+.5f))<<16);
        }
    }
    static void BlurLine(Weighted[] source,Weighted[] target,int start,int stride,int length,int radius)
    {
        double r=0,g=0,b=0,w=0,scale=1.0/(radius*2+1);
        for(int i=-radius;i<length+radius;i++)
        {
            int p=start+Math.Min(length-1,Math.Max(0,i))*stride;
            b+=source[p].B;g+=source[p].G;r+=source[p].R;w+=source[p].W;
            if(i<radius)continue;
            int dest=start+(i-radius)*stride;
            target[dest].B=(float)(b*scale);target[dest].G=(float)(g*scale);
            target[dest].R=(float)(r*scale);target[dest].W=(float)(w*scale);
            int leave=start+Math.Max(0,i-2*radius)*stride;
            b-=source[leave].B;g-=source[leave].G;r-=source[leave].R;w-=source[leave].W;
        }
    }
    Weighted[] reduced,work;
    int[] blurred;
    int sw,sh,step;
    // A comparable target standard deviation for the CPU kernel and the
    // D3D11 mip filter. Keep the full-size foreground out of both kernels.
    internal static float Sigma(int amount,int h)
    {return Math.Max(1f,Math.Min(160f,Math.Max(0,Math.Min(100,amount))*h/1550f));}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    int Opacity(int x,int y)
    {
        int i=dy[y]>>8,t=dy[y]&255;
        int a=rows[i*width+x],b=rows[Math.Min(i+1,side-1)*width+x];
        return a+(((b-a)*t+128)>>8);
    }
    // Average every camera pixel before decimation. Sparse taps can turn
    // a one-pixel shift of blinds into a flash across the entire frame.
    unsafe Weighted Tile(BitmapData data,int x,int y)
    {
        int right=Math.Min(x+step,width),bottom=Math.Min(y+step,height);
        int first=dx[x]>>8,last=Math.Min(side-1,(dx[right-1]>>8)+1);
        int end=Math.Min(side-1,(dy[bottom-1]>>8)+1);
        var plane=mask.Matte;
        int start=dy[y]>>8,alpha=plane[start*side+first];
        bool solid=true;
        for(int j=start;j<=end && solid;j++)
        for(int i=first;i<=last;i++)
            if(plane[j*side+i]!=alpha){solid=false;break;}
        var sum=new Weighted();
        float scale=4f/((right-x)*(bottom-y));
        if(solid)
        {
            if(alpha==255)return sum;
            // Each 16-bit lane fits 16*16*255. Ignore the camera alpha
            // byte and use the same weight as Pixel(...,alpha) at mixed edges.
            uint rb=0,g=0;
            for(int j=y;j<bottom;j++)
            {
                uint* line=(uint*)((byte*)data.Scan0+j*data.Stride);
                for(int i=x;i<right;i++)
                {
                    uint c=line[i];
                    rb+=c&0xff00ff;
                    g+=c&0xff00;
                }
            }
            int weight=Weighted.Weight(alpha);
            sum.B=(rb&0xffff)*scale*weight;
            sum.R=(rb>>16)*scale*weight;
            sum.G=(g>>8)*scale*weight;
            sum.W=4*weight;
            return sum;
        }
        for(int j=y;j<bottom;j++)
        {
            int* line=(int*)((byte*)data.Scan0+j*data.Stride);
            for(int i=x;i<right;i++)sum.Pixel(line[i],Opacity(i,j));
        }
        sum.B*=scale;sum.G*=scale;sum.R*=scale;sum.W*=scale;
        return sum;
    }
    // Three separable boxes approximate a Gaussian. Both the base and
    // far planes use normalised, premultiplied samples of the background.
    // In particular, "0% extra" never copies unblurred video back in.
    int[] near;
    void Spread(double sigma)
    {
        double s=sigma/step;
        int span=Math.Max(1,Math.Min(216,(int)Math.Round(3*(Math.Sqrt(s*s+.25)-.5))));
        for(int pass=0;pass<3;pass++)
        {
            int radius=(span+pass)/3;
            if(radius==0)continue;
            Parallel.For(0,sh,Pixels.Options,y=>BlurLine(reduced,work,y*sw,1,sw,radius));
            Parallel.For(0,sw,Pixels.Options,x=>BlurLine(work,reduced,x,sw,sh,radius));
        }
    }
    static int BackgroundColor(Weighted sample,int average)
    {
        int local=sample.Color();
        if(local<0)return average;
        if(average<0 || sample.W>=Weighted.MinimumSupport)return local;
        int distance=Math.Max(Math.Abs((local>>16)-(average>>16)),Math.Max(
            Math.Abs(((local>>8)&255)-((average>>8)&255)),Math.Abs((local&255)-(average&255))));
        // Keep coherent faint samples. Reject foreground-colour remnants
        // only when the kernel has very little support and differs from
        // the trusted background. Feather the switch to avoid a new seam.
        int confidence=Math.Max(0,Math.Min(255,(distance-8)*255/24));
        return Blend(local,average,confidence);
    }
    int Average()
    {
        double b=0,g=0,r=0,w=0;
        for(int i=0;i<reduced.Length;i++)
        {
            var sample=reduced[i];
            if(sample.W<Weighted.MinimumSupport)continue;
            b+=sample.B;g+=sample.G;r+=sample.R;w+=sample.W;
        }
        return w<=0 ? -1 : (int)(b/w+.5)|((int)(g/w+.5)<<8)|((int)(r/w+.5)<<16);
    }
    static int Distance(byte[] map,int x,int y,int w,int h)
    {
        // MiDaS predicts relative distance, square 256x256, pixel centres.
        int u=Math.Max(0,Math.Min(255*256,(2*x+1)*32768/w-128));
        int v=Math.Max(0,Math.Min(255*256,(2*y+1)*32768/h-128));
        int top=(v>>8)*256,bottom=Math.Min(255*256,top+256),lo=u>>8,hi=Math.Min(255,lo+1);
        u&=255;v&=255;
        int a=map[top+lo]*(256-u)+map[top+hi]*u;
        int b=map[bottom+lo]*(256-u)+map[bottom+hi]*u;
        return (a*(256-v)+b*v+32768)>>16;
    }
    unsafe void Blur(BitmapData data,int amount,int power,byte[] distance,int depth)
    {
        int longSide=Math.Max(width,height);
        float sigma=Sigma(amount,height);
        step=longSide>2560?16:longSide>960?8:4;
        if(sigma<step*1.7f)step/=2;
        sw=(width+step-1)/step; sh=(height+step-1)/step;
        if(small==null || sw*sh!=small.Length)
        {
            small=new int[sw*sh];
            reduced=new Weighted[sw*sh];work=new Weighted[sw*sh];
        }
        if(blurred==null || blurred.Length!=width*sh)blurred=new int[width*sh];
        Parallel.For(0,sh,Pixels.Options,y=>{
            int row=y*sw;
            for(int x=0;x<sw;x++)reduced[row+x]=Tile(data,x*step,y*step);
        });
        int veil=(Math.Max(0,Math.Min(100,power))*250+50)/100;
        int average=Average();
        Spread(sigma);
        bool variable=distance!=null && depth>0;
        if(variable)
        {
            if(distance.Length!=256*256)throw new ArgumentException("distance");
            depth=Math.Min(100,depth);
            if(near==null || near.Length!=small.Length)near=new int[small.Length];
            for(int i=0;i<small.Length;i++)near[i]=BackgroundColor(reduced[i],average);
            // The second Gaussian adds variance only to the far plane.
            Spread(Math.Max(2.4*sigma,height/29.0));
        }
        Parallel.For(0,sh,Pixels.Options,y=>{
            int row=y*sw;
            for(int x=0;x<sw;x++)
            {
                int i=row+x;
                int c=BackgroundColor(reduced[i],average);
                if(variable)
                {
                    int far=(Distance(distance,x,y,sw,sh)*depth+50)/100;
                    c=Interpolate(near[i],c,far);
                }
                small[i]=Interpolate(c,average,veil);
            }
            int pitch=step*2;
            for(int x=0,dst=y*width;x<width;x++,dst++)
            {
                int pos=Math.Max(0,2*x+1-step),left=pos/pitch,right=Math.Min(sw-1,left+1);
                int u=(pos&(pitch-1))*(256/pitch);
                blurred[dst]=Interpolate(small[row+left],small[row+right],u);
            }
        });
    }
    // A tile wholly inside the person has no background colour. It is
    // missing data, not a black sample to interpolate into a nearby edge.
    static int Interpolate(int a,int b,int t)
    {
        return a<0?b:b<0?a:Blend(a,b,t);
    }
    static int Blend(int a,int b,int t)
    {
        if (t==0) return a;
        if (t>=255) return b;
        int rb=unchecked((((a&0xff00ff)*(256-t)+(b&0xff00ff)*t+0x800080)>>8)&0xff00ff);
        int g=(((a&0xff00)*(256-t)+(b&0xff00)*t+0x8000)>>8)&0xff00;
        return rb|g;
    }
    public unsafe void Apply(Bitmap frame,Backdrop mode,PersonMask person,string picture,int amount,int power=0,int[] prepared=null,
        byte[] distance=null,int depth=0)
    {
        if (mode==Backdrop.Off) return;
        if (person==null) throw new ArgumentNullException("person");
        if (frame.Width>8192 || frame.Height>8192 || (long)frame.Width*frame.Height>9000000)
            throw new ArgumentException();
        Size(frame.Width,frame.Height,person.Side);
        Upsample(person);
        if (mode==Backdrop.Picture)
        {
            if(prepared!=null && prepared.Length!=width*height)throw new ArgumentException("prepared");
            if(prepared!=null)scene=prepared;
            else if(cached!=picture || scene==null)scene=Decode(picture,width,height);
            cached=picture;
        }
        else { scene=null;cached=null; }
        var bits=Pixels.Lock(frame,ImageLockMode.ReadWrite);
        try
        {
            if (mode==Backdrop.Blur) Blur(bits,amount,power,distance,depth);
            Parallel.For(0,height,Pixels.Options,y=>{
                int* line=(int*)((byte*)bits.Scan0+y*bits.Stride);
                int i=dy[y]>>8,t=dy[y]&255,lo=i*width,hi=Math.Min(side-1,i+1)*width;
                int top=0,bottom=0,v=0;
                if(mode==Backdrop.Blur)
                {
                    int pitch=2*step,pos=Math.Max(0,2*y+1-step),row=pos/pitch;
                    top=row*width;
                    bottom=Math.Min(sh-1,row+1)*width;
                    v=(pos&(pitch-1))*(256/pitch);
                }
                for(int x=0;x<width;x++)
                {
                    int a=rows[lo+x]+(((rows[hi+x]-rows[lo+x])*t+128)>>8);
                    if (a==255) continue;
                    if (mode==Backdrop.Remove)
                    {
                        // Never leave RGB information from removed pixels in a PNG.
                        line[x]=a==0 ? 0 : (line[x]&0xffffff) | a<<24;
                        continue;
                    }
                    int bg=mode==Backdrop.Picture?scene[y*width+x]:Interpolate(blurred[top+x],blurred[bottom+x],v);
                    if(mode==Backdrop.Blur && bg<0)continue;
                    line[x]=unchecked((int)0xff000000)|Blend(bg,line[x],a);
                }
            });
        }
        finally { frame.UnlockBits(bits); }
    }
}
