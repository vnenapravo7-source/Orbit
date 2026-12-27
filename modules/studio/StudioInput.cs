using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;

// No local fallback to a raw camera. If Studio loses the authenticated link
// the overlay and inset go blank and the screen recording continues.
sealed class StudioInput : IDisposable
{
    readonly NamedPipeClientStream pipe;
    readonly Size limit;
    readonly byte[] data;
    readonly byte[] request={1};
    readonly Timer timeout;
    internal StudioInput(Size inset)
    {
        int quality=inset.IsEmpty?1:inset.Width<=512 && inset.Height<=288?2:3;
        limit=StudioVideo.Limit(quality);
        data=new byte[StudioVideo.Length(limit)];
        pipe=new NamedPipeClientStream(".",MediaPeer.Pipe(StudioVideo.Channel),PipeDirection.InOut,
                                       PipeOptions.Asynchronous,TokenImpersonationLevel.Identification);
        timeout=new Timer(delegate{pipe.Dispose();},null,2400,-1);
        try
        {
            pipe.Connect(900);
            MediaPeer.Check(pipe,"camera",true);
            pipe.WriteByte((byte)quality);
            if(pipe.ReadByte()!=1)throw new IOException("Камера отклонила подключение.");
            timeout.Change(-1,-1);
        }
        catch(Exception ex)
        {
            Dispose();
            throw new IOException("Включите камеру и разрешите передачу в «Студию» в группе «Передача в приложения».",ex);
        }
    }
    void Read(int offset,int count)
    {
        while(count>0)
        {
            int n=pipe.Read(data,offset,count);
            if(n<=0)throw new EndOfStreamException("Передача с камеры остановлена.");
            offset+=n;count-=n;
        }
    }
    internal Bitmap Next()
    {
        timeout.Change(1750,-1);
        pipe.Write(request,0,1);
        Read(0,1);
        if(data[0]==0)
        {
            timeout.Change(-1,-1);
            var black=new Bitmap(16,9);
            using(var g=Graphics.FromImage(black))g.Clear(Color.Black);
            return black;
        }
        Read(1,StudioVideo.Header-1);
        var size=StudioVideo.Read(data,limit);
        Read(StudioVideo.Header,size.Width*size.Height*4);
        timeout.Change(-1,-1);
        return Decode(data,size);
    }
    internal static Bitmap Decode(byte[] frame,Size size)
    {
        if(size.Width<1 || size.Width>960 || size.Height<1 || size.Height>540 ||
           frame.Length<StudioVideo.Length(size))throw new InvalidDataException("Пустой кадр.");
        var result=new Bitmap(size.Width,size.Height,PixelFormat.Format32bppPArgb);
        try
        {
            var bits=result.LockBits(new Rectangle(Point.Empty,size),ImageLockMode.WriteOnly,result.PixelFormat);
            try
            {
                if(bits.Stride!=4*size.Width)throw new InvalidDataException("Неверная ширина.");
                Marshal.Copy(frame,StudioVideo.Header,bits.Scan0,bits.Stride*size.Height);
            }
            finally{result.UnlockBits(bits);}
            return result;
        }
        catch{result.Dispose();throw;}
    }
    public void Dispose()
    {
        timeout.Dispose();
        pipe.Dispose();
    }
}
