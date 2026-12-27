using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Threading;
using System.Threading.Tasks;

// Keep the field of view, including a rotated or 4:3 camera. The virtual
// output adds bars if the negotiated video format is a different aspect.
static class FrameOps
{
    internal static Size Fit(Size input,int height)
    {
        if(height!=1080 && height!=1440 && height!=2160)return input;
        if(input.Width<=0 || input.Height<=0)throw new ArgumentOutOfRangeException();
        int shortSide=Math.Min(input.Width,input.Height);
        int longSide=Math.Max(input.Width,input.Height);
        double scale=Math.Min(height/(double)shortSide,(height*16/9)/(double)longSide);
        return new Size(Math.Max(2,2*(int)Math.Round(input.Width*scale/2)),
                        Math.Max(2,2*(int)Math.Round(input.Height*scale/2)));
    }
    internal static void Replace(ref Bitmap input,Bitmap next)
    {
        if(input==next)return;
        Bitmap old=input;
        input=next;
        old.Dispose();
    }
    internal static Bitmap Scale(Bitmap input,Size size,bool cubic)
    {
        if(size.Width<1 || size.Height<1 || (long)size.Width*size.Height>9000000)throw new ArgumentOutOfRangeException();
        if(cubic)return Resample.Scale(input,size);
        if(!cubic && input.PixelFormat==PixelFormat.Format32bppArgb &&
           input.Width<=8192 && input.Height<=8192 && size.Width<=8192 && size.Height<=8192)
            return Bilinear.Scale(input,size);
        if(input.Size==size)return input.Clone(new Rectangle(Point.Empty,size),PixelFormat.Format32bppArgb);
        Bitmap scaled=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppArgb);
        try
        {
            using(var g=Graphics.FromImage(scaled))
            using(var a=new ImageAttributes())
            {
                a.SetWrapMode(WrapMode.TileFlipXY);
                g.CompositingMode=CompositingMode.SourceCopy;
                g.InterpolationMode=InterpolationMode.Bilinear;
                g.PixelOffsetMode=PixelOffsetMode.Half;
                g.DrawImage(input,new Rectangle(Point.Empty,size),0,0,input.Width,input.Height,GraphicsUnit.Pixel,a);
            }
            return scaled;
        }
        catch {scaled.Dispose();throw;}
    }
    internal static int Clamp(int x,int max){return x<0?0:x>max?max:x;}
    internal static byte Saturate(int value){return (byte)Clamp(value,255);}
    internal static unsafe int Y(byte* p){return (29*p[0]+150*p[1]+77*p[2]+128)>>8;}
    internal static unsafe void Add(byte* p,int delta)
    {
        if(p[3]==0){*(int*)p=0;return;}
        p[0]=Saturate(p[0]+delta);p[1]=Saturate(p[1]+delta);p[2]=Saturate(p[2]+delta);
    }
    internal static unsafe void ClearHidden(Bitmap frame)
    {
        var data=Pixels.Lock(frame,ImageLockMode.ReadWrite);
        try
        {
            Parallel.For(0,data.Height,Pixels.Options,y=>{
                uint* q=(uint*)((byte*)data.Scan0+y*data.Stride);
                for(int x=0;x<data.Width;x++) if((q[x]>>24)==0)q[x]=0;
            });
        }
        finally{frame.UnlockBits(data);}
    }
    internal static unsafe void PortraitLight(Bitmap frame, PersonMask mask,int strength)
    {
        if(mask==null || strength<=0)return;
        var data=Pixels.Lock(frame,ImageLockMode.ReadWrite);
        try
        {
            long sum=0,weight=0;
            // Sample the top of the subject with a soft skin/centre bias.
            // Dark, backlit and very light faces need different compensation.
            for(int y=0;y<144;y+=2)
            {
                byte* line=(byte*)data.Scan0+(y*data.Height/192)*data.Stride;
                for(int x=12;x<180;x+=2)
                {
                    byte* pixel=line+(x*data.Width/192)*4;
                    if(pixel[3]==0)continue;
                    int l=Y(pixel);
                    int w=mask.Alpha[x+y*192]*(pixel[2]>=pixel[1] && pixel[1]>=pixel[0]?3:1);
                    sum+=w*l;weight+=w;
                }
            }
            if(weight<1000)return;
            int lift=Clamp((int)(143-sum/weight),45)*Clamp(strength,100)/100;
            if(lift<2)return;
            var curve=new int[256];
            for(int i=0;i<256;i++)curve[i]=(int)(lift*(1-(i/255.0)*(i/255.0)));
            Parallel.For(0,data.Height,Pixels.Options,y=>{
                byte* p=(byte*)data.Scan0+y*data.Stride;
                int baseMask=(y*192/data.Height)*192;
                for(int x=0;x<data.Width;x++,p+=4)
                {
                    int alpha=mask.Alpha[baseMask+x*192/data.Width];
                    if(alpha>0)Add(p,(curve[Y(p)]*alpha+127)/255);
                }
            });
        }
        finally {frame.UnlockBits(data);}
    }
}

