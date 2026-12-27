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
sealed class BackdropMixer
{
    int[] scene,small,work;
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
                        float sw=(float)(w/scale),sh=(float)(h/scale);
                        g.DrawImage(img,new Rectangle(0,0,w,h),(img.Width-sw)/2,(img.Height-sh)/2,sw,sh,GraphicsUnit.Pixel);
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
        width=w;height=h;side=matteSide;
        dx=new int[w];dy=new int[h];
        for(int i=0;i<w;i++) dx[i]=Math.Max(0,Math.Min((side-1)*256,(int)(((long)i*2+1)*side*128/w)-128));
        for(int j=0;j<h;j++) dy[j]=Math.Max(0,Math.Min((side-1)*256,(int)(((long)j*2+1)*side*128/h)-128));
        rows=new byte[w*side]; mask=null; cached=null; scene=null;
    }
    void Upsample(PersonMask next)
    {
        if (next==mask) return;
        byte[] source=next.Matte;
        for(int y=0;y<side;y++)
        {
            int offset=y*side;
            for(int x=0;x<width;x++)
            {
                int i=dx[x]>>8,t=dx[x]&255;
                int a=source[offset+i],b=source[offset+Math.Min(side-1,i+1)];
                rows[y*width+x]=(byte)(a+(((b-a)*t+128)>>8));
            }
        }
        mask=next;
    }
    void Picture(string path)
    {
        if (cached==path && scene!=null) return;
        using (var photo=Load(path,width,height))
        {
            var bits=Pixels.Lock(photo,ImageLockMode.ReadOnly);
            try
            {
                scene=new int[width*height];
                Pixels.Copy(bits,scene);
                cached=path;
            }
            finally { photo.UnlockBits(bits); }
        }
    }
    static void BlurLine(int[] source,int[] target,int start,int stride,int length,int radius)
    {
        int r=0,g=0,b=0,size=radius*2+1;
        for (int i=-radius;i<length+radius;i++)
        {
            int p=source[start+Math.Min(length-1,Math.Max(0,i))*stride];
            b+=p&255;g+=(p>>8)&255;r+=(p>>16)&255;
            if (i<radius) continue;
            target[start+(i-radius)*stride]=b/size | (g/size)<<8 | (r/size)<<16;
            int leave=source[start+Math.Max(0,i-2*radius)*stride];
            b-=leave&255;g-=(leave>>8)&255;r-=(leave>>16)&255;
        }
    }
    int sw,sh;
    // A reduced, separable box blur and a second pass approximate a large
    // Gaussian without per-pixel GDI+ effects or additional full-size frames.
    unsafe void Blur(BitmapData data,int amount)
    {
        sw=(width+7)/8; sh=(height+7)/8;
        if (small==null || sw*sh!=small.Length)
        {
            small=new int[sw*sh]; work=new int[sw*sh];
        }
        int radius=Math.Max(1,Math.Min(20,amount*sh/1150));
        for (int y=0;y<sh;y++)
        {
            int* line=(int*)((byte*)data.Scan0+Math.Min(height-1,y*8+4)*data.Stride);
            for (int x=0;x<sw;x++) small[y*sw+x]=line[Math.Min(width-1,x*8+4)];
        }
        for(int pass=0;pass<2;pass++)
        {
            for(int y=0;y<sh;y++) BlurLine(small,work,y*sw,1,sw,radius);
            for(int x=0;x<sw;x++) BlurLine(work,small,x,sw,sh,radius);
        }
    }
    static int Blend(int a,int b,int t)
    {
        if (t==0) return a;
        if (t>=255) return b;
        int rb=unchecked((((a&0xff00ff)*(256-t)+(b&0xff00ff)*t)>>8)&0xff00ff);
        int g=(((a&0xff00)*(256-t)+(b&0xff00)*t)>>8)&0xff00;
        return rb|g;
    }
    public unsafe void Apply(Bitmap frame,Backdrop mode,PersonMask person,string picture,int amount)
    {
        if (mode==Backdrop.Off) return;
        if (person==null) throw new ArgumentNullException("person");
        if (frame.Width>8192 || frame.Height>8192 || (long)frame.Width*frame.Height>9000000)
            throw new ArgumentException();
        Size(frame.Width,frame.Height,person.Side);
        Upsample(person);
        if (mode==Backdrop.Picture) Picture(picture);
        else { scene=null;cached=null; }
        var bits=Pixels.Lock(frame,ImageLockMode.ReadWrite);
        try
        {
            if (mode==Backdrop.Blur) Blur(bits,amount);
            Parallel.For(0,height,Pixels.Options,y=>{
                int* line=(int*)((byte*)bits.Scan0+y*bits.Stride);
                int i=dy[y]>>8,t=dy[y]&255,lo=i*width,hi=Math.Min(side-1,i+1)*width;
                int top=Math.Max(0,y-4)>>3;
                int bottom=Math.Min(sh-1,top+1);
                int v=(Math.Max(0,y-4)&7)<<5;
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
                    int bg;
                    if (mode==Backdrop.Picture) bg=scene[y*width+x];
                    else
                    {
                        int col=Math.Max(0,x-4),left=col>>3,right=Math.Min(sw-1,left+1);
                        int u=(col&7)<<5;
                        int upper=Blend(small[top*sw+left],small[top*sw+right],u);
                        int lower=Blend(small[bottom*sw+left],small[bottom*sw+right],u);
                        bg=Blend(upper,lower,v);
                    }
                    line[x]=unchecked((int)0xff000000)|Blend(bg,line[x],a);
                }
            });
        }
        finally { frame.UnlockBits(bits); }
    }
}
