using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

// Output is always the final composited image, never the raw DirectShow
// frame. A stale, hidden, mismatched or partly converted frame is black.
sealed class VirtualFrames : IDisposable
{
    static readonly int[] Heights={720,1080,1440,2160};
    readonly int maxIndex;
    int w,h,bytes;
    readonly object gate=new object();
    readonly Stopwatch clock=Stopwatch.StartNew();
    long lastRequested=-5000,stamp=-5000;
    int revision=-1,epoch;
    bool closed,privateFrame=true,requested;
    internal bool NeedsFrame
    {
        get{lock(gate)return !closed && !privateFrame && requested && clock.ElapsedMilliseconds-lastRequested<=600;}
    }
    byte[] front,back;
    internal int Length {get{lock(gate)return bytes;}}
    internal int Height {get{lock(gate)return h;}}
    internal static uint Format(int height,bool fast)
    {
        int index=Array.IndexOf(Heights,height);
        if(index<0)throw new ArgumentOutOfRangeException();
        return (uint)((index&1)|((index&2)<<1)|(fast && height<2160?2:0));
    }
    internal static int ResolveHeight(int selected,int capture,Size actual)
    {
        if(selected!=0)
        {
            if(Array.IndexOf(Heights,selected)<0)throw new ArgumentOutOfRangeException("selected");
            return selected;
        }
        // "Как на камере" follows the negotiated physical size. For an
        // uncommon mode pick the first 16:9 canvas that fits both axes.
        if(actual.Width>0 && actual.Height>0)
        {
            foreach(int height in Heights)
                if(height>=actual.Height && height*16/9>=actual.Width)return height;
            return Heights[Heights.Length-1];
        }
        return Array.IndexOf(Heights,capture)<0?Heights[0]:capture;
    }
    internal VirtualFrames(int width,int height)
    {
        maxIndex=Array.IndexOf(Heights,height);
        if(maxIndex<0 || width!=height*16/9)throw new ArgumentOutOfRangeException();
        Select(maxIndex+1);
    }
    // A validated one-byte request chooses an offered format. On a mode change
    // old pixels are discarded and the first pull is a black frame.
    internal bool Select(int request)
    {
        if(request<1 || request>maxIndex+1)return false;
        lock(gate)
        {
            if(closed)return false;
            int next=Heights[request-1];
            if(next==h)return true;
            Forget();
            h=next;w=h*16/9;bytes=w*h*3/2;
            return true;
        }
    }
    internal void Update(int version,bool hide)
    {
        lock(gate)
        {
            if(closed)return;
            if(revision!=version || hide!=privateFrame)Forget();
            revision=version;privateFrame=hide;
        }
    }
    void Forget()
    {
        epoch++;
        if(front!=null)Array.Clear(front,0,front.Length);
        if(back!=null)Array.Clear(back,0,back.Length);
        front=back=null;
        stamp=lastRequested=-5000;
        requested=false;
    }
    internal void Detach()
    {
        lock(gate)Forget();
    }
    internal static void Black(byte[] data)
    {
        int y=data.Length*2/3;
        Fill(data,0,y,16);Fill(data,y,data.Length-y,128);
    }
    static void Fill(byte[] pixels,int start,int count,byte value)
    {
        int filled=Math.Min(64,count);
        for(int i=0;i<filled;i++)pixels[start+i]=value;
        while(filled<count)
        {
            int amount=Math.Min(count-filled,filled);
            Buffer.BlockCopy(pixels,start,pixels,start+filled,amount);
            filled+=amount;
        }
    }
    // A single producer calls Offer. The consumer takes a copy so a slow
    // downstream client cannot hold a bitmap or the camera worker hostage.
    internal void Offer(Bitmap frame,int version)
    {
        byte[] destination;
        int targetWidth,targetHeight,generation;
        lock(gate)
        {
            if(closed || privateFrame || !requested || revision!=version || clock.ElapsedMilliseconds-lastRequested>600)return;
            // Never encode more frames than the consumer asks for (e.g.
            // a 30 Hz browser connected to a 60 Hz preview).
            requested=false;
            generation=epoch;
            targetWidth=w;targetHeight=h;
            destination=back??new byte[bytes];back=null;
        }
        try {ConvertFrame(frame,destination,targetWidth,targetHeight);}
        catch {Array.Clear(destination,0,destination.Length);throw;}
        lock(gate)
        {
            if(closed || epoch!=generation || privateFrame || revision!=version)
            {
                Array.Clear(destination,0,destination.Length);
                return;
            }
            back=front;front=destination;stamp=clock.ElapsedMilliseconds;
        }
    }
    internal bool Pull(byte[] output)
    {
        lock(gate)
        {
            if(output.Length!=bytes)throw new ArgumentException();
            lastRequested=clock.ElapsedMilliseconds;requested=!closed && !privateFrame;
            if(!closed && !privateFrame && front!=null && lastRequested-stamp<=250)
            {
                Buffer.BlockCopy(front,0,output,0,bytes);
                return true;
            }
        }
        Black(output);
        return false;
    }
    internal static void ConvertFrame(Bitmap source,byte[] nv,int width,int height)
    {
        if(width<2 || height<2 || width>3840 || height>2160 || ((width|height)&1)!=0 ||
           nv==null || nv.Length!=width*height*3/2)throw new ArgumentOutOfRangeException();
        if(source.Width==width && source.Height==height){Encode(source,nv);return;}
        using(var resized=new Bitmap(width,height,PixelFormat.Format32bppArgb))
        {
            using(var g=Graphics.FromImage(resized))
            {
                g.Clear(Color.Black);
                g.InterpolationMode=InterpolationMode.Bilinear;
                g.DrawImage(source,MediaView.Fit(source.Size,new Rectangle(0,0,width,height)));
            }
            Encode(resized,nv);
        }
    }
    static unsafe void Encode(Bitmap frame,byte[] output)
    {
        var data=Pixels.Lock(frame,ImageLockMode.ReadOnly);
        try
        {
            int width=data.Width,height=data.Height;
            if((width|height)%2!=0 || output.Length!=width*height*3/2)throw new ArgumentOutOfRangeException();
            // BT.601 limited range. Each UV element is the mean of its 2x2
            // cell. Transparent pixels are composited onto black.
            Parallel.For(0,height/2,Pixels.Options,pair=>{
                byte* row=(byte*)data.Scan0+pair*2*data.Stride;
                int y=pair*2*width,uv=height*width+pair*width;
                for(int x=0;x<width;x+=2)
                {
                    int red=0,green=0,blue=0;
                    for(int i=0;i<2;i++)
                    {
                        byte* p=row+i*data.Stride+x*4;
                        int dst=y+x+i*width;
                        for(int j=0;j<2;j++,p+=4)
                        {
                            int b=p[0],g=p[1],r=p[2],a=p[3];
                            if(a!=255){b=(b*a+127)/255;g=(g*a+127)/255;r=(r*a+127)/255;}
                            output[dst+j]=(byte)(((66*r+129*g+25*b+128)>>8)+16);
                            red+=r;green+=g;blue+=b;
                        }
                    }
                    output[uv+x]=(byte)(((-38*red-74*green+112*blue+512)>>10)+128);
                    output[uv+x+1]=(byte)(((112*red-94*green-18*blue+512)>>10)+128);
                }
            });
        }
        finally{frame.UnlockBits(data);}
    }
    public void Dispose()
    {
        lock(gate)
        {
            closed=true;
            Forget();
        }
    }
}
