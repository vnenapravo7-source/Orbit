using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.CompilerServices;

// The application receiving a virtual camera may negotiate a smaller mode.
// Integrate the whole source footprint before NV12 conversion. Keep only two
// rows per job, not an additional full-resolution GDI surface per frame.
sealed partial class VirtualFrames
{
    const uint RB=0x00ff00ff;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static uint OnBlack(uint value)
    {
        uint a=value>>24;
        if(a==255)return value;
        if(a==0)return 0;
        uint rb=(value&RB)*a+0x800080;
        uint g=(((value>>8)&255)*a+127)/255;
        return (((rb+((rb>>8)&RB))>>8)&RB)|(g<<8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Four(uint a,uint b,uint c,uint d)
    {
        uint rb=(a&RB)+(b&RB)+(c&RB)+(d&RB)+0x20002;
        uint g=(a&0xff00)+(b&0xff00)+(c&0xff00)+(d&0xff00)+512;
        return ((rb>>2)&RB)|((g>>2)&0xff00);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Ninth(uint rb,uint g)
    {
        return (((rb>>16)+4)/9<<16)|((g+4)/9<<8)|(((rb&65535)+4)/9);
    }
    static unsafe void Third(uint* a,uint* b,uint* c,uint* dst,int count)
    {
        for(int x=0;x<count;x++,a+=3,b+=3,c+=3)
        {
            uint p=OnBlack(a[0]),q=OnBlack(a[1]),r=OnBlack(a[2]);
            uint s=OnBlack(b[0]),t=OnBlack(b[1]),u=OnBlack(b[2]);
            uint v=OnBlack(c[0]),w=OnBlack(c[1]),z=OnBlack(c[2]);
            uint rb=(p&RB)+(q&RB)+(r&RB)+(s&RB)+(t&RB)+(u&RB)+(v&RB)+(w&RB)+(z&RB);
            uint g=(p&0xff00)+(q&0xff00)+(r&0xff00)+(s&0xff00)+(t&0xff00)+(u&0xff00)+
                (v&0xff00)+(w&0xff00)+(z&0xff00);
            dst[x]=Ninth(rb,g>>8);
        }
    }

    // 3:2 and 4:3 cover the other camera modes. Each output pixel spans
    // two neighbours per axis with a repeating pattern of exact weights.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Separate(uint value)
    {
        uint pixel=OnBlack(value);
        return (pixel&RB)|((ulong)(pixel&0xff00)<<24);
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Divide16(ulong value)
    {
        ulong rgb=((value+0x000800080008UL)>>4)&0x00ff00ff00ffUL;
        return (uint)rgb|(uint)((rgb>>24)&0xff00);
    }
    static unsafe void Fraction(uint* top,uint* bottom,uint* dst,int count,int denominator,int y)
    {
        uint upper=(uint)(denominator-y%denominator),lower=(uint)denominator+1-upper;
        // A 3:2 group uses exactly three input columns for two output
        // columns. The shared tap is composited and weighted only once.
        if(denominator==2)
        {
            for(int x=0;x<count;x+=2,top+=3,bottom+=3)
            {
                ulong a=Separate(top[0])*upper+Separate(bottom[0])*lower;
                ulong b=Separate(top[1])*upper+Separate(bottom[1])*lower;
                ulong c=Separate(top[2])*upper+Separate(bottom[2])*lower;
                ulong p=2*a+b,q=b+2*c;
                dst[x]=Ninth((uint)p,(uint)(p>>32));
                dst[x+1]=Ninth((uint)q,(uint)(q>>32));
            }
            return;
        }
        for(int x=0;x<count;x+=3,top+=4,bottom+=4)
        {
            ulong a=Separate(top[0])*upper+Separate(bottom[0])*lower;
            ulong b=Separate(top[1])*upper+Separate(bottom[1])*lower;
            ulong c=Separate(top[2])*upper+Separate(bottom[2])*lower;
            ulong d=Separate(top[3])*upper+Separate(bottom[3])*lower;
            dst[x]=Divide16(3*a+b);
            dst[x+1]=Divide16(2*(b+c));
            dst[x+2]=Divide16(c+3*d);
        }
    }

    // Exact overlap for uncommon sensor shapes and odd sizes. Each target
    // footprint has total weight source.Width * source.Height, so use Int64.
    static unsafe void Area(BitmapData source,uint* dst,int w,int h,int y)
    {
        int leftY=y*source.Height,rightY=leftY+source.Height;
        long area=(long)source.Width*source.Height;
        for(int x=0;x<w;x++)
        {
            int leftX=x*source.Width,rightX=leftX+source.Width;
            long red=0,green=0,blue=0;
            for(int j=leftY/h;j*h<rightY;j++)
            {
                uint* row=(uint*)((byte*)source.Scan0+j*source.Stride);
                int covered=Math.Min(rightY,(j+1)*h)-Math.Max(leftY,j*h);
                for(int i=leftX/w;i*w<rightX;i++)
                {
                    uint p=OnBlack(row[i]);
                    long weight=(long)covered*(Math.Min(rightX,(i+1)*w)-Math.Max(leftX,i*w));
                    blue+=(p&255)*weight;green+=((p>>8)&255)*weight;red+=((p>>16)&255)*weight;
                }
            }
            dst[x]=(uint)((blue+area/2)/area | ((green+area/2)/area)<<8 | ((red+area/2)/area)<<16);
        }
    }

    static unsafe void Row(BitmapData data,uint* dst,Rectangle rect,int y)
    {
        int w=rect.Width,h=rect.Height;
        y-=rect.Top;
        dst+=rect.Left;
        if(y<0 || y>=h)
        {
            for(int x=0;x<w;x++)dst[x]=0;
            return;
        }
        int j=y*data.Height/h;
        uint* a=(uint*)((byte*)data.Scan0+j*data.Stride);
        if(data.Width==w && data.Height==h)
        {
            for(int x=0;x<w;x++)dst[x]=OnBlack(a[x]);
            return;
        }
        if(data.Width==2*w && data.Height==2*h)
        {
            uint* b=(uint*)((byte*)a+data.Stride);
            for(int x=0;x<w;x++,a+=2,b+=2)
                dst[x]=Four(OnBlack(a[0]),OnBlack(a[1]),OnBlack(b[0]),OnBlack(b[1]));
        }
        else if(data.Width==3*w && data.Height==3*h)
            Third(a,(uint*)((byte*)a+data.Stride),(uint*)((byte*)a+2*data.Stride),dst,w);
        else if(data.Width*2==3*w && data.Height*2==3*h)
            Fraction(a,(uint*)((byte*)a+data.Stride),dst,w,2,y);
        else if(data.Width*3==4*w && data.Height*3==4*h)
            Fraction(a,(uint*)((byte*)a+data.Stride),dst,w,3,y);
        else Area(data,dst,w,h,y);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static byte Luma(uint rgb)
    {
        return (byte)(((66*((rgb>>16)&255)+129*((rgb>>8)&255)+25*(rgb&255)+128)>>8)+16);
    }
    static unsafe void Rows(BitmapData data,byte* output,int width,int height,Rectangle rect,int first,int end)
    {
        // BT.601 limited range. A UV sample represents the mean of four
        // downscaled, black-composited RGB pixels including any letterbox.
        bool direct=data.Width==width && data.Height==height;
        var lines=direct?null:new uint[2*width];
        fixed(uint* scratch=lines)
        {
            for(int pair=first;pair<end;pair++)
            {
                uint* line;
                uint* second;
                if(direct)
                {
                    line=(uint*)((byte*)data.Scan0+pair*2*data.Stride);
                    second=(uint*)((byte*)line+data.Stride);
                }
                else
                {
                    line=scratch;second=line+width;
                    Row(data,line,rect,2*pair);
                    Row(data,second,rect,2*pair+1);
                }
                byte* y=output+pair*2*width;
                byte* uv=output+height*width+pair*width;
                for(int x=0;x<width;x+=2)
                {
                    uint p=line[x],q=line[x+1],r=second[x],s=second[x+1];
                    if(direct && (p&q&r&s)<0xff000000u)
                    {
                        p=OnBlack(p);q=OnBlack(q);r=OnBlack(r);s=OnBlack(s);
                    }
                    y[x]=Luma(p);y[x+1]=Luma(q);y[x+width]=Luma(r);y[x+width+1]=Luma(s);
                    uint rb=(p&RB)+(q&RB)+(r&RB)+(s&RB);
                    int red=(int)(rb>>16),blue=(int)(rb&65535);
                    int green=(int)(((p&0xff00)+(q&0xff00)+(r&0xff00)+(s&0xff00))>>8);
                    uv[x]=(byte)(((-38*red-74*green+112*blue+512)>>10)+128);
                    uv[x+1]=(byte)(((112*red-94*green-18*blue+512)>>10)+128);
                }
            }
        }
    }
}
