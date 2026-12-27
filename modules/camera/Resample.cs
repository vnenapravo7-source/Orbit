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
    internal static Bitmap Scale(Bitmap source,Size size)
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
