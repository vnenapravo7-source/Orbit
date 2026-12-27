using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

// Pixel-centre mapping, replicated end samples. Input and output have
// straight alpha. Interpolate coverage and premultiplied colour together,
// so invisible RGB cannot tint a boundary or reappear after background removal.
static unsafe class Bilinear
{
    // One extra byte for each sum. Opaque samples use all four channels
    // in the same integer. The largest lane is 255*256+128 < 2^16.
    const ulong Lanes=0x00ff00ff00ff00ffUL;
    const ulong Round=0x0080008000800080UL;
    const ulong Half16=0x0008000800080008UL;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Expand(uint v){return (v | ((ulong)v<<24))&Lanes;}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Pack(ulong sum)
    {
        sum&=Lanes;
        return unchecked((uint)(sum | (sum>>24)));
    }

    static uint Covered(uint a,uint b,uint c,uint d,int x,int y,int width,int height)
    {
        // Exact rational weights, including odd resize ratios. Up to
        // 16384*16384*255*255 fits comfortably in an unsigned 64-bit sum.
        ulong wa=(ulong)(a>>24)*(uint)((width-x)*(height-y));
        ulong wb=(ulong)(b>>24)*(uint)(x*(height-y));
        ulong wc=(ulong)(c>>24)*(uint)((width-x)*y);
        ulong wd=(ulong)(d>>24)*(uint)(x*y);
        ulong sum=wa+wb+wc+wd,area=(uint)(width*height);
        if(2*sum<area)return 0;
        uint alpha=(uint)((sum+(area>>1))/area);
        uint red=(uint)((wa*((a>>16)&255)+wb*((b>>16)&255)+wc*((c>>16)&255)+wd*((d>>16)&255)+(sum>>1))/sum);
        uint green=(uint)((wa*((a>>8)&255)+wb*((b>>8)&255)+wc*((c>>8)&255)+wd*((d>>8)&255)+(sum>>1))/sum);
        uint blue=(uint)((wa*(a&255)+wb*(b&255)+wc*(c&255)+wd*(d&255)+(sum>>1))/sum);
        return (alpha<<24)|(red<<16)|(green<<8)|blue;
    }

