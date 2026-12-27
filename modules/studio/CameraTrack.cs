using System;
using System.IO;
using System.Threading;
using System.Drawing;
using System.Drawing.Imaging;
using System.Collections.Concurrent;
using System.Linq;

// Camera frames are sparse and independent of the screen encoder. Dropping
// a late camera sample must never slow down the 60 Hz desktop capture path.
sealed class CameraTrack : IDisposable
{
    sealed class Sample
    {
        internal int Frame;
        internal long Started;
        internal Bitmap Image;
    }
    readonly BlockingCollection<Sample> queue=new BlockingCollection<Sample>(2);
    readonly Project stream;
    readonly Thread worker;
    readonly Action<Exception> fail;
    volatile bool failed;
    readonly StudioMeter meter;
    internal int Dropped {get{return meter.Sample().Dropped;}}
    internal CameraTrack(string name,int fps,Action<Exception> failure,StudioMeter stats=null)
    {
        meter=stats??new StudioMeter();
        fail=failure;
        stream=new Project(Project.CameraPath(name),960,540,fps);
        worker=new Thread(Run){Name="sTools Studio camera encoder",IsBackground=true};
        try{worker.Start();}
        catch{stream.Dispose();queue.Dispose();throw;}
    }
    internal void Offer(Bitmap source,int index,long captured=0)
    {
        if(source==null)return;
        if(captured<=0)captured=System.Diagnostics.Stopwatch.GetTimestamp();
        if(!failed && queue.TryAdd(new Sample{Frame=index,Image=source,Started=captured}))return;
        source.Dispose();
        meter.Drop(1);
    }
    // Webcam frames are normally opaque. Avoid a PNG encoder for these,
    // but preserve per-pixel alpha when sTools removed the background.
    internal static unsafe bool HasAlpha(Bitmap image)
    {
        var area=new Rectangle(Point.Empty,image.Size);
        var data=image.LockBits(area,ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try
        {
            if(data.Scan0==IntPtr.Zero || data.Width>960 || data.Height>540 ||
               Math.Abs((long)data.Stride)<4*data.Width || Math.Abs((long)data.Stride)*data.Height>Int32.MaxValue)
                throw new InvalidDataException("Неверная ширина кадра камеры.");
            for(int y=0;y<data.Height;y++)
            {
                byte* row=(byte*)data.Scan0+y*data.Stride;
                for(int x=0;x<data.Width;x++)if(row[x*4+3]!=255)return true;
            }
            return false;
        }
        finally{image.UnlockBits(data);}
    }
    void Run()
    {
        try
        {
            var encoder=ImageCodecInfo.GetImageEncoders().First(x=>x.FormatID==ImageFormat.Jpeg.Guid);
            using(var settings=new EncoderParameters(1))
            using(var output=new MemoryStream(65536))
            {
                settings.Param[0]=new EncoderParameter(Encoder.Quality,89L);
                foreach(var sample in queue.GetConsumingEnumerable())
                using(var image=sample.Image)
                {
                    output.SetLength(0);
                    if(HasAlpha(image))image.Save(output,ImageFormat.Png);
                    else image.Save(output,encoder,settings);
                    // The STR2 sidecar reuses the X/Y slots for actual size.
                    // A change of webcam orientation is legal mid-recording.
                    if(!stream.Append(sample.Frame,new Point(image.Width,image.Height),-1,
                        output.GetBuffer(),checked((int)output.Length)))
                        throw new IOException("Не удалось сохранить отдельный кадр камеры.");
                    meter.Commit(sample.Started,true);
                }
            }
        }
        catch(Exception ex){failed=true;fail(ex);}
    }
    public void Dispose()
    {
        queue.CompleteAdding();
        worker.Join();
        Sample sample;
        while(queue.TryTake(out sample))sample.Image.Dispose();
        queue.Dispose();stream.Dispose();
    }
}
