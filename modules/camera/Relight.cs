// Directional portrait lighting adapted from Relight-Lite by Batuhan Çağan.
// MIT license and attribution: assets/licenses/Relight-Lite-MIT.txt.
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading.Tasks;

// Owned by one camera's processing thread. Geometry is bounded at 192 samples
// on the long axis. Only the final tone mapping touches full-resolution RGB.
sealed partial class Relight : IDisposable
{
    const int Grid=192;
    int w,h,pitch,n;
    float[] alpha,body,tmp,faceZ,faceWeight,meshZ,meshWeight;
    int[] shade,columns,matteX;
    int matteSide;
    byte[] red,green,blue;
    int lastPower,lastWarmth,lastWidth;
    PersonMask previous;
    RectangleF previousFace;
    readonly PointF[] lastPoints=new PointF[5];
    int lastCount,lightX,lightY,lightZ;
    bool cached;

    static int Limit(int x,int lo,int hi){return x<lo?lo:x>hi?hi:x;}
    static float Saturate(float x){return x>0?x<1?x:1:0;}
    static float Smooth(float x){x=Saturate(x);return x*x*(3-2*x);}

    void Prepare(Size size)
    {
        float step=Math.Min(1,Grid/(float)Math.Max(size.Width,size.Height));
        int a=Math.Max(1,(int)Math.Round(size.Width*step)),b=Math.Max(1,(int)Math.Round(size.Height*step));
        if(body!=null && lastWidth==size.Width && w==a && h==b)return;
        w=a;h=b;pitch=w+1;n=pitch*(h+1);
        lastWidth=size.Width;
        alpha=new float[n];
        body=new float[n];
        tmp=new float[n];
        shade=new int[n];
        columns=new int[pitch];
        for(int i=0;i<=w;i++)columns[i]=(i*size.Width+w/2)/w;
        faceZ=faceWeight=meshZ=meshWeight=null;
        previous=null;
        cached=false;
    }

