using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

// Output is always the final composited image, never the raw DirectShow
// frame. A stale, hidden, mismatched or partly converted frame is black.
sealed partial class VirtualFrames : IDisposable
{
    static readonly int[] Heights={720,1080,1440,2160};
    readonly int maxIndex;
    int w,h,bytes;
    readonly object gate=new object();
    readonly Stopwatch clock=Stopwatch.StartNew();
    long lastRequested=-5000,stamp=-5000;
    int revision=-1,epoch;
    bool closed,privateFrame=true,requested,fresh;
    internal bool NeedsFrame
    {
        get{lock(gate)return !closed && !privateFrame && requested && clock.ElapsedMilliseconds-lastRequested<=600;}
    }
    byte[] front,back;
    internal int Length {get{lock(gate)return bytes;}}
    internal int Height {get{lock(gate)return h;}}
    internal bool Hidden {get{lock(gate)return closed || privateFrame;}}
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
        requested=fresh=false;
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
            back=front;front=destination;fresh=true;stamp=clock.ElapsedMilliseconds;
        }
    }
    internal bool Pull(byte[] output)
    {
        bool first;
        return Pull(output,out first);
    }
    internal bool Pull(byte[] output,out bool first)
    {
        first=false;
        lock(gate)
        {
            if(output.Length!=bytes)throw new ArgumentException();
            lastRequested=clock.ElapsedMilliseconds;requested=!closed && !privateFrame;
            if(!closed && !privateFrame && front!=null && lastRequested-stamp<=250)
            {
                Buffer.BlockCopy(front,0,output,0,bytes);
                first=fresh;
                fresh=false;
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
        var rect=MediaView.Fit(source.Size,new Rectangle(0,0,width,height));
        if(rect.Width>source.Width || rect.Height>source.Height)
        {
            using(var larger=Bilinear.Scale(source,rect.Size))Encode(larger,nv,width,height,rect);
            return;
        }
        Encode(source,nv,width,height,rect);
    }
    static unsafe void Encode(Bitmap frame,byte[] output,int width,int height,Rectangle rect)
    {
        var data=Pixels.Lock(frame,ImageLockMode.ReadOnly);
        try
        {
            int jobs=Math.Min(Pixels.Options.MaxDegreeOfParallelism,Math.Max(1,height/64));
            fixed(byte* first=output)
            {
                var start=(IntPtr)first;
                Parallel.For(0,jobs,Pixels.Options,i=>Rows(data,(byte*)start,width,height,rect,
                    i*(height/2)/jobs,(i+1)*(height/2)/jobs));
            }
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