// CPU packing and residual fusion are the same for Windows ML with DirectML
// and its CPU provider. Work in a bounded tile with eight samples of context
// on every edge. Neither the global scene nor any camera frame goes to disk.
sealed class ResolutionKernel : IDisposable
{
    internal readonly int Width,Height,Factor;
    internal readonly Effect EffectId;
    internal readonly bool Hardware;
    readonly float[] input;
    readonly WinModel net;
    const int Halo=6;
    readonly int columns,rows,plane;
    internal ResolutionKernel(Effect id,int k,int w,int h,string folder,bool hardware)
        :this(id,k,w,h)
    {
        Hardware=hardware;
        var asset=CameraAssets.Model(id,k).ForFrame(new long[]{1,4,rows,columns},plane*k*k);
        net=new WinModel(folder,asset,hardware);
    }
    // Factored separately to test the exact camera preprocessing and fusion
    // against ONNX Runtime independently of a Windows ML installation.
    internal ResolutionKernel(Effect id,int k,int w,int h)
    {
        if(w<1 || h<1 || w>8192 || h>8192 || (long)w*h>9000000 || k<2 || k>4)
            throw new ArgumentOutOfRangeException();
        Width=w;Height=h;Factor=k;EffectId=id;
        columns=Math.Min(320,(w+1)/2)+2*Halo;
        rows=Math.Min(192,(h+1)/2)+2*Halo;
        plane=columns*rows;
        input=new float[plane*4];
    }
    internal Bitmap Apply(Bitmap frame,int strength,Func<bool> cancel)
    {
        return Run(frame,strength,x=>net.Evaluate(x)[0],cancel);
    }
    internal unsafe Bitmap Run(Bitmap frame,int strength,Func<float[],float[]> evaluate,Func<bool> cancel)
    {
        if(frame.Width!=Width || frame.Height!=Height)throw new ArgumentException("Изменился формат камеры.");
        int k=Factor;
        var size=new Size((Width*k+1)/2,(Height*k+1)/2);
        Bitmap output=FrameOps.Scale(frame,size,false);
        try
        {
            BitmapData src=null,dst=null;
            try
            {
                src=Pixels.Lock(frame,ImageLockMode.ReadOnly);
                dst=Pixels.Lock(output,ImageLockMode.ReadWrite);
                float blend=FrameOps.Clamp(strength,100)/100f;
                int bound=EffectId==Effect.Night?112:EffectId==Effect.Noise?52:EffectId==Effect.Deblock?18:32;
                int tw=columns-2*Halo,th=rows-2*Halo;
                for(int top=0;top*2<Height;top+=th)
                for(int left=0;left*2<Width;left+=tw)
                {
                    if(cancel())throw new OperationCanceledException();
                    int originX=(left-Halo)*2,originY=(top-Halo)*2;
                    Parallel.For(0,rows,Pixels.Options,y=>{
                        for(int dy=0;dy<2;dy++)
                        {
                            int sy=FrameOps.Clamp(originY+y*2+dy,Height-1);
                            byte* line=(byte*)src.Scan0+sy*src.Stride;
                            int idx=(2*dy)*plane+y*columns;
                            for(int x=0;x<columns;x++,idx++)
                            {
                                int sx=originX+x*2;
                                byte* a=line+4*FrameOps.Clamp(sx,Width-1);
                                byte* b=line+4*FrameOps.Clamp(sx+1,Width-1);
                                input[idx]=a[3]==0?-1f:FrameOps.Y(a)*(2f/255)-1f;
                                input[idx+plane]=b[3]==0?-1f:FrameOps.Y(b)*(2f/255)-1f;
                            }
                        }
                    });
                    var result=evaluate(input);
                    if(result==null || result.Length!=plane*k*k)throw new InvalidDataException("Проверьте версию модели камеры.");
                    int right=Math.Min((left+tw)*k,size.Width);
                    int bottom=Math.Min((top+th)*k,size.Height);
                    int px=left*k,py=top*k;
                    Parallel.For(py,bottom,Pixels.Options,y=>{
                        byte* p=(byte*)dst.Scan0+y*dst.Stride+px*4;
                        int off=(Halo+(y-py)/k)*columns+Halo+((y-py)%k)*k*plane;
                        for(int x=px;x<right;x++,p+=4)
                        {
                            float residual=result[off+(x-px)/k+(x-px)%k*plane];
                            if(!(residual>-16 && residual<16))continue;
                            float delta=residual*63.75f; // inverse network training gain
                            if(EffectId==Effect.Night)delta=Math.Max(0,delta)*(1-FrameOps.Y(p)/320f);
                            int d=(int)Math.Round(Math.Min(bound,Math.Max(-bound,delta))*blend);
                            FrameOps.Add(p,d);
                        }
                    });
                }
            }
            finally
            {
                if(dst!=null)output.UnlockBits(dst);
                if(src!=null)frame.UnlockBits(src);
            }
            return output;
        }
        catch{output.Dispose();throw;}
    }
    public void Dispose(){if(net!=null)net.Dispose();}
}
