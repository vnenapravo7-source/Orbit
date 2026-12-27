using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

// Local preview only. A 4K exposure remains available for snapshots and the
// output devices. Repaint into a reusable display-sized buffer, accounting for
// all covered source pixels. The two sides of the comparison share that buffer.
sealed unsafe class PreviewRaster:IDisposable
{
    const int One=4096;
    const ulong Half=2048UL+(2048UL<<20)+(2048UL<<40);
    const ulong Mask=255UL+(255UL<<20)+(255UL<<40);
    struct Tap
    {
        public readonly int From,To;
        public readonly uint Start,Middle,End;
        public Tap(int x,int source,int target,int zoom,float center)
        {
            Middle=0;
            if(zoom>1)
            {
                double origin=Math.Max(0,Math.Min(1-1.0/zoom,center-.5/zoom));
                From=To=Math.Max(0,Math.Min(source-1,(int)(source*(origin+(x+.5)/(zoom*target)))));
                Start=One;End=0;
                return;
            }
            if(source<=target)
            {
                int pos=Math.Max(0,Math.Min(2*(source-1)*target,(2*x+1)*source-target));
                From=pos/(target*2);
                To=Math.Min(source-1,From+1);
                End=(uint)(((pos-2*From*target)*One+target)/(2*target));
                Start=One-End;
                return;
            }
            int left=x*source,right=left+source;
            From=left/target;To=(right-1)/target;
            Middle=(uint)(target*One/source);
            Start=(uint)(((From+1)*target-left)*One/source);
            End=One-Start-(uint)(To-From-1)*Middle;
        }
    }
    sealed class Axis
    {
        int from,to,magnification;
        float center;
        Tap[] taps;
        public Tap[] Get(int input,int size,int zoom,float pos)
        {
            if(input!=from || size!=to || zoom!=magnification || center!=pos)
            {
                var next=taps!=null && taps.Length==size?taps:new Tap[size];
                for(int i=0;i<size;i++)next[i]=new Tap(i,input,size,zoom,pos);
                taps=next;
                from=input;to=size;magnification=zoom;center=pos;
            }
            return taps;
        }
    }
    readonly Axis[] horizontal={new Axis(),new Axis()},vertical={new Axis(),new Axis()};
    Bitmap surface;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Separate(uint value)
    {
        ulong pixel=VirtualFrames.OnBlack(value);
        return (pixel&255)|((pixel&0xff00)<<12)|((pixel&0xff0000)<<24);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Sample(uint* row,ref Tap t)
    {
        ulong v=Separate(row[t.From])*t.Start+Separate(row[t.To])*t.End;
        for(int i=t.From+1;i<t.To;i++)v+=Separate(row[i])*t.Middle;
        return ((v+Half)>>12)&Mask;
    }
    void Paint(Bitmap frame,BitmapData canvas,Rectangle box,int index,int x0,int x1,int zoom,float cx,float cy)
    {
        if(x0>=x1)return;
        var data=Pixels.Lock(frame,ImageLockMode.ReadOnly);
        try
        {
            var columns=horizontal[index].Get(data.Width,box.Width,zoom,cx);
            var rows=vertical[index].Get(data.Height,box.Height,zoom,cy);
            bool inspect=zoom>1 || data.Width==box.Width && data.Height==box.Height;
            int jobs=Math.Min(Pixels.Options.MaxDegreeOfParallelism,Math.Max(1,box.Height/48));
            Parallel.For(0,jobs,Pixels.Options,i=>{
                int end=(i+1)*box.Height/jobs;
                for(int y=i*box.Height/jobs;y<end;y++)
                {
                    uint* dst=(uint*)((byte*)canvas.Scan0+(y+box.Y)*canvas.Stride)+box.X;
                    Tap t=rows[y];
                    uint* top=(uint*)((byte*)data.Scan0+t.From*data.Stride);
                    if(inspect)
                    {
                        for(int x=x0;x<x1;x++)dst[x]=0xff000000u|VirtualFrames.OnBlack(top[columns[x].From]);
                        continue;
                    }
                    uint* bottom=(uint*)((byte*)data.Scan0+t.To*data.Stride);
                    for(int x=x0;x<x1;x++)
                    {
                        ulong v=Sample(top,ref columns[x])*t.Start+Sample(bottom,ref columns[x])*t.End;
                        for(int j=t.From+1;j<t.To;j++)
                            v+=Sample((uint*)((byte*)data.Scan0+j*data.Stride),ref columns[x])*t.Middle;
                        v=((v+Half)>>12)&Mask;
                        dst[x]=0xff000000u|(uint)((v&255)|((v>>12)&0xff00)|((v>>24)&0xff0000));
                    }
                }
            });
        }
        finally{frame.UnlockBits(data);}
    }
    static void Border(BitmapData surface,Rectangle box,uint back)
    {
        int w=surface.Width,h=surface.Height;
        for(int y=0;y<h;y++)
        {
            uint* p=(uint*)((byte*)surface.Scan0+y*surface.Stride);
            if(y<box.Top || y>=box.Bottom)
                for(int x=0;x<w;x++)p[x]=0xff000000u;
            else
            {
                for(int x=0;x<box.Left;x++)p[x]=0xff000000u;
                for(int x=box.Right;x<w;x++)p[x]=0xff000000u;
            }
        }
        int radius=Math.Min(12,Math.Min(w,h)/2);
        // Only the four small corners require antialiasing.
        for(int y=0;y<radius;y++)
        for(int x=0;x<radius;x++)
        {
            double dx=radius-x-.5,dy=radius-y-.5;
            double blend=Math.Sqrt(dx*dx+dy*dy)-radius+.5;
            if(blend<=0)continue;
            uint a=(uint)(Math.Min(1,blend)*256);
            for(int corner=0;corner<4;corner++)
            {
                int row=corner<2?y:h-1-y,col=(corner&1)==0?x:w-1-x;
                uint* p=(uint*)((byte*)surface.Scan0+row*surface.Stride)+col;
                uint rb=((*p&0xff00ff)*(256-a)+(back&0xff00ff)*a)>>8;
                uint g=((*p&0xff00)*(256-a)+(back&0xff00)*a)>>8;
                *p=0xff000000u|(rb&0xff00ff)|(g&0xff00);
            }
        }
    }
    public Bitmap Render(Size size,Rectangle box,Color background,Bitmap processed,Bitmap reference,int split,
        int zoom=1,float cx=.5f,float cy=.5f)
    {
        if(size.Width<1 || size.Height<1 || size.Width>8192 || size.Height>8192 ||
            (long)size.Width*size.Height>9000000 || box.Width<1 || box.Height<1 ||
            box.X<0 || box.Y<0 || box.X>size.Width-box.Width || box.Y>size.Height-box.Height ||
            (zoom!=1 && zoom!=2 && zoom!=4) || !(cx>=0 && cx<=1 && cy>=0 && cy<=1))
            throw new ArgumentOutOfRangeException();
        if(surface==null || surface.Size!=size)
        {
            Dispose();
            surface=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppArgb);
        }
        int x=reference==null?0:Math.Min(box.Width,Math.Max(0,split));
        var target=Pixels.Lock(surface,ImageLockMode.WriteOnly);
        try
        {
            Paint(processed,target,box,0,x,box.Width,zoom,cx,cy);
            if(x>0)Paint(reference,target,box,1,0,x,zoom,cx,cy);
            Border(target,box,unchecked((uint)background.ToArgb()));
        }
        finally{surface.UnlockBits(target);}
        return surface;
    }
    public void Dispose()
    {
        if(surface!=null)surface.Dispose();
        surface=null;
    }
}
