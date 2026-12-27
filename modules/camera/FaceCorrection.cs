using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading.Tasks;

// A signed, bounded RGB adjustment map. The original sensor pixels stay
// full resolution. In particular we do not paste a generated face or
// interpolate a 256px thumbnail over eyes, eyelashes, eyebrows or lips.
sealed class FaceCorrection
{
    const int N=256,Area=N*N;
    internal readonly FaceRegion Region;
    internal readonly float[] Mesh;
    internal readonly int IrisCount;
    internal readonly PortraitRecipe Recipe;
    readonly float[] luma=new float[Area],red=new float[Area],green=new float[Area],blue=new float[Area];
    static readonly int[][] protect={
        new[]{70,63,105,66,107,55,65,52,53,46},
        new[]{336,296,334,293,300,276,283,282,295,285},
        new[]{61,185,40,39,37,0,267,269,270,409,291,375,321,405,314,17,84,181,91,146}
    };
    static float Unit(float v){return Math.Max(0,Math.Min(1,v));}
    static float Clamp(float v,float bound){return Math.Max(-bound,Math.Min(bound,v));}
    // Rasterise small face contours using winding crossings. Leave 1.5 px
    // of feathering at protected edges in the analysis coordinate system.
    void Exclude(float[] mask,int[] loop,float[] sclera)
    {
        int left=N,right=0,top=N,bottom=0;
        foreach(int pt in loop)
        {
            int x=(int)(Mesh[3*pt]*N),y=(int)(Mesh[3*pt+1]*N);
            left=Math.Min(x-2,left);right=Math.Max(x+3,right);
            top=Math.Min(y-2,top);bottom=Math.Max(y+3,bottom);
        }
        for(int y=Math.Max(0,top);y<Math.Min(N,bottom);y++)
        for(int x=Math.Max(0,left);x<Math.Min(N,right);x++)
        {
            bool inside=false;
            float best=16;
            int last=3*loop[loop.Length-1];
            foreach(int pt in loop)
            {
                int i=3*pt;
                float px=Mesh[last]*N-x-.5f,py=Mesh[last+1]*N-y-.5f;
                float dx=Mesh[i]*N-x-.5f-px,dy=Mesh[i+1]*N-y-.5f-py;
                if((py>0)!=(py+dy>0) && px>py*dx/dy)inside=!inside;
                float t=Unit(-(px*dx+py*dy)/(dx*dx+dy*dy+.0001f));
                best=Math.Min(best,(px+t*dx)*(px+t*dx)+(py+t*dy)*(py+t*dy));
                last=i;
            }
            int j=y*N+x;
            if(inside && sclera!=null)sclera[j]=Unit(best*1.6f);
            mask[j]*=inside?0:Unit((best-1f)/3);
        }
    }
    static double[] Integral(float[] channel,float[] weight)
    {
        double[] sum=new double[(N+1)*(N+1)];
        for(int y=0;y<N;y++)
        {
            double row=0;
            for(int x=0;x<N;x++)
            {
                int i=y*N+x,k=y*(N+1)+x+1;
                row+=weight[i]*(channel==null?1:channel[i]);
                sum[k+N+1]=sum[k]+row;
            }
        }
        return sum;
    }
    static float Block(double[] s,int x,int y,int r)
    {
        int x0=Math.Max(0,x-r),x1=Math.Min(N,x+r+1);
        int y0=Math.Max(0,y-r)*(N+1),y1=Math.Min(N,y+r+1)*(N+1);
        return (float)(s[y1+x1]-s[y1+x0]-s[y0+x1]+s[y0+x0]);
    }
    static float Curve(float[] field,int k,float value)
    {
        // Neutral blend at .5. Bound highlights and shadows by the
        // available headroom in that channel.
        return 2*(field[k]-.5f)*value*(1-value/255f);
    }
    internal FaceCorrection(FaceRegion region,float[] vertices,FaceAnalysis.Pupil[] pupils,
        float[] pixels,float[] classes,float[] field,PortraitRecipe recipe)
    {
        Region=region;Mesh=vertices;Recipe=recipe;
        var values=recipe.Values;
        float[] alpha=new float[Area],cr=new float[Area],cb=new float[Area];
        var lids=new[]{new float[Area],new float[Area]};
        for(int i=0;i<Area;i++)
        {
            float r=pixels[i]*255,g=pixels[i+Area]*255,b=pixels[i+2*Area]*255;
            luma[i]=r*.2126f+g*.7152f+b*.0722f;
            cr[i]=r-luma[i];cb[i]=b-luma[i];
            int p=i*6;
            float other=classes[p];
            for(int t=1;t<6;t++)if(t!=3)other=Math.Max(other,classes[p+t]);
            alpha[i]=Unit((classes[p+3]-other-.02f)*.65f);
        }
        for(int j=0;j<2;j++)
        {
            Exclude(alpha,FaceAnalysis.Eyes[j],lids[j]);
            if(pupils[j].R>0)IrisCount++;
        }
        foreach(var loop in protect)Exclude(alpha,loop,null);
        var coverage=Integral(null,alpha);
        var light=Integral(luma,alpha);
        var redTint=Integral(cr,alpha);
        var blueTint=Integral(cb,alpha);
        float meanR=(float)(redTint[redTint.Length-1]/Math.Max(1,coverage[coverage.Length-1]));
        float meanB=(float)(blueTint[blueTint.Length-1]/Math.Max(1,coverage[coverage.Length-1]));
        int n=recipe.Side;
        int colorRadius=Math.Max(2,values[12]*13/100);
        int[] radii={1,Math.Max(2,values[10]*3/100),Math.Max(3,values[10]*6/100),Math.Max(5,values[10]*12/100)};
        for(int y=0;y<N;y++)
        for(int x=0;x<N;x++)
        {
            int i=y*N+x;
            float v=luma[i];
            if(alpha[i]>.01f)
            {
                // Weighted local colour from the same person's skin only.
                // Global tone is chroma, not an absolute target complexion.
                float count=Math.Max(.01f,Block(coverage,x,y,colorRadius));
                float areaY=Block(light,x,y,colorRadius)/count;
                float hueLimit=Unit(1.25f-Math.Abs(v-areaY)*values[13]/4300f);
                float hue=values[1]*.0055f,local=values[2]*.008f;
                float dr=hueLimit*((meanR-cr[i])*hue+(Block(redTint,x,y,colorRadius)/count-cr[i])*local);
                float db=hueLimit*((meanB-cb[i])*hue+(Block(blueTint,x,y,colorRadius)/count-cb[i])*local);
                float dg=-(dr*.2126f+db*.0722f)/.7152f;
                float previous=v,soften=0,small=0;
                for(int j=0;j<4;j++)
                {
                    float next=Block(light,x,y,radii[j])/Math.Max(.01f,Block(coverage,x,y,radii[j]));
                    if(j==1)small=next;
                    soften+=(next-previous)*(values[6+j]*.01f);
                    previous=next;
                }
                float edges=Unit(1.35f-Math.Abs(previous-v)*values[11]/3800);
                float smooth=soften*values[4]*.01f;
                float dodge=Clamp(areaY-small,14)*values[3]*.0085f;
                float dy=(smooth+dodge)*edges;
                if(field!=null)
                {
                    int j=((2*y+1)*n/(2*N))*n+(2*x+1)*n/(2*N);
                    float k=values[0]*.013f;
                    dr+=k*Curve(field,j,pixels[i]*255);
                    dg+=k*Curve(field,j+n*n,pixels[i+Area]*255);
                    db+=k*Curve(field,j+2*n*n,pixels[i+2*Area]*255);
                }
                float weight=alpha[i]*Unit(Block(coverage,x,y,1)/7);
                red[i]=Clamp(dy+dr,32)*weight;
                green[i]=Clamp(dy+dg,32)*weight;
                blue[i]=Clamp(dy+db,32)*weight;
            }
            for(int j=0;j<2;j++)
            {
                if(lids[j][i]==0 || pupils[j].R<=0)continue;
                float u=((x+.5f)/N-pupils[j].X)/pupils[j].R;
                float w=((y+.5f)/N-pupils[j].Y)/pupils[j].R;
                float f=Unit((u*u+w*w-.78f)*1.95f);
                float amount=lids[j][i]*values[5]*.01f;
                float whites=f*Unit((v-52)/75f)*Unit((250-v)/74f);
                float rim=(1-f)*Unit((u*u+w*w-.14f)*3.2f);
                float delta=(whites*24+rim*Unit(v/60)*14)*amount;
                red[i]=delta-.32f*whites*cr[i]*amount;
                green[i]=delta;
                blue[i]=delta-.40f*whites*cb[i]*amount;
            }
        }
    }
    static float At(float[] a,int i,float x,float y)
    {
        float top=a[i]+x*(a[i+1]-a[i]);
        float bottom=a[i+N]+x*(a[i+N+1]-a[i+N]);
        return top+y*(bottom-top);
    }
    static byte Byte(float value){return (byte)Math.Max(0,Math.Min(255,(int)(value+.5f)));}
    internal unsafe void Render(Bitmap frame,FaceRegion target,float strength)
    {
        if(strength<=0 || !Region.Fits(target))return;
        int left=Math.Max(0,(int)(target.X-.7f*target.Side));
        int right=Math.Min(frame.Width,(int)(target.X+.7f*target.Side)+1);
        int top=Math.Max(0,(int)(target.Y-.7f*target.Side));
        int bottom=Math.Min(frame.Height,(int)(target.Y+.7f*target.Side)+1);
        float du=N*target.Cos/target.Side,dv=N*target.Sin/target.Side;
        var data=Pixels.Lock(frame,ImageLockMode.ReadWrite);
        try
        {
            Parallel.For(top,bottom,Pixels.Options,y=>{
                byte* dest=(byte*)data.Scan0+data.Stride*y+4*left;
                float u=N*.5f-.5f+(left+.5f-target.X)*du+(y+.5f-target.Y)*dv;
                float v=N*.5f-.5f+(y+.5f-target.Y)*du-(left+.5f-target.X)*dv;
                for(int x=left;x<right;x++,dest+=4,u+=du,v-=dv)
                {
                    if(u<0 || v<0 || u>=N-1 || v>=N-1 || dest[3]==0)continue;
                    int i=(int)v*N+(int)u;
                    float a=u-(int)u,b=v-(int)v;
                    float d=Math.Abs(At(luma,i,a,b)-(dest[0]*.0722f+dest[1]*.7152f+dest[2]*.2126f));
                    if(d>=48)continue;
                    float k=strength*Unit((48-d)/32);
                    dest[0]=Byte(dest[0]+k*At(blue,i,a,b));
                    dest[1]=Byte(dest[1]+k*At(green,i,a,b));
                    dest[2]=Byte(dest[2]+k*At(red,i,a,b));
                }
            });
        }
        finally{frame.UnlockBits(data);}
    }
}
