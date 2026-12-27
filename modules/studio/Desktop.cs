using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// One top-down DIB per in-flight job. The encoder reads the same storage
// without CopyFromScreen, an intermediate bitmap or a managed RGBA array.
sealed class ScreenBuffer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo
    {
        public int size,w,h;
        public short planes,bits;
        public int format,bytes,x,y,colours,important;
    }
    [DllImport("gdi32.dll",SetLastError=true)] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll",SetLastError=true)] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll",SetLastError=true)]
    static extern IntPtr CreateDIBSection(IntPtr dc,ref BitmapInfo info,uint usage,out IntPtr bits,IntPtr section,int start);
    [DllImport("gdi32.dll",SetLastError=true)] static extern IntPtr SelectObject(IntPtr dc,IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(IntPtr dc,int mode);
    internal readonly int Width,Height;
    readonly Bitmap image;
    internal readonly IntPtr Dc,Data;
    readonly IntPtr dib,old;
    public ScreenBuffer(int width,int height)
    {
        if(width<16 || width>3840 || height<16 || height>2160) throw new ArgumentOutOfRangeException();
        Width=width;Height=height;
        try
        {
            Dc=CreateCompatibleDC(IntPtr.Zero);
            if(Dc==IntPtr.Zero) throw new Win32Exception();
            var info=new BitmapInfo{size=40,w=width,h=-height,planes=1,bits=32};
            dib=CreateDIBSection(Dc,ref info,0,out Data,IntPtr.Zero,0);
            if (dib==IntPtr.Zero || Data==IntPtr.Zero) throw new Win32Exception();
            old=SelectObject(Dc,dib);
            if(old==IntPtr.Zero || old==new IntPtr(-1)) throw new Win32Exception();
            SetStretchBltMode(Dc,3); // COLORONCOLOR for the GDI compatibility path
            image=new Bitmap(width,height,Stride(width),PixelFormat.Format24bppRgb,Data);
        }
        catch { Dispose();throw; }
    }
    static int Stride(int width){return (width*3+3)&~3;}
    // Both DXGI and GDI deliver a complete top-down BGRX surface into an
    // exclusively owned slot. Compact it for the native JPEG codec in place.
    // Each group is loaded before any write, and the destination never
    // advances beyond unread pixels. The next fresh frame replaces all bytes.
    internal static unsafe void Pack(IntPtr pixels,int bytes,int width,int height)
    {
        if(pixels==IntPtr.Zero || width<16 || width>3840 || height<16 || height>2160 ||
           bytes<width*height*4)throw new ArgumentOutOfRangeException();
        int stride=Stride(width);
        for(int y=0;y<height;y++)
        {
            uint* from=(uint*)pixels+width*y;
            uint* to=(uint*)((byte*)pixels+stride*y);
            for(int count=width/4;count>0;count--)
            {
                uint a=from[0],b=from[1],c=from[2],d=from[3];
                to[0]=(a&0xffffff)|(b<<24);
                to[1]=((b&0xffffff)>>8)|(c<<16);
                to[2]=(c>>16&255)|(d<<8);
                from+=4;to+=3;
            }
            byte* tail=(byte*)to;
            for(int x=0;x<(width&3);x++)
            {
                uint value=from[x];
                *tail++=(byte)(value&255);*tail++=(byte)(value>>8&255);*tail++=(byte)(value>>16&255);
            }
            for(int p=3*width;p<stride;p++)*tail++=0;
        }
    }
    internal void Encode(System.IO.Stream output,ImageCodecInfo codec,EncoderParameters settings)
    {
        Pack(Data,Width*Height*4,Width,Height);
        image.Save(output,codec,settings);
    }
    public void Dispose()
    {
        if(image!=null) image.Dispose();
        if(old!=IntPtr.Zero && old!=new IntPtr(-1)) SelectObject(Dc,old);
        if(dib!=IntPtr.Zero) DeleteObject(dib);
        if(Dc!=IntPtr.Zero) DeleteDC(Dc);
    }
}

