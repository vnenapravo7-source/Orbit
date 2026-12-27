using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;

// Private, mutually verified local link to Studio. A single pull may wait for
// one new composited frame. Never send a cached preview when the user hides
// the picture, changes background, closes the window or disables the module.
sealed class StudioLink : IDisposable
{
    readonly object gate=new object();
    readonly Action<bool,string> state;
    volatile NamedPipeServerStream current;
    volatile bool stopping,active;
    int revision=-1,ticket,length;
    bool privacy=true;
    byte[] pending;
    Size limit;
    internal bool Connected {get{return active && !stopping;}}
    internal bool NeedsFrame {get{lock(gate)return !stopping && !privacy && pending!=null;}}
    internal StudioLink(Action<bool,string> changed){state=changed;}
    internal void Update(int version,bool hide)
    {
        lock(gate)
        {
            if(version!=revision || hide)Drop();
            revision=version;privacy=hide;
        }
    }
    void Drop()
    {
        ++ticket;pending=null;length=0;
        Monitor.PulseAll(gate);
    }
    // A request owns the buffer until its turn expires. Only the single
    // producer may write it and only a successful hand-off allows reading.
    internal int Pull(byte[] data,Size maximum)
    {
        lock(gate)
        {
            if(privacy || stopping)return 0;
            int request=++ticket;
            length=0;limit=maximum;pending=data;
            Monitor.Wait(gate,350);
            int bytes=stopping || privacy || request!=ticket ? 0 : length;
            Drop();
            return bytes;
        }
    }
    internal void Offer(Bitmap frame,int version)
    {
        int request;
        byte[] buffer;
        Size maximum;
        lock(gate)
        {
            if(stopping || privacy || version!=revision || pending==null)return;
            request=ticket;maximum=limit;buffer=pending;pending=null;
        }
        int count=Pack(frame,buffer,maximum);
        lock(gate)
        {
            if(stopping || privacy || version!=revision || request!=ticket)
            {
                Array.Clear(buffer,0,count);
                return;
            }
            length=count;
            Monitor.PulseAll(gate);
        }
    }
    static readonly ParallelOptions scaleJobs=new ParallelOptions{MaxDegreeOfParallelism=Math.Min(6,Environment.ProcessorCount)};
    // Four samples at quarter-cell offsets. Downscale directly to the inset
    // and premultiply alpha before sharing, without a 4K GDI+ intermediate.
    internal static unsafe int Pack(Bitmap frame,byte[] data,Size maximum)
    {
        int fromW=frame.Width,fromH=frame.Height;
        int w=Math.Min(maximum.Width,fromW),h=Math.Min(maximum.Height,fromH);
        Size size=MediaView.Fit(frame.Size,new Rectangle(0,0,w,h)).Size;
        if(size.Width<1 || size.Height<1 || size.Width>w || size.Height>h || fromW>8192 || fromH>8192 ||
           w>960 || h>540 || data.Length<StudioVideo.Length(size))throw new ArgumentOutOfRangeException();
        w=size.Width;h=size.Height;
        data[0]=1;data[1]=(byte)w;data[2]=(byte)(w>>8);
        data[3]=(byte)h;data[4]=(byte)(h>>8);
        var bits=frame.LockBits(new Rectangle(0,0,fromW,fromH),ImageLockMode.ReadOnly,PixelFormat.Format32bppArgb);
        try
        {
            long stride=Math.Abs((long)bits.Stride);
            if(bits.Scan0==IntPtr.Zero || stride<4*fromW || stride*fromH>Int32.MaxValue)
                throw new InvalidDataException("Ошибка чтения кадра камеры.");
            fixed(byte* destination=data)
            {
                IntPtr start=(IntPtr)(destination+StudioVideo.Header);
                Parallel.For(0,h,scaleJobs,y=>{
                    int upper=(4*y+1)*fromH/(4*h),lower=(4*y+3)*fromH/(4*h);
                    uint* line1=(uint*)((byte*)bits.Scan0+upper*bits.Stride);
                    uint* line2=(uint*)((byte*)bits.Scan0+lower*bits.Stride);
                    byte* dst=(byte*)start+4*w*y;
                    for(int x=0;x<w;x++,dst+=4)
                    {
                        int left=(4*x+1)*fromW/(4*w),right=(4*x+3)*fromW/(4*w);
                        uint a=line1[left],b=line1[right],c=line2[left],d=line2[right];
                        if(((a&b&c&d)>>24)==255)
                        {
                            const uint rb=0x00ff00ff;
                            uint pair=(a&rb)+(b&rb)+(c&rb)+(d&rb)+0x20002;
                            dst[0]=(byte)(pair>>2);dst[2]=(byte)(pair>>18);
                            dst[1]=(byte)(((a&0xff00)+(b&0xff00)+(c&0xff00)+(d&0xff00)+512)>>10);
                            dst[3]=255;
                        }
                        else
                        {
                            uint wa=a>>24,wb=b>>24,wc=c>>24,wd=d>>24;
                            dst[3]=(byte)((wa+wb+wc+wd+2)/4);
                            for(int k=0;k<3;k++)
                            {
                                int shift=k*8;
                                dst[k]=(byte)((((a>>shift)&255)*wa+((b>>shift)&255)*wb+
                                    ((c>>shift)&255)*wc+((d>>shift)&255)*wd+510)/1020);
                            }
                        }
                    }
                });
            }
        }
        finally{frame.UnlockBits(bits);}
        return StudioVideo.Length(size);
    }
    static PipeSecurity Access()
    {
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        using(var user=WindowsIdentity.GetCurrent())
            acl.AddAccessRule(new PipeAccessRule(user.User,PipeAccessRights.FullControl,AccessControlType.Allow));
        return acl;
    }
    internal async void Start()
    {
        try
        {
            var name=MediaPeer.Pipe(StudioVideo.Channel);
            var acl=Access();
            while(!stopping)
            using(var pipe=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,256,65536,acl))
            {
                current=pipe;
                if(stopping)break;
                await pipe.WaitForConnectionAsync().ConfigureAwait(false);
                if(stopping)break;
                try
                {
                    MediaPeer.Check(pipe,"studio",false);
                    await Serve(pipe).ConfigureAwait(false);
                }
                catch(IOException ex){if(!stopping)System.Diagnostics.Debug.WriteLine(ex);}
                catch(ObjectDisposedException){if(!stopping)System.Diagnostics.Debug.WriteLine("Studio disconnected");}
                finally
                {
                    lock(gate)Drop();
                    current=null;
                    bool notify=active;
                    active=false;
                    if(notify && !stopping)state(false,null);
                }
            }
        }
        catch(Exception ex)
        {
            if(!stopping)state(false,"Передача в Студию недоступна. "+ex.GetBaseException().Message);
        }
    }
    async Task Serve(NamedPipeServerStream pipe)
    {
        byte[] code={0},black={0},accepted={1};
        using(var timeout=new Timer(delegate{pipe.Dispose();},null,4000,-1))
        {
            if(await pipe.ReadAsync(code,0,1).ConfigureAwait(false)!=1)return;
            var size=StudioVideo.Limit(code[0]);
            var data=new byte[StudioVideo.Length(size)];
            active=true;
            state(true,null);
            await pipe.WriteAsync(accepted,0,1).ConfigureAwait(false);
            while(!stopping && await pipe.ReadAsync(code,0,1).ConfigureAwait(false)==1 && code[0]==1)
            {
                timeout.Change(4000,-1);
                int bytes=Pull(data,size);
                if(stopping)return;
                if(bytes==0)await pipe.WriteAsync(black,0,1).ConfigureAwait(false);
                else await pipe.WriteAsync(data,0,bytes).ConfigureAwait(false);
            }
        }
    }
    public void Dispose()
    {
        stopping=true;
        lock(gate)Drop();
        var pipe=current;
        if(pipe!=null)pipe.Dispose();
    }
}
