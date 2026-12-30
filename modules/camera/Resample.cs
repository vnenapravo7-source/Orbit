using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading.Tasks;

// Separable Keys cubic (a = -0.5). Widen the footprint when shrinking.
// Explicit pixel-centre coordinates avoid device-dependent DrawImage sampling,
// particularly when a neural x2 output must be reduced to the requested size.
static unsafe class Resample
{
    const int Unit=4096;
    sealed class Axis
    {
        internal readonly int[] Start,Offset,Weights;
        internal readonly int Span;
        internal Axis(int source,int target)
        {
            double ratio=(double)source/target,footprint=Math.Max(1,ratio);
            Span=Math.Min(source,1+(int)Math.Ceiling(4*footprint));
            Start=new int[target];Offset=new int[target+1];Weights=new int[checked(target*Span)];
            var coefficients=new double[Span];
            int pos=0;
            for(int i=0;i<target;i++)
            {
                double center=(i+.5)*ratio-.5;
                int left=Math.Max(0,(int)Math.Ceiling(center-2*footprint));
                int end=Math.Min(source,(int)Math.Floor(center+2*footprint)+1);
                int nearest=Math.Max(left,Math.Min(end-1,(int)Math.Floor(center+.5)));
                double sum=0;
                for(int j=left;j<end;j++)
                {
                    double t=Math.Abs(j-center)/footprint;
                    double w=t<1?1+t*t*(1.5*t-2.5):-.5*(t-1)*(t-2)*(t-2);
                    sum+=coefficients[j-left]=w;
                }
                Start[i]=left;Offset[i]=pos;
                int total=0;
                for(int j=left;j<end;j++)
                    total+=Weights[pos++]=(int)Math.Round(coefficients[j-left]*Unit/sum);
                Weights[Offset[i]+nearest-left]+=Unit-total;
            }
            Offset[target]=pos;
        }
    }
    static void Horizontal(byte* p,Axis x,int[] line)
    {
        int length=x.Start.Length;
        for(int i=0;i<length;i++)
        {
            byte* q=p+4*x.Start[i];
            int a=0,b=0,g=0,r=0;
            for(int j=x.Offset[i];j<x.Offset[i+1];j++,q+=4)
            {
                int w=x.Weights[j]*q[3];
                a+=w;b+=w*q[0];g+=w*q[1];r+=w*q[2];
            }
            int k=i*4;
            line[k]=(b+2048)>>12;line[k+1]=(g+2048)>>12;
            line[k+2]=(r+2048)>>12;line[k+3]=(a+8)>>4;
        }
    }
    static void Rows(BitmapData src,BitmapData dst,Axis h,Axis v,int begin,int end)
    {
        // Ring buffer: at most one filter footprint per worker. No full-size
        // float planes, including when a phone is in portrait orientation.
        int width=dst.Width;
        var rows=new int[v.Span][];
        int next=v.Start[begin];
        int[] acc=new int[width*4];
        for(int y=begin;y<end;y++)
        {
            int first=v.Start[y],upper=first+v.Offset[y+1]-v.Offset[y];
            Array.Clear(acc,0,acc.Length);
            for(int j=first;j<upper;j++)
            {
                int z=j%v.Span;
                if(rows[z]==null)rows[z]=new int[acc.Length];
                var values=rows[z];
                if(j>=next)
                {
                    Horizontal((byte*)src.Scan0+src.Stride*j,h,values);
                    next=j+1;
                }
                int w=v.Weights[v.Offset[y]+j-first];
                for(int i=0;i<acc.Length;i++)acc[i]+=values[i]*w;
            }
            byte* q=(byte*)dst.Scan0+dst.Stride*y;
            for(int x=0,i=0;x<width;x++,i+=4,q+=4)
            {
                int alpha=(acc[i+3]+128)>>8;
                if(alpha<Unit/2){*(uint*)q=0;continue;}
                q[3]=FrameOps.Saturate((alpha+Unit/2)>>12);
                for(int c=0;c<3;c++)q[c]=FrameOps.Saturate((acc[i+c]+alpha/2)/alpha);
            }
        }
    }
    // When enlarging opaque video, coverage is constant. Keep the same
    // coefficients and intermediate rounding as the general alpha path.
    static bool Opaque(BitmapData data)
    {
        const ulong alpha=0xff000000ff000000UL;
        for(int y=0;y<data.Height;y++)
        {
            uint* p=(uint*)((byte*)data.Scan0+y*data.Stride);
            int i=0;
            for(;i+1<data.Width;i+=2)if((*(ulong*)(p+i)&alpha)!=alpha)return false;
            if(i<data.Width && p[i]>>24!=255)return false;
        }
        return true;
    }

