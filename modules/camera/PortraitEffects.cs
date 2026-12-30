using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

sealed class PortraitFocus
{
    internal static readonly RectangleF Full=new RectangleF(0,0,1,1);
    internal const int DefaultFace=43,DefaultZone=16;
    internal const float FaceY=.405f;
    long last=-1,seen=-1000;
    double x=.5,y=.5,size=1,goalX=.5,goalY=.5,goalSize=1;
    int lastFace;
    internal void Reset(){last=-1;seen=-1000;lastFace=0;x=y=goalX=goalY=.5;size=goalSize=1;}
    static double Clamp(double value,double span)
    {return PortraitInference.Bound(value,span*.5,1-span*.5);}
    static double Follow(double current,double target,double time,double seconds)
    {
        double movement=(target-current)*(1-Math.Exp(-time/seconds));
        return current+PortraitInference.Bound(movement,-.55*time,.55*time);
    }
    // Both the preview guide and the controller use output coordinates.
    // Once outside the guide, move towards its inner half. The hysteresis
    // prevents repeated starts and stops when sitting right on the line.
    internal static RectangleF Guide(int percent,int facePercent)
    {
        float side=Math.Max(0,Math.Min(40,percent))*.01f;
        float height=Math.Min(side,2*FaceY-Math.Max(25,Math.Min(65,facePercent))*.01f-.08f);
        return new RectangleF(.5f-side/2,FaceY-height/2,side,height);
    }
    static double Pan(double previous,double centre,double span,double radius)
    {
        double delta=centre-previous;
        if(Math.Abs(delta)>radius)previous=centre-Math.Sign(delta)*radius*.5;
        return Clamp(previous,span);
    }
    internal RectangleF Step(RectangleF face,long now,int speed=50,
        int facePercent=DefaultFace,int freeZone=DefaultZone)
    {
        if(last>now || (last>=0 && now-last>900))Reset();
        double dt=last<0?.016:Math.Min(.075,(now-last)*.001);
        last=now;
        // Bounded exponential response, independent of input frame rate.
        dt*=Math.Pow(3,(Math.Max(1,Math.Min(100,speed))-50)/50.0);
        if(!face.IsEmpty)
        {
            seen=now;
            facePercent=Math.Max(25,Math.Min(65,facePercent));
            double scale=DefaultFace/(double)facePercent;
            double target=PortraitInference.Bound(Math.Max(face.Width/.32,face.Height/.43)*scale,.58*scale,1);
            var zone=Guide(freeZone,facePercent);
            // Jitter in face size must not zoom a stationary shot. A manual
            // change in framing, including one slider step, always takes effect.
            bool acquire=lastFace==0;
            if(lastFace!=facePercent || Math.Abs(target-goalSize)>Math.Max(.012,zone.Width*.24)*goalSize)
                goalSize=target;
            lastFace=facePercent;
            goalX=Pan(goalX,face.X+.5*face.Width,goalSize,acquire?0:zone.Width*goalSize*.5);
            goalY=Pan(goalY,face.Y+.5*face.Height+(.5-FaceY)*goalSize,goalSize,acquire?0:zone.Height*goalSize*.5);
        }
        else if(now-seen>420){goalSize=1;goalX=goalY=.5;lastFace=0;}
        size=Follow(size,goalSize,dt,goalSize==1?.44:.34);
        x=Clamp(Follow(x,goalX,dt,.23),size);
        y=Clamp(Follow(y,goalY,dt,.23),size);
        if(size>.9993)return Full;
        return new RectangleF((float)(x-.5*size),(float)(y-.5*size),(float)size,(float)size);
    }
    internal static RectangleF Project(RectangleF face,RectangleF crop)
    {
        if(face.IsEmpty || crop.IsEmpty)return RectangleF.Empty;
        var hit=RectangleF.Intersect(face,crop);
        if(hit.Width<=0 || hit.Height<=0)return RectangleF.Empty;
        return new RectangleF((hit.X-crop.X)/crop.Width,(hit.Y-crop.Y)/crop.Height,
            hit.Width/crop.Width,hit.Height/crop.Height);
    }
}

