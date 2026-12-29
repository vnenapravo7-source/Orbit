using System;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;

sealed partial class BackgroundMotion
{
    // One colour match against a distant sample of skin or clothing is
    // not evidence of a moving person. A pixel that would reverse a solid
    // semantic prediction must have independent spatial support. Use camera
    // pixels here, not the coarse tracking grid (a cell can cover 18x15 px).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static bool Agrees(Pair pair,int pixel,bool entering)
    {
        if(((uint)pixel>>24)==0)return false;
        int weight;
        int t=pair.Project(pixel,out weight);
        return weight>64 && (entering?t>166:t<90);
    }
    static unsafe bool Supported(BitmapData bits,int* row,int x,int y,Pair pair,bool entering)
    {
        int support=0;
        if(x>0 && Agrees(pair,row[x-1],entering))support++;
        if(x+1<bits.Width && Agrees(pair,row[x+1],entering))support++;
        if(y>0 && Agrees(pair,*(int*)((byte*)(row+x)-bits.Stride),entering))support++;
        if(y+1<bits.Height && Agrees(pair,*(int*)((byte*)(row+x)+bits.Stride),entering))support++;
        return support>=2;
    }

    // Only reject small, disconnected foreground fragments. Eroding the
    // whole mask would remove hair, close finger gaps and trim every edge.
    // Label horizontal runs; the ordinary case needs a few hundred entries.
    struct Run
    {
        internal int X,End,Offset,Parent,Mass;
    }
    Run[] runs=new Run[1536];
    int Root(int r)
    {
        while(runs[r].Parent!=r)
        {
            runs[r].Parent=runs[runs[r].Parent].Parent;
            r=runs[r].Parent;
        }
        return r;
    }
    void RemoveSpecks(int n)
    {
        int count=0,start=0;
        for(int y=0;y<n;y++)
        {
            int prev=start,offset=y*n;
            start=count;
            for(int x=0;x<n;)
            {
                while(x<n && full[offset+x]<12)x++;
                if(x==n)break;
                int left=x,mass=0;
                do{mass+=full[offset+x];x++;}while(x<n && full[offset+x]>=12);
                if(count>=runs.Length)Array.Resize(ref runs,2*runs.Length);
                int parent=count;
                // Include diagonals. A thin, slanted strand may only touch
                // the row above at its end.
                while(prev<start && runs[prev].End<left)prev++;
                for(int r=prev;r<start && runs[r].X<=x;r++)
                {
                    int other=Root(r);
                    if(other==parent)continue;
                    if(parent==count)parent=other;
                    else
                    {
                        if(runs[parent].Mass<runs[other].Mass)
                        {int swap=parent;parent=other;other=swap;}
                        runs[other].Parent=parent;
                        runs[parent].Mass+=runs[other].Mass;
                    }
                }
                runs[count++]=new Run{X=left,End=x,Parent=parent,Offset=offset+left};
                runs[parent].Mass+=mass;
            }
        }
        int threshold=Math.Max(4,n*n/6200)*255;
        for(int i=0;i<count;i++)
            if(runs[Root(i)].Mass<threshold)
                Array.Clear(full,runs[i].Offset,runs[i].End-runs[i].X);
    }

    readonly int[] priorColor=new int[Count];
    readonly byte[] motionDelta=new byte[Count];
    byte[] priorMask;
    int priorWidth,priorHeight,priorTick;
    long priorTime;
    void ForgetMask(){priorWidth=0;}

    void FilterMatte(PersonMask source,bool unmix)
    {
        int n=source.Side;
        RemoveSpecks(n);
        if(unmix){ForgetMask();return;}
        int now=Environment.TickCount;
        int width=source.Reference.Width,height=source.Reference.Height;
        bool reuse=priorWidth==width && priorHeight==height && priorMask!=null &&
                   priorMask.Length==full.Length && source.Time>=priorTime && source.Time-priorTime<230 &&
                   unchecked((uint)(now-priorTick))<300;
        if(reuse)
        {
            // Gate the alpha history on raw motion in this exposure and
            // adjacent cells. Never feed processed colours into tracking.
            for(int i=0;i<Count;i++)motionDelta[i]=(byte)Distance(priorColor[i],current[i]);
            for(int y=0,p=0;y<H;y++)
            {
                int first=Boundary(y,n,H),end=Boundary(y+1,n,H);
                for(int x=0;x<W;x++,p++)
                {
                    int d=motionDelta[p];
                    if(x>0)d=Math.Max(d,motionDelta[p-1]);
                    if(x+1<W)d=Math.Max(d,motionDelta[p+1]);
                    if(y>0)d=Math.Max(d,motionDelta[p-W]);
                    if(y+1<H)d=Math.Max(d,motionDelta[p+W]);
                    if(d>=23)continue;
                    int keep=Math.Min(193,(23-d)*14);
                    int left=Boundary(x,n,W),right=Boundary(x+1,n,W);
                    for(int j=first;j<end;j++)
                    for(int k=j*n+left,limit=j*n+right;k<limit;k++)
                    {
                        int value=full[k],delta=priorMask[k]-value;
                        int amount=Math.Abs(delta);
                        if(delta==0 || amount>=126)continue;
                        // Never reintroduce a revealed patch of background.
                        if(value<12 && delta>0 || value>243 && delta<0)continue;
                        // A moving outline may cross two regions of the same
                        // colour. Smooth small jitter, release larger changes.
                        int history=d<=5 || amount<=32?keep:keep*(126-amount)/94;
                        full[k]=(byte)(value+((delta*history+128)>>8));
                    }
                }
            }
        }
        if(priorMask==null || priorMask.Length!=full.Length)priorMask=new byte[full.Length];
        Buffer.BlockCopy(full,0,priorMask,0,full.Length);
        Buffer.BlockCopy(current,0,priorColor,0,Count*4);
        priorWidth=width;priorHeight=height;priorTime=source.Time;priorTick=now;
    }
}