    // Use the matte for opacity and a distance transform for volume. It is
    // deliberately independent of RGB texture, so eyelashes, pores, hair and
    // text printed on clothes cannot become embossed by the moving lamp.
    bool Silhouette(PersonMask mask)
    {
        if(mask==null)
        {
            Array.Clear(alpha,0,n);
            Array.Clear(body,0,n);
            return false;
        }
        byte[] source=mask.Matte;
        int side=mask.Side;
        bool any=false;
        for(int y=0,k=0;y<=h;y++)
        {
            int row=((y*(side-1)+h/2)/h)*side;
            for(int x=0;x<=w;x++,k++)
            {
                byte opacity=source[row+(x*(side-1)+w/2)/w];
                alpha[k]=Smooth((opacity-9)/237f);
                body[k]=opacity>=128?Grid:0;
                any|=opacity>=128;
            }
        }
        if(!any)return false;
        const float diag=1.41421356f;
        for(int y=0,k=0;y<=h;y++)
            for(int x=0;x<=w;x++,k++)
            {
                float d=body[k];
                if(d==0)continue;
                if(x>0 && body[k-1]+1<d)d=body[k-1]+1;
                if(y>0)
                {
                    if(body[k-pitch]+1<d)d=body[k-pitch]+1;
                    if(x>0 && body[k-pitch-1]+diag<d)d=body[k-pitch-1]+diag;
                    if(x<w && body[k-pitch+1]+diag<d)d=body[k-pitch+1]+diag;
                }
                body[k]=d;
            }
        for(int y=h,k=n-1;y>=0;y--)
            for(int x=w;x>=0;x--,k--)
            {
                float d=body[k];
                if(d==0)continue;
                if(x<w && body[k+1]+1<d)d=body[k+1]+1;
                if(y<h)
                {
                    if(body[k+pitch]+1<d)d=body[k+pitch]+1;
                    if(x>0 && body[k+pitch-1]+diag<d)d=body[k+pitch-1]+diag;
                    if(x<w && body[k+pitch+1]+diag<d)d=body[k+pitch+1]+diag;
                }
                body[k]=d;
            }
        for(int k=0;k<n;k++)body[k]=.45f*(float)Math.Sqrt(body[k]*w);
        int radius=Math.Max(1,(int)(Math.Min(w,h)*.045f));
        Blur(body,radius);
        Blur(body,radius);
        return true;
    }
    static void Pass(float[] input,float[] output,int start,int stride,int count,int radius)
    {
        float sum=0;
        float gain=1f/(2*radius+1);
        for(int i=-radius;i<count+radius;i++)
        {
            sum+=input[start+Limit(i,0,count-1)*stride];
            if(i<radius)continue;
            output[start+(i-radius)*stride]=sum*gain;
            sum-=input[start+Math.Max(0,i-2*radius)*stride];
        }
    }
    void Blur(float[] source,int radius)
    {
        for(int y=0;y<=h;y++)Pass(source,tmp,y*pitch,1,pitch,radius);
        for(int x=0;x<=w;x++)Pass(tmp,source,x,pitch,h+1,radius);
    }
    void Shade(int x,int y,int z,bool hasFace)
    {
        float sourceX=(x+100)*.005f*w,sourceY=(y+100)*.005f*h;
        float dz=(.13f+.0054f*z)*w;
        float falloff=3.25f/(w*w),direct=1+falloff*dz*dz;
        for(int j=0,k=0;j<=h;j++)
            for(int i=0;i<=w;i++,k++)
            {
                if(alpha[k]<=0){shade[k]=0;continue;}
                int left=i>0?k-1:k,right=i<w?k+1:k,top=j>0?k-pitch:k,bottom=j<h?k+pitch:k;
                float sx=(body[left]-body[right])*.5f,sy=(body[top]-body[bottom])*.5f;
                if(hasFace && faceWeight[k]>0)
                {
                    float fx=(faceZ[left]-faceZ[right])*.5f,fy=(faceZ[top]-faceZ[bottom])*.5f;
                    if(detailed)
                    {
                        // Blend slopes, not absolute depths. Moving a tracked
                        // head along Z cannot create a glowing mesh outline.
                        float support=Math.Min(Math.Min(meshWeight[left],meshWeight[right]),
                                               Math.Min(meshWeight[top],meshWeight[bottom]));
                        float mix=.92f*Smooth(support*.65f);
                        fx+=mix*((meshZ[left]-meshZ[right])*.5f-fx);
                        fy+=mix*((meshZ[top]-meshZ[bottom])*.5f-fy);
                    }
                    sx+=(fx-sx)*faceWeight[k];
                    sy+=(fy-sy)*faceWeight[k];
                }
                float nz=1f/(float)Math.Sqrt(sx*sx+sy*sy+1),nx=sx*nz,ny=sy*nz;
                float dx=sourceX-i,dy=sourceY-j,r2=dx*dx+dy*dy+dz*dz;
                float inv=1f/(float)Math.Sqrt(r2),attenuation=direct/(1+falloff*r2);
                float lx=dx*inv,ly=dy*inv,lz=dz*inv;
                float dot=nx*lx+ny*ly+nz*lz;
                // Wrapped Lambert diffuse, a small Blinn-Phong highlight
                // and a rim on grazing normals. No spill on a replaced wall.
                float diffuse=Saturate((dot+.27f)/1.27f);
                float spec=0;
                if(dot>0)
                {
                    float half=Saturate((dot+nz)/(float)Math.Sqrt(2+2*lz));
                    float square=half*half,four=square*square,eight=four*four;
                    spec=eight*eight*eight*four;
                }
                float rim=(1-nz)*(1-nz)*diffuse;
                float exposure=attenuation*(1.21f*diffuse+.15f*spec+.32f*rim)-.346f;
                // Store signed light only. The original full-resolution
                // texture and colours are never resampled or blurred.
                shade[k]=Limit((int)Math.Round(127*alpha[k]*exposure),-127,127);
            }
    }

