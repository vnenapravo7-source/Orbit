using System;
using System.Runtime.CompilerServices;

// Shared source sampling and colour-guided refinement of PPHumanSeg.
static class BackgroundGuide
{
    // A single nearest pixel aliases a 4K or 1440p texture directly into
    // both person networks. Average a bounded footprint before decimation.
    // Two 16-bit lanes hold R/B, another holds green, with room for 16 taps.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Lanes(uint c)
    {
        if((c>>24)==0)return 0;
        return (c&0xff00ffu)|((ulong)(c&0xff00u)<<24);
    }
    // Two adjacent little-endian BGRA pixels per load. The ordinary
    // opaque-camera path sums four pixels without branching on each alpha.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe ulong Four(uint* left,uint* right)
    {
        const ulong alpha=0xff000000ff000000UL;
        ulong a=*(ulong*)left,b=*(ulong*)right;
        if((a&b&alpha)!=alpha)
            return Lanes(left[0])+Lanes(left[1])+Lanes(right[0])+Lanes(right[1]);
        const ulong rb=0x00ff00ff00ff00ffUL,g=0x0000ff000000ff00UL;
        ulong pairs=(a&rb)+(b&rb),green=(a&g)+(b&g);
        return (uint)pairs+(pairs>>32) | (((uint)green+(green>>32))<<24);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static unsafe int Average(uint* center,int stride,int taps)
    {
        ulong sum;
        if(taps==4)
        {
            uint* p=center-2;
            sum=Four(p-2*stride,p-2*stride+2)+Four(p-stride,p-stride+2)+
                Four(p,p+2)+Four(p+stride,p+stride+2);
            sum=(sum+0x800080008UL)>>4;
        }
        else sum=(Four(center-1-stride,center-1)+0x200020002UL)>>2;
        return (int)((sum&0xff00ffUL)|((sum>>24)&0xff00UL));
    }
    internal static int Footprint(int w,int h,int targetW,int targetH)
    {
        int ratio=Math.Min(w/targetW,h/targetH);
        return ratio>=4?4:ratio>=2?2:1;
    }

    const int N=192,Side=N*2;
    static readonly byte[] weights=BuildWeights();
    static byte[] BuildWeights()
    {
        var table=new byte[1+3*255*255/32];
        for(int i=0;i<table.Length;i++)table[i]=(byte)(255*24/(24+i));
        return table;
    }

    // Centre-aligned bilinear RGB sampling. Avoids a nearest-neighbour
    // rounding jump when a webcam alternates between neighbouring pixels.
    internal static void Input(byte[] rgb,int width,int height,float[] dst)
    {
        const int area=N*N;
        const float gain=2f/(255*65536);
        var columns=new int[N];
        for(int x=0;x<N;x++)columns[x]=Math.Max(0,Math.Min((width-1)*256,(2*x+1)*width*128/N-128));
        for(int y=0,d=0;y<N;y++)
        {
            int v=Math.Max(0,Math.Min((height-1)*256,(2*y+1)*height*128/N-128));
            int top=(v>>8)*width*3,bot=Math.Min(top+width*3,(height-1)*width*3);
            int t=v&255;
            for(int x=0;x<N;x++,d++)
            {
                int left=(columns[x]>>8)*3,right=Math.Min(left+3,(width-1)*3),u=columns[x]&255;
                for(int c=0;c<3;c++)
                {
                    int a=rgb[top+left+c]*(256-u)+rgb[top+right+c]*u;
                    int b=rgb[bot+left+c]*(256-u)+rgb[bot+right+c]*u;
                    dst[d+area*c]=(a*(256-t)+b*t)*gain-1;
                }
            }
        }
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Similarity(byte[] rgb,int i,int r,int g,int b)
    {
        int dr=r-rgb[i],dg=g-rgb[i+1],db=b-rgb[i+2];
        return weights[(dr*dr+dg*dg+db*db)>>5];
    }

    internal static void Refine(PersonMask mask,byte[] rgb,int width,int height)
    {
        byte[] source=mask.Alpha;
        var fine=new byte[Side*Side];
        var cols=new int[Side];
        var rows=new int[Side];
        var smallX=new int[N];
        var smallY=new int[N];
        for(int i=0;i<Side;i++)
        {
            cols[i]=((2*i+1)*width/(2*Side))*3;
            rows[i]=((2*i+1)*height/(2*Side))*width*3;
        }
        for(int i=0;i<N;i++)
        {
            smallX[i]=((2*i+1)*width/(2*N))*3;
            smallY[i]=((2*i+1)*height/(2*N))*width*3;
        }
        // Only trust semantic samples surrounded by compatible neighbours
        // as colour references. A saturated but misplaced boundary pixel
        // cannot be its own evidence that it is part of the subject.
        var core=new byte[N*N];
        for(int y=1;y<N-1;y++)
        for(int x=1,p=y*N+1;x<N-1;x++,p++)
        {
            if(source[p]>218 && source[p-N]>155 && source[p+N]>155 && source[p-1]>155 && source[p+1]>155)
                core[p]=2;
            if(source[p]<37 && source[p-N]<100 && source[p+N]<100 && source[p-1]<100 && source[p+1]<100)
                core[p]=1;
        }
        for(int y=0,k=0;y<Side;y++)
        {
            int v=Math.Max(0,Math.Min((N-1)*4,y*2-1));
            int top=(v>>2)*N,bot=Math.Min(top+N,(N-1)*N);
            v&=3;
            for(int x=0;x<Side;x++,k++)
            {
                int u=Math.Max(0,Math.Min((N-1)*4,x*2-1));
                int left=u>>2,right=Math.Min(left+1,N-1);
                u&=3;
                int a=source[top+left]*(4-u)+source[top+right]*u;
                int b=source[bot+left]*(4-u)+source[bot+right]*u;
                int alpha=(a*(4-v)+b*v+8)>>4;
                if(alpha>0 && alpha<255)
                {
                    int offset=rows[y]+cols[x],px=x>>1,py=y>>1;
                    int r=rgb[offset],g=rgb[offset+1],blue=rgb[offset+2];
                    int sum=0,total=0,min=255,max=0,front=-1,back=-1;
                    // Joint bilateral interpolation only inside uncertain
                    // contours. The sparse outer ring helps with thin hair.
                    for(int j=Math.Max(0,py-3);j<=Math.Min(N-1,py+3);j++)
                    for(int i=Math.Max(0,px-3);i<=Math.Min(N-1,px+3);i++)
                    {
                        int d=Math.Abs(i-px)+Math.Abs(j-py);
                        if(d>3)continue;
                        int color=Similarity(rgb,smallX[i]+smallY[j],r,g,blue);
                        byte region=core[j*N+i];
                        if(region==2 && color>front)front=color;
                        if(region==1 && color>back)back=color;
                        if(d==3)continue;
                        int weight=color*(d==0?4:d==1?3:2);
                        total+=weight;
                        sum+=source[j*N+i]*weight;
                        if(color>max)max=color;
                        if(color<min)min=color;
                    }
                    // If the subject and wall look alike, keep the network's
                    // estimate. Never generate a silhouette from colour alone.
                    if(front>=0 && back>=0 && Math.Abs(front-back)>50)
                    {
                        int edge=255*front/(front+back);
                        int amount=Math.Min(234,(Math.Abs(front-back)-40)*2);
                        alpha+=((edge-alpha)*amount+128)>>8;
                    }
                    else if(total>0 && max-min>38)
                    {
                        int edge=(sum+total/2)/total;
                        int amount=Math.Min(208,max-min-30);
                        alpha+=((edge-alpha)*amount+128)>>8;
                    }
                }
                fine[k]=(byte)(alpha<3?0:alpha>252?255:alpha);
            }
        }
        mask.HighRes=fine;
        mask.HighSize=Side;
    }
}
