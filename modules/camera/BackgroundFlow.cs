using System;
using System.Drawing.Imaging;

sealed partial class BackgroundMotion
{
    // Estimate motion only from textured areas INSIDE the subject. A
    // patterned pullover must never punch holes through an otherwise good
    // silhouette. Correspondences live on the same exposure as the model.
    const int NX=4,NY=16,BW=W/NX,BH=H/NY;
    const int Limit=BW*BH/9;
    readonly int[] samples=new int[Limit],sampleX=new int[Limit],sampleY=new int[Limit];
    struct Flow { internal int X,Y,Confidence,Seed; }
    readonly Flow[] nodes=new Flow[NX*NY],field=new Flow[NX*NY];
    int count;

    unsafe int Score(BitmapData bits,int dx,int dy,int best)
    {
        int cost=0;
        for(int i=0;i<count && cost<best;i++)
        {
            int u=sampleX[i]+dx,v=sampleY[i]+dy;
            if((uint)u>=(uint)bits.Width || (uint)v>=(uint)bits.Height){cost+=60;continue;}
            int c=((int*)((byte*)bits.Scan0+v*bits.Stride))[u];
            cost+=Math.Min(60,Distance(old[samples[i]],c&0xffffff));
        }
        return cost;
    }

    Flow Match(BitmapData bits,int bx,int by)
    {
        count=0;
        int moving=0,distinct=0;
        uint colors=0;
        for(int j=by;j<by+BH;j+=3)
        for(int i=bx;i<bx+BW;i+=3)
        {
            int best=27,chosen=-1;
            for(int y=Math.Max(j,1);y<Math.Min(j+3,H-1);y++)
            for(int x=Math.Max(i,1);x<Math.Min(i+3,W-1);x++)
            {
                int p=y*W+x;
                if(alpha[p]<228 || alpha[p-1]<200 || alpha[p+1]<200 ||
                    alpha[p-W]<200 || alpha[p+W]<200)continue;
                int contrast=Math.Max(Distance(old[p-1],old[p+1]),Distance(old[p-W],old[p+W]));
                if(contrast>best){best=contrast;chosen=p;}
            }
            if(chosen<0)continue;
            // Flat colour patches (including an outstretched hand) have
            // no unique correspondence. Leave them to local matting.
            int color=old[chosen];
            uint bit=1u<<((((color>>16)+((color>>8)&255)+(color&255))*31)/765);
            if((colors&bit)==0){colors|=bit;distinct++;}
            if(active[chosen]==2)moving++;
            samples[count]=chosen;
            sampleX[count]=(2*(chosen%W)+1)*bits.Width/(2*W);
            sampleY[count]=(2*(chosen/W)+1)*bits.Height/(2*H);
            count++;
        }
        if(count<7 || distinct<4)return new Flow();
        var zero=new Flow{Confidence=count,Seed=samples[count/2]};
        if(moving==0)return zero;
        int still=Score(bits,0,0,Int32.MaxValue),score=still;
        if(still<count*7)return zero;
        int dx=0,dy=0;
        for(int y=-12;y<=12;y++)
        for(int x=-17;x<=17;x++)
        {
            int sum=count*(Math.Abs(x)+Math.Abs(y));
            for(int j=0;j<count && sum<score;j++)
            {
                int p=samples[j];
                if((uint)(p%W+x)>=W || (uint)(p/W+y)>=H)sum+=60;
                else sum+=Math.Min(60,Distance(old[p],current[p+y*W+x]));
            }
            if(sum<score){dx=x;dy=y;score=sum;}
        }
        // Refine from guide cells to *camera* pixels. At 1440p a cell
        // spans up to 18 pixels, enough for a second outline around a face.
        dx=(int)Math.Round((double)dx*bits.Width/W);
        dy=(int)Math.Round((double)dy*bits.Height/H);
        score=Score(bits,dx,dy,Int32.MaxValue);
        for(int step=Math.Max(1,Math.Max(bits.Width/W,bits.Height/H)/2);;step=(step+1)/2)
        {
            int cx=dx,cy=dy;
            for(int y=cy-step;y<=cy+step;y+=step)
            for(int x=cx-step;x<=cx+step;x+=step)
            {
                int sum=Score(bits,x,y,score);
                if(sum<score){dx=x;dy=y;score=sum;}
            }
            if(step==1)break;
        }
        if(score*5>=still*3)return still<count*18?zero:new Flow();
        return new Flow{X=dx,Y=dy,Confidence=count,Seed=zero.Seed};
    }

