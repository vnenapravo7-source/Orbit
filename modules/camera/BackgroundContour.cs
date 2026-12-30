using System;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;

sealed partial class BackgroundMotion
{
    // At 1080p a 192-wide prediction represents about ten camera pixels.
    // Re-evaluate only the contour, with colour evidence from both sides.
    // Never use a cleaned-up neighbour as a new donor on the same scan.
    byte[] contour;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe int CameraColour(uint* p,int pitch,int samples)
    {
        if(samples>1)return BackgroundGuide.Average(p,pitch,samples);
        uint c=*p;
        return c>>24==0?0:(int)(c&0xffffff);
    }
    unsafe void RefineContour(BitmapData bits,int n)
    {
        if(contour==null || contour.Length!=full.Length)contour=new byte[full.Length];
        Buffer.BlockCopy(full,0,contour,0,full.Length);
        int pitch=bits.Stride/4,taps=BackgroundGuide.Footprint(bits.Width,bits.Height,n,n);
        int* col=stackalloc int[n];
        int* row=stackalloc int[n];
        for(int i=0;i<n;i++)
        {
            col[i]=(2*i+1)*bits.Width/(2*n);
            row[i]=(2*i+1)*bits.Height/(2*n)*pitch;
        }
        uint* pixels=(uint*)bits.Scan0;
        // A two-sided gradient is the local normal. Skip both solid regions
        // and ambiguous texture. Use a stronger correction during motion.
        int confidence=subjectChanges<3?2:6;
        for(int y=4;y<n-4;y++)
        for(int x=4,k=y*n+x;x<n-4;x++,k++)
        {
            int a=contour[k];
            if(a<8 || a>247)continue;
            int dx=contour[k+2]-contour[k-2],dy=contour[k+3*n]-contour[k-3*n];
            int gx=Math.Abs(dx),gy=Math.Abs(dy);
            if(gx+gy<96)continue;
            int u=gx*2<gy?0:dx>0?2:-2,v=gy*2<gx?0:dy>0?3:-3;
            int offset=v*n+u;
            if(contour[k+offset]<212 || contour[k-offset]>43)
            {
                u+=Math.Sign(u);v+=Math.Sign(v);offset=v*n+u;
                if(contour[k+offset]<212 || contour[k-offset]>43)continue;
            }
            int fg=CameraColour(pixels+row[y+v]+col[x+u],pitch,taps);
            int bg=CameraColour(pixels+row[y-v]+col[x-u],pitch,taps);
            var pair=new Pair(fg,bg,1900);
            if(pair.Trust<=0)continue;
            int weight;
            int t=pair.Project(CameraColour(pixels+row[y]+col[x],pitch,taps),out weight);
            if(weight<16)continue;
            weight=weight*confidence>>3;
            int value=a+(((t-a)*weight+128)>>8);
            full[k]=(byte)(value<3?0:value>252?255:value);
        }
    }

    // The compact network can classify a patch of the wall or the top of
    // a chair as opaque. Require two independent kinds of support to trim it:
    // a continuous colour path OUT to known background and a colour barrier
    // towards the solid interior of the person. A same-colour sleeve or a
    // contour with no clear interior stays with the semantic prediction.
    readonly byte[] interior=new byte[Count],exterior=new byte[Count],nearBody=new byte[Count];
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    int EdgeCost(byte[] costs,int src,int dst)
    {
        if(costs[src]>=64)return 64;
        int d=Distance(stable[src],stable[dst]);
        return d>26?64:costs[src]+2+Math.Max(0,d-8);
    }

    void Propagate(byte[] costs)
    {
        for(int p=0;p<Count;p++)
        {
            int cost=costs[p];
            if(cost>0 && p>=W)cost=Math.Min(cost,EdgeCost(costs,p-W,p));
            if(cost>0 && p%W!=0)cost=Math.Min(cost,EdgeCost(costs,p-1,p));
            costs[p]=(byte)cost;
        }
        for(int p=Count-1;p>=0;p--)
        {
            int cost=costs[p];
            if(cost>0 && p<Count-W)cost=Math.Min(cost,EdgeCost(costs,p+W,p));
            if(cost>0 && p%W!=W-1)cost=Math.Min(cost,EdgeCost(costs,p+1,p));
            costs[p]=(byte)cost;
        }
    }

    // Distance through the image without colour penalties. In particular,
    // a disconnected hand can be far from the torso even in a flat scene.
    // Distance alone is not evidence that the hand belongs to the room.
    void CoreDistance()
    {
        for(int p=0;p<Count;p++)
        {
            int v=interior[p];
            if(p>=W)v=Math.Min(v,nearBody[p-W]+1);
            if(p%W!=0)v=Math.Min(v,nearBody[p-1]+1);
            nearBody[p]=(byte)v;
        }
        for(int p=Count-1;p>=0;p--)
        {
            int v=nearBody[p];
            if(p<Count-W)v=Math.Min(v,nearBody[p+W]+1);
            if(p%W!=W-1)v=Math.Min(v,nearBody[p+1]+1);
            nearBody[p]=(byte)v;
        }
    }

