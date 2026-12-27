using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading;

// Selected-file jobs are synchronous. Keep one WinML session and tensor on
// the caller's MTA for the entire clip. No link to the live camera pipeline.
sealed class PortraitFileDetector : IDisposable
{
    readonly int owner=Thread.CurrentThread.ManagedThreadId;
    readonly float[] input=new float[3*640*640];
    readonly PortraitImage image=new PortraitImage();
    PortraitEngine.IEvaluator model;
    RectangleF previous;
    internal PortraitFileDetector(string folder,bool gpu)
        :this(new PortraitEngine.Evaluator(folder,PortraitEngine.FaceModel,gpu)){}
    internal PortraitFileDetector(PortraitEngine.IEvaluator evaluator)
    {
        if(evaluator==null)throw new ArgumentNullException("evaluator");
        model=evaluator;
    }
    void VerifyThread()
    {
        if(Thread.CurrentThread.ManagedThreadId!=owner)
            throw new InvalidOperationException("Используйте поток, в котором открыт детектор лица.");
    }
    internal RectangleF Detect(Bitmap frame)
    {
        VerifyThread();
        if(model==null)throw new ObjectDisposedException("PortraitFileDetector");
        if(frame==null)throw new ArgumentNullException("frame");
        int w=frame.Width,h=frame.Height;
        if(frame.PixelFormat==PixelFormat.Format32bppArgb && w<=8192 && h<=8192 && (long)w*h<=9000000)
            image.Capture(frame,640);
        else
        {
            // High-resolution photos or indexed formats need only a bounded
            // conversion; do not allocate another full-size ARGB photograph.
            double scale=640.0/Math.Max(w,h);
            int sw=Math.Max(1,(int)Math.Round(w*scale)),sh=Math.Max(1,(int)Math.Round(h*scale));
            using(var small=new Bitmap(sw,sh,PixelFormat.Format32bppArgb))
            {
                using(var canvas=Graphics.FromImage(small))
                {
                    canvas.InterpolationMode=InterpolationMode.HighQualityBilinear;
                    canvas.DrawImage(frame,new Rectangle(0,0,sw,sh),0,0,w,h,GraphicsUnit.Pixel);
                }
                image.Capture(small,640);
            }
        }
        image.FaceInput(input);
        previous=PortraitInference.Face(model.Evaluate(input),image.Width,image.Height,previous);
        return previous;
    }
    public void Dispose()
    {
        VerifyThread();
        if(model!=null){model.Dispose();model=null;}
    }
}