    // A disconnected hand need not move with a textured shirt. Only
    // propagate motion through the same connected silhouette. The small
    // guide and queue are reused, even when fingers split and rejoin.
    const byte Tracked=1,Local=2;
    readonly byte[] region=new byte[Count];
    readonly int[] queue=new int[Count];
    bool hasLocal;
    void Spread(ref int end,int first,int last,int minAlpha)
    {
        for(int i=first;i<last;i++)
        {
            int p=queue[i],x=p%W;
            if(x>0)Visit(p-1,region[p],minAlpha,ref end);
            if(x+1<W)Visit(p+1,region[p],minAlpha,ref end);
            if(p>=W)Visit(p-W,region[p],minAlpha,ref end);
            if(p<Count-W)Visit(p+W,region[p],minAlpha,ref end);
        }
    }
    void Visit(int p,byte kind,int minAlpha,ref int end)
    {
        if(region[p]!=0 || alpha[p]<minAlpha)return;
        region[p]=kind;queue[end++]=p;
    }
    bool LocateIslands()
    {
        Array.Clear(region,0,Count);
        int end=0;
        foreach(var node in nodes)
            if(node.Confidence>0)Visit(node.Seed,Tracked,64,ref end);
        for(int i=0;i<end;) {int last=end;Spread(ref end,i,last,64);i=last;}
        int tracked=end;
        for(int p=0;p<Count;p++)
            if(region[p]==0 && alpha[p]>=192)Visit(p,Local,192,ref end);
        if(end==tracked)return false;
        // Assign the surrounding wall to its nearest silhouette. Keep
        // corrections local to the same radius as the colour search.
        int start=0;
        for(int d=0;d<19 && start<end;d++)
        {
            int last=end;Spread(ref end,start,last,0);start=last;
        }
        return true;
    }

    // Validate a rigid pan against the original camera pixels, including
    // areas too smooth to provide reliable matches of their own.
    unsafe bool Rigid(BitmapData bits,Flow shift)
    {
        int votes=0,total=0;
        for(int y=1;y<H;y+=2)
        {
            int row=(2*y+1)*bits.Height/(2*H)+shift.Y;
            if((uint)row>=(uint)bits.Height)continue;
            int* line=(int*)((byte*)bits.Scan0+row*bits.Stride);
            for(int x=1;x<W;x+=2)
            {
                int p=y*W+x;
                if(alpha[p]<224)continue;
                int col=(2*x+1)*bits.Width/(2*W)+shift.X;
                if((uint)col>=(uint)bits.Width)continue;
                total++;
                if(Distance(old[p],line[col]&0xffffff)<18)votes++;
            }
        }
        return total>=20 && votes*20>=total*19;
    }

    bool Estimate(BitmapData bits)
    {
        int moving=0;
        for(int y=0,k=0;y<NY;y++)
        for(int x=0;x<NX;x++,k++)
        {
            var flow=nodes[k]=Match(bits,x*BW,y*BH);
            if(flow.X!=0 || flow.Y!=0)moving+=flow.Confidence;
        }
        if(moving<15)return false;
        // A patch may have matched a different stripe on the same shirt.
        // Reject isolated large jumps before filling the surrounding cells.
        int tolerance=Math.Max(4,Math.Max(bits.Width/W,bits.Height/H)*2);
        for(int p=0;p<nodes.Length;p++)
        {
            var item=nodes[p];
            if(item.Confidence==0 || Math.Max(Math.Abs(item.X),Math.Abs(item.Y))<=tolerance)continue;
            bool near=false;
            for(int q=0;q<nodes.Length;q++)
            {
                if(q==p || nodes[q].Confidence==0 || Math.Abs(q/NX-p/NX)>1 || Math.Abs(q%NX-p%NX)>1)continue;
                if(Math.Abs(nodes[q].X-item.X)<=tolerance && Math.Abs(nodes[q].Y-item.Y)<=tolerance)
                {near=true;break;}
            }
            if(!near){nodes[p].Confidence=0;moving-=item.Confidence;}
        }
        if(moving<15)return false;
        hasLocal=LocateIslands();
        // Check for a single coherent translation.
        int total=0,support=0;
        var consensus=new Flow();
        foreach(var candidate in nodes)
        {
            if(candidate.Confidence==0)continue;
            total+=candidate.Confidence;
            int votes=0;
            foreach(var other in nodes)
                if(Math.Abs(other.X-candidate.X)<=1 && Math.Abs(other.Y-candidate.Y)<=1)
                    votes+=other.Confidence;
            if(votes>support || (votes==support && candidate.Confidence>consensus.Confidence))
            {support=votes;consensus=candidate;}
        }
        if(support*2>=total && (consensus.X!=0 || consensus.Y!=0) && Rigid(bits,consensus))
        {
            for(int i=0;i<field.Length;i++)field[i]=consensus;
            return true;
        }
        // Interpolate a missing row between two reliable measurements
        // before extending motion to the less textured outer silhouette.
        for(int p=NX;p<nodes.Length-NX;p++)
        {
            if(nodes[p].Confidence!=0)continue;
            var up=nodes[p-NX];var down=nodes[p+NX];
            if(up.Confidence!=0 && down.Confidence!=0)
                nodes[p]=new Flow{X=(up.X+down.X)/2,Y=(up.Y+down.Y)/2,
                                  Confidence=Math.Min(up.Confidence,down.Confidence)};
        }
        // Fill low-texture areas from nearby supported measurements. Do
        // not average across the entire frame when only the head moves.
        for(int y=0,k=0;y<NY;y++)
        for(int x=0;x<NX;x++,k++)
        {
            var best=nodes[k];
            if(best.Confidence==0)
            {
                int cost=Int32.MaxValue;
                for(int p=0;p<nodes.Length;p++)
                {
                    if(nodes[p].Confidence==0)continue;
                    int u=x-p%NX,v=y-p/NX;
                    int distance=32*(2*u*u+v*v)-nodes[p].Confidence;
                    if(distance<cost){best=nodes[p];cost=distance;}
                }
            }
            field[k]=best;
        }
        return true;
    }

