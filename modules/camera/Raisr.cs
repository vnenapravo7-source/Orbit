// CPU implementation of the Intel Library for Video Super Resolution
// high-resolution, 8-bit, one-pass RAISR pipeline. The upstream coefficient
// tables are optional downloads. See docs/raisr.md for licence and attribution.
// Original algorithm and tables copyright (c) 2022, Intel Corporation.
// SPDX-License-Identifier: BSD-3-Clause
using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

sealed class Raisr : IDisposable
{
    const string Source="https://raw.githubusercontent.com/OpenVisualCloud/Video-Super-Resolution-Library/"+
        "ea37e77bcf705a5f8ffeab56b83424bed6ea2461/filters_";
    const int Buckets=24*3*3,Patch=11,Area=121,Margin=6;
    static readonly VisionModel OneHalf=Table("1.5",1,"38e58df189952a3c39a0b8b40e716bc4607138993700e20f90b81bbea94e060c");
    static readonly VisionModel Twice=Table("2",4,"4f17a198a594e4680d49bc90c890fdd5d29de829c4b7527929b9bbd5e0403918");
    // Use the existing immutable download descriptor for a binary table.
    // These are not ONNX graphs and never enter a WinML session.
    static VisionModel Table(string scale,int phases,string sha)
    {
        return new VisionModel("intel-raisr-"+scale+"x.bin",Source+scale+"x/filters_highres/filterbin_2_8",
            16+Buckets*phases*Area*4,sha,new long[]{Buckets,phases,Area},"filters",new string[0],new int[0]);
    }
    internal static VisionModel[] Models { get { return new[]{OneHalf,Twice}; } }
    internal static Size OutputSize(Size input,int ratio)
    {
        if(ratio!=3 && ratio!=4)throw new ArgumentOutOfRangeException("ratio");
        if(input.Width<=0 || input.Height<=0 || input.Width>8192 || input.Height>8192)
            throw new ArgumentOutOfRangeException("input");
        int w=input.Width*ratio/2,h=input.Height*ratio/2;
        if(w>8192 || h>8192 || (long)w*h>9000000)throw new ArgumentException("Для RAISR нужен результат не более 9 Мп.");
        return new Size(w,h);
    }
    static float[] Read(string folder,int phases)
    {
        var descriptor=phases==1?OneHalf:Twice;
        using(var file=descriptor.Verified(folder))
        using(var reader=new BinaryReader(file))
        {
            if(reader.ReadUInt32()!=0x32337066 || reader.ReadInt32()!=Buckets || reader.ReadInt32()!=phases ||
                reader.ReadInt32()!=Area || !BitConverter.IsLittleEndian)throw new InvalidDataException("Проверьте таблицу фильтров RAISR.");
            var weights=new float[Buckets*phases*Area];
            byte[] data=reader.ReadBytes(weights.Length*4);
            if(data.Length!=weights.Length*4)throw new EndOfStreamException("Неполная таблица RAISR.");
            Buffer.BlockCopy(data,0,weights,0,data.Length);
            for(int i=0;i<weights.Length;i++)
                if(!(Math.Abs(weights[i])<64))throw new InvalidDataException("Некорректный коэффициент RAISR.");
            return weights;
        }
    }

