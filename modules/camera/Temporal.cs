using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;

// FastDVDnet uses five pictures and a noise map. RealBasicVSR aligns its
// immediate neighbors with SPyNet and reconstructs just the center picture.
// Inputs are RGB in [0,1]. Tiles include context beyond their written region.
sealed class TemporalNet : IDisposable
{
    readonly int count,edge,pad,factor;
    readonly float[] tensor;
    readonly bool super;
    NativeInference model;
    readonly string folder;
    bool useGpu;
    readonly Action<string> note;
    internal bool Gpu { get{return useGpu;} }
    internal TemporalNet(string folder,bool useGpu,bool upscale,Action<string> note)
    {
        this.folder=folder;this.useGpu=useGpu;this.note=note;super=upscale;
        count=upscale?3:5;edge=upscale?128:192;pad=upscale?20:24;factor=upscale?4:1;
        tensor=new float[edge*edge*(upscale?9:16)];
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
        var spec=super?ProModels.RealVideo:ProModels.Dvd;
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
            if(note!=null)note((super?"RealBasicVSR":"FastDVDnet")+" · CPU. "+ex.GetBaseException().Message);
            model=new NativeInference(folder,spec,false);
            return model.Evaluate(tensor)[0];
        }
    }
    internal static Size VideoTarget(Size size,int target)
    {
        if(target!=0)return FrameOps.Fit(size,target);
        int w=size.Width*4,h=size.Height*4;
        return Math.Max(w,h)>3840 || Math.Min(w,h)>2160 ? FrameOps.Fit(size,2160):new Size(w,h);
    }
    internal unsafe Bitmap Apply(Bitmap[] frames,int strength,int sigma,int height,Func<bool> cancel)
    {
        if(frames==null || frames.Length!=count)throw new ArgumentException("Неверная длина серии.");
        var main=frames[count/2];
        var size=main.Size;
        foreach(var f in frames)if(f.Size!=size)throw new InvalidDataException("Изменилось разрешение внутри серии.");
        var scaled=super?VideoTarget(size,height):size;
        var result=FrameOps.Scale(main,scaled,super);
        if(strength<=0)return result;
        try
        {
            if(!super)
            {
                float noise=Math.Max(1,Math.Min(55,sigma))/255f;
                for(int i=15*edge*edge;i<tensor.Length;i++)tensor[i]=noise;
            }
            int core=edge-2*pad,outside=edge*factor,plane=outside*outside;
            float mix=Math.Min(100,strength)*.01f;
            float sx=factor*size.Width/(float)scaled.Width,sy=factor*size.Height/(float)scaled.Height;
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
                    int left=x*scaled.Width/size.Width,top=y*scaled.Height/size.Height;
                    int right=Math.Min(scaled.Width,(x+core)*scaled.Width/size.Width);
                    int bottom=Math.Min(scaled.Height,(y+core)*scaled.Height/size.Height);
                    Parallel.For(top,bottom,Pixels.Options,j=>{
                        byte* p=(byte*)dst.Scan0+dst.Stride*j+left*4;
                        float fy=(j+.5f)*sy-.5f+(pad-y)*factor;
                        int yy=FrameOps.Clamp((int)fy,outside-2);float dy=fy-yy;
                        for(int i=left;i<right;i++,p+=4)
                        {
                            if(p[3]==0){*(int*)p=0;continue;}
                            float fx=(i+.5f)*sx-.5f+(pad-x)*factor;
                            int xx=FrameOps.Clamp((int)fx,outside-2);float dx=fx-xx;
                            for(int c=0;c<3;c++)
                            {
                                int k=(2-c)*plane+yy*outside+xx;
                                float a=rgb[k]+dx*(rgb[k+1]-rgb[k]);
                                float b=rgb[k+outside]+dx*(rgb[k+outside+1]-rgb[k+outside]);
                                float value=a+dy*(b-a);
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

// A decoder can reuse its output buffer. Retain at most one fixed-radius
// window of independent copies. Replication only at the two clip boundaries
// preserves the frame count and audio sync, including one-frame clips.
static class TemporalSequence
{
    internal static IEnumerable<Bitmap> Window(IEnumerable<Bitmap> source,int radius,Func<Bitmap[],Bitmap> render)
    {
        if(radius!=1 && radius!=2)throw new ArgumentOutOfRangeException();
        var queue=new List<Bitmap>(radius*2+1);
        using(var input=source.GetEnumerator())
        try
        {
            int middle=0;
            bool end=false;
            while(true)
            {
                while(!end && queue.Count<middle+radius+1)
                {
                    if(!input.MoveNext()){end=true;break;}
                    queue.Add((Bitmap)input.Current.Clone());
                }
                if(middle>=queue.Count)yield break;
                var frames=new Bitmap[2*radius+1];
                for(int i=0;i<frames.Length;i++)frames[i]=queue[FrameOps.Clamp(middle+i-radius,queue.Count-1)];
                using(var output=render(frames))yield return output;
                if(++middle>radius){queue[0].Dispose();queue.RemoveAt(0);middle--;}
            }
        }
        finally{foreach(var frame in queue)frame.Dispose();}
    }
    internal static IEnumerable<Bitmap> Process(IEnumerable<Bitmap> source,CameraOptions options,Action<string> message,CancellationToken cancel)
    {
        bool noise=CameraAssets.Has(options.Features,Effect.Dvd);
        bool restoration=CameraAssets.Has(options.Features,Effect.RealVideo);
        using(var clean=noise?new TemporalNet(options.ModelFolder,options.Hardware,false,message):null)
        using(var upscale=restoration?new TemporalNet(options.ModelFolder,options.Hardware,true,message):null)
        {
            Func<bool> abort=()=>cancel.IsCancellationRequested;
            if(noise)source=Window(source,2,a=>clean.Apply(a,options.Strength,options.DvdNoise,0,abort));
            if(restoration)source=Window(source,1,a=>upscale.Apply(a,options.Strength,0,options.TargetHeight,abort));
            foreach(var frame in source)yield return frame;
        }
    }
}
