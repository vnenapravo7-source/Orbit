using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading.Tasks;

// Estimate a small camera translation from the centre and two side strips.
// Reject scene changes, flat frames and ambiguous matches. Matching is done
// once on a luma thumbnail, not per pixel on the full-resolution image.
sealed class FrameMotion:IDisposable
{
    const int W=128,H=72;
    byte[] prior,thumbnail=new byte[W*H];
    readonly int[,] errors=new int[9,9];
    double driftX,driftY;
    int width,height;
    PointF delta;
    Bitmap previous;
    internal bool Aligned {get; private set;}
    internal PointF Offset {get{return delta;}}
    static int Match(byte[] a,byte[] b,int dx,int dy)
    {
        int error=0;
        for(int y=6;y<H-6;y+=2)for(int x=6;x<W-6;x+=2)
        {
            int i=y*W+x;
            error+=Math.Min(45,Math.Abs(a[i]-b[i+dy*W+dx]));
        }
        return error;
    }
    static float OffsetSubpixel(int a,int b,int c)
    {
        int d=a-2*b+c;
        return d<=0?0:Math.Max(-.5f,Math.Min(.5f,(a-c)*.5f/d));
    }
    internal unsafe void Measure(Bitmap source)
    {
        if(width!=source.Width || height!=source.Height)
        {
            Dispose();
            width=source.Width;height=source.Height;
        }
        var data=Pixels.Lock(source,ImageLockMode.ReadOnly);
        try
        {
            for(int y=0;y<H;y++)
            {
                byte* line=(byte*)data.Scan0+((2*y+1)*height/(2*H))*data.Stride;
                for(int x=0;x<W;x++)
                {
                    byte* p=line+((2*x+1)*width/(2*W))*4;
                    thumbnail[y*W+x]=p[3]==0?(byte)0:(byte)FrameOps.Y(p);
                }
            }
        }
        finally{source.UnlockBits(data);}
        Aligned=false;
        if(prior!=null)
        {
            int best=int.MaxValue,dx=0,dy=0;
            for(int i=-4;i<=4;i++)for(int j=-4;j<=4;j++)
            {
                int value=Match(thumbnail,prior,i,j);
                errors[i+4,j+4]=value;
                if(value<best || value==best && Math.Abs(i)+Math.Abs(j)<Math.Abs(dx)+Math.Abs(dy))
                { best=value;dx=i;dy=j; }
            }
            int cx=dx+4,cy=dy+4;
            if(best<1740*17 && Math.Abs(dx)<4 && Math.Abs(dy)<4)
            {
                var ax=OffsetSubpixel(errors[cx-1,cy],best,errors[cx+1,cy]);
                var ay=OffsetSubpixel(errors[cx,cy-1],best,errors[cx,cy+1]);
                delta=new PointF((dx+ax)*width/W,(dy+ay)*height/H);
                driftX=Math.Max(-width*.028,Math.Min(width*.028,(driftX-delta.X)*.84));
                driftY=Math.Max(-height*.028,Math.Min(height*.028,(driftY-delta.Y)*.84));
                Aligned=true;
            }
        }
        if(!Aligned){driftX=driftY=0;delta=PointF.Empty;DropFrame();}
        var old=prior;prior=thumbnail;thumbnail=old??new byte[W*H];
    }
    // A single inverse radial map combines translation, safe crop and lens
    // correction. Never sample outside this (already composited) frame.
    internal unsafe void Warp(ref Bitmap source,bool stabilize,int barrel)
    {
        if(!stabilize && barrel==0)return;
        int w=source.Width,h=source.Height;
        float ox=stabilize?(float)driftX:0,oy=stabilize?(float)driftY:0;
        float crop=stabilize?.935f:1f;
        float amount=Math.Max(-65,Math.Min(65,barrel))*.0025f;
        float cx=(w-1)*.5f,cy=(h-1)*.5f;
        float norm=1/Math.Max(1f,cx*cx+cy*cy);
        if(amount<0)crop/=1-amount;
        var dest=new Bitmap(w,h,PixelFormat.Format32bppArgb);
        try
        {
            BitmapData src=null,dst=null;
            try
            {
                src=Pixels.Lock(source,ImageLockMode.ReadOnly);dst=Pixels.Lock(dest,ImageLockMode.WriteOnly);
                Parallel.For(0,h,Pixels.Options,y=>{
                    byte* line=(byte*)dst.Scan0+y*dst.Stride;
                    float ry=y-cy;
                    for(int x=0;x<w;x++)
                    {
                        float rx=x-cx,scale=crop*(1-amount*(rx*rx+ry*ry)*norm);
                        float px=Math.Max(0,Math.Min(w-1,cx+rx*scale+ox)),py=Math.Max(0,Math.Min(h-1,cy+ry*scale+oy));
                        int ix=(int)px,iy=(int)py,fx=(int)((px-ix)*256),fy=(int)((py-iy)*256);
                        byte* p=(byte*)src.Scan0+iy*src.Stride+ix*4;
                        byte* next=iy+1<h?p+src.Stride:p;
                        int d=ix+1<w?4:0;
                        byte* target=line+x*4;
                        for(int c=0;c<4;c++)
                        {
                            int a=p[c]*(256-fx)+p[c+d]*fx,b=next[c]*(256-fx)+next[c+d]*fx;
                            target[c]=(byte)((a*(256-fy)+b*fy+32768)>>16);
                        }
                        if(target[3]==0)*(int*)target=0;
                    }
                });
            }
            finally
            {
                if(src!=null)source.UnlockBits(src);
                if(dst!=null)dest.UnlockBits(dst);
            }
        }
        catch{dest.Dispose();throw;}
        FrameOps.Replace(ref source,dest);
    }
    // Reproject the last high-resolution result, reject moving/disoccluded
    // pixels and mix only its high-frequency luma. Alpha is never copied.
    internal unsafe void Fuse(Bitmap current,int strength,bool stabilized)
    {
        if(previous!=null && previous.Size==current.Size && Aligned)
        {
            int w=current.Width,h=current.Height;
            int dx=stabilized?0:(int)Math.Round(delta.X*w/width);
            int dy=stabilized?0:(int)Math.Round(delta.Y*h/height);
            int rate=FrameOps.Clamp(strength,100);
            BitmapData now=null,old=null;
            try
            {
                now=Pixels.Lock(current,ImageLockMode.ReadWrite);
                old=Pixels.Lock(previous,ImageLockMode.ReadOnly);
                Parallel.For(0,h,Pixels.Options,y=>{
                    if(y+dy<1||y+dy>=h-1)return;
                    byte* a=(byte*)now.Scan0+y*now.Stride;
                    byte* b=(byte*)old.Scan0+(y+dy)*old.Stride;
                    int end=Math.Min(w,w-1-dx);
                    for(int x=Math.Max(0,1-dx);x<end;x++)
                    {
                        byte* p=a+4*x,q=b+4*(x+dx);
                        if(q[3]<250 || p[3]<250)continue;
                        int l=FrameOps.Y(q),diff=l-FrameOps.Y(p);
                        if(Math.Abs(diff)>12 || Math.Abs(p[0]-q[0])+Math.Abs(p[2]-q[2])>30)continue;
                        int edge=l-(FrameOps.Y(q-4)+FrameOps.Y(q+4)+FrameOps.Y(q-old.Stride)+FrameOps.Y(q+old.Stride)+2)/4;
                        int mix=(diff*3+Math.Max(-10,Math.Min(10,edge)))*rate*(13-Math.Abs(diff));
                        FrameOps.Add(p,mix/10400);
                    }
                });
            }
            finally
            {
                if(old!=null)previous.UnlockBits(old);
                if(now!=null)current.UnlockBits(now);
            }
        }
        DropFrame();previous=(Bitmap)current.Clone();
    }
    void DropFrame(){if(previous!=null)previous.Dispose();previous=null;}
    public void Dispose()
    {
        DropFrame();prior=null;driftX=driftY=0;delta=PointF.Empty;Aligned=false;
    }
}