    readonly object gate=new object();
    readonly Size source;
    readonly int width,height,phases,threads;
    readonly int[] columns,rows;
    readonly float strengthLow,strengthHigh,coherenceLow,coherenceHigh;
    float[] weights,raw,filtered;
    float[][] scratch;
    byte[] valid;
    RaisrNative native;
    internal bool Accelerated { get {return native!=null;} }
    bool disposed;
    internal Raisr(string folder,Size input,int ratio) : this(folder,input,ratio,true) { }
    internal Raisr(string folder,Size input,int ratio,bool useAcceleration)
    {
        Size size=OutputSize(input,ratio);
        source=input;
        width=size.Width;height=size.Height;
        threads=Math.Max(1,Math.Min(Math.Min(8,Environment.ProcessorCount-1),height/72));
        phases=ratio==3?1:4;
        weights=Read(folder,phases);
        // Qfactor_strbin_2_8 and Qfactor_cohbin_2_8 from the exact same
        // upstream revisions as the phase filters. Two thresholds per axis.
        strengthLow=ratio==3?.001149f:.001269f;
        strengthHigh=ratio==3?.020424f:.022169f;
        coherenceLow=CoherenceLimit(ratio==3?.213046f:.192916f);
        coherenceHigh=CoherenceLimit(ratio==3?.441748f:.405942f);
        columns=Coordinates(source.Width,width);
        rows=Coordinates(source.Height,height);
        if(useAcceleration && width>=20 && height>=13)native=RaisrNative.TryOpen(weights);
    }
    static int[] Coordinates(int input,int output)
    {
        var map=new int[output];
        for(int i=0;i<output;i++)
            map[i]=Math.Max(0,Math.Min((input-1)*256,(int)(((2L*i+1)*input*128+output/2)/output)-128));
        return map;
    }