    static byte Tone(int value,double exposure)
    {
        // A smooth shoulder protects highlights and retains black levels.
        if(value==0 || value==255)return (byte)value;
        double gain=exposure>0?1+1.46*exposure:1/(1-1.6*exposure);
        return (byte)Limit((int)Math.Round(value*gain/(1+(gain-1)*(value/255.0))),1,254);
    }
    void Palette(int power,int warmth)
    {
        if(red!=null && lastPower==power && lastWarmth==warmth)return;
        if(red==null){red=new byte[65536];green=new byte[65536];blue=new byte[65536];}
        for(int step=0;step<256;step++)
        {
            double q=(step-128)*power/12700.0;
            double tint=Math.Max(0,q)*warmth*.01;
            double r=q+tint*(warmth>=0?.28:.64),b=q-tint*(warmth>=0?.65:.28);
            double g=q-.06*Math.Abs(tint);
            for(int value=0,k=step*256;value<256;value++,k++)
            {
                red[k]=Tone(value,r);
                green[k]=Tone(value,g);
                blue[k]=Tone(value,b);
            }
        }
        lastPower=power;lastWarmth=warmth;
    }
    unsafe void Composite(Bitmap frame,PersonMask mask)
    {
        int side=mask==null?0:mask.Side;
        byte[] source=mask==null?null:mask.Matte;
        if(side>0 && (matteSide!=side || matteX==null || matteX.Length!=frame.Width))
        {
            matteSide=side;
            int width=frame.Width;
            if(matteX==null || matteX.Length!=width)matteX=new int[width];
            for(int x=0;x<width;x++)matteX[x]=(2*x+1)*side/(2*width);
        }
        var data=Pixels.Lock(frame,ImageLockMode.ReadWrite);
        try
        {
            Parallel.For(0,data.Height,Pixels.Options,delegate(int y){
                byte* row=(byte*)data.Scan0+y*data.Stride;
                int t=(int)((long)(2*y+1)*h*128/data.Height),k=(t>>8)*pitch,v=t&255,u=256-v;
                int matteRow=(2*y+1)*side/(2*data.Height)*side;
                int current=shade[k]*u+shade[k+pitch]*v;
                for(int i=0;i<w;i++)
                {
                    k++;
                    int next=shade[k]*u+shade[k+pitch]*v;
                    int l=columns[i],r=columns[i+1];
                    if((current|next)!=0)
                    {
                        // Interpolate at pixel centres so that opposing light
                        // directions mirror even with an odd frame width.
                        int slope=(next-current)*64;
                        int step=slope*w/data.Width;
                        int phase=(2*l+1)*w-2*i*data.Width;
                        int q=((current+32896)<<6)+slope*phase/(2*data.Width);
                        for(int x=l;x<r;x++,q+=step)
                        {
                            byte* p=row+x*4;
                            if(p[3]==0){*(int*)p=0;continue;}
                            // The coarse grid must not light through fine holes
                            // in a high-resolution cutout or alter its background.
                            if(source!=null && source[matteRow+matteX[x]]==0)continue;
                            int offset=(q>>14)<<8;
                            p[0]=blue[offset+p[0]];
                            p[1]=green[offset+p[1]];
                            p[2]=red[offset+p[2]];
                        }
                    }
                    else
                    {
                        for(int x=l;x<r;x++)
                        {
                            byte* p=row+x*4;
                            if(p[3]==0)*(int*)p=0;
                        }
                    }
                    current=next;
                }
            });
        }
        finally {frame.UnlockBits(data);}
    }

    internal void Apply(Bitmap frame,PersonMask mask,RectangleF face,PointF[] landmarks,
                        int x,int y,int z,int power,int warmth,float[] mesh=null)
    {
        if(frame==null)throw new ArgumentNullException("frame");
        if(power<=0)return;
        Prepare(frame.Size);
        x=Limit(x,-100,100);y=Limit(y,-100,100);z=Limit(z,0,100);
        int count=landmarks!=null && landmarks.Length>=5?5:0;
        bool same=cached && mesh==null && previous==mask && previousFace==face &&
            count==lastCount && lightX==x && lightY==y && lightZ==z;
        for(int i=0;same && i<count;i++)same=lastPoints[i]==landmarks[i];
        if(!same)
        {
            cached=false;
            previous=null;
            bool person=Silhouette(mask);
            bool head=Face(face,landmarks,mesh,mask==null);
            if(!person && (!head || mask!=null))return;
            Shade(x,y,z,head);
            previous=mask;previousFace=face;
            lightX=x;lightY=y;lightZ=z;
            lastCount=count;
            if(count>0)Array.Copy(landmarks,lastPoints,count);
            cached=mesh==null;
        }
        Palette(Math.Min(100,power),Limit(warmth,-100,100));
        Composite(frame,mask);
    }

    public void Dispose()
    {
        previous=null;
        previousFace=RectangleF.Empty;
        Array.Clear(lastPoints,0,lastPoints.Length);
        alpha=body=tmp=faceZ=faceWeight=meshZ=meshWeight=null;
        shade=columns=matteX=null;
        red=green=blue=null;
        cached=false;
    }
}
