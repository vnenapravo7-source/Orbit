using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;

// Reproject an asynchronous segmentation onto the frame that will actually
// be displayed. Motion is measured only from the original camera exposures.
// Only a 54 KiB RGB reference from the same exposure travels with the model.
sealed partial class BackgroundMotion
{
    const int W=144,H=96,Count=W*H;
    internal sealed class Reference
    {
        internal readonly int[] Rgb=new int[Count];
        internal int Width,Height,Tick;
        internal Reference(BitmapData data){Refresh(data);}
        internal void Refresh(BitmapData data)
        {
            Tick=Environment.TickCount;
            Width=data.Width;Height=data.Height;
            Read(data,Rgb);
        }
    }

    static unsafe void Read(BitmapData data,int[] dst)
    {
        int* col=stackalloc int[W];
        for(int x=0;x<W;x++)col[x]=(2*x+1)*data.Width/(2*W);
        for(int y=0,k=0;y<H;y++)
        {
            int row=(2*y+1)*data.Height/(2*H);
            int* line=(int*)((byte*)data.Scan0+row*data.Stride);
            for(int x=0;x<W;x++,k++)
            {
                int c=line[col[x]];
                dst[k]=((uint)c>>24)==0?0:c&0xffffff;
            }
        }
    }

    struct Offset { internal int X,Y,Distance; }
    static readonly Offset[] search=Rings();
    static Offset[] Rings()
    {
        // Dense centre for hair, sparse outer rings for rapid disocclusion.
        var list=new List<Offset>{new Offset()};
        foreach(int r in new[]{1,2,3,5,7,10,14,19,25,32})
        foreach(int t in new[]{0,1,-1,2})
        {
            if(r<3 && Math.Abs(t)==1)continue;
            int x=r,y=r*t/2;
            for(int i=0;i<4;i++)
            {
                list.Add(new Offset{X=x,Y=y,Distance=r});
                int z=y;y=x;x=-z;
            }
        }
        return list.ToArray();
    }
    readonly int[] current=new int[Count],old=new int[Count],hist=new int[3*511];
    readonly byte[] alpha=new byte[Count],active=new byte[Count];
    readonly byte[] small=new byte[192*192];
    byte[] full,spareFull;
    // Alternate models use different grids. Hold just the two most
    // recent sizes instead of allocating several large arrays per switch.
    static void SizeBuffer(ref byte[] data,ref byte[] spare,int count)
    {
        if(data!=null && data.Length==count)return;
        byte[] next=spare!=null && spare.Length==count?spare:new byte[count];
        spare=data;data=next;
    }
    int floor,changed,subjectChanges;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Clip(int v){return v<0?0:v>255?255:v;}
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Distance(int a,int b)
    {
        int r=Math.Abs((a>>16)-(b>>16)),g=Math.Abs(((a>>8)&255)-((b>>8)&255));
        return Math.Max(Math.Max(r,g),Math.Abs((a&255)-(b&255)));
    }
    int Median(int start)
    {
        int n=0;
        for(int i=0;i<511;i++)if((n+=hist[start+i])>=Count/2)return i;
        return 0;
    }
    int Exposure(int start){return Math.Max(-48,Math.Min(48,Median(start)-255));}