    // c=(sqrt(L1)-sqrt(L2))/(sqrt(L1)+sqrt(L2)). Comparing L2 with
    // L1 * ((1-c)/(1+c))^2 avoids two square roots at every output pixel.
    static float CoherenceLimit(float c)
    {
        float ratio=(1-c)/(1+c);
        return ratio*ratio;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Angle(float b,float denom)
    {
        // Quantise atan2(b,L1-d) modulo pi into 24 bins. The Intel reference
        // maps b==0 to 0 even when the horizontal gradient dominates.
        if(b==0)return 0;
        float y=Math.Abs(b),x=Math.Max(0,denom);
        bool steep=y>x;
        float value=steep?x/y:y/x;
        int bin=value<.41421356237f?
            (value<.13165249759f?0:value<.26794919243f?1:2):
            (value<.57735026919f?3:value<.76732698798f?4:value<1?5:6);
        if(steep)bin=11-bin;
        if(b<0)bin=bin==6 && y==x?18:23-bin;
        return bin;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    int Bucket(float a,float b,float d)
    {
        float delta=a-d,root=(float)Math.Sqrt(delta*delta+4*b*b);
        float large=(a+d+root)*.5f,small=Math.Max(0,(a+d-root)*.5f);
        int angle=Angle(b,large-d);
        int strength=large<=strengthLow?0:large<=strengthHigh?1:2;
        int coherence=small>=large*coherenceLow?0:small>=large*coherenceHigh?1:2;
        return angle*9+strength*3+coherence;
    }

    // One stripe per worker with bounded row storage. Neither the tensor field
    // nor all 121 neighbouring pixel values are materialised for a full image.
    void Prepare()
    {
        if(raw!=null)return;
        int area=width*height;
        filtered=new float[area];
        valid=new byte[area];
        scratch=new float[threads][];
        for(int i=0;i<threads;i++)scratch[i]=new float[width*3*(Patch+1)];
        raw=new float[area];
    }
    sealed class Operation
    {
        readonly Func<bool> cancel;
        volatile bool cancelled;
        public Operation(Func<bool> callback){cancel=callback;}
        public bool Stop()
        {
            if(cancel==null)return false;
            if(cancelled)return true;
            lock(this)
            {
                if(!cancelled && cancel())cancelled=true;
                return cancelled;
            }
        }
        public void Check(){if(Stop())throw new OperationCanceledException();}
    }
    void Workers(Action<int> work,Operation job)
    {
        if(threads==1)work(0);
        else Parallel.For(0,threads,work);
        job.Check();
    }
    unsafe void VectorPass(BitmapData data,int strength,int stage,int worker,Operation job)
    {
        int first=Margin+(height-2*Margin)*worker/threads;
        int end=Margin+(height-2*Margin)*(worker+1)/threads;
        fixed(float* src=raw,dest=filtered,coeff=native.Filters,buffer=scratch[worker])
        fixed(byte* safe=valid)
        {
            var stripe=new RaisrNative.Stripe{
                Source=src,Result=dest,Valid=safe,Filters=coeff,Scratch=buffer,Pixels=(byte*)data.Scan0,
                Stride=data.Stride,Width=width,Height=height,Phases=phases,Strength=strength,Stage=stage,
                StrengthLow=strengthLow,StrengthHigh=strengthHigh,CoherenceLow=coherenceLow,CoherenceHigh=coherenceHigh};
            // Poll the caller's frame budget between bounded native batches.
            int batch=stage==1?96:Math.Max(12,Math.Min(64,64000/width));
            for(int y=first;y<end;y+=batch)
            {
                if(job.Stop())return;
                stripe.First=y;
                stripe.End=Math.Min(end,y+batch);
                if(native.Batch(ref stripe)!=1)throw new InvalidOperationException("Проверьте размер кадра RAISR.");
            }
        }
    }

    // At 2x every phase is a quarter-pixel multiple. Keep four 16-bit
    // lanes across both axes. Rounding twice can inject a one-code edge
    // into a low-contrast surface before the trained filter sees it.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Expanded(uint pixel)
    {
        return (pixel | ((ulong)pixel<<24))&0x00ff00ff00ff00ffUL;
    }
    static uint Quarter(uint a,uint b,uint c,uint d,uint u,uint v)
    {
        if((a&b&c&d)<0xff000000u)return PortraitEffects.Sample(a,b,c,d,u,v);
        uint x=u>>6,y=v>>6;
        ulong top=Expanded(a)*(4-x)+Expanded(b)*x;
        ulong bottom=Expanded(c)*(4-x)+Expanded(d)*x;
        ulong sum=((top*(4-y)+bottom*y+0x0008000800080008UL)>>4)&0x00ff00ff00ff00ffUL;
        return unchecked((uint)(sum | (sum>>24)));
    }

    unsafe void Interpolate(BitmapData input,BitmapData output,bool refine,Operation job,bool exact)
    {
        var interpolation=native==null?null:exact?native.InterpolateExact:native.Interpolate;
        Workers(worker=>{
            int end=(worker+1)*height/threads;
            if(refine && interpolation!=null && Math.Abs((long)input.Stride)<=65536 && Math.Abs((long)output.Stride)<=65536)
            {
                fixed(int* xx=columns,yy=rows)
                fixed(float* src=raw,dest=filtered)
                fixed(byte* safe=valid)
                {
                    var resample=new RaisrNative.Resize{
                        Input=(byte*)input.Scan0,Output=(byte*)output.Scan0,Columns=xx,Rows=yy,
                        Source=src,Result=dest,Valid=safe,InputStride=input.Stride,OutputStride=output.Stride,
                        InputWidth=source.Width,InputHeight=source.Height,Width=width,Height=height};
                    for(int start=worker*height/threads;start<end;start+=48)
                    {
                        if(job.Stop())return;
                        resample.First=start;
                        resample.End=Math.Min(end,start+48);
                        if(interpolation(ref resample)!=1)throw new InvalidOperationException("Проверьте размер кадра RAISR.");
                    }
                }
                return;
            }
            for(int y=worker*height/threads;y<end;y++)
            {
                if((y&15)==0 && job.Stop())return;
                int v=rows[y],top=v>>8,bottom=Math.Min(top+1,source.Height-1);
                uint* a=(uint*)((byte*)input.Scan0+top*input.Stride);
                uint* b=(uint*)((byte*)input.Scan0+bottom*input.Stride);
                uint* line=(uint*)((byte*)output.Scan0+y*output.Stride);
                int run=0;
                for(int x=0,p=y*width;x<width;x++,p++)
                {
                    int u=columns[x],left=u>>8,right=Math.Min(left+1,source.Width-1);
                    uint pixel=exact?Quarter(a[left],a[right],b[left],b[right],(uint)(u&255),(uint)(v&255)):
                          PortraitEffects.Sample(a[left],a[right],b[left],b[right],(uint)(u&255),(uint)(v&255));
                    line[x]=pixel;
                    if(!refine)continue;
                    // Work in full-range BT.709-like luma, keeping the colour
                    // and straight alpha of the premultiplied interpolation.
                    float value=(float)(((pixel>>16&255)*54+(pixel>>8&255)*183+(pixel&255)*19+128)>>8);
                    raw[p]=filtered[p]=value;
                    run=(pixel>>24)==255?run+1:0;
                    if(x>=Margin*2)valid[p-Margin]=(byte)(run>Margin*2?1:0);
                }
            }
        },job);
    }

    // Normalised sigma=2 Gaussian over an 11x11 patch. Central differences
    // span two pixels, hence the factor 1/(2*255) for 8-bit input.
    const float G0=.20056541424f,G1=.17699835683f,G2=.12164907301f,G3=.0651140566f,
        G4=.02714357714f,G5=.00881222929f;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe float Horizontal(float* p)
    {
        return G0*p[0]+G1*(p[-1]+p[1])+G2*(p[-2]+p[2])+G3*(p[-3]+p[3])+
            G4*(p[-4]+p[4])+G5*(p[-5]+p[5]);
    }
    unsafe void Gradients(float* src,float* buffer,int y)
    {
        float* tmp=buffer+Patch*width*3;
        float* output=buffer+(y%Patch)*width*3;
        float* line=src+y*width;
        int w=width;
        const float k=1f/510;
        for(int x=1;x<w-1;x++)
        {
            float a=(line[x+w]-line[x-w])*k,b=(line[x+1]-line[x-1])*k;
            tmp[x]=a*a;tmp[x+w]=a*b;tmp[x+2*w]=b*b;
        }
        for(int x=Margin;x<w-Margin;x++)
        {
            output[x]=Horizontal(tmp+x);
            output[x+w]=Horizontal(tmp+x+w);
            output[x+2*w]=Horizontal(tmp+x+2*w);
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe float Vertical(float** lines,int x)
    {
        return G0*lines[5][x]+G1*(lines[4][x]+lines[6][x])+G2*(lines[3][x]+lines[7][x])+
            G3*(lines[2][x]+lines[8][x])+G4*(lines[1][x]+lines[9][x])+G5*(lines[0][x]+lines[10][x]);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe float Dot(float* patch,float* coefficients,int w)
    {
        float left=0,centre=0,right=0;
        for(int y=0;y<Patch;y++)
        {
            left+=patch[0]*coefficients[0]+patch[1]*coefficients[1]+patch[2]*coefficients[2]+patch[3]*coefficients[3];
            centre+=patch[4]*coefficients[4]+patch[5]*coefficients[5]+patch[6]*coefficients[6]+patch[7]*coefficients[7];
            right+=patch[8]*coefficients[8]+patch[9]*coefficients[9]+patch[10]*coefficients[10];
            patch+=w;
            coefficients+=Patch;
        }
        return left+centre+right;
    }
    unsafe void Filter(int worker,Operation job)
    {
        int w=width,h=height;
        int first=Margin+(h-2*Margin)*worker/threads;
        int end=Margin+(h-2*Margin)*(worker+1)/threads;
        float** rows=stackalloc float*[Patch];
        fixed(float* src=raw,dest=filtered,coeff=weights,buffer=scratch[worker])
        fixed(byte* safe=valid)
        {
            for(int y=first-5;y<first+5;y++)Gradients(src,buffer,y);
            for(int y=first;y<end;y++)
            {
                if((y&3)==0 && job.Stop())return;
                Gradients(src,buffer,y+5);
                for(int i=0;i<Patch;i++)rows[i]=buffer+((y+i-5)%Patch)*3*w;
                for(int x=Margin,p=y*w+x;x<w-Margin;x++,p++)
                {
                    // Ignore the complete 13x13 stencil at a transparency
                    // boundary, including the 1-pixel gradient margin.
                    if(safe[p]==0)continue;
                    int yy=1;
                    for(;yy<=Margin;yy++)if((safe[p-w*yy]&safe[p+w*yy])==0)break;
                    if(yy<=Margin)continue;
                    float a=Vertical(rows,x),d=Vertical(rows,x+w*2);
                    if(a+d==0)continue;
                    int bin=Bucket(a,Vertical(rows,x+w),d);
                    int phase=phases==1?0:((y-5)&1)*2+((x-5)&1);
                    float value=Dot(src+p-5*w-5,coeff+(bin*phases+phase)*Area,w);
                    if(value>=0 && value<=255)dest[p]=value;
                }
            }
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe int Change(float* source,float* estimate,int offset)
    {
        return (source[offset]<source[0])!=(estimate[offset]<estimate[0])?1:0;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Clamp(int value){return (uint)(value<0?0:value>255?255:value);}
    // At 1.5x a sensor cell covers two or three pixels per axis. The
    // common even-size phases are 2/3 + 1/3 and 1/3 + 2/3. Odd camera
    // sizes require the actual footprint after output-size truncation.
    struct Footprint
    {
        internal readonly int First;
        internal readonly float A,B,C;
        internal Footprint(int x,int sensor,int high)
        {
            int position=x*high;
            First=position/sensor;
            int left=sensor-position%sensor,right=Math.Max(0,high-left-sensor);
            A=left/(float)high;
            B=(high-left-right)/(float)high;
            C=right/(float)high;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe int Stable(float* a,float* b,int w)
    {
        // Census bits that retained the same ordering after filtering.
        return 8-Change(a,b,-w-1)-Change(a,b,-w)-Change(a,b,1-w)-Change(a,b,-1)-
            Change(a,b,1)-Change(a,b,w-1)-Change(a,b,w)-Change(a,b,w+1);
    }

    // Project the unmodified estimate and the proposed correction back
    // onto sensor cells. Choose the bounded least-squares gain that best
    // reconstructs the measured input. Neither a reference image nor a
    // second inference pass is needed. Sparse sampling is bounded at 4K.
    unsafe int ConsistentStrength(BitmapData input,int requested,Operation job)
    {
        int iw=input.Width,ih=input.Height,w=width;
        int dx=2*(iw/160)+1,dy=2*(ih/104)+1;
        double cross=0,energy=0;
        int count=0;
        fixed(float* src=raw,estimate=filtered)
        {
            for(int y=5;y<ih-5;y+=dy)
            {
                job.Check();
                var vertical=new Footprint(y,ih,height);
                uint* row=(uint*)((byte*)input.Scan0+y*input.Stride);
                for(int x=5+y*7%dx;x<iw-5;x+=dx)
                {
                    uint pixel=row[x];
                    if(pixel<0xff000000u)continue;
                    var horizontal=new Footprint(x,iw,w);
                    float basis=0,correction=0;
                    for(int j=0;j<3;j++)
                    {
                        float wy=j==0?vertical.A:j==1?vertical.B:vertical.C;
                        if(wy==0)break;
                        int p=(vertical.First+j)*w+horizontal.First;
                        for(int i=0;i<3;i++,p++)
                        {
                            float wx=i==0?horizontal.A:i==1?horizontal.B:horizontal.C;
                            if(wx==0)break;
                            float weight=wx*wy;
                            basis+=weight*src[p];
                            correction+=weight*(estimate[p]-src[p])*Stable(src+p,estimate+p,w)*.125f;
                        }
                    }
                    int measured=(int)(((pixel>>16&255)*54+(pixel>>8&255)*183+(pixel&255)*19+128)>>8);
                    cross+=(measured-basis)*correction;
                    energy+=correction*correction;
                    count++;
                }
            }
        }
        if(count==0)return requested;
        // Include the variance of a one-code quantisation interval, so
        // flat regions and sensor noise cannot induce unbounded gain.
        double noise=count/12.0;
        double gain=Math.Max(0,Math.Min(1,(cross-(phases==4?noise:0))/(energy+noise)));
        if(phases==4)
        {
            // The four 2x kernels already reconstruct a soft optical edge.
            // Let them retain their gain where the correction is clear.
            // Use the projection near one code RMS and drop unresolvable
            // changes below the quantisation floor.
            if(cross<=noise)return 0;
            gain+=(1-gain)*energy/(energy+count);
            if(gain*gain*energy<noise)return 0;
        }
        return (int)(requested*gain+.5);
    }

    unsafe void Blend(BitmapData data,int strength,int worker,Operation job)
    {
        int w=width,h=height;
        int first=Margin+(h-2*Margin)*worker/threads;
        int end=Margin+(h-2*Margin)*(worker+1)/threads;
        float gain=strength/800f;
        fixed(float* src=raw,dest=filtered)
        {
            for(int y=first;y<end;y++)
            {
                if((y&15)==0 && job.Stop())return;
                uint* line=(uint*)((byte*)data.Scan0+y*data.Stride);
                for(int x=Margin,p=y*w+x;x<w-Margin;x++,p++)
                {
                    float change=dest[p]-src[p];
                    if(Math.Abs(change)<.5f)continue;
                    int delta=(int)Math.Floor(change*Stable(src+p,dest+p,w)*gain+.5f);
                    if(delta==0)continue;
                    uint v=line[x];
                    line[x]=0xff000000|Clamp((int)((v>>16)&255)+delta)<<16|
                        Clamp((int)((v>>8)&255)+delta)<<8|Clamp((int)(v&255)+delta);
                }
            }
        }
    }

    // Input ownership remains with the caller. The returned bitmap is owned
    // by the caller, including at zero strength or for a sub-patch image.
    internal Bitmap Scale(Bitmap frame,int strength,Func<bool> cancel)
    {
        return ScaleCore(frame,strength,cancel,true);
    }
    // Reference path for independent validation of the unmodified Intel
    // coefficients, subpixel phases and the two implementations.
    internal Bitmap ScaleReference(Bitmap frame,int strength,Func<bool> cancel)
    {
        return ScaleCore(frame,strength,cancel,false);
    }
    Bitmap ScaleCore(Bitmap frame,int strength,Func<bool> cancel,bool adapt)
    {
        lock(gate)
        {
            if(disposed)throw new ObjectDisposedException("Raisr");
            if(frame==null || frame.Size!=source)throw new ArgumentException("Изменился размер кадра RAISR.");
            if(strength<0 || strength>100)throw new ArgumentOutOfRangeException("strength");
            var job=new Operation(cancel);
            job.Check();
            bool refine=strength!=0 && width>2*Margin && height>2*Margin;
            if(refine)Prepare();
            var output=new Bitmap(width,height,PixelFormat.Format32bppArgb);
            try
            {
                var destination=Pixels.Lock(output,ImageLockMode.ReadWrite);
                try
                {
                    var input=Pixels.Lock(frame,ImageLockMode.ReadOnly);
                    bool vector=native!=null && Math.Abs((long)destination.Stride)<=65536;
                    try
                    {
                        Interpolate(input,destination,refine,job,adapt && phases==4);
                        if(refine)
                        {
                            if(vector)Workers(worker=>VectorPass(destination,strength,0,worker,job),job);
                            else Workers(worker=>Filter(worker,job),job);
                            if(adapt)strength=ConsistentStrength(input,strength,job);
                        }
                    }
                    finally {frame.UnlockBits(input);}
                    if(refine && strength!=0)
                    {
                        if(vector)Workers(worker=>VectorPass(destination,strength,1,worker,job),job);
                        else Workers(worker=>Blend(destination,strength,worker,job),job);
                    }
                }
                finally { output.UnlockBits(destination); }
                return output;
            }
            catch { output.Dispose();throw; }
        }
    }
    public void Dispose()
    {
        lock(gate)
        {
            disposed=true;
            if(native!=null){native.Dispose();native=null;}
            valid=null;weights=raw=filtered=null;scratch=null;
        }
    }
}
