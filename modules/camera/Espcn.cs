using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading.Tasks;

// Two RGB ESPCN networks. Split only large frames and discard a halo wider
// than the network's receptive field. Work buffers live for a camera session.
sealed class Espcn : IDisposable
{
    internal readonly Effect Model;
    internal readonly bool Gpu;
    internal readonly int Width,Height;
    readonly int w,h,n;
    const int Border=8;
    readonly NativeInference graph;
    readonly float[] tensor;
    internal Espcn(string dir,Effect mode,bool useGpu,Size source)
    {
        if(mode!=Effect.EspcnFast && mode!=Effect.EspcnFine)throw new ArgumentException("ESPCN");
        Width=source.Width;Height=source.Height;Model=mode;Gpu=useGpu;
        if(Width<1 || Height<1 || (long)Width*Height>9000000)throw new ArgumentOutOfRangeException();
        w=Tile(Width,useGpu?640:384);h=Tile(Height,useGpu?384:224);n=w*h;
        tensor=new float[n*3];
        var spec=(mode==Effect.EspcnFast?ProModels.Fast:ProModels.Quality).ForFrame(new long[]{1,3,h,w},n*12);
        graph=new NativeInference(dir,spec,useGpu);
    }
    static int Tile(int edge,int cap)
    {
        int count=(edge+cap-1)/cap;
        return (edge+count-1)/count+2*Border;
    }
    internal unsafe Bitmap Scale(Bitmap source,int strength,Func<bool> cancel)
    {
        if(source.Width!=Width || source.Height!=Height)throw new ArgumentException("Изменился размер кадра");
        Bitmap result=FrameOps.Scale(source,new Size(2*Width,2*Height),false);
        if(strength<=0)return result;
        BitmapData src=null,dst=null;
        try
        {
            try
            {
                src=Pixels.Lock(source,ImageLockMode.ReadOnly);dst=Pixels.Lock(result,ImageLockMode.ReadWrite);
                int innerW=w-2*Border,innerH=h-2*Border;
                float mix=FrameOps.Clamp(strength,100)*.01f;
                for(int top=0;top<Height;top+=innerH)
                for(int left=0;left<Width;left+=innerW)
                {
                    if(cancel())throw new OperationCanceledException();
                    Parallel.For(0,h,Pixels.Options,y=>{
                        byte* line=(byte*)src.Scan0+FrameOps.Clamp(top+y-Border,Height-1)*src.Stride;
                        for(int x=0,j=y*w;x<w;x++,j++)
                        {
                            byte* p=line+4*FrameOps.Clamp(left+x-Border,Width-1);
                            float f=p[3]==0 ? 0f:1f/255f;
                            tensor[j]=p[2]*f;tensor[j+n]=p[1]*f;tensor[j+2*n]=p[0]*f;
                        }
                    });
                    var rgb=graph.Evaluate(tensor)[0];
                    int right=2*Math.Min(Width,left+innerW),end=2*Math.Min(Height,top+innerH);
                    Parallel.For(top*2,end,Pixels.Options,y=>{
                        byte* p=(byte*)dst.Scan0+y*dst.Stride+8*left;
                        int k=((y-2*top+2*Border)*w+Border)*2;
                        for(int x=2*left;x<right;x++,k++,p+=4)
                        {
                            if(p[3]==0){*(int*)p=0;continue;}
                            for(int c=0;c<3;c++)
                            {
                                float est=rgb[k+(2-c)*4*n];
                                if(est>=-2 && est<=3)p[c]=FrameOps.Saturate((int)(.5f+p[c]+mix*(255*est-p[c])));
                            }
                        }
                    });
                }
            }
            finally
            {
                if(src!=null)source.UnlockBits(src);
                if(dst!=null)result.UnlockBits(dst);
            }
            return result;
        }
        catch{result.Dispose();throw;}
    }
    public void Dispose(){graph.Dispose();}
}