    struct Four
    {
        internal int X,A,B,C,D;
    }

    static Four[] Taps(Axis axis,int length)
    {
        var taps=new Four[axis.Start.Length];
        for(int i=0;i<taps.Length;i++)
        {
            int from=axis.Offset[i],end=axis.Offset[i+1],s=axis.Start[i];
            // Only drop trailing zeroes. Dropping leading zeroes would
            // make the four-row ring rewind at integer phases (e.g. 3x).
            while(end>from && axis.Weights[end-1]==0)end--;
            if(end-from>4)return null;
            int x=Math.Min(s,length-4);
            var t=new Four{X=x};
            for(int j=from;j<end;j++)
            {
                int w=axis.Weights[j];
                switch(s-x+j-from)
                {
                    case 0:t.A=w;break;
                    case 1:t.B=w;break;
                    case 2:t.C=w;break;
                    case 3:t.D=w;break;
                    default:return null;
                }
            }
            taps[i]=t;
        }
        return taps;
    }

    struct Sample { internal long RB;internal int G; }
    // A Keys magnification spans four samples. The negative lobes weigh
    // less than 1/5 in total even at the clipped boundary. Bias each
    // 21-bit sum by 2^18 to keep the lanes independent in signed math.
    const long lane=(1L<<21)-1;
    const int bias=1<<18;
    const long round=bias*(1+(1L<<21)+(1L<<42));
    static void OpaqueHorizontal(uint* src,int length,Four[] plan,long[] scratch,Sample[] to)
    {
        fixed (long* expanded=scratch)
        fixed (Four* taps=plan)
        fixed (Sample* target=to)
        {
            for(int x=0;x<length;x++)
            {
                uint c=src[x];
                expanded[x]=(c&255u)|(((long)c&0xff00)<<13)|(((long)c&0xff0000)<<26);
            }
            for(int i=0;i<plan.Length;i++)
            {
                var t=taps[i];
                int p=t.X;
                long sum=round+t.A*expanded[p]+t.B*expanded[p+1]+t.C*expanded[p+2]+t.D*expanded[p+3];
                int b=((int)(sum&lane)-bias)*255+2048;
                int g=((int)((sum>>21)&lane)-bias)*255+2048;
                int r=((int)(sum>>42)-bias)*255+2048;
                target[i].RB=((long)(r>>12)<<32)+(b>>12);
                target[i].G=g>>12;
            }
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    static uint OpaqueByte(int v)
    {
        const int alpha=255*Unit;
        // Divide by 4096 then 255. The reciprocal is exact throughout
        // the in-range channel values. Clamp both undershoot and ringing.
        int value=((((v+alpha/2)>>12)+1)*257)>>16;
        return value<0?0u:value>255?255u:(uint)value;
    }
    static void OpaqueRows(BitmapData src,BitmapData dst,Four[] h,Four[] v,int begin,int end)
    {
        int width=dst.Width;
        var rows=new Sample[4][];
        var expanded=new long[src.Width];
        for(int i=0;i<4;i++)rows[i]=new Sample[width];
        int next=v[begin].X;
        for(int y=begin;y<end;y++)
        {
            var t=v[y];
            for(;next<t.X+4;next++)
                OpaqueHorizontal((uint*)((byte*)src.Scan0+src.Stride*next),src.Width,h,expanded,rows[next&3]);
            fixed(Sample* a=rows[t.X&3],b=rows[(t.X+1)&3],c=rows[(t.X+2)&3],d=rows[(t.X+3)&3])
            {
                uint* p=(uint*)((byte*)dst.Scan0+dst.Stride*y);
                for(int x=0;x<width;x++)
                {
                    // Red and blue share an accumulator. The low sum can
                    // be negative. Add a bias before extracting red so a
                    // borrow from blue cannot change its value.
                    long rb=t.A*a[x].RB+t.B*b[x].RB+t.C*c[x].RB+t.D*d[x].RB;
                    int g=t.A*a[x].G+t.B*b[x].G+t.C*c[x].G+t.D*d[x].G;
                    p[x]=0xff000000u|OpaqueByte((int)rb)|(OpaqueByte(g)<<8)|(OpaqueByte((int)((rb+(1L<<30))>>32))<<16);
                }
            }
        }
    }

    // DXGI R32G32B32A32_SINT holds the left coordinate and the first
    // three coefficients. The fourth is the remainder to exactly 4096.
    internal static int[] ShaderTaps(Size source,Size target)
    {
        if(source.Width<4 || source.Height<4 || target.Width<source.Width ||
           target.Height<source.Height || target.Width>8192 || target.Height>8192 ||
           (long)target.Width*target.Height>9000000)throw new ArgumentOutOfRangeException("target");
        // Keep the output dimensions in the first texel. Some SM5
        // compilers can't query dimensions on a write-only texture.
        int pitch=(Math.Max(target.Width,target.Height)+1)*4;
        var data=new int[pitch*2];
        data[0]=target.Width;data[1]=target.Height;
        for(int row=0;row<2;row++)
        {
            int length=row==0?source.Width:source.Height;
            var taps=Taps(new Axis(length,row==0?target.Width:target.Height),length);
            if(taps==null)throw new NotSupportedException("Для масштабирования нужен фильтр шире четырёх пикселей.");
            for(int i=0,k=row*pitch+4;i<taps.Length;i++,k+=4)
            {
                var t=taps[i];
                data[k]=t.X;data[k+1]=t.A;data[k+2]=t.B;data[k+3]=t.C;
            }
        }
        return data;
    }

    internal static Bitmap Scale(Bitmap source,Size size,bool optimizeOpaque=true)
    {
        if(size.Width<1 || size.Height<1 || (long)size.Width*size.Height>9000000 ||
           size.Width>8192 || size.Height>8192 || source.Width>8192 || source.Height>8192)
            throw new ArgumentOutOfRangeException("size");
        if(source.Size==size)return source.Clone(new Rectangle(Point.Empty,size),PixelFormat.Format32bppArgb);
        var h=new Axis(source.Width,size.Width);
        var v=new Axis(source.Height,size.Height);
        // Bound row-cache memory for extreme, non-camera aspect changes.
        if((long)v.Span*size.Width>1500000)
            throw new ArgumentOutOfRangeException("size","Слишком большая разница пропорций.");
        Bitmap image=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppArgb);
        try
        {
            var input=Pixels.Lock(source,ImageLockMode.ReadOnly);
            try
            {
                var output=Pixels.Lock(image,ImageLockMode.WriteOnly);
                try
                {
                    int n=Math.Min(Pixels.Options.MaxDegreeOfParallelism,Math.Max(1,size.Height/48));
                    Four[] cols=null,rows=null;
                    if(optimizeOpaque && input.Width>=4 && input.Height>=4 && size.Width>=input.Width &&
                       size.Height>=input.Height && Opaque(input))
                    {
                        cols=Taps(h,input.Width);rows=Taps(v,input.Height);
                    }
                    if(cols!=null && rows!=null)
                        Parallel.For(0,n,Pixels.Options,i=>OpaqueRows(input,output,cols,rows,i*size.Height/n,(i+1)*size.Height/n));
                    else
                        Parallel.For(0,n,Pixels.Options,i=>Rows(input,output,h,v,i*size.Height/n,(i+1)*size.Height/n));
                }
                finally{image.UnlockBits(output);}
            }
            finally{source.UnlockBits(input);}
            return image;
        }
        catch{image.Dispose();throw;}
    }
}