    // The reference is sampled at integer camera pixels, not idealised
    // normalised positions. A one-pixel error can turn a strand of hair into
    // a background colour donor. Sample the model at the same pixel centre.
    static int Coordinate(int cell,int grid,int extent,int side)
    {
        int pixel=(2*cell+1)*extent/(2*grid);
        int q=(2*pixel+1)*side*128/extent-128;
        return Math.Max(0,Math.Min((side-1)*256,q));
    }
    unsafe bool Compare(PersonMask person)
    {
        int[] source=person.Reference.Rgb;
        Array.Clear(hist,0,hist.Length);
        for(int i=0;i<Count;i++)
        {
            int c=current[i],s=source[i];
            hist[255+(c>>16)-(s>>16)]++;
            hist[766+((c>>8)&255)-((s>>8)&255)]++;
            hist[1277+(c&255)-(s&255)]++;
        }
        // Ignore a global exposure/white-balance change. Estimate the noise
        // floor as well, so similar clothing and wall colours stay semantic.
        int dr=Exposure(0),dg=Exposure(511),db=Exposure(1022);
        Array.Clear(hist,0,511);
        int side=person.Side,cut=0;
        var matte=person.Matte;
        int* col=stackalloc int[W];
        for(int x=0;x<W;x++)col[x]=Coordinate(x,W,person.Reference.Width,side);
        for(int y=0,i=0;y<H;y++)
        {
            int q=Coordinate(y,H,person.Reference.Height,side);
            int top=(q>>8)*side,bottom=Math.Min((side-1)*side,top+side),v=q&255;
            for(int x=0;x<W;x++,i++)
            {
                int s=source[i];
                old[i]=(Clip((s>>16)+dr)<<16)|(Clip(((s>>8)&255)+dg)<<8)|Clip((s&255)+db);
                int delta=Distance(current[i],old[i]);
                hist[delta]++;
                if(delta>96)cut++;
                active[i]=(byte)delta;
                int left=col[x]>>8,right=Math.Min(side-1,left+1),u=col[x]&255;
                int a=matte[top+left]*(256-u)+matte[top+right]*u;
                int b=matte[bottom+left]*(256-u)+matte[bottom+right]*u;
                alpha[i]=(byte)((a*(256-v)+b*v+32768)>>16);
            }
        }
        // Do not transplant the silhouette of a different exposure/scene.
        if(cut>Count*4/5)return false;
        int noise=Median(0),threshold=Math.Max(22,Math.Min(55,noise*2+4));
        int contrast=Math.Max(24,Math.Min(95,noise*4-15));
        floor=contrast*contrast;
        changed=subjectChanges=0;
        for(int y=0,i=0;y<H;y++)
        for(int x=0;x<W;x++,i++)
        {
            int a=alpha[i];
            bool edge=(a>3 && a<252) || (x>0 && Math.Abs(alpha[i-1]-a)>28) ||
                (x+1<W && Math.Abs(alpha[i+1]-a)>28) || (y>0 && Math.Abs(alpha[i-W]-a)>28) ||
                (y+1<H && Math.Abs(alpha[i+W]-a)>28);
            // The wall may dominate the exposure estimate when only its
            // lighting changes. Do not invent motion on unchanged clothing.
            bool moved=active[i]>threshold && (a<96 || Distance(current[i],source[i])>7);
            active[i]=(byte)(moved?2:edge?1:0);
            if(active[i]==2){changed++;if(a>=96)subjectChanges++;}
        }
        return true;
    }

    // Estimate opacity by projecting the current colour onto the local
    // background-to-foreground line. Residual and separation limit trust.
    struct Pair
    {
        internal int R,G,B,Dr,Dg,Db,Norm,Trust;
        internal Pair(int fg,int bg,int threshold)
        {
            R=bg>>16;G=(bg>>8)&255;B=bg&255;
            Dr=(fg>>16)-R;Dg=((fg>>8)&255)-G;Db=(fg&255)-B;
            Norm=Dr*Dr+Dg*Dg+Db*Db;
            Trust=Math.Min(256,(Norm-threshold)/10);
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int Project(int color,out int weight)
        {
            int r=((color>>16)&255)-R,g=((color>>8)&255)-G,b=(color&255)-B;
            int t=((r*Dr+g*Dg+b*Db)*256+(Norm>>1))/Norm;
            t=t<0?0:t>256?256:t;
            r-=(t*Dr+128)>>8;g-=(t*Dg+128)>>8;b-=(t*Db+128)>>8;
            weight=Math.Min(Trust,(4608-r*r-g*g-b*b)>>4);
            return t;
        }
    }

    Pair Find(int x,int y,int c)
    {
        int fg=-1,bg=-1,bestF=9999,bestB=9999;
        for(int k=0;k<search.Length;k++)
        {
            int r=search[k].Distance;
            if(r>4 && fg>=0 && bg>=0)
            {
                int best=Math.Min(bestB,bestF);
                if(best<16 || (r>8 && best<33) || r>19)break;
            }
            if(r>19 && fg<0)break;
            int u=x+search[k].X,v=y+search[k].Y;
            if((uint)u>=W || (uint)v>=H)continue;
            int j=v*W+u,col=old[j];
            // Only a genuinely departing foreground sample can explain a
            // large expansion. A matching colour elsewhere is insufficient.
            if(alpha[j]>=224 && (r<=4 || (r<=19 && active[j]==2)))
            {
                int cost=Distance(col,c)+2*r;
                if(cost<bestF){fg=col;bestF=cost;}
            }
            else if(alpha[j]<=31)
            {
                int cost=Distance(col,c)+r;
                if(cost<bestB){bg=col;bestB=cost;}
            }
        }
        return fg<0 || bg<0 ? new Pair():new Pair(fg,bg,floor);
    }

    // A guide sample covers exactly the source pixel centres in [lo, hi).
    // Works with odd and portrait dimensions and inputs smaller than the mask.
    static int Boundary(int cell,int size,int grid){return (2*cell*size+grid-1)/(2*grid);}
    static bool Matches(Reference reference,Bitmap frame)
    {return reference!=null && reference.Width==frame.Width && reference.Height==frame.Height;}

