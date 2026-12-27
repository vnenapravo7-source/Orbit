using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

// Coordinates of an upright square in the original frame. When the person
// moves between analyses, re-project the correction, never a texture of the
// person's old face. A crop only exists in process memory until inference.
struct FaceRegion
{
    internal float X,Y,Side,Cos,Sin;
    internal FaceRegion(Size image,RectangleF face,PointF[] points)
    {
        X=(face.X+face.Width*.5f)*image.Width;
        Y=(face.Y+face.Height*.48f)*image.Height;
        Side=1.65f*Math.Max(face.Width*image.Width,face.Height*image.Height);
        Cos=1;Sin=0;
        if(points==null || points.Length<2)return;
        float dx=(points[1].X-points[0].X)*image.Width,dy=(points[1].Y-points[0].Y)*image.Height;
        if(dx<0){dx=-dx;dy=-dy;}
        float d=(float)Math.Sqrt(dx*dx+dy*dy);
        if(d>Side*.07f){Cos=dx/d;Sin=dy/d;}
    }
    internal bool Fits(FaceRegion next)
    {
        float dx=X-next.X,dy=Y-next.Y;
        return Side>0 && next.Side>Side*.62f && next.Side<Side*1.52f &&
            dx*dx+dy*dy<.20f*Side*Side && Cos*next.Cos+Sin*next.Sin>.80f;
    }
    internal float[] Project(float[] mesh,Size size)
    {
        var world=new float[mesh.Length];
        for(int p=0;p<mesh.Length;p+=3)
        {
            float u=(mesh[p]-.5f)*Side,v=(mesh[p+1]-.5f)*Side;
            world[p]=(X+u*Cos-v*Sin)/size.Width;
            world[p+1]=(Y+u*Sin+v*Cos)/size.Height;
            world[p+2]=mesh[p+2]*Side/size.Width;
        }
        return world;
    }
    internal unsafe byte[] Read(Bitmap frame,int n)
    {
        if(!(Side>0 && Side<=15000))throw new ArgumentException("Нет области лица.");
        var result=new byte[3*n*n];
        var data=Pixels.Lock(frame,ImageLockMode.ReadOnly);
        try
        {
            float du=Cos*Side/n,dv=Sin*Side/n;
            for(int y=0;y<n;y++)
            {
                float x0=X-.5f+(.5f-.5f*n)*du-(y+.5f-.5f*n)*dv;
                float y0=Y-.5f+(.5f-.5f*n)*dv+(y+.5f-.5f*n)*du;
                for(int x=0,j=y*n*3;x<n;x++,j+=3)
                {
                    float sx=Math.Max(0,Math.Min(data.Width-1,x0+x*du));
                    float sy=Math.Max(0,Math.Min(data.Height-1,y0+x*dv));
                    int ix=(int)sx,iy=(int)sy;
                    float a=sx-ix,b=sy-iy;
                    byte* p=(byte*)data.Scan0+iy*data.Stride+ix*4;
                    int right=ix+1<data.Width?4:0,below=iy+1<data.Height?data.Stride:0;
                    uint pixel=PortraitEffects.Sample(*(uint*)p,*(uint*)(p+right),*(uint*)(p+below),
                        *(uint*)(p+below+right),(uint)(a*256),(uint)(b*256));
                    result[j]=(byte)(pixel>>16);result[j+1]=(byte)(pixel>>8);result[j+2]=(byte)pixel;
                }
            }
        }
        finally{frame.UnlockBits(data);}
        return result;
    }
}

// Immutable per-frame controls. The 14 values cover retouch, skin tone,
// local colour, dodge & burn, softness, eyes, four detail scales,
// structure size, structure protection, colour radius and colour protection.
sealed class PortraitRecipe
{
    internal static readonly int[][] Presets={
        new[]{40,40,0,30,20,25,45,85,70,20,100,100,100,100},
        new[]{70,70,30,55,40,50,35,90,80,25,115,110,110,100},
        new[]{100,100,60,80,60,80,25,95,90,35,130,115,120,100},
        new[]{100,100,90,100,100,80,100,100,100,70,130,100,160,100}
    };
    internal readonly int[] Values;
    internal readonly bool Fine;
    internal PortraitRecipe(int[] values,bool fine)
    {
        Values=new int[14];
        for(int i=0;i<Values.Length;i++)
            Values[i]=values==null || values.Length<=i?Presets[1][i]:
                Math.Max(i<10?0:25,Math.Min(i<10?100:200,values[i]));
        Fine=fine;
    }
    internal bool Enabled
    {
        get{for(int i=0;i<6;i++)if(Values[i]!=0)return true;return false;}
    }
    internal int Side{get{return Fine?512:384;}}
}

