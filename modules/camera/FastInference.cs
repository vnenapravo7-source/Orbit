using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading.Tasks;

// In frame-rate mode use the current frame at all times. Expensive networks
// can work on a smaller input; no stale pixels are ever copied across frames.
sealed partial class SuperResolution
{
    const Effect AdaptiveModels=CameraAssets.Compact;
    Effect constrained;
    bool limited;
    static int CountFlags(Effect flags)
    {
        long bits=(long)flags;
        int n=0;
        while(bits!=0){bits&=bits-1;n++;}
        return n;
    }
    bool UseSmallerInput(Effect id)
    {
        if(current.PrioritizeQuality || !Has(id,AdaptiveModels))return false;
        if(!current.Hardware || cpuFallback.Contains(id) ||
            current.QualityTier>0 || current.FrameBudgetMs-stopwatch.Elapsed.TotalMilliseconds<2)
            constrained|=id;
        return Has(constrained,id);
    }
    Size WorkingSize(Effect id,Size original)
    {
        if(!limited)return original;
        int n=CountFlags(current.Features&AdaptiveModels);
        int edge=n>=2?352:480;
        int longest=Math.Max(original.Width,original.Height);
        if(longest<=edge)return original;
        return new Size(Math.Max(2,original.Width*edge/longest/2*2),
                        Math.Max(2,original.Height*edge/longest/2*2));
    }
    // Predict the correction on a small copy. Lift the *difference*, never
    // the reduced picture, onto the original sensor pixels. Preserve alpha.
    static unsafe Bitmap RestoreDetail(Bitmap original,Bitmap low,Bitmap result)
    {
        var small=Pixels.Lock(low,ImageLockMode.ReadOnly);
        try
        {
            var output=Pixels.Lock(result,ImageLockMode.ReadWrite);
            try
            {
                Parallel.For(0,small.Height,Pixels.Options,y=>{
                    byte* p=(byte*)small.Scan0+y*small.Stride;
                    byte* q=(byte*)output.Scan0+y*output.Stride;
                    for(int x=0;x<small.Width;x++,p+=4,q+=4)
                    {
                        int diff=p[3]>0?FrameOps.Y(q)-FrameOps.Y(p):0;
                        uint grey=FrameOps.Saturate(diff+128);
                        *(uint*)q=0xff000000u|grey*0x010101u;
                    }
                });
            }
            finally{result.UnlockBits(output);}
        }
        finally{low.UnlockBits(small);}
        using(var detail=FrameOps.Scale(result,original.Size,false))
        {
            var data=Pixels.Lock(detail,ImageLockMode.ReadOnly);
            try
            {
                var outData=Pixels.Lock(original,ImageLockMode.ReadWrite);
                try
                {
                    Parallel.For(0,data.Height,Pixels.Options,y=>{
                        byte* p=(byte*)data.Scan0+y*data.Stride;
                        byte* q=(byte*)outData.Scan0+y*outData.Stride;
                        for(int x=0;x<data.Width;x++,p+=4,q+=4)
                            FrameOps.Add(q,(p[0]-128)*q[3]/255);
                    });
                }
                finally{original.UnlockBits(outData);}
            }
            finally{detail.UnlockBits(data);}
        }
        return original;
    }
    Bitmap RenderModel(Bitmap source,Effect effect,int factor,Func<Bitmap,Bitmap> render)
    {
        var size=WorkingSize(effect,source.Size);
        if(factor!=2)throw new ArgumentOutOfRangeException("factor");
        if(size==source.Size)return render(source);
        using(var low=FrameOps.Scale(source,size,false))
        using(var result=render(low))
        {
            if(result.Size!=low.Size)throw new InvalidOperationException("Изменился размер кадра модели.");
            if(Abort())throw new OperationCanceledException();
            sample.Reduced|=effect;
            return RestoreDetail(source,low,result);
        }
    }
}
