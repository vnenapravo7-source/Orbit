using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

// FastDVDnet uses five pictures and a noise map to restore the centre frame.
// Inputs are RGB in [0,1]. Tiles include context beyond their written region.
sealed class TemporalNet : IDisposable
{
    const int count=5,edge=192,pad=24;
    readonly float[] tensor;
    NativeInference model;
    readonly string folder;
    bool useGpu;
    readonly Action<string> note;
    internal bool Gpu { get{return useGpu;} }
    internal TemporalNet(string folder,bool useGpu,Action<string> note)
    {
        this.folder=folder;this.useGpu=useGpu;this.note=note;
        tensor=new float[edge*edge*16];
    }
    static int Coordinate(int value,int length)
    {
        if(value>=0 && value<length)return value;
        if(length==1)return 0;
        int n=(length-1)*2;
        int x=Math.Abs(value)%n;
        return x<length?x:n-x;
    }
    unsafe void Pack(Bitmap frame,int index,int ox,int oy)
    {
        var input=Pixels.Lock(frame,ImageLockMode.ReadOnly);
        try
        {
            int pixels=edge*edge;
            Parallel.For(0,edge,Pixels.Options,y=>{
                byte* line=(byte*)input.Scan0+Coordinate(oy+y,input.Height)*input.Stride;
                for(int x=0,j=3*index*pixels+y*edge;x<edge;x++,j++)
                {
                    byte* p=line+4*Coordinate(ox+x,input.Width);
                    float f=p[3]>0?1f/255f:0;
                    tensor[j]=p[2]*f;tensor[j+pixels]=p[1]*f;tensor[j+pixels*2]=p[0]*f;
                }
            });
        }
        finally{frame.UnlockBits(input);}
    }
    float[] Evaluate()
    {
        var spec=ProModels.Dvd;
        try
        {
            if(model==null)model=new NativeInference(folder,spec,useGpu);
            return model.Evaluate(tensor)[0];
        }
        catch(Exception ex)
        {
            if(!useGpu)throw;
            if(model!=null)model.Dispose();
            useGpu=false;
            if(note!=null)note("FastDVDnet"+" · CPU. "+ex.GetBaseException().Message);
            model=new NativeInference(folder,spec,false);
            return model.Evaluate(tensor)[0];
        }
    }
    internal unsafe Bitmap Apply(Bitmap[] frames,int strength,int sigma,Func<bool> cancel)
    {
        if(frames==null || frames.Length!=count)throw new ArgumentException("Неверная длина серии.");
        var main=frames[count/2];
        var size=main.Size;
        foreach(var f in frames)if(f.Size!=size)throw new InvalidDataException("Изменилось разрешение внутри серии.");
        var result=(Bitmap)main.Clone();
        if(strength<=0)return result;
        try
        {
            float noise=Math.Max(1,Math.Min(55,sigma))/255f;
            for(int i=15*edge*edge;i<tensor.Length;i++)tensor[i]=noise;
            int core=edge-2*pad,plane=edge*edge;
            float mix=Math.Min(100,strength)*.01f;
            var dst=Pixels.Lock(result,ImageLockMode.ReadWrite);
            try
            {
                for(int y=0;y<size.Height;y+=core)
                for(int x=0;x<size.Width;x+=core)
                {
                    if(cancel())throw new OperationCanceledException();
                    for(int i=0;i<frames.Length;i++)Pack(frames[i],i,x-pad,y-pad);
                    var rgb=Evaluate();
                    if(cancel())throw new OperationCanceledException();
                    int right=Math.Min(size.Width,x+core);
                    int bottom=Math.Min(size.Height,y+core);
                    Parallel.For(y,bottom,Pixels.Options,j=>{
                        byte* p=(byte*)dst.Scan0+dst.Stride*j+x*4;
                        int index=(j-y+pad)*edge+pad;
                        for(int i=x;i<right;i++,p+=4,index++)
                        {
                            if(p[3]==0){*(int*)p=0;continue;}
                            for(int c=0;c<3;c++)
                            {
                                float value=rgb[index+(2-c)*plane];
                                if(value>=-2 && value<=3)
                                    p[c]=FrameOps.Saturate((int)(.5f+p[c]+mix*(255*value-p[c])));
                            }
                        }
                    });
                }
            }
            finally{result.UnlockBits(dst);}
            return result;
        }
        catch{result.Dispose();throw;}
    }
    public void Dispose(){if(model!=null){model.Dispose();model=null;}}
}
