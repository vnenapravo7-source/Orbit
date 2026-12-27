using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading.Tasks;

// In frame-rate mode use the current frame at all times. Expensive networks
// can work on a smaller input; no stale pixels are ever copied across frames.
sealed partial class SuperResolution
{
    const Effect AdaptiveModels=CameraAssets.Compact|CameraAssets.Espcn|Effect.Raisr|Effect.Dvd;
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
        if(!current.Hardware || cpuFallback.Contains(id) || id==Effect.Raisr ||
            current.QualityTier>0 || current.FrameBudgetMs-stopwatch.Elapsed.TotalMilliseconds<2)
            constrained|=id;
        return Has(constrained,id);
    }
    Size WorkingSize(Effect id,Size original)
    {
        if(!limited)return original;
        int n=CountFlags(current.Features&AdaptiveModels);
        int edge=id==Effect.Dvd?144:id==Effect.EspcnFine?128:id==Effect.EspcnFast?256:id==Effect.Raisr?512:
            n>=4?256:n>=2?352:480;
        int longest=Math.Max(original.Width,original.Height);
        if(longest<=edge)return original;
        return new Size(Math.Max(2,original.Width*edge/longest/2*2),
                        Math.Max(2,original.Height*edge/longest/2*2));
    }
    // Predict the correction on a small copy. Lift the *difference*, never
    // the reduced picture, onto the original sensor pixels. Preserve alpha.
    static unsafe Bitmap RestoreDetail(Bitmap original,Bitmap low,Bitmap result,Bitmap latest=null)
    {
        var small=Pixels.Lock(low,ImageLockMode.ReadOnly);
        BitmapData guide=null;
        try
        {
            if(latest!=null)guide=Pixels.Lock(latest,ImageLockMode.ReadOnly);
            var output=Pixels.Lock(result,ImageLockMode.ReadWrite);
            try
            {
                Parallel.For(0,small.Height,Pixels.Options,y=>{
                    byte* p=(byte*)small.Scan0+y*small.Stride;
                    byte* q=(byte*)output.Scan0+y*output.Stride;
                    for(int x=0;x<small.Width;x++,p+=4,q+=4)
                    {
                        int diff=p[3]>0?FrameOps.Y(q)-FrameOps.Y(p):0;
                        if(guide!=null)
                        {
                            // FastDVDnet predicts the centre of five frames.
                            // Transfer corrections only where the new scene
                            // still agrees. Never transfer opacity or motion.
                            byte* now=(byte*)guide.Scan0+y*guide.Stride+4*x;
                            int motion=Math.Max(Math.Abs(now[3]-p[3]),Math.Abs(FrameOps.Y(now)-FrameOps.Y(p)));
                            diff=diff*Math.Max(0,32-motion)/32;
                        }
                        uint grey=FrameOps.Saturate(diff+128);
                        *(uint*)q=0xff000000u|grey*0x010101u;
                    }
                });
            }
            finally{result.UnlockBits(output);}
        }
        finally{low.UnlockBits(small);if(guide!=null)latest.UnlockBits(guide);}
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
    // Scaling a thumbnail and stretching it would destroy the details the
    // model is meant to recover. Give the network actual sensor pixels in a
    // face-centred crop; scale the rest normally with a soft transition.
    static int Origin(int start,int length,int extent)
    {
        return Math.Max(0,Math.Min(extent-length,start-length/2))&~1;
    }
    Bitmap RenderModel(Bitmap source,Effect effect,int factor,Func<Bitmap,Bitmap> render)
    {
        var size=WorkingSize(effect,source.Size);
        if(size==source.Size)return render(source);
        if(factor==2)
        {
            using(var low=FrameOps.Scale(source,size,false))
            using(var result=render(low))
            {
                if(result.Size!=low.Size)throw new InvalidOperationException("Изменился размер кадра модели.");
                if(Abort())throw new OperationCanceledException();
                sample.Reduced|=effect;
                return RestoreDetail(source,low,result);
            }
        }
        var focus=sample.Face;
        float cx=focus.IsEmpty?.5f:focus.Left+.5f*focus.Width;
        float cy=focus.IsEmpty?.45f:focus.Top+.5f*focus.Height;
        var crop=new Rectangle(Origin((int)(source.Width*cx),size.Width,source.Width),
                               Origin((int)(source.Height*cy),size.Height,source.Height),size.Width,size.Height);
        using(var input=source.Clone(crop,PixelFormat.Format32bppArgb))
        using(var patch=render(input))
        {
            if(Abort())throw new OperationCanceledException();
            var dimensions=new Size((source.Width*factor+1)/2,(source.Height*factor+1)/2);
            Bitmap output=FrameOps.Scale(source,dimensions,false);
            try
            {
                Feather(output,patch,crop.X*factor/2,crop.Y*factor/2);
                sample.Region|=effect;
                return output;
            }
            catch{output.Dispose();throw;}
        }
    }
    internal static unsafe void Feather(Bitmap output,Bitmap patch,int left,int top)
    {
        if(left<0 || top<0 || left>output.Width-patch.Width || top>output.Height-patch.Height)
            throw new ArgumentOutOfRangeException("patch");
        var data=Pixels.Lock(patch,ImageLockMode.ReadOnly);
        try
        {
            var target=Pixels.Lock(output,ImageLockMode.ReadWrite);
            try
            {
                int feather=Math.Max(1,Math.Min(28,Math.Min(data.Width,data.Height)/4));
                Parallel.For(0,data.Height,Pixels.Options,y=>{
                    byte* p=(byte*)data.Scan0+y*data.Stride;
                    byte* q=(byte*)target.Scan0+(y+top)*target.Stride+left*4;
                    int vertical=Math.Min(feather,Math.Min(y,data.Height-1-y));
                    for(int x=0;x<data.Width;x++,p+=4,q+=4)
                    {
                        if(q[3]==0){*(int*)q=0;continue;}
                        if(p[3]==0)continue;
                        int w=Math.Min(vertical,Math.Min(x,data.Width-1-x));
                        if(w==feather && p[3]==q[3])*(int*)q=*(int*)p;
                        else for(int i=0;i<3;i++)q[i]=(byte)(q[i]+(p[i]-q[i])*w/feather);
                    }
                });
            }
            finally{output.UnlockBits(target);}
        }
        finally{patch.UnlockBits(data);}
    }
}