// Depth-dependent defocus and the crop are fused into one pass over the
// output. Small and large blur kernels run at bounded size. Foreground pixels
// have zero weight in the background colour sum, preventing bright halos.
sealed class PortraitEffects
{
    struct Sum
    {
        internal int R,G,B,W;
        internal void Add(Sum c){R+=c.R;G+=c.G;B+=c.B;W+=c.W;}
        internal void Remove(Sum c){R-=c.R;G-=c.G;B-=c.B;W-=c.W;}
        internal uint Color(uint fallback)
        {
            if(W<=0)return fallback;
            return (uint)(((R/W)<<16)|((G/W)<<8)|(B/W));
        }
    }
    int sw,sh;
    Sum[] source,temp,small,large;
    uint[] field,rows;
    int[] cropX,cropY,blurX,blurY;
    internal void ReleaseDepth()
    {
        source=temp=small=large=null;field=rows=null;blurX=blurY=null;
    }
    static void Axis(ref int[] coords,int dest,int src,double origin,double size)
    {
        if(coords==null || coords.Length!=dest)coords=new int[dest];
        double start=origin*src,step=size*src/dest;
        for(int i=0;i<dest;i++)coords[i]=Math.Max(0,Math.Min((src-1)*256,
            (int)((start+(i+.5)*step-.5)*256+.5)));
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Mix(uint a,uint b,uint f)
    {
        const uint pairs=0x00ff00ff,half=0x00800080;
        uint rb=(((a&pairs)*(256-f)+(b&pairs)*f+half)>>8)&pairs;
        uint ag=(((a>>8)&pairs)*(256-f)+((b>>8)&pairs)*f+half)&0xff00ff00;
        return rb|ag;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Paint(uint pixel,uint overlay)
    {
        if((pixel>>24)==0)return 0;
        uint amount=overlay>>24;
        if(amount==0)return pixel;
        return (pixel&0xff000000)|(Mix(pixel,overlay,amount+(amount>>7))&0x00ffffff);
    }
    // Straight-alpha bilinear resampling requires colour interpolation in
    // premultiplied space. A fully transparent source has no visible RGB.
    internal static uint Sample(uint p,uint q,uint r,uint s,uint u,uint v)
    {
        if(((p&q&r&s)>>24)==255)return Mix(Mix(p,q,u),Mix(r,s,u),v);
        uint a=(p>>24)*(256-u)*(256-v),b=(q>>24)*u*(256-v),
             c=(r>>24)*(256-u)*v,d=(s>>24)*u*v;
        uint total=a+b+c+d,alpha=(total+32768)>>16;
        if(alpha==0)return 0;
        uint result=alpha<<24;
        for(int bit=0;bit<=16;bit+=8)
        {
            uint val=((p>>bit)&255)*a+((q>>bit)&255)*b+((r>>bit)&255)*c+((s>>bit)&255)*d;
            result|=((val+total/2)/total)<<bit;
        }
        return result;
    }

    static void BoxLine(Sum[] src,Sum[] dst,int start,int stride,int n,int radius)
    {
        Sum sum=new Sum();
        for(int i=-radius;i<n+radius;i++)
        {
            sum.Add(src[start+Math.Min(n-1,Math.Max(0,i))*stride]);
            if(i<radius)continue;
            dst[start+(i-radius)*stride]=sum;
            sum.Remove(src[start+Math.Max(0,i-2*radius)*stride]);
        }
    }
    void Box(Sum[] output,int radius)
    {
        for(int y=0;y<sh;y++)BoxLine(source,temp,y*sw,1,sw,radius);
        for(int x=0;x<sw;x++)BoxLine(temp,output,x,sw,sh,radius);
    }
    // Decimating one point per cell aliases moving blinds into a change
    // of exposure. Cover the whole source once, both here and for MiDaS.
    internal static unsafe uint Average(BitmapData input,int left,int top,int right,int bottom)
    {
        int area=(right-left)*(bottom-top);
        if(area==1)
        {
            uint pixel=*((uint*)((byte*)input.Scan0+top*input.Stride)+left);
            return pixel>>24==0?0:pixel;
        }
        // Even and odd BGRA pixels accumulate in separate 16-bit lanes.
        // A 22x22 cell at UHD still has only 242 samples in each lane.
        // In an odd-width tile the last column goes to the low lanes.
        if(area<=256 || ((right-left+1)/2)*(bottom-top)<=256)
        {
            const ulong pairs=0x00ff00ff00ff00ffUL;
            ulong rb=0,ga=0;
            for(int y=top;y<bottom;y++)
            {
                uint* row=(uint*)((byte*)input.Scan0+y*input.Stride);
                int x=left;
                for(;x+1<right;x+=2)
                {
                    ulong c=*(ulong*)(row+x);
                    rb+=c&pairs;ga+=(c>>8)&pairs;
                }
                if(x<right){uint c=row[x];rb+=c&0xff00ff;ga+=(c>>8)&0xff00ff;}
            }
            uint n=(uint)area,half=n/2;
            // Fold into 32-bit totals before adding. A 16-bit carry would
            // corrupt the next channel when the area exceeds 257 pixels.
            if(((uint)ga>>16)+(uint)(ga>>48)==255*n)
            {
                uint red=((uint)rb>>16)+(uint)(rb>>48);
                uint green=(uint)(ga&65535)+(uint)((ga>>32)&65535);
                uint blue=(uint)(rb&65535)+(uint)((rb>>32)&65535);
                return 0xff000000|(((red+half)/n)<<16)|(((green+half)/n)<<8)|((blue+half)/n);
            }
        }
        // Straight-alpha input: invisible colours must never enter a blur.
        long r=0,g=0,b=0,a=0;
        for(int y=top;y<bottom;y++)
        {
            uint* row=(uint*)((byte*)input.Scan0+y*input.Stride);
            for(int x=left;x<right;x++)
            {
                uint p=row[x],w=p>>24;
                a+=w;r+=((p>>16)&255)*w;g+=((p>>8)&255)*w;b+=(p&255)*w;
            }
        }
        long alpha=(a+area/2)/area;
        if(alpha==0)return 0;
        return (uint)((alpha<<24)|(((r+a/2)/a)<<16)|(((g+a/2)/a)<<8)|((b+a/2)/a));
    }

    unsafe void Depth(BitmapData input,RectangleF crop,byte[] map,int tier,int amount)
    {
        int w=input.Width,h=input.Height;
        int limit=tier<=0?320:tier==1?256:176;
        double scale=Math.Min(1.0,(double)limit/Math.Max(w,h));
        sw=Math.Max(1,(int)Math.Round(w*scale));sh=Math.Max(1,(int)Math.Round(h*scale));
        int size=sw*sh;
        if(source==null || source.Length<size)
        {
            source=new Sum[size];temp=new Sum[size];small=new Sum[size];large=new Sum[size];
            field=new uint[size];
        }
        if(rows==null || rows.Length<w*sh)rows=new uint[w*sh];
        Parallel.For(0,sh,Pixels.Options,delegate(int y){
            int top=y*h/sh,bottom=(y+1)*h/sh,row=((2*y+1)*128/sh)*256;
            for(int x=0,i=y*sw;x<sw;x++,i++)
            {
                uint p=Average(input,x*w/sw,top,(x+1)*w/sw,bottom);
                int v=map[row+(2*x+1)*128/sw];
                int weight=(int)((p>>24)*v/255);
                source[i]=new Sum{R=(int)((p>>16)&255)*weight,G=(int)((p>>8)&255)*weight,
                    B=(int)(p&255)*weight,W=weight};
                field[i]=(p&0x00ffffff)|((uint)v<<24);
            }
        });
        Box(small,1);
        Box(large,Math.Max(2,limit/60));
        for(int i=0;i<size;i++)
        {
            uint fraction=field[i]>>24;
            uint a=small[i].Color(field[i]),b=large[i].Color(a);
            uint far=(uint)Math.Max(0,Math.Min(256,2*(int)fraction-154));
            field[i]=(((fraction*(uint)amount+50)/100)<<24)|(Mix(a,b,far)&0x00ffffff);
        }
        Axis(ref blurX,w,sw,crop.X,crop.Width);
        Axis(ref blurY,h,sh,crop.Y,crop.Height);
        // Pre-expand horizontal rows once, leaving only vertical interpolation
        // in the full-size pass. The work buffer never holds a full UHD frame.
        Parallel.For(0,sh,Pixels.Options,delegate(int y){
            int offset=y*sw;
            for(int x=0,dst=y*w;x<w;x++,dst++)
            {
                int coord=blurX[x],index=coord>>8;
                rows[dst]=Mix(field[offset+index],field[offset+Math.Min(sw-1,index+1)],(uint)(coord&255));
            }
        });
    }
    unsafe void Render(BitmapData input,BitmapData output,bool crop,bool depth,int tier)
    {
        int w=input.Width,h=input.Height;
        bool fast=tier>=2 && (long)w*h>2000000;
        if(fast && crop)for(int x=0;x<w;x++)cropX[x]=(cropX[x]+128)>>8;
        Parallel.For(0,h,Pixels.Options,delegate(int y){
            uint* dest=(uint*)((byte*)output.Scan0+y*output.Stride);
            int top=0,bottom=0;
            uint mix=0;
            if(depth)
            {
                int pos=blurY[y];
                top=(pos>>8)*w;bottom=Math.Min((sh-1)*w,top+w);mix=(uint)(pos&255);
            }
            if(fast)
            {
                // In the video budget mode, UHD uses one camera sample per
                // output pixel. The ML map and original resolution are kept.
                int offset=mix<128?top:bottom;
                uint* line=crop?(uint*)((byte*)input.Scan0+((cropY[y]+128)>>8)*input.Stride):dest;
                if(!crop)
                {
                    for(int x=0;x<w;x++)dest[x]=Paint(line[x],rows[offset+x]);
                }
                else if(depth)
                {
                    for(int x=0;x<w;x++)dest[x]=Paint(line[cropX[x]],rows[offset+x]);
                }
                else for(int x=0;x<w;x++)
                {
                    uint p=line[cropX[x]];
                    dest[x]=p>>24==0?0:p;
                }
                return;
            }
            if(!crop)
            {
                for(int x=0;x<w;x++)
                    dest[x]=Paint(dest[x],Mix(rows[top+x],rows[bottom+x],mix));
                return;
            }
            int sy=cropY[y],iy=sy>>8;
            uint fy=(uint)(sy&255);
            uint* row0=(uint*)((byte*)input.Scan0+iy*input.Stride);
            uint* row1=iy+1<h?(uint*)((byte*)row0+input.Stride):row0;
            for(int x=0;x<w;x++)
            {
                int sx=cropX[x],left=sx>>8,right=Math.Min(w-1,left+1);
                uint u=(uint)(sx&255);
                uint p=row0[left],q=row0[right],r=row1[left],s=row1[right];
                uint value;
                if(((p&q&r&s)>>24)==255)
                    value=Mix(Mix(p,q,u),Mix(r,s,u),fy);
                else value=Sample(p,q,r,s,u,fy);
                dest[x]=depth?Paint(value,Mix(rows[top+x],rows[bottom+x],mix)):value;
            }
        });
    }
    internal void Apply(ref Bitmap frame,RectangleF crop,byte[] depth,int tier,int amount=100)
    {
        bool moving=crop!=PortraitFocus.Full;
        if(amount<=0)depth=null;
        if(depth!=null && depth.Length!=256*256)throw new ArgumentException("Карта глубины.");
        if(!moving && depth==null)return;
        if(!(crop.X>=0 && crop.Y>=0 && crop.Width>0 && crop.Height>0 && crop.Right<=1.00001f && crop.Bottom<=1.00001f))
            throw new ArgumentException("Границы автокадрирования.");
        Bitmap replacement=null;
        try
        {
            var input=Pixels.Lock(frame,moving?ImageLockMode.ReadOnly:ImageLockMode.ReadWrite);
            try
            {
                if(depth!=null)Depth(input,crop,depth,tier,Math.Min(100,amount));
                if(moving)
                {
                    Axis(ref cropX,input.Width,input.Width,crop.X,crop.Width);
                    Axis(ref cropY,input.Height,input.Height,crop.Y,crop.Height);
                    replacement=new Bitmap(input.Width,input.Height,PixelFormat.Format32bppArgb);
                    var output=Pixels.Lock(replacement,ImageLockMode.WriteOnly);
                    try { Render(input,output,true,depth!=null,tier); }
                    finally { replacement.UnlockBits(output); }
                }
                else Render(input,input,false,true,tier);
            }
            finally {frame.UnlockBits(input);}
            if(replacement!=null)
            {
                var old=frame;frame=replacement;replacement=null;
                old.Dispose();
            }
        }
        finally { if(replacement!=null)replacement.Dispose(); }
    }
}