    // A newer compact segmentation can resolve a low-contrast motion that
    // colour alone cannot explain. Require the current exposure and a solid
    // 3x3 neighbourhood to agree. Preserve fine matte detail when stationary.
    bool PreferRecent(PersonMask recent,int p,int x,int y,out int value)
    {
        value=0;
        if(recent==null || Distance(old[p],current[p])<Distance(recent.Reference.Rgb[p],current[p])+8)
            return false;
        int side=recent.Side;
        int u=(Coordinate(x,W,recent.Reference.Width,side)+128)>>8;
        int v=(Coordinate(y,H,recent.Reference.Height,side)+128)>>8;
        int lo=255,hi=0;
        var data=recent.Matte;
        for(int j=Math.Max(0,v-1);j<=Math.Min(side-1,v+1);j++)
        for(int i=Math.Max(0,u-1);i<=Math.Min(side-1,u+1);i++)
        {
            int a=data[j*side+i];
            lo=Math.Min(lo,a);hi=Math.Max(hi,a);
        }
        if(hi<24 && alpha[p]>210)return true;
        if(lo>231 && alpha[p]<45){value=255;return true;}
        return false;
    }

    struct Fringe { internal int X,Y;internal Pair Colors; }
    readonly Fringe[] fringe=new Fringe[Count];
    int fringeCount;

    unsafe void Align(BitmapData bits,PersonMask source,PersonMask recent,bool islands=false)
    {
        int n=source.Side;
        SizeBuffer(ref full,ref spareFull,n*n);
        if(!islands)Buffer.BlockCopy(source.Matte,0,full,0,n*n);
        int* columns=stackalloc int[n];
        for(int x=0;x<n;x++)columns[x]=(2*x+1)*bits.Width/(2*n);
        fringeCount=0;
        for(int y=0,p=0;y<H;y++)
        for(int x=0;x<W;x++,p++)
        {
            if(islands)
            {
                if(region[p]!=Local)continue;
                int begin=Boundary(x,n,W),length=Boundary(x+1,n,W)-begin;
                for(int j=Boundary(y,n,H);j<Boundary(y+1,n,H);j++)
                    Buffer.BlockCopy(source.Matte,j*n+begin,full,j*n+begin,length);
            }
            int fresh;
            bool prefer=PreferRecent(recent,p,x,y,out fresh);
            if(!prefer && active[p]==0 && (x==0 || active[p-1]==0) && (x+1==W || active[p+1]==0) &&
               (y==0 || active[p-W]==0) && (y+1==H || active[p+W]==0))continue;
            var pair=Find(x,y,current[p]);
            if(pair.Trust<=0 && !prefer)continue;
            int left=Boundary(x,n,W),right=Boundary(x+1,n,W),bottom=Boundary(y+1,n,H);
            bool clean=false;
            bool moving=active[p]==2 || (x>0 && active[p-1]==2) || (x+1<W && active[p+1]==2) ||
                (y>0 && active[p-W]==2) || (y+1<H && active[p+W]==2);
            for(int j=Boundary(y,n,H);j<bottom;j++)
            {
                int* line=(int*)((byte*)bits.Scan0+((2*j+1)*bits.Height/(2*n))*bits.Stride);
                for(int i=left,k=j*n+left;i<right;i++,k++)
                {
                    int value=full[k],weight=0;
                    int t=pair.Trust>0?pair.Project(line[columns[i]],out weight):value;
                    if(prefer && weight<96)value=fresh;
                    else if(moving && weight>0)
                    {
                        // Only a confident match to actual foreground or
                        // background may flip an opaque semantic prediction.
                        if(value<8 || value>247)
                        {
                            if(t>28 && t<227)continue;
                            if(Math.Abs(value-t)>160 &&
                               !Supported(bits,line,columns[i],(2*j+1)*bits.Height/(2*n),pair,t>128))continue;
                        }
                        t=t<18?0:t>237?255:t;
                        if(Math.Abs(value-t)<48 && value>0 && value<255)weight=weight*3>>2;
                        value+=((t-value)*weight+128)>>8;
                    }
                    if(value>7 && value<248 && weight>=128)clean=true;
                    full[k]=(byte)(value<3?0:value>252?255:value);
                }
            }
            if(clean)fringe[fringeCount++]=new Fringe{X=x,Y=y,Colors=pair};
        }
    }