// IDXGIOutputDuplication on the adapter which owns the selected display.
// Crop and bilinear downscale on-device, then copy only the output pixels.
// Timeout means the desktop did not change, not a dropped video frame.
sealed partial class DesktopDuplication : IDisposable
{
    const string ResizeCode=@"
Texture2D<float4> original : register(t0);
RWTexture2D<unorm float4> outputImage : register(u0);
[numthreads(16,16,1)]
void Resize(uint3 id : SV_DispatchThreadID)
{
    uint w,h,sw,sh;
    outputImage.GetDimensions(w,h);
    if (id.x>=w || id.y>=h) return;
    original.GetDimensions(sw,sh);
    float2 pos=(float2(id.xy)+0.5)*float2(sw,sh)/float2(w,h)-0.5;
#ifdef WINDOW
    float fit=min(float(w)/float(sw),float(h)/float(sh));
    float2 at=(float2(id.xy)+0.5-(float2(w,h)-float2(sw,sh)*fit)*0.5)/fit;
    if(at.x<0 || at.y<0 || at.x>=sw || at.y>=sh)
    {
        outputImage[id.xy]=float4(0,0,0,1);
        return;
    }
    pos=max(at-0.5,0.0);
#endif
    int2 a=clamp(int2(floor(pos)),int2(0,0),int2(sw-1,sh-1));
    int2 b=min(a+1,int2(sw-1,sh-1));
    float2 f=frac(pos);
    float4 top=lerp(original.Load(int3(a,0)),original.Load(int3(b.x,a.y,0)),f.x);
    float4 bottom=lerp(original.Load(int3(a.x,b.y,0)),original.Load(int3(b,0)),f.x);
    outputImage[id.xy]=float4(lerp(top,bottom,f.y).bgr,1.0);
}";
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]
    struct Output
    {
        [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string name;
        public int left,top,right,bottom,attached,rotation;
        public IntPtr monitor;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct FrameInfo
    {
        public long present,pointer;
        public int accumulated,coalesced,protectedPixels,x,y,visible,metadata,shape;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Box { public int left,top,front,right,bottom,back; }
    [StructLayout(LayoutKind.Sequential)]
    struct Texture
    {
        public int width,height,levels,array,format,samples,quality,usage,bind,cpu,misc;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Mapping { public IntPtr start; public int pitch,length; }
    [DllImport("dxgi.dll")] static extern int CreateDXGIFactory1(ref Guid iid,out IntPtr factory);
    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(IntPtr adapter,int type,IntPtr software,uint flags,IntPtr levels,
        uint count,uint sdk,out IntPtr device,out int level,out IntPtr immediate);
    [DllImport("d3dcompiler_47.dll",ExactSpelling=true,CharSet=CharSet.Ansi)]
    static extern int D3DCompile(byte[] source,UIntPtr size,string name,IntPtr macros,IntPtr include,
                                 string entry,string profile,uint flags,uint flags2,out IntPtr code,out IntPtr error);
    [DllImport("kernel32.dll",EntryPoint="RtlMoveMemory")]
    static extern void Copy(IntPtr destination,IntPtr source,UIntPtr bytes);
    delegate int Enumerate(IntPtr obj,int i,out IntPtr item);
    delegate int Describe(IntPtr obj,out Output info);
    delegate int Duplicate(IntPtr obj,IntPtr device,out IntPtr duplication);
    delegate int Acquire(IntPtr obj,uint timeout,out FrameInfo info,out IntPtr resource);
    delegate int End(IntPtr obj);
    delegate int Allocate(IntPtr obj,ref Texture desc,IntPtr data,out IntPtr texture);
    delegate int View(IntPtr obj,IntPtr resource,IntPtr desc,out IntPtr view);
    delegate IntPtr Blob(IntPtr obj);
    delegate UIntPtr Length(IntPtr obj);
    delegate int Compile(IntPtr obj,IntPtr data,UIntPtr length,IntPtr options,out IntPtr shader);
    delegate void Shader(IntPtr obj,IntPtr shader,IntPtr classes,int count);
    delegate void Sources(IntPtr obj,int slot,int count,ref IntPtr input);
    delegate void Targets(IntPtr obj,int slot,int count,ref IntPtr output,IntPtr counts);
    delegate void Crop(IntPtr obj,IntPtr dest,int dstLevel,int x,int y,int z,IntPtr src,int srcLevel,ref Box box);
    delegate void Dispatch(IntPtr obj,int w,int h,int d);
    delegate void Transfer(IntPtr obj,IntPtr dest,IntPtr src);
    delegate int Enqueue(IntPtr obj,IntPtr signal);
    delegate int Map(IntPtr obj,IntPtr resource,int level,int mode,int flags,out Mapping data);
    delegate void Unmap(IntPtr obj,IntPtr resource,int level);
    delegate void Clear(IntPtr obj);

    static T Method<T>(IntPtr obj,int slot) where T:class
    {
        if (obj==IntPtr.Zero) throw new InvalidOperationException("DXGI не предоставил объект.");
        IntPtr p=Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),slot*IntPtr.Size);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(p,typeof(T));
    }
    static void Check(int hr) { if (hr<0) Marshal.ThrowExceptionForHR(hr,IntPtr.Zero); }
    static void Free(ref IntPtr p)
    {
        if (p!=IntPtr.Zero) Marshal.Release(p);
        p=IntPtr.Zero;
    }
    static IntPtr As(IntPtr obj,string id)
    {
        IntPtr next;
        var guid=new Guid(id);
        Check(Marshal.QueryInterface(obj,ref guid,out next));
        return next;
    }
    readonly int width,height;
    readonly AutoResetEvent done=new AutoResetEvent(false);
    IntPtr device,context,dxgi,dup,stage,src,dst,srv,uav,shader;
    Box crop;
    bool valid;
    Acquire next;
    End finish;
    Crop copy;
    Dispatch scale;
    Transfer transfer;
    Enqueue enqueue;
    Map map;
    Unmap unmap;
    internal DesktopDuplication(Rectangle area,Size target,StudioWindow window=null)
    {
        width=target.Width;height=target.Height;
        try
        {
            if (area.Width>16384 || area.Height>16384 || width>area.Width || height>area.Height ||
                width<16 || height<16 || width>3840 || height>2160)
                throw new ArgumentOutOfRangeException("area");
            if(window==null)
            {
                Find(area);
                next=Method<Acquire>(dup,8);finish=Method<End>(dup,14);
            }
            else StartWindow(window);
            copy=Method<Crop>(context,46);
            map=Method<Map>(context,14);unmap=Method<Unmap>(context,15);
            dxgi=As(device,"05008617-fbfd-4051-a790-144884b4f6a9"); // IDXGIDevice2
            enqueue=Method<Enqueue>(dxgi,16);
            bool resize=window!=null || width!=area.Width || height!=area.Height;
            if(resize)ConfigureScaler(window==null?area.Width:itemSize.Width,window==null?area.Height:itemSize.Height);
            var d=new Texture{width=width,height=height,levels=1,array=1,samples=1,
                               format=resize?28:87,usage=3,cpu=0x20000};
            Check(Method<Allocate>(device,5)(device,ref d,IntPtr.Zero,out stage));
        }
        catch { Dispose();throw; }
    }
    void Find(Rectangle area)
    {
        const int noMore=unchecked((int)0x887A0002);
        var factoryId=new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        IntPtr factory=IntPtr.Zero,adapter=IntPtr.Zero,output=IntPtr.Zero,output1=IntPtr.Zero;
        try
        {
            Check(CreateDXGIFactory1(ref factoryId,out factory));
            var adapters=Method<Enumerate>(factory,12);
            for (int i=0;;i++)
            {
                int hr=adapters(factory,i,out adapter);
                if (hr==noMore) break;
                Check(hr);
                var outputs=Method<Enumerate>(adapter,7);
                for (int j=0;;j++)
                {
                    hr=outputs(adapter,j,out output);
                    if (hr==noMore) break;
                    Check(hr);
                    Output info;
                    Check(Method<Describe>(output,7)(output,out info));
                    if (info.attached!=0 && info.rotation==1 &&
                        Rectangle.FromLTRB(info.left,info.top,info.right,info.bottom).Contains(area))
                    {
                        crop=new Box{left=area.Left-info.left,top=area.Top-info.top,
                                     right=area.Right-info.left,bottom=area.Bottom-info.top,back=1};
                        int level;
                        Check(D3D11CreateDevice(adapter,0,IntPtr.Zero,0,IntPtr.Zero,0,7,out device,out level,out context));
                        output1=As(output,"00cddea8-939b-4b83-a340-a685226666cc");
                        Check(Method<Duplicate>(output1,22)(output1,device,out dup));
                        return;
                    }
                    Free(ref output);
                }
                Free(ref adapter);
            }
            throw new NotSupportedException("Область вне одного горизонтального монитора.");
        }
        finally { Free(ref output1);Free(ref output);Free(ref adapter);Free(ref factory); }
    }
    void ResizeInput(int w,int h)
    {
        Free(ref srv);Free(ref src);
        var d=new Texture{width=w,height=h,levels=1,array=1,samples=1,bind=8,format=87};
        Check(Method<Allocate>(device,5)(device,ref d,IntPtr.Zero,out src));
        Check(Method<View>(device,7)(device,src,IntPtr.Zero,out srv));
        Method<Sources>(context,67)(context,0,1,ref srv);
    }
    void ConfigureScaler(int w,int h)
    {
        IntPtr code=IntPtr.Zero,error=IntPtr.Zero;
        try
        {
            byte[] data=Encoding.ASCII.GetBytes((selected==null?"":"#define WINDOW 1\n")+ResizeCode);
            int hr=D3DCompile(data,(UIntPtr)data.Length,null,IntPtr.Zero,IntPtr.Zero,"Resize","cs_5_0",0,0,out code,out error);
            if (hr<0 && error!=IntPtr.Zero)
                throw new NotSupportedException(Marshal.PtrToStringAnsi(Method<Blob>(error,3)(error)));
            Check(hr);
            Check(Method<Compile>(device,18)(device,Method<Blob>(code,3)(code),Method<Length>(code,4)(code),
                                               IntPtr.Zero,out shader));
        }
        finally { Free(ref code);Free(ref error); }
        ResizeInput(w,h);
        var d=new Texture{width=width,height=height,levels=1,array=1,samples=1,bind=128,format=28};
        Check(Method<Allocate>(device,5)(device,ref d,IntPtr.Zero,out dst));
        Check(Method<View>(device,8)(device,dst,IntPtr.Zero,out uav));
        Method<Shader>(context,69)(context,shader,IntPtr.Zero,0);
        Method<Targets>(context,68)(context,0,1,ref uav,IntPtr.Zero);
        scale=Method<Dispatch>(context,41);
        transfer=Method<Transfer>(context,47);
    }
    internal bool Read(ScreenBuffer frame,bool refresh)
    {
        if (frame.Width!=width || frame.Height!=height) throw new ArgumentException();
        bool changed=selected==null?DesktopFrame():WindowFrame();
        if(!changed && !refresh)return false;
        return Download(frame);
    }
    void Stage(IntPtr texture)
    {
        copy(context,src==IntPtr.Zero?stage:src,0,0,0,0,texture,0,ref crop);
        if(src!=IntPtr.Zero)
        {
            scale(context,(width+15)/16,(height+15)/16,1);
            transfer(context,stage,dst);
        }
        if(enqueue!=null)
        {
            int queued=enqueue(dxgi,done.SafeWaitHandle.DangerousGetHandle());
            // Some compatibility drivers only support a synchronous mapping.
            if(queued==unchecked((int)0x80004001))enqueue=null;
            else
            {
                Check(queued);
                if(!done.WaitOne(350))throw new TimeoutException("Истекло время ожидания DXGI.");
            }
        }
        valid=true;
    }
    bool DesktopFrame()
    {
        FrameInfo info;
        IntPtr resource=IntPtr.Zero,texture=IntPtr.Zero;
        int hr=next(dup,valid?0u:60u,out info,out resource);
        bool changed=false;
        if (hr==unchecked((int)0x887A0027))
        {
            if (!valid) throw new TimeoutException("DXGI не вернул первый кадр.");
        }
        else
        {
            Check(hr);
            try
            {
                if (!valid || info.present!=0)
                {
                    texture=As(resource,"6f15aaf2-d208-4e89-9ab4-489535d34f9c"); // ID3D11Texture2D
                    Stage(texture);
                    changed=true;
                }
            }
            finally
            {
                Free(ref texture);Free(ref resource);Check(finish(dup));
            }
        }
        return changed;
    }
    bool Download(ScreenBuffer frame)
    {
        Mapping data;
        Check(map(context,stage,0,1,enqueue==null?0:0x100000,out data));
        try
        {
            int line=width*4;
            if (data.start==IntPtr.Zero || data.pitch<line || (long)data.pitch*height>Int32.MaxValue)
                throw new InvalidOperationException("Неверная ширина строки DXGI.");
            if(data.pitch==line) Copy(frame.Data,data.start,(UIntPtr)(height*line));
            else for(int y=0;y<height;y++)
                Copy(IntPtr.Add(frame.Data,y*line),IntPtr.Add(data.start,y*data.pitch),(UIntPtr)line);
            return true;
        }
        finally { unmap(context,stage,0); }
    }
    public void Dispose()
    {
        StopWindow();
        if (context!=IntPtr.Zero) Method<Clear>(context,110)(context);
        Free(ref shader);Free(ref srv);Free(ref uav);Free(ref src);Free(ref dst);Free(ref stage);
        Free(ref dup);Free(ref dxgi);Free(ref context);Free(ref device);
        done.Dispose();
        if(runtime){runtime=false;RoUninitialize();}
    }
}

sealed class DesktopReader : IDisposable
{
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr window,IntPtr dc);
    [DllImport("gdi32.dll",SetLastError=true)]
    static extern bool BitBlt(IntPtr dest,int x,int y,int w,int h,IntPtr src,int sx,int sy,uint flags);
    [DllImport("gdi32.dll",SetLastError=true)]
    static extern bool StretchBlt(IntPtr dest,int x,int y,int w,int h,IntPtr src,int sx,int sy,int sw,int sh,uint flags);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();

    readonly Rectangle area;
    readonly Action<string> status;
    readonly bool singleWindow;
    DesktopDuplication desktop;
    IntPtr screen;
    internal DesktopReader(Rectangle bounds,Size output,Action<string> message,StudioWindow window=null)
    {
        area=bounds;status=message;singleWindow=window!=null;
        try { desktop=new DesktopDuplication(area,output,window); }
        catch(Exception ex) { Fallback(ex); }
    }
    void Fallback(Exception ex)
    {
        // A window-only request must never silently become screen capture.
        if(singleWindow)throw new InvalidOperationException("Захват окна остановлен. Нужны Windows 10 2004 или новее и доступное окно. "+ex.Message);
        if(desktop!=null) { desktop.Dispose();desktop=null; }
        screen=GetDC(IntPtr.Zero);
        if (screen==IntPtr.Zero) throw new Win32Exception();
        status("Захват GDI · "+ex.GetBaseException().Message);
    }
    internal void Resume(long stamp)
    {
        if(singleWindow)desktop.IgnoreBefore(stamp);
    }
    internal bool Read(ScreenBuffer frame,bool refresh)
    {
        if (desktop!=null)
        {
            try { return desktop.Read(frame,refresh); }
            catch(Exception ex) { Fallback(ex); }
        }
        int w=frame.Width,h=frame.Height;
        const uint flags=0x40cc0020; // SRCCOPY | CAPTUREBLT
        bool ok=area.Width==w && area.Height==h
            ? BitBlt(frame.Dc,0,0,w,h,screen,area.X,area.Y,flags)
            : StretchBlt(frame.Dc,0,0,w,h,screen,area.X,area.Y,area.Width,area.Height,flags);
        if(!ok || !GdiFlush()) throw new Win32Exception();
        return true;
    }
    public void Dispose()
    {
        if (desktop!=null) desktop.Dispose();
        if (screen!=IntPtr.Zero) ReleaseDC(IntPtr.Zero,screen);
    }
}
