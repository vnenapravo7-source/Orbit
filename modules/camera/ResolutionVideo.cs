using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;

// Decode and encode through bounded pipes. Temporal filters, if requested,
// retain a fixed window only. A slow neural net cannot drop frames.
sealed partial class Conversion
{
    internal sealed class MovieSize
    {
        internal readonly Size Size;
        internal readonly string Rate;
        internal MovieSize(string header)
        {
            if(header==null || !header.StartsWith("YUV4MPEG2 ",StringComparison.Ordinal) || header.Length>1024)
                throw new InvalidDataException("Не удалось прочитать формат видеозаписи.");
            int w=0,h=0,n=0,d=0;
            foreach(string item in header.Trim().Split(' '))
            {
                if(item.StartsWith("W"))int.TryParse(item.Substring(1),out w);
                if(item.StartsWith("H"))int.TryParse(item.Substring(1),out h);
                if(item.StartsWith("F"))
                {
                    var pair=item.Substring(1).Split(':');
                    if(pair.Length==2){int.TryParse(pair[0],out n);int.TryParse(pair[1],out d);}
                }
            }
            if(w<2 || h<2 || w>8192 || h>8192 || (w|h)%2!=0 || w*h>9000000 ||
                d<1 || n<1 || (double)n/d>240 || (double)n/d<.1)
                throw new InvalidDataException("Выберите запись до 9 Мп с частотой до 240 кадров в секунду.");
            Size=new Size(w,h);
            Rate=n+"/"+d;
        }
    }
    sealed class CodecPipe:IDisposable
    {
        readonly Process child;
        readonly string file;
        readonly StringBuilder error=new StringBuilder();
        CancellationTokenRegistration cancel;
        System.Threading.Timer timeout;
        volatile bool expired;
        internal Stream Data;
        internal CodecPipe(string path,string args,bool write,CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            file=path;
            child=new Process{StartInfo=new ProcessStartInfo(file,"-nostdin -hide_banner -loglevel error -n "+args)
                {UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=write,
                 RedirectStandardOutput=!write,RedirectStandardError=true}};
            child.ErrorDataReceived+=(s,e)=>{if(e.Data!=null)lock(error)if(error.Length<1500)error.AppendLine(e.Data);};
            try
            {
                if(!child.Start())throw new IOException("Не удалось запустить FFmpeg.");
                cancel=stop.Register(Stop);
                child.BeginErrorReadLine();
                Data=write?child.StandardInput.BaseStream:child.StandardOutput.BaseStream;
                timeout=new System.Threading.Timer(s=>{expired=true;Stop();},null,-1,-1);
            }
            catch{Dispose();throw;}
        }
        void Stop()
        {
            try{if(!child.HasExited)child.Kill();}
            catch(InvalidOperationException){}
            catch(System.ComponentModel.Win32Exception){}
        }
        internal int Read(byte[] data,int count)
        {
            timeout.Change(60000,-1);
            try
            {
                int pos=0,n;
                while(pos<count && (n=Data.Read(data,pos,count-pos))>0)pos+=n;
                return pos;
            }
            finally{timeout.Change(-1,-1);}
        }
        internal void Write(byte[] data,int count)
        {
            timeout.Change(60000,-1);
            try {Data.Write(data,0,count);}
            finally{timeout.Change(-1,-1);}
        }
        internal void Finish()
        {
            Data.Close();
            if(expired || !child.WaitForExit(60000))throw new TimeoutException("FFmpeg не отвечает.");
            child.WaitForExit();
            if(child.ExitCode!=0)
            {
                string detail=error.ToString().Trim();
                throw new IOException("Ошибка FFmpeg. "+detail.Substring(0,Math.Min(420,detail.Length)));
            }
        }
        public void Dispose()
        {
            if(timeout!=null)timeout.Dispose();
            cancel.Dispose();
            Stop();
            if(Data!=null)Data.Dispose();
            try{child.WaitForExit(4000);}catch(InvalidOperationException){}
            child.Dispose();
        }
    }
    static void CopyPixels(Bitmap frame,byte[] buffer,bool load)
    {
        var bitmap=Pixels.Lock(frame,load?ImageLockMode.WriteOnly:ImageLockMode.ReadOnly);
        try
        {
            int pitch=bitmap.Width*4;
            if(buffer.Length<pitch*bitmap.Height)throw new InvalidDataException("Изменился размер кадра.");
            for(int y=0;y<bitmap.Height;y++)
            {
                var addr=IntPtr.Add(bitmap.Scan0,y*bitmap.Stride);
                if(load)Marshal.Copy(buffer,pitch*y,addr,pitch);
                else Marshal.Copy(addr,buffer,pitch*y,pitch);
            }
        }
        finally{frame.UnlockBits(bitmap);}
    }
    static IEnumerable<Bitmap> Decode(CodecPipe reader,Bitmap frame,CancellationToken cancel)
    {
        var buffer=new byte[checked(frame.Width*frame.Height*4)];
        int n;
        while((n=reader.Read(buffer,buffer.Length))>0)
        {
            cancel.ThrowIfCancellationRequested();
            if(n!=buffer.Length)throw new EndOfStreamException("Неполный кадр в записи.");
            CopyPixels(frame,buffer,true);
            yield return frame;
        }
    }
    internal int ProcessMovie(string source,string target,Size requested,Func<Bitmap,Bitmap> transform,
        CancellationToken stop,Action<int> onFrame,Func<IEnumerable<Bitmap>,IEnumerable<Bitmap>> series=null)
    {
        string input="-threads 3 -protocol_whitelist file,pipe -i "+Quoted(source);
        string view=input+" -map 0:v:0 -vf pad=ceil(iw/2)*2:ceil(ih/2)*2 ";
        using(var program=VerifiedEncoder())
        {
            MovieSize original;
            using(var probe=new CodecPipe(program.Name,view+"-frames:v 0 -f yuv4mpegpipe -pix_fmt yuv420p pipe:1",false,stop))
            {
                var bytes=new byte[1024];
                int n=probe.Read(bytes,bytes.Length);
                probe.Finish();
                original=new MovieSize(Encoding.ASCII.GetString(bytes,0,n));
            }
            int width=original.Size.Width,height=original.Size.Height;
            string decode=view+"-r "+original.Rate+" -fps_mode cfr -f rawvideo -pix_fmt bgra pipe:1";
            using(var reader=new CodecPipe(program.Name,decode,false,stop))
            using(var frame=new Bitmap(width,height,PixelFormat.Format32bppArgb))
            {
                var output=new byte[0];
                int frames=0;
                CodecPipe writer=null;
                try
                {
                    var sequence=Decode(reader,frame,stop);
                    foreach(var next in series==null?sequence:series(sequence))
                    {
                        stop.ThrowIfCancellationRequested();
                        onFrame(frames+1);
                        using(var picture=transform(next))
                        {
                            if(writer==null)
                            {
                                if(requested.IsEmpty)requested=picture.Size;
                                string format="-f rawvideo -pixel_format bgra -video_size "+requested.Width+"x"+
                                    requested.Height+" -framerate "+original.Rate+" -i pipe:0 ";
                                string args=format+input+" -map 0:v:0 -map 1:a:0? -map_metadata -1 -c:v libx264 "+
                                    "-pix_fmt yuv420p -preset fast -crf 16 -threads 3 -c:a aac -b:a 192k "+
                                    "-movflags +faststart -f mp4 "+Quoted(target);
                                writer=new CodecPipe(program.Name,args,true,stop);
                                output=new byte[checked(requested.Width*requested.Height*4)];
                            }
                            if(requested!=picture.Size)throw new InvalidDataException("Изменилось разрешение записи.");
                            CopyPixels(picture,output,false);
                            writer.Write(output,output.Length);
                            frames++;
                        }
                    }
                    stop.ThrowIfCancellationRequested();
                    reader.Finish();
                    if(frames==0)throw new InvalidDataException("В записи нет кадров.");
                    writer.Finish();
                    return frames;
                }
                finally{if(writer!=null)writer.Dispose();}
            }
        }
    }
}