    // Bilinear sampling of both the displacement and the matte. Read
    // from the immutable model, never the previously displayed mask.
    void Warp(PersonMask source,bool defocus)
    {
        int n=source.Side;
        if(full==null || full.Length!=n*n)full=new byte[n*n];
        var input=source.Matte;
        for(int k=0;k<field.Length;k++)
        {
            field[k].X=(int)Math.Round(-field[k].X*256.0*n/source.Reference.Width);
            field[k].Y=(int)Math.Round(-field[k].Y*256.0*n/source.Reference.Height);
        }
        for(int j=0,k=0;j<n;j++)
        {
            int q=Math.Max(0,Math.Min(256*(NY-1),(2*j+1)*128*NY/n-128));
            int a=(q>>8)*NX,b=Math.Min(a+NX,(NY-1)*NX),v=q&255;
            for(int x=0;x<=NX;x++)
            {
                int l=Math.Max(0,x-1),r=Math.Min(NX-1,x);
                int start=(2*x-1)*n/(2*NX),end=(2*x+1)*n/(2*NX),span=end-start;
                int x0=field[a+l].X+(((field[b+l].X-field[a+l].X)*v+128)>>8);
                int y0=field[a+l].Y+(((field[b+l].Y-field[a+l].Y)*v+128)>>8);
                int dx=field[a+r].X+(((field[b+r].X-field[a+r].X)*v+128)>>8)-x0;
                int dy=field[a+r].Y+(((field[b+r].Y-field[a+r].Y)*v+128)>>8)-y0;
                for(int i=Math.Max(0,start);i<Math.Min(n,end);i++,k++)
                {
                    int u=(i-start)*256/span;
                    int sx=(i<<8)+x0+((dx*u+128)>>8);
                    int sy=(j<<8)+y0+((dy*u+128)>>8);
                    // This strip has just entered the frame. Repeating the
                    // old edge pixel would expose the wall as foreground.
                    if((uint)sx>(n-1)*256 || (uint)sy>(n-1)*256)
                    {
                        // A head can move while a plain shirt remains still at
                        // the bottom. In defocus only, retain the original mask
                        // inside a stationary, solid region. Never stretch an
                        // edge or expose the room in a replacement background.
                        full[k]=defocus && input[k]>=240 && StableBorder(i,j,n,source.Reference.Rgb)?
                            input[k]:(byte)0;
                        continue;
                    }
                    int low=sx>>8,high=Math.Min(n-1,low+1),top=(sy>>8)*n,bot=Math.Min(top+n,n*(n-1));
                    int f=sx&255,t=sy&255;
                    int c=input[top+low]*(256-f)+input[top+high]*f;
                    int d=input[bot+low]*(256-f)+input[bot+high]*f;
                    full[k]=(byte)((c*(256-t)+d*t+32768)>>16);
                }
            }
        }
    }

    bool StableBorder(int x,int y,int side,int[] reference)
    {
        int u=(2*x+1)*W/(2*side),v=(2*y+1)*H/(2*side);
        for(int j=Math.Max(0,v-1);j<=Math.Min(H-1,v+1);j++)
        for(int i=Math.Max(0,u-1);i<=Math.Min(W-1,u+1);i++)
        {
            int p=j*W+i;
            if(alpha[p]<240 || Distance(current[p],reference[p])>18)return false;
        }
        return true;
    }
}
