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
        internal int X,End,Offset,Parent,Mass,Area,Support;
        internal bool HasArea;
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
    void RemoveSpecks(int n,PersonMask witness)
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
                        runs[parent].Area+=runs[other].Area;
                        runs[parent].HasArea|=runs[other].HasArea;
                    }
                }
                runs[count++]=new Run{X=left,End=x,Parent=parent,Offset=offset+left};
                runs[parent].Mass+=mass;
                runs[parent].Area+=x-left;
                // A long, one-pixel scan line can exceed the mass threshold.
                // Preserve both diagonal strands and single-pixel hairs
                // attached to the main component, even by a corner.
                if(parent!=count-1 && (left!=runs[parent].X || x-left>1 ||
                   runs[parent].End-runs[parent].X>1))runs[parent].HasArea=true;
            }
        }
        int threshold=Math.Max(4,n*n/6200)*255;
        // A recurrent mask may show detached objects for several frames
        // while it warms up. Only reject a small, unsupported component.
        // Keep a dense hand, anything touching the body and anything with
        // evidence of actual movement, even if the second model missed it.
        // Do not veto a fragment if even a tenth of its opacity is in
        // dispute. A few aliased pixels along the boundary are common.
        const int supportScale=10;
        int limit=n*n*255/90;
        if(witness!=null)
        for(int i=0;i<count;i++)
        {
            int root=Root(i),mass=runs[root].Mass;
            if(mass>=limit || mass<threshold || runs[root].Support*supportScale>=mass)continue;
            if(mass>=limit/4 && mass>=runs[root].Area*236)
            {
                runs[root].Support=mass;
                continue;
            }
            int y=runs[i].Offset/n;
            int cell=(2*y+1)*H/(2*n)*W,row=(2*y+1)*192/(2*n)*192;
            for(int x=runs[i].X;x<runs[i].End;x++)
            {
                int p=cell+(2*x+1)*W/(2*n);
                if(active[p]==2)
                {
                    runs[root].Support=mass;
                    break;
                }
                if(votes[p]<2 || witness.Alpha[row+(2*x+1)*192/(2*n)]>=32)
                    runs[root].Support+=full[y*n+x];
            }
        }
        for(int i=0;i<count;i++)
        {
            int root=Root(i);
            if(!runs[root].HasArea || runs[root].Mass<threshold ||
               witness!=null && runs[root].Mass<limit && runs[root].Support*supportScale<runs[root].Mass)
                Array.Clear(full,runs[i].Offset,runs[i].End-runs[i].X);
        }
    }

    // Flow needs exact pixel correspondences. For stability only, measure
    // colour over a small area so that sensor noise is not treated as motion.
    readonly int[] stable=new int[Count];
    unsafe void ReadStable(BitmapData bits)
    {
        int taps=BackgroundGuide.Footprint(bits.Width,bits.Height,W,H);
        if(taps==1){Array.Copy(current,stable,Count);return;}
        for(int y=0,k=0;y<H;y++)
        {
            int row=(2*y+1)*bits.Height/(2*H);
            uint* line=(uint*)((byte*)bits.Scan0+row*bits.Stride);
            for(int x=0;x<W;x++,k++)
                stable[k]=BackgroundGuide.Average(line+(2*x+1)*bits.Width/(2*W),bits.Stride/4,taps);
        }
    }
    // Approximate geodesic distance from exposed background in two sweeps.
    // A chair can touch the face in the matte while its fabric continues
    // into the visible background. Do not cross a strong colour edge.
    void Separate(PersonMask source,PersonMask guide,int separation,bool sameScene)
    {
        // Retreat to the motion estimate while a subject is moving. Even a
        // small hand should suppress separation in nearby cells immediately.
        // Ease the upper end: pushing uncertain alpha all the way to zero
        // amplifies little fluctuations around the edge of a dark object.
        if(separation>50)separation=50+(separation-50)*3/10;
        separation=separation*Math.Max(0,Math.Min(24,30-subjectChanges))/24;
        if(separation==0)return;
        int n=source.Side;
        for(int p=0;p<Count;p++)exterior[p]=alpha[p]<10?(byte)0:(byte)64;
        Propagate(exterior);
        for(int y=0,p=0;y<H;y++)
        {
            int top=Boundary(y,n,H),bottom=Boundary(y+1,n,H);
            for(int x=0;x<W;x++,p++)
            {
                if(active[p]==2 || (x>0 && active[p-1]==2) || (x<W-1 && active[p+1]==2) ||
                    (y>0 && active[p-W]==2) || (y<H-1 && active[p+W]==2))continue;
                int score=64-exterior[p];
                if(sameScene && Distance(priorColor[p],stable[p])>12)continue;
                if(alpha[p]>=248 && guide==null)continue;
                // A second mask can reject an isolated object even where
                // colour continuity ends. Require a solid background patch,
                // never treat a single coarse sample as a veto on hair.
                if(guide!=null && Distance(current[p],guide.Reference.Rgb[p])<18)
                {
                    int i=((2*y+1)*192/(2*H))*192+(2*x+1)*192/(2*W);
                    var a=guide.Alpha;
                    int support=Math.Max(a[i],a[i-192]);
                    if(y+1<H)support=Math.Max(support,a[i+192]);
                    if(x>0)support=Math.Max(support,a[i-1]);
                    if(x<W-1)support=Math.Max(support,a[i+1]);
                    if(support<40)score=Math.Max(score,56-support);
                }
                if(score==0)continue;
                int left=Boundary(x,n,W),right=Boundary(x+1,n,W);
                int amount=Math.Min(226,(score*separation*6+50)/100);
                for(int j=top;j<bottom;j++)
                for(int k=j*n+left,limit=j*n+right;k<limit;k++)
                {
                    int v=full[k];
                    if(v==0 || v>=250)continue;
                    int weight=Math.Min(amount,(250-v)*2);
                    full[k]=(byte)(v-((v*weight+128)>>8));
                }
            }
        }
    }

    // Thin edges and isolated hands can disappear from a compact mask.
    // Override an opaque matte only across a large, persistent disagreement,
    // with an independently detected subject and matching camera samples.
    readonly byte[] votes=new byte[Count],candidate=new byte[Count];
    Reference lastVote;
    const byte Strong=1,Weak=2,Visited=128;
    void VisitPatch(int p,ref int count)
    {
        if(candidate[p]==0 || candidate[p]>=Visited)return;
        candidate[p]|=Visited;
        queue[count++]=p;
    }

    bool StaticObjects(PersonMask source,PersonMask guide,int separation,bool cutout=false)
    {
        if(guide==null || separation==0){lastVote=null;return false;}
        var vote=guide.Reference;
        bool fresh=vote!=lastVote;
        if(lastVote==null || vote.Width!=lastVote.Width || vote.Height!=lastVote.Height ||
           unchecked((uint)(vote.Tick-lastVote.Tick))>450)
            Array.Clear(votes,0,Count);
        lastVote=vote;
        int body=0;
        for(int y=0,p=0;y<H;y++)
        for(int x=0;x<W;x++,p++)
        {
            int i=((2*y+1)*192/(2*H))*192+(2*x+1)*192/(2*W);
            var a=guide.Alpha;
            if(a[i]>220 && alpha[p]>220)body++;
            candidate[p]=0;
            if(active[p]==2 || a[i]>=96 || a[i-192]>=100 ||
               y+1<H && a[i+192]>=100 || x>0 && a[i-1]>=100 || x<W-1 && a[i+1]>=100 ||
               Distance(current[p],vote.Rgb[p])>=18 || Distance(priorColor[p],stable[p])>12)
            {
                votes[p]=0;
                continue;
            }
            if(fresh && votes[p]<6)votes[p]++;
            if(votes[p]>=3 && alpha[p]>=24)candidate[p]=(byte)(a[i]<28?Strong:Weak);
        }
        // Reuse the flow queue only after projection. A compact-only
        // frame can contribute votes but must not overrule itself.
        if(body<Count/50 || guide==source)return false;
        int n=source.Side;
        for(int start=0;start<Count;start++)
        {
            if(candidate[start]==0 || candidate[start]>=Visited)continue;
            int count=0,minX=W,maxX=0,maxY=0,strong=0;
            VisitPatch(start,ref count);
            for(int j=0;j<count;j++)
            {
                int p=queue[j],x=p%W;
                if(candidate[p]==(Visited|Strong))strong++;
                minX=Math.Min(minX,x);maxX=Math.Max(maxX,x);maxY=Math.Max(maxY,p/W);
                if(p>=W)VisitPatch(p-W,ref count);
                if(p<Count-W)VisitPatch(p+W,ref count);
                if(x>0)VisitPatch(p-1,ref count);
                if(x<W-1)VisitPatch(p+1,ref count);
            }
            // Require a large connected patch spanning a third of one
            // dimension, with at least 75% strong background evidence.
            if(count<Count/80 || strong*4<count*3 ||
               (maxX-minX<W/3 && maxY-start/W<H/3))continue;
            for(int j=0;j<count;j++)
            {
                int p=queue[j],x=p%W,y=p/W;
                int left=Boundary(x,n,W),right=Boundary(x+1,n,W);
                int top=Boundary(y,n,H),bottom=Boundary(y+1,n,H);
                int weight=(votes[p]-2)*separation*(200-separation)*64/10000;
                if(votes[p]==6)ObjectEdge(guide,n,x,y,weight,cutout);
                for(int r=top;r<bottom;r++)
                for(int k=r*n+left,limit=r*n+right;k<limit;k++)
                    full[k]=(byte)((full[k]*(256-weight)+128)>>8);
            }
        }
        return true;
    }

    // A hard 144x96 cut leaves square steps on clothing. Bound the
    // adjacent stationary cells by the compact model's full matte. Never
    // add alpha, and leave the motion estimate in charge of moving hands.
    void ObjectEdge(PersonMask guide,int n,int x,int y,int weight,bool cutout)
    {
        int m=guide.Side;
        var matte=guide.Matte;
        for(int v=Math.Max(0,y-1);v<=Math.Min(H-1,y+1);v++)
        for(int u=Math.Max(0,x-1);u<=Math.Min(W-1,x+1);u++)
        {
            int p=v*W+u;
            if(candidate[p]!=0 || active[p]==2 || Distance(priorColor[p],stable[p])>12 ||
               Distance(current[p],guide.Reference.Rgb[p])>=18)continue;
            // A one-cell horizontal gap inside the rejected object can
            // otherwise retain a sharp bar. Only close it if the compact
            // model also puts its centre on the background side.
            bool gap=!cutout && v>0 && v+1<H && candidate[p-W]>Visited && candidate[p+W]>Visited &&
                guide.Alpha[((2*v+1)*192/(2*H))*192+(2*u+1)*192/(2*W)]<128;
            candidate[p]=Visited; // apply partial weights exactly once
            int left=Boundary(u,n,W),right=Boundary(u+1,n,W),bottom=Boundary(v+1,n,H);
            for(int r=Boundary(v,n,H);r<bottom;r++)
            {
                int row=(2*r+1)*m/(2*n)*m;
                for(int col=left;col<right;col++)
                {
                    int k=r*n+col,a=full[k],limit=matte[row+(2*col+1)*m/(2*n)];
                    if(gap && limit<128)limit=0;
                    if(a>limit)full[k]=(byte)(a-((weight*(a-limit)+128)>>8));
                }
            }
        }
    }

    readonly int[] priorColor=new int[Count];
    readonly byte[] motionDelta=new byte[Count];
    byte[] priorMask,priorInput,spareMask,spareInput;
    int priorSide;
    Reference priorReference;
    bool priorCutout;
    int priorTick,priorSeparation,priorStability;
    void ForgetMask(){priorReference=lastVote=lastTrim=null;}

    // A compact fallback and a portrait mask refer to the same camera
    // coordinates. Transfer alpha, never RGB. The ordinary motion, age and
    // reveal checks below apply unchanged on the first frame of a new grid.
    unsafe void TransferHistory(int side)
    {
        int* axis=stackalloc int[side];
        for(int x=0;x<side;x++)axis[x]=Coordinate(x,side,side,priorSide);
        for(int y=0,k=0;y<side;y++)
        {
            int top=(axis[y]>>8)*priorSide,bottom=Math.Min((priorSide-1)*priorSide,top+priorSide);
            int v=axis[y]&255;
            for(int x=0;x<side;x++,k++)
            {
                int left=axis[x]>>8,right=Math.Min(priorSide-1,left+1),u=axis[x]&255;
                int a=spareMask[top+left]*(256-u)+spareMask[top+right]*u;
                int b=spareMask[bottom+left]*(256-u)+spareMask[bottom+right]*u;
                priorInput[k]=priorMask[k]=(byte)((a*(256-v)+b*v+32768)>>16);
            }
        }
    }

    void ObserveMotion(int n)
    {
        int moving=0,enter=0,leave=0;
        for(int p=0;p<Count;p++)
        {
            int d=Distance(priorColor[p],stable[p]);
            if(d>=18 && alpha[p]>=96 && ++moving>30)break;
            // Similar colours can still hide a coherent translation.
            // Require opposing changes in both the prediction and the
            // exposure. A static flickering pixel is not such evidence.
            if(d<3 || n!=priorSide)continue;
            int k=((2*(p/W)+1)*n/(2*H))*n+(2*(p%W)+1)*n/(2*W);
            if(full[k]>225 && priorInput[k]<30)enter++;
            if(full[k]<30 && priorInput[k]>225)leave++;
            if(enter>=20 && leave>=20){moving=31;break;}
        }
        subjectChanges=Math.Max(moving,subjectChanges);
    }

    readonly byte[] detailDistance=new byte[Count];
    const int DetailLimit=7;

    // Find local support for a short inference dropout. Only connect
    // previously opaque cells to a part which is still in the new matte.
    // Motion elsewhere in the image does not affect a stationary contour.
    void SupportDetail(int n)
    {
        for(int p=0;p<Count;p++)
        {
            int k=((2*(p/W)+1)*n/(2*H))*n+(2*(p%W)+1)*n/(2*W);
            bool stable=motionDelta[p]<=8 && active[p]!=2;
            detailDistance[p]=!stable || priorInput[k]<176 || priorMask[k]<152 ? (byte)255 :
                full[k]>=220 ? (byte)0 : (byte)(DetailLimit+1);
        }
        for(int p=0;p<Count;p++)
        {
            int d=detailDistance[p];
            if(d==255 || d==0)continue;
            if(p>=W)d=Math.Min(d,detailDistance[p-W]+1);
            if(p%W!=0)d=Math.Min(d,detailDistance[p-1]+1);
            detailDistance[p]=(byte)d;
        }
        for(int p=Count-1;p>=0;p--)
        {
            int d=detailDistance[p];
            if(d==255 || d==0)continue;
            if(p<Count-W)d=Math.Min(d,detailDistance[p+W]+1);
            if(p%W!=W-1)d=Math.Min(d,detailDistance[p+1]+1);
            detailDistance[p]=(byte)d;
        }
    }

    void FilterMatte(PersonMask source,bool unmix,PersonMask guide,PersonMask compact,int separation,int stability)
    {
        int n=source.Side;
        // A cutout needs the same temporal stability as a defocused
        // background. Never import the blur-only chair trim into a cutout.
        if(unmix)separation=100;
        // Slider changes invalidate filtered alpha, not observations of
        // the scene. Discarding both briefly restores the rejected object.
        if(priorCutout!=unmix || priorSeparation!=separation || priorStability!=stability)priorReference=null;
        priorCutout=unmix;
        priorSeparation=separation;priorStability=stability;
        int ceiling=stability<=50?215*stability/50:215+(stability-50)*18/50;
        int now=Environment.TickCount;
        // The portrait and compact models have different Stopwatch origins.
        // Compare the capture ticks shared by both, including across wrap.
        var reference=source.Reference;
        bool switchGrid=priorSide!=n;
        int lag=switchGrid?150:0;
        bool reuse=priorReference!=null && priorReference.Width==reference.Width &&
                   priorReference.Height==reference.Height &&
                   unchecked((uint)(reference.Tick-priorReference.Tick+lag))<230+lag &&
                   unchecked((uint)(now-priorTick))<300;
        if(switchGrid)
        {
            SizeBuffer(ref priorMask,ref spareMask,full.Length);
            SizeBuffer(ref priorInput,ref spareInput,full.Length);
            if(reuse && stability>0)TransferHistory(n);
            priorSide=n;
        }
        if(!unmix)Separate(source,guide,separation,reuse);
        bool witnessed=StaticObjects(source,compact,separation,unmix);
        RemoveSpecks(n,witnessed?compact:null);
        bool repeated=!switchGrid && reference==priorReference;
        bool freshDetail=unchecked((uint)(now-reference.Tick))<=140;
        if(reuse && stability>0)
        {
            // Gate the alpha history on raw motion in this exposure and
            // adjacent cells. Never feed processed colours into tracking.
            for(int i=0;i<Count;i++)motionDelta[i]=(byte)Distance(priorColor[i],stable[i]);
            if(!repeated && !switchGrid)SupportDetail(n);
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
                    int keep=Math.Min(ceiling,(23-d)*16);
                    int left=Boundary(x,n,W),right=Boundary(x+1,n,W);
                    for(int j=first;j<end;j++)
                    for(int k=j*n+left,limit=j*n+right;k<limit;k++)
                    {
                        int value=full[k],delta=priorMask[k]-value;
                        // One inference can cover many exposures. Filtering
                        // it again on each repaint makes the contour pulse at
                        // the inference rate. Reuse only the identical sample
                        // of the projected matte, never a moving/revealed edge.
                        int before=priorInput[k];
                        bool duplicate=repeated && value==before;
                        priorInput[k]=(byte)value;
                        if(d>=23 || delta==0)continue;
                        if(duplicate)
                        {
                            if(freshDetail || value>=12)full[k]=priorMask[k];
                            continue;
                        }
                        int amount=Math.Abs(delta);
                        // A large change between models is not necessarily
                        // motion. In a static neighbourhood admit it gradually.
                        // With global movement and locally similar colours,
                        // even a small real colour change can reveal an edge.
                        bool quiet=!repeated && d<=10 && active[p]!=2 &&
                            (subjectChanges<=30 || d<=2);
                        // One low estimate can erase an earcup or the tip of
                        // an elbow. Keep it briefly only if a nearby part of
                        // the same still silhouette remains in both estimates.
                        bool dropout=freshDetail && quiet && !switchGrid && d<=8 && value<12 && before>=176 &&
                            priorMask[k]>=152 && detailDistance[p]<=DetailLimit;
                        if(dropout)
                        {
                            int hold=Math.Min(246,keep+36);
                            full[k]=(byte)(value+((delta*hold+128)>>8));
                            continue;
                        }
                        if(amount>=126 && !quiet)continue;
                        // Release a second miss or an actually revealed edge.
                        if(value<12 && delta>0 || value>243 && delta<0 && !quiet)continue;
                        // A moving outline may cross two regions of the same
                        // colour. Smooth small jitter, release larger changes.
                        int history=quiet || d<=5 || amount<=32?keep:keep*(126-amount)/94;
                        // A single positive outlier at the edge of a static
                        // room is often an isolated, full-opacity flash. Ask
                        // for a second observation before restoring detail.
                        if(quiet && delta<0 && before<12 && priorMask[k]<12)
                            history=Math.Min(248,history+stability);
                        // Let a fading foreground recede faster, before
                        // the hard release at a fully exposed background.
                        if(quiet && delta>0 && value<120)history=Math.Min(history,128+value*2/3);
                        full[k]=(byte)(value+((delta*history+128)>>8));
                    }
                }
            }
        }
        else
        {
            Buffer.BlockCopy(full,0,priorInput,0,full.Length);
        }
        Buffer.BlockCopy(full,0,priorMask,0,full.Length);
        Buffer.BlockCopy(stable,0,priorColor,0,Count*4);
        priorReference=reference;priorTick=now;
    }
}