// FaceMesh and Iris use RGB [0,1]. Segmenter and luminance blend use [-1,1].
// The iris model only runs for open eyes when the eye controls are active.
sealed class FaceAnalysis:IDisposable
{
    readonly string folder;
    readonly bool fine;
    internal bool OnGpu{get;private set;}
    NativeInference mesh,iris,skin,blend;
    internal FaceAnalysis(string folder,bool gpu,bool fine)
    {
        this.folder=folder;OnGpu=gpu;this.fine=fine;
    }
    internal static float[] Tensor(byte[] rgb,int n,int target,bool signed)
    {
        var result=new float[target*target*3];
        for(int y=0;y<target;y++)
        {
            float fy=Math.Max(0,(y+.5f)*n/target-.5f);
            int iy=(int)fy,iy1=Math.Min(n-1,iy+1);
            fy-=iy;
            for(int x=0;x<target;x++)
            {
                float fx=Math.Max(0,(x+.5f)*n/target-.5f);
                int ix=(int)fx,ix1=Math.Min(n-1,ix+1);
                fx-=ix;
                int a=(iy*n+ix)*3,b=(iy*n+ix1)*3,c=(iy1*n+ix)*3,d=(iy1*n+ix1)*3;
                for(int k=0;k<3;k++)
                {
                    float v=(1-fy)*(rgb[a+k]+fx*(rgb[b+k]-rgb[a+k]))+fy*(rgb[c+k]+fx*(rgb[d+k]-rgb[c+k]));
                    result[(k*target+y)*target+x]=signed?v/127.5f-1:v/255;
                }
            }
        }
        return result;
    }
    float[] Vision(ref NativeInference model,VisionModel spec,float[] tensor)
    {
        try
        {
            if(model==null)model=new NativeInference(folder,spec,OnGpu);
            return model.Evaluate(tensor)[0];
        }
        catch(Exception)
        {
            if(model==null?!OnGpu:!model.Gpu)throw;
            OnGpu=false;
            if(model!=null)model.Dispose();
            model=null;
            model=new NativeInference(folder,spec,false);
            return model.Evaluate(tensor)[0];
        }
    }
    // Eye contours are in the upright crop. Mirror the second eye only for
    // the iris inference, then undo the mirror and rotation on the output.
    internal static readonly int[][] Eyes={
        new[]{33,7,163,144,145,153,154,155,133,173,157,158,159,160,161,246},
        new[]{362,382,381,380,374,373,390,249,263,466,388,387,386,385,384,398}
    };
    internal struct Pupil { internal float X,Y,R; }
    Pupil Locate(byte[] image,int side,float[] m,int eye)
    {
        var loop=Eyes[eye];
        int start=loop[0]*3,end=loop[8]*3,upper=loop[12]*3,lower=loop[4]*3;
        float dx=m[end]-m[start],dy=m[end+1]-m[start+1];
        float width=(float)Math.Sqrt(dx*dx+dy*dy);
        if(!(width>.018f && width<.25f) || m[lower+1]-m[upper+1]<width*.115f)return new Pupil();
        float cx=(m[start]+m[end])*.5f,cy=(m[start+1]+m[end+1])*.5f;
        float mirror=eye==0?1:-1;
        float[] input=new float[3*64*64];
        for(int y=0;y<64;y++)
        for(int x=0;x<64;x++)
        {
            float u=(x+.5f-32)*2.3f/64*mirror,v=(y+.5f-32)*2.3f/64;
            int ix=Math.Max(0,Math.Min(side-1,(int)((cx+u*dx-v*dy)*side)));
            int iy=Math.Max(0,Math.Min(side-1,(int)((cy+u*dy+v*dx)*side)));
            for(int c=0;c<3;c++)input[(c*64+y)*64+x]=image[(iy*side+ix)*3+c]/255f;
        }
        if(iris==null)iris=new NativeInference(folder,ProModels.Iris,false);
        var points=iris.Evaluate(input)[1];
        float ax=(points[0]-32)*2.3f/64*mirror,ay=(points[1]-32)*2.3f/64;
        float radius=0;
        for(int j=3;j<15;j+=3)
        {
            float rx=points[j]-points[0],ry=points[j+1]-points[1];
            radius+=(float)Math.Sqrt(rx*rx+ry*ry)*2.3f/256;
        }
        if(!(radius>.10f && radius<.43f && Math.Abs(ax)<.46f && Math.Abs(ay)<.25f))return new Pupil();
        return new Pupil{X=cx+ax*dx-ay*dy,Y=cy+ax*dy+ay*dx,R=radius*width};
    }
    internal FaceCorrection Analyze(FaceRegion region,byte[] image,PortraitRecipe recipe,Func<bool> cancel)
    {
        if(mesh==null)mesh=new NativeInference(folder,ProModels.Mesh,false);
        int n=recipe.Side;
        var pixels=Tensor(image,n,256,false);
        var topology=mesh.Evaluate(pixels);
        if(!(topology[1][0]>1.3863f))return null; // probability > 0.8
        float[] vertices=(float[])topology[0].Clone();
        for(int k=0;k<vertices.Length;k++)
        {
            vertices[k]/=256;
            if(!(vertices[k]>-3 && vertices[k]<3))return null;
        }
        if(cancel())throw new OperationCanceledException();
        var eyes=new Pupil[2];
        if(recipe.Values[5]>0)
            for(int i=0;i<2;i++)eyes[i]=Locate(image,n,vertices,i);
        var mask=Vision(ref skin,ProModels.Skin,Tensor(image,n,256,true));
        if(cancel())throw new OperationCanceledException();
        var field=recipe.Values[0]>0?Vision(ref blend,fine?ProModels.Fine:ProModels.Quick,Tensor(image,n,n,true)):null;
        if(cancel())throw new OperationCanceledException();
        return new FaceCorrection(region,vertices,eyes,pixels,mask,field,recipe);
    }
    public void Dispose()
    {
        if(iris!=null)iris.Dispose();
        if(mesh!=null)mesh.Dispose();
        if(skin!=null)skin.Dispose();
        if(blend!=null)blend.Dispose();
    }
}