    // Two colour lanes per integer. At 2x the sum of the four
    // interpolation coefficients is 16. The largest channel value
    // is 16*255*255, so adding lanes can never carry into the other.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong RB(uint v){return (((ulong)(v&0xff0000u)<<16)|(v&255u))*(v>>24);}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong GA(uint v){return (((ulong)(v&0xff00u)<<24)|1u)*(v>>24);}
    // Scale = ceil(2^32 / sum). For sum <= 4080 the largest
    // numerator (255*sum + sum/2) is below 2^32 / sum, so this
    // reciprocal produces exactly the integer division result.
    static readonly uint[] Inverse=Reciprocals();
    static uint[] Reciprocals()
    {
        var inv=new uint[4081];
        for(uint i=8;i<inv.Length;i++)inv[i]=(uint)(((1UL<<32)+i-1)/i);
        return inv;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Recover(ulong rb,ulong ga)
    {
        uint sum=(uint)ga;
        if(sum<8)return 0;
        uint half=sum>>1;
        ulong inv=Inverse[sum];
        uint red=(uint)((((uint)(rb>>32)+half)*inv)>>32);
        uint green=(uint)((((uint)(ga>>32)+half)*inv)>>32);
        uint blue=(uint)((((uint)rb+half)*inv)>>32);
        return (((sum+8)>>4)<<24)|(red<<16)|(green<<8)|blue;
    }
    static void Edge(uint a,uint b,uint c,uint d,uint* first,uint* second)
    {
        ulong ra=RB(a),rb=RB(b),rc=RB(c),rd=RB(d);
        ulong ga=GA(a),gb=GA(b),gc=GA(c),gd=GA(d);
        ulong ru=3*ra+rc,rv=3*rb+rd,rw=ra+3*rc,rz=rb+3*rd;
        ulong gu=3*ga+gc,gv=3*gb+gd,gw=ga+3*gc,gz=gb+3*gd;
        first[0]=Recover(3*ru+rv,3*gu+gv);
        first[1]=Recover(ru+3*rv,gu+3*gv);
        second[0]=Recover(3*rw+rz,3*gw+gz);
        second[1]=Recover(rw+3*rz,gw+3*gz);
    }

    // At 2x every interior phase is 1/4 or 3/4. Compute both output
    // scanlines together, retaining the preceding vertical sums. No
    // temporary image or intermediate rounding for the opaque path.
    static void DoubleRow(uint* top,uint* bottom,uint* first,uint* second,int width)
    {
        uint a=top[0],c=bottom[0];
        first[0]=Covered(a,a,c,c,0,1,4,4);
        second[0]=Covered(a,a,c,c,0,3,4,4);
        ulong u=Expand(a),v=Expand(c);
        ulong leftTop=u*3+v,leftBottom=u+v*3;
        for(int x=1;x<width;x++)
        {
            uint b=top[x],d=bottom[x];
            u=Expand(b);v=Expand(d);
            ulong rightTop=u*3+v,rightBottom=u+v*3;
            int k=x*2-1;
            if((a&b&c&d)>=0xff000000u)
            {
                ulong t=leftTop+rightTop+Half16,s=leftBottom+rightBottom+Half16;
                first[k]=Pack((t+leftTop*2)>>4);
                first[k+1]=Pack((t+rightTop*2)>>4);
                second[k]=Pack((s+leftBottom*2)>>4);
                second[k+1]=Pack((s+rightBottom*2)>>4);
            }
            else if((a|b|c|d)<0x01000000u)
            {
                first[k]=first[k+1]=second[k]=second[k+1]=0;
            }
            else
            {
                Edge(a,b,c,d,first+k,second+k);
            }
            leftTop=rightTop;leftBottom=rightBottom;
            a=b;c=d;
        }
        first[2*width-1]=Covered(a,a,c,c,0,1,4,4);
        second[2*width-1]=Covered(a,a,c,c,0,3,4,4);
    }

    struct Tap
    {
        internal readonly int Left,Right,Phase;
        internal readonly uint Weight;
        internal Tap(int index,int source,int output)
        {
            int steps=2*output;
            int pos=Math.Max(0,Math.Min((source-1)*steps,(2*index+1)*source-output));
            Left=pos/steps;
            Right=Math.Min(source-1,Left+1);
            Phase=pos-Left*steps;
            Weight=(uint)((Phase*256+output)/steps);
        }
    }

    static void Row(uint* top,uint* bottom,uint* dest,Tap[] columns,Tap row,int height)
    {
        uint v=row.Weight;
        for(int x=0;x<columns.Length;x++)
        {
            Tap col=columns[x];
            uint a=top[col.Left],b=top[col.Right],c=bottom[col.Left],d=bottom[col.Right];
            if((a&b&c&d)>=0xff000000u)
            {
                uint w=col.Weight;
                ulong t=((Expand(a)*(256-w)+Expand(b)*w+Round)>>8)&Lanes;
                ulong s=((Expand(c)*(256-w)+Expand(d)*w+Round)>>8)&Lanes;
                dest[x]=Pack((t*(256-v)+s*v+Round)>>8);
            }
            else if((a|b|c|d)<0x01000000u)dest[x]=0;
            else dest[x]=Covered(a,b,c,d,col.Phase,row.Phase,2*columns.Length,2*height);
        }
    }

    static void Resize(BitmapData source,BitmapData target)
    {
        int iw=source.Width,ih=source.Height,w=target.Width,h=target.Height;
        int from=source.Stride,to=target.Stride;
        byte* src=(byte*)source.Scan0,dst=(byte*)target.Scan0;
        if(src==null || Math.Abs((long)from)<4*iw || Math.Abs((long)from)*ih>int.MaxValue)
            throw new InvalidDataException("Недоступный формат кадра.");
        if(w==iw && h==ih)
        {
            // Some residual filters want an independent copy at 1x.
            Parallel.For(0,h,Pixels.Options,y=>{
                uint* s=(uint*)(src+y*from),d=(uint*)(dst+y*to);
                for(int x=0;x<w;x++)d[x]=s[x]>=0x01000000u?s[x]:0;
            });
            return;
        }
        if(w==2*iw && h==2*ih)
        {
            // At the outer edges both pointers in a pair refer to that
            // same scanline. Adjacent iterations always own disjoint rows.
            Parallel.For(0,ih+1,Pixels.Options,y=>{
                DoubleRow((uint*)(src+Math.Max(0,y-1)*from),(uint*)(src+Math.Min(y,ih-1)*from),
                    (uint*)(dst+Math.Max(0,2*y-1)*to),(uint*)(dst+Math.Min(2*y,h-1)*to),iw);
            });
            return;
        }
        var columns=new Tap[w];
        for(int x=0;x<w;x++)columns[x]=new Tap(x,iw,w);
        Parallel.For(0,h,Pixels.Options,y=>{
            Tap row=new Tap(y,ih,h);
            Row((uint*)(src+row.Left*from),(uint*)(src+row.Right*from),(uint*)(dst+y*to),columns,row,h);
        });
    }

    internal static Bitmap Scale(Bitmap input,Size size)
    {
        var output=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppArgb);
        try
        {
            var read=input.LockBits(new Rectangle(Point.Empty,input.Size),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
            try
            {
                var write=Pixels.Lock(output,ImageLockMode.WriteOnly);
                try {Resize(read,write);}
                finally {output.UnlockBits(write);}
            }
            finally {input.UnlockBits(read);}
            return output;
        }
        catch {output.Dispose();throw;}
    }
}