    // Remove the old wall colour from fractions of hair/clothing before
    // either compositor blends with a new scene. Never touch solid colours,
    // a fully removed pixel or an edge whose colour model does not agree.
    unsafe void Unmix(BitmapData bits,int n)
    {
        for(int k=0;k<fringeCount;k++)
        {
            int x=fringe[k].X,y=fringe[k].Y;
            var pair=fringe[k].Colors;
            int left=Boundary(x,bits.Width,W),right=Boundary(x+1,bits.Width,W);
            int bottom=Boundary(y+1,bits.Height,H);
            for(int j=Boundary(y,bits.Height,H);j<bottom;j++)
            {
                int row=(2*j+1)*n/(2*bits.Height)*n;
                int* line=(int*)((byte*)bits.Scan0+j*bits.Stride);
                for(int i=left;i<right;i++)
                {
                    int a=full[row+(2*i+1)*n/(2*bits.Width)];
                    if(a<8 || a>247)continue;
                    int c=line[i],weight;
                    if(((uint)c>>24)==0)continue;
                    int t=pair.Project(c,out weight);
                    if(weight<128 || t<8 || t>247 || Math.Abs(t-a)>42)continue;
                    int amount=(weight*3>>2)*Math.Min(256,(255-t)*7)>>8;
                    int r=(c>>16)&255,g=(c>>8)&255,b=c&255;
                    r+=((pair.R+pair.Dr-r)*amount+128)>>8;
                    g+=((pair.G+pair.Dg-g)*amount+128)>>8;
                    b+=((pair.B+pair.Db-b)*amount+128)>>8;
                    line[i]=(unchecked((int)0xff000000)&c) | (r<<16) | (g<<8) | b;
                }
            }
        }
    }

    // Capture thread only. Output planes are borrowed until the next call.
    // Always use a new wrapper so texture/row caches notice a new exposure.
    internal PersonMask Follow(Bitmap frame,PersonMask source,PersonMask recent=null,bool unmix=false,
        int separation=50,int edgeStability=50)
    {
        if(source==null || source.Reference==null){ForgetMask();return source;}
        if(!Matches(source.Reference,frame)){ForgetMask();return null;}
        // Stable background votes can accumulate while the portrait model
        // is warming up. Require agreement with the current exposure.
        var compact=recent!=null && Matches(recent.Reference,frame) &&
            unchecked((uint)(Environment.TickCount-recent.Reference.Tick))<=350?recent:null;
        // Edge refinement still requires near-synchronous observations.
        var guide=compact!=null && recent!=source &&
            unchecked((uint)(recent.Reference.Tick-source.Reference.Tick+75))<=225 &&
            unchecked((uint)(Environment.TickCount-recent.Reference.Tick))<=150 ? recent:null;
        if(recent==null || !Matches(recent.Reference,frame) ||
           unchecked(recent.Reference.Tick-source.Reference.Tick)<48 ||
           unchecked(Environment.TickCount-recent.Reference.Tick)>150)recent=null;
        var bits=Pixels.Lock(frame,unmix?ImageLockMode.ReadWrite:ImageLockMode.ReadOnly);
        try
        {
            Read(bits,current);
            if(!Compare(source))
            {
                ForgetMask();
                if(recent==null || !Compare(recent))return null;
                source=recent;recent=guide=null;
            }
            // Ignore movement wholly outside the person (TV, curtains).
            bool still=!unmix && subjectChanges<3 && recent==null;
            bool warped=!still && changed>36 && subjectChanges>=3 && Estimate(bits);
            fringeCount=0;
            if(still)
            {
                SizeBuffer(ref full,ref spareFull,source.Matte.Length);
                Buffer.BlockCopy(source.Matte,0,full,0,full.Length);
            }
            else
            {
                if(warped)Warp(source,!unmix);
                if(!warped || hasLocal)Align(bits,source,recent,warped);
            }
            if(guide!=null)ConfirmMotion(source,guide);
            ReadStable(bits);
            // Correct for residual misalignment only. When the exposure
            // matches, motion itself doesn't justify sharpening the edges.
            RefineContour(bits,source.Side);
            // A correctly paired mask and camera frame have no residual
            // motion against each other, even during a fast head turn.
            // Measure actual movement between displayed exposures as well
            // before classifying a changing outline as a stationary object.
            if(priorReference!=null && priorReference.Width==bits.Width && priorReference.Height==bits.Height &&
                unchecked((uint)(Environment.TickCount-priorTick))<300 && subjectChanges<=30)
                ObserveMotion(source.Side);
            separation=Math.Max(0,Math.Min(100,separation));
            edgeStability=Math.Max(0,Math.Min(100,edgeStability));
            if(source==compact)
            {
                CleanCompact(bits,source,unmix?50:separation,edgeStability);
                if(unmix || separation>0)ConfirmMotion(source,compact);
            }
            else lastTrim=null;
            FilterMatte(source,unmix,guide,compact,separation,edgeStability);
            // Defocus uses the same scene. Unmixing the camera RGB there
            // paints the guessed shirt or wall colour onto real hair.
            if(unmix)Unmix(bits,source.Side);
        }
        finally{frame.UnlockBits(bits);}
        var result=new PersonMask(source.Time,small,full,source.Side);
        PortraitInference.RefreshAlpha(result);
        return result;
    }
}
