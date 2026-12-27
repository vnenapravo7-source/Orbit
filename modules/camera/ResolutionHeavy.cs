using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Threading;

// Still and user-selected file processing only. Large nets do not contend
// with capture on every frame. All sessions belong to the same MTA worker.
sealed class HighQuality : IDisposable
{
    readonly string folder;
    readonly Action<string> status;
    readonly CancellationToken stop;
    readonly Effect effects;
    readonly int strength,height;
    bool gpu;
    WinModel restore,scale;
    PortraitFileDetector detector;
    internal int Faces;
    internal HighQuality(CameraOptions options,Action<string> progress,CancellationToken cancel)
    {
        folder=options.ModelFolder;effects=options.Features;gpu=options.Hardware;
        strength=FrameOps.Clamp(options.Strength,100);height=options.TargetHeight;
        status=progress;stop=cancel;
    }
    void CloseModels()
    {
        if(scale!=null){scale.Dispose();scale=null;}
        if(restore!=null){restore.Dispose();restore=null;}
        if(detector!=null){detector.Dispose();detector=null;}
    }
    public void Dispose(){CloseModels();}
    internal static Size Output(Size input,int height,Effect flags)
    {
        if(height!=0)return FrameOps.Fit(input,height);
        if(!CameraAssets.Has(flags,CameraAssets.HeavyScale))return input;
        if(Math.Max(input.Width,input.Height)<=1920 && Math.Min(input.Width,input.Height)<=1080)
            return new Size(input.Width*2,input.Height*2);
        return FrameOps.Fit(input,2160);
    }
    internal Bitmap Render(Bitmap input)
    {
        stop.ThrowIfCancellationRequested();
        try{return Pass(input);}
        catch(OperationCanceledException){throw;}
        catch(Exception)
        {
            if(!gpu || (effects&CameraAssets.StillOnly)==0)throw;
            CloseModels();gpu=false;
            status("Повтор на CPU. Не удалось обработать на GPU.");
            return Pass(input);
        }
    }
    Bitmap Pass(Bitmap input)
    {
        var flag=effects&CameraAssets.HeavyScale;
        var target=Output(input.Size,height,effects);
        Bitmap processed=null;
        try
        {
            if(flag!=0 && strength>0)
            {
                var asset=CameraAssets.Model(flag,2);
                if(scale==null)scale=new WinModel(folder,asset,gpu);
                // A preview can already be upscaled. Reconstruct once at
                // the requested output size and preserve its original alpha.
                var size=new Size(Math.Min((target.Width+1)/2,input.Width),Math.Min((target.Height+1)/2,input.Height));
                using(var small=FrameOps.Scale(input,size,true))
                using(var baseImage=FrameOps.Scale(input,new Size(size.Width*2,size.Height*2),true))
                {
                    Reconstruct(small,baseImage,(int)asset.Shape[2],strength,
                        data=>scale.Evaluate(data)[0],(n,total)=>status("Сверхразрешение · "+n+" из "+total),stop);
                    processed=FrameOps.Scale(baseImage,target,true);
                }
            }
            else processed=FrameOps.Scale(input,target,true);
            stop.ThrowIfCancellationRequested();
            if(CameraAssets.Has(effects,Effect.RestoreFace) && strength>0)
            {
                status("Поиск лица");
                if(detector==null)detector=new PortraitFileDetector(folder,gpu);
                var rect=detector.Detect(processed);
                if(!rect.IsEmpty)
                {
                    status("Восстановление лица");
                    if(restore==null)restore=new WinModel(folder,CameraAssets.Face,gpu);
                    Restore(processed,rect,strength,data=>restore.Evaluate(data)[0]);
                    Faces++;
                }
                else status("Лицо не найдено. Этот этап пропущен.");
            }
            stop.ThrowIfCancellationRequested();
            return processed;
        }
        catch{if(processed!=null)processed.Dispose();throw;}
    }
    static int Reflect(int p,int n)
    {
        if(n<2)return 0;
        if(p<0)p=-p;
        if(p<n)return p;
        p%=2*n-2;
        return p<n?p:2*n-2-p;
    }
    static unsafe void Pack(BitmapData src,int x0,int y0,int n,float[] rgb,bool face)
    {
        int pixels=n*n;
        float gain=face?2f/255:1f/255,offset=face?-1:0;
        for(int y=0,i=0;y<n;y++)
        {
            byte* line=(byte*)src.Scan0+src.Stride*Reflect(y+y0,src.Height);
            for(int x=0;x<n;x++,i++)
            {
                byte* p=line+4*Reflect(x+x0,src.Width);
                for(int c=0;c<3;c++)
                    rgb[i+pixels*c]=p[3]==0?offset:gain*p[2-c]+offset;
            }
        }
    }
    static unsafe void Lerp(byte* p,float[] rgb,int i,int plane,float factor,bool face)
    {
        if(p[3]==0){*(int*)p=0;return;}
        for(int c=0;c<3;c++)
        {
            float f=rgb[i+plane*(2-c)];
            if(!(f>-32 && f<32))continue;
            if(face)f=.5f*(f+1);
            p[c]=FrameOps.Saturate((int)(.5+p[c]+factor*(Math.Max(0,Math.Min(1,f))*255-p[c])));
        }
    }
    // Mirror outside the picture. Discard low-context borders, crossfade
    // adjacent tiles over 16 output pixels and blend the result only once.
    internal static unsafe void Reconstruct(Bitmap src,Bitmap dest,int tile,int strength,
        Func<float[],float[]> evaluate,Action<int,int> progress,CancellationToken stop)
    {
        const int border=16,overlap=8;
        int step=tile-2*border-overlap,side=2*tile;
        if(step<overlap || tile>512 || src.Width*2!=dest.Width || src.Height*2!=dest.Height)
            throw new InvalidDataException("Проверьте размер фрагментов модели.");
        int cols=Math.Max(1,(src.Width-overlap+step-1)/step);
        int rows=Math.Max(1,(src.Height-overlap+step-1)/step);
        var rgb=new float[3*tile*tile];
        using(var neural=FrameOps.Scale(dest,dest.Size,false))
        {
            BitmapData source=null,output=null,baseline=null;
            try
            {
                source=Pixels.Lock(src,ImageLockMode.ReadOnly);
                output=Pixels.Lock(neural,ImageLockMode.ReadWrite);
                baseline=Pixels.Lock(dest,ImageLockMode.ReadWrite);
                for(int row=0;row<rows;row++)
                for(int col=0;col<cols;col++)
                {
                    stop.ThrowIfCancellationRequested();
                    int left=col*step,top=row*step;
                    Pack(source,left-border,top-border,tile,rgb,false);
                    var result=evaluate(rgb);
                    if(result==null || result.Length!=side*side*3)
                        throw new InvalidDataException("Неожиданный размер ответа модели.");
                    int right=Math.Min(output.Width,2*(left+step+overlap));
                    int bottom=Math.Min(output.Height,2*(top+step+overlap));
                    for(int y=top*2;y<bottom;y++)
                    {
                        byte* line=(byte*)output.Scan0+y*output.Stride;
                        float fy=row==0?1:Math.Min(1,(y-top*2+1)/(overlap*2f+1));
                        int index=(y-top*2+2*border)*side+2*border;
                        for(int x=left*2;x<right;x++,index++)
                        {
                            float fx=col==0?1:Math.Min(1,(x-left*2+1)/(overlap*2f+1));
                            Lerp(line+x*4,result,index,side*side,fx*fy,false);
                        }
                    }
                    progress(row*cols+col+1,rows*cols);
                }
                int a=FrameOps.Clamp(strength,100);
                for(int y=0;y<baseline.Height;y++)
                {
                    byte* p=(byte*)baseline.Scan0+y*baseline.Stride;
                    byte* q=(byte*)output.Scan0+y*output.Stride;
                    for(int x=0;x<baseline.Width;x++,p+=4,q+=4)
                    {
                        if(p[3]==0){*(int*)p=0;continue;}
                        for(int c=0;c<3;c++)p[c]=(byte)((p[c]*(100-a)+q[c]*a+50)/100);
                    }
                }
            }
            finally
            {
                if(source!=null)src.UnlockBits(source);
                if(output!=null)neural.UnlockBits(output);
                if(baseline!=null)dest.UnlockBits(baseline);
            }
        }
    }
    internal static unsafe void Restore(Bitmap frame,RectangleF face,int strength,Func<float[],float[]> evaluate)
    {
        if(face.Width<=0 || face.Height<=0 || strength==0)return;
        float cx=(face.Left+face.Width/2)*frame.Width,cy=(face.Top+face.Height/2)*frame.Height;
        int side=Math.Max(4,(int)(Math.Max(frame.Width*face.Width,frame.Height*face.Height)*1.62));
        var window=new Rectangle((int)(cx-side*.5f),(int)(cy-side*.49f),side,side);
        using(var patch=new Bitmap(512,512,PixelFormat.Format32bppArgb))
        {
            using(var g=Graphics.FromImage(patch))
            using(var attr=new ImageAttributes())
            {
                attr.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);
                g.InterpolationMode=System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(frame,new Rectangle(0,0,512,512),window.Left,window.Top,side,side,GraphicsUnit.Pixel,attr);
            }
            var input=new float[3*512*512];
            var data=Pixels.Lock(patch,ImageLockMode.ReadWrite);
            try
            {
                Pack(data,0,0,512,input,true);
                var prediction=evaluate(input);
                if(prediction==null || prediction.Length!=input.Length)
                    throw new InvalidDataException("Неожиданный формат модели лица.");
                for(int y=0;y<512;y++)
                {
                    byte* line=(byte*)data.Scan0+y*data.Stride;
                    for(int x=0;x<512;x++)
                        Lerp(line+4*x,prediction,y*512+x,512*512,1,true);
                }
            }
            finally{patch.UnlockBits(data);}
            using(var scaled=FrameOps.Scale(patch,window.Size,true))
            {
                var rect=Rectangle.Intersect(new Rectangle(Point.Empty,frame.Size),window);
                BitmapData dst=null,src=null;
                try
                {
                    dst=Pixels.Lock(frame,ImageLockMode.ReadWrite);
                    src=Pixels.Lock(scaled,ImageLockMode.ReadOnly);
                    double w=Math.Max(1,face.Width*frame.Width*.57),h=Math.Max(1,face.Height*frame.Height*.57);
                    for(int y=rect.Top;y<rect.Bottom;y++)
                    {
                        byte* q=(byte*)src.Scan0+(y-window.Top)*src.Stride;
                        byte* p=(byte*)dst.Scan0+y*dst.Stride;
                        double dy=(y-cy)/h;
                        for(int x=rect.Left;x<rect.Right;x++)
                        {
                            double dx=(x-cx)/w;
                            double f=Math.Min(1,(1-dx*dx-dy*dy)*2.1)*FrameOps.Clamp(strength,100)/100;
                            byte* a=p+x*4;byte* b=q+4*(x-window.Left);
                            if(f<=0 || a[3]==0)continue;
                            for(int c=0;c<3;c++)a[c]=(byte)(.5+a[c]+f*(b[c]-a[c]));
                        }
                    }
                }
                finally
                {
                    if(src!=null)scaled.UnlockBits(src);
                    if(dst!=null)frame.UnlockBits(dst);
                }
            }
        }
    }
}
