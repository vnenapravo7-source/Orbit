using System;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;

sealed partial class BackgroundMotion
{
    // At 1080p a 192-wide prediction represents about ten camera pixels.
    // Re-evaluate only the contour, with colour evidence from both sides.
    // Never use a cleaned-up neighbour as a new donor on the same scan.
    byte[] contour,spareContour;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe int CameraColour(uint* p,int pitch,int samples)
    {
        if(samples>1)return BackgroundGuide.Average(p,pitch,samples);
        uint c=*p;
        return c>>24==0?0:(int)(c&0xffffff);
    }
    unsafe void RefineContour(BitmapData bits,int n)
    {
        SizeBuffer(ref contour,ref spareContour,full.Length);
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
    readonly byte[] movingEdge=new byte[Count];
    Reference lastTrim;
    // The matte comes from an earlier exposure. Once a sleeve or face
    // crosses its boundary, colour connectivity to a former background
    // cell is no longer evidence that we can erase the new foreground.
    // Protect the neighbourhood for 180 ms, regardless of render rate.
    void ProtectMovement(bool reset)
    {
        uint elapsed=unchecked((uint)(Environment.TickCount-priorTick));
        if(reset || elapsed>=300)Array.Clear(movingEdge,0,Count);
        else if(elapsed!=0)
            for(int i=0;i<Count;i++)movingEdge[i]=(byte)Math.Max(0,movingEdge[i]-(int)elapsed);
        for(int y=0,p=0;y<H;y++)
        for(int x=0;x<W;x++,p++)
        {
            if(active[p]!=2 && (reset || Distance(priorColor[p],stable[p])<16))continue;
            int left=Math.Max(x-2,0),right=Math.Min(x+2,W-1);
            for(int j=Math.Max(y-2,0);j<=Math.Min(y+2,H-1);j++)
            for(int i=j*W+left;i<=j*W+right;i++)movingEdge[i]=180;
        }
    }

    // The compact network keeps the original prediction as well as a
    // finer, colour-corrected version. Where the subject is moving, only
    // let the original repair an edge if it describes this exact exposure.
    // A one-frame-old "fresh" mask can otherwise cut the same arm twice.
    void ConfirmMotion(PersonMask source,PersonMask guide)
    {
        if(guide==null)return;
        bool compact=guide==source;
        if(!compact && guide.Recovered!=null)ConfirmRecovered(source,guide);
        if(compact)
        {
            if(changed!=0 || subjectChanges<=30)return;
        }
        else if(changed<28 || subjectChanges<12 ||
                unchecked(guide.Reference.Tick-source.Reference.Tick)<0)return;
        var rgb=guide.Reference.Rgb;
        for(int p=0;p<Count;p++)if(rgb[p]!=current[p])return;
        int n=source.Side;
        var coarse=guide.Alpha;
        // Exclude the outer tracking cells. Both bilinear neighbours are
        // inside the 192x192 prediction for all supported output grids.
        for(int y=1;y<H-1;y++)
        for(int x=1,p=y*W+1;x<W-1;x++,p++)
        {
            int amount;
            if(compact)
            {
                if(movingEdge[p]==0 && active[p]==0)continue;
                // Preserve fine hair against a high-contrast background.
                int contrast=0;
                for(int j=p-W;j<=p+W;j+=W)
                for(int i=j-1;i<=j+1;i++)
                    contrast=Math.Max(contrast,Distance(stable[p],stable[i]));
                amount=Math.Min(224,(133-contrast)*4);
            }
            else
            {
                // A late portrait result still owns the stationary parts.
                amount=Math.Min(224,(Distance(old[p],current[p])-6)*11);
            }
            if(amount<=0)continue;
            int top=Boundary(y,n,H),bottom=Boundary(y+1,n,H);
            int left=Boundary(x,n,W),right=Boundary(x+1,n,W);
            for(int j=top;j<bottom;j++)
            {
                int q=(2*j+1)*192*128/n-128;
                int t=(q>>8)*192,v=q&255;
                for(int i=left,k=j*n+left;i<right;i++,k++)
                {
                    int z=(2*i+1)*192*128/n-128;
                    int l=t+(z>>8),u=z&255;
                    int a=coarse[l]*(256-u)+coarse[l+1]*u;
                    int b=coarse[l+192]*(256-u)+coarse[l+193]*u;
                    int target=(a*(256-v)+b*v+32768)>>16;
                    int w=Math.Min(amount,(Math.Abs(target-128)-(compact?60:66))*4);
                    if(w>0)full[k]=(byte)(full[k]+(((target-full[k])*w+128)>>8));
                }
            }
        }
    }

    void AddRecovery(byte[] added,int p,ref int length)
    {
        if(added[p]==0 || small[p]!=0)return;
        if(length==queue.Length)Array.Resize(ref queue,small.Length);
        queue[length++]=p;
        small[p]=1;
    }

    // Let a second view repair a missing part of the detailed matte
    // only when the detailed model saw that same part. Never transplant
    // an old hand onto a later frame, even when the timestamps are close.
    void ConfirmRecovered(PersonMask source,PersonMask guide)
    {
        var rgb=guide.Reference.Rgb;
        for(int p=0;p<Count;p++)if(rgb[p]!=current[p])return;
        // Reuse the flow queue and the unpublished output plane. A hand
        // must not lend support to another patch elsewhere in the room.
        // 0 is unvisited, 1 is visited, higher values are accepted alpha.
        var proposed=guide.Recovered;
        bool any=false;
        Array.Clear(small,0,small.Length);
        for(int p=0;p<proposed.Length;p++)
        {
            if(small[p]!=0 || proposed[p]<160)continue;
            int votes=0,hits=0,length=0;
            AddRecovery(proposed,p,ref length);
            for(int i=0;i<length;i++)
            {
                int k=queue[i];
                if(proposed[k]>=160)
                {
                    votes++;
                    if(source.Alpha[k]>=128)hits++;
                }
                if(k>=192)AddRecovery(proposed,k-192,ref length);
                if(k+192<small.Length)AddRecovery(proposed,k+192,ref length);
                if(k%192>0)AddRecovery(proposed,k-1,ref length);
                if(k%192<191)AddRecovery(proposed,k+1,ref length);
            }
            if(votes<48 || hits*4<votes)continue;
            any=true;
            for(int i=0;i<length;i++)small[queue[i]]=proposed[queue[i]];
        }
        if(!any)return;
        var added=small;
        for(int p=0;p<added.Length;p++)if(added[p]==1)added[p]=0;
        int n=source.Side;
        for(int y=0;y<n;y++)
        {
            int j=Math.Max(0,Math.Min(191*256-1,(2*y+1)*192*128/n-128));
            int row=(j>>8)*192,v=j&255;
            for(int x=0,k=y*n;x<n;x++,k++)
            {
                if(full[k]>=250)continue;
                int i=Math.Max(0,Math.Min(191*256-1,(2*x+1)*192*128/n-128));
                int p=row+(i>>8),u=i&255;
                int a=added[p]*(256-u)+added[p+1]*u;
                int b=added[p+192]*(256-u)+added[p+193]*u;
                int target=(a*(256-v)+b*v+32768)>>16;
                if(target>full[k])full[k]=(byte)target;
            }
        }
    }

    unsafe void CleanCompact(BitmapData bits,PersonMask source,int strength,int stability)
    {
        if(strength==0){lastTrim=null;return;}
        int n=source.Side;
        bool reset=lastTrim==null || lastTrim.Width!=bits.Width || lastTrim.Height!=bits.Height ||
            unchecked((uint)(source.Reference.Tick-lastTrim.Tick))>250;
        bool changed=source.Reference!=lastTrim;
        lastTrim=source.Reference;
        ProtectMovement(reset);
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
            // Near motion only keep previously established, unchanged
            // background. Never retain a rejected pixel over a new object.
            else if(movingEdge[p]!=0)
                estimate=reset || Distance(priorColor[p],stable[p])>=10?0:Math.Min(confirmed[p],estimate);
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
            if(movingEdge[p]!=0 && confirmed[p]<128 && alpha[p]>225)continue;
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