    readonly byte[] confirmed=new byte[Count];
    Reference lastTrim;
    unsafe void CleanCompact(BitmapData bits,PersonMask source,int strength,int stability)
    {
        if(strength==0){lastTrim=null;return;}
        int n=source.Side;
        bool reset=lastTrim==null || lastTrim.Width!=bits.Width || lastTrim.Height!=bits.Height ||
            unchecked((uint)(source.Reference.Tick-lastTrim.Tick))>250;
        bool changed=source.Reference!=lastTrim;
        lastTrim=source.Reference;
        int known=0;
        for(int y=0,p=0;y<H;y++)
        for(int x=0;x<W;x++,p++)
        {
            bool core=alpha[p]>241 && x>=5 && y>=6 && x<W-5 && y<H-6 &&
                alpha[p-5]>228 && alpha[p+5]>228 && alpha[p-W*6]>228 && alpha[p+W*6]>228 &&
                alpha[p-3-W*3]>220 && alpha[p+3-W*3]>220 &&
                alpha[p-3+W*3]>220 && alpha[p+3+W*3]>220;
            interior[p]=core?(byte)0:(byte)64;
            if(core)known++;
            bool clear=alpha[p]<10 && x>=1 && y>=1 && x<W-1 && y<H-1 &&
                alpha[p-1]<24 && alpha[p+1]<24 && alpha[p-W]<24 && alpha[p+W]<24;
            exterior[p]=clear?(byte)0:(byte)64;
        }
        if(known<Count/50){lastTrim=null;return;}
        CoreDistance();
        Propagate(interior);
        Propagate(exterior);

        int pitch=bits.Stride/4,taps=BackgroundGuide.Footprint(bits.Width,bits.Height,n,n);
        strength=Math.Min(256,strength*5+16);
        for(int p=0;p<Count;p++)
        {
            int margin=interior[p]-exterior[p];
            int estimate=exterior[p]>=48 || interior[p]<36 || interior[p]-2*nearBody[p]<24 ? 0 :
                Math.Max(0,Math.Min(255,(margin-16)*12));
            if(active[p]==2)estimate=0;
            else if(!reset && stability>0 && Distance(priorColor[p],stable[p])<10)
            {
                int h=changed?Math.Min(218,stability*4):256;
                estimate+=((confirmed[p]-estimate)*h+128)>>8;
            }
            exterior[p]=confirmed[p]=(byte)estimate;
        }
        // Each tracking cell can cover 15 or more camera pixels. Force the
        // removal boundary to follow the current camera exposure instead of
        // carving a block out of a sleeve or leaving an opaque square.
        int* neighbours=stackalloc int[9];
        for(int y=0,p=0;y<H;y++)
        for(int x=0;x<W;x++,p++)
        {
            if(active[p]==2 || interior[p]<12 || nearBody[p]>20)continue;
            if(alpha[p]==0 && x>0 && x+1<W && y>0 && y+1<H &&
               (alpha[p-1]|alpha[p+1]|alpha[p-W]|alpha[p+W])==0)continue;
            int count=0;
            for(int j=Math.Max(0,y-1);j<=Math.Min(y+1,H-1);j++)
            for(int i=Math.Max(0,x-1);i<=Math.Min(x+1,W-1);i++)
            {
                int q=j*W+i;
                if(exterior[q]!=0)neighbours[count++]=q;
            }
            if(count==0)continue;
            int top=Boundary(y,n,H),bottom=Boundary(y+1,n,H);
            int left=Boundary(x,n,W),right=Boundary(x+1,n,W);
            for(int j=top;j<bottom;j++)
            {
                uint* row=(uint*)bits.Scan0+((2*j+1)*bits.Height/(2*n))*pitch;
                for(int i=left,k=j*n+left;i<right;i++,k++)
                {
                    if(full[k]==0)continue;
                    int c=CameraColour(row+((2*i+1)*bits.Width/(2*n)),pitch,taps);
                    int weight=0,second=0;
                    for(int t=0;t<count;t++)
                    {
                        int q=neighbours[t];
                        if(exterior[q]<=second)continue;
                        int d=Distance(c,stable[q]);
                        int w=Math.Min((int)exterior[q],(24-d)*18);
                        if(w>weight){second=weight;weight=w;}else if(w>second)second=w;
                    }
                    weight=(second*3+weight+2)/4;
                    int v=(full[k]*(256-((weight*strength+127)/255))+128)>>8;
                    full[k]=(byte)(v<6?0:v);
                }
            }
        }
    }
}
