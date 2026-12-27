using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// An explicitly selected top-level window. Titles live only in the open
// selector. A stale selection cannot be applied to a different process.
sealed class StudioWindow
{
    internal readonly IntPtr Handle;
    readonly uint process,thread;
    readonly string title;
    [StructLayout(LayoutKind.Sequential)] struct Bounds {internal int X,Y,Right,Bottom;}
    delegate bool Visit(IntPtr hwnd,IntPtr data);
    [DllImport("user32.dll",SetLastError=true)]static extern bool EnumWindows(Visit callback,IntPtr data);
    [DllImport("user32.dll")]static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")]static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]static extern int GetWindowText(IntPtr hwnd,StringBuilder text,int count);
    [DllImport("user32.dll")]static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    [DllImport("user32.dll")]static extern bool GetWindowRect(IntPtr hwnd,out Bounds rect);
    [DllImport("user32.dll")]static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")]static extern IntPtr GetAncestor(IntPtr hwnd,int flag);
    [DllImport("kernel32.dll")]static extern uint GetCurrentProcessId();
    [DllImport("dwmapi.dll")]static extern int DwmGetWindowAttribute(IntPtr hwnd,int key,out int value,int bytes);
    [DllImport("dwmapi.dll")]static extern int DwmGetWindowAttribute(IntPtr hwnd,int key,out Bounds rect,int bytes);
    StudioWindow(IntPtr hwnd,uint pid,uint tid,string label)
    {
        Handle=hwnd;process=pid;thread=tid;title=label;
    }
    public override string ToString(){return title;}
    internal static List<StudioWindow> List()
    {
        var items=new List<StudioWindow>();
        if(Environment.OSVersion.Platform!=PlatformID.Win32NT)return items;
        uint self=GetCurrentProcessId();
        var caption=new StringBuilder(240);
        Visit add=delegate(IntPtr hwnd,IntPtr ignored){
            uint pid;
            uint tid=GetWindowThreadProcessId(hwnd,out pid);
            if(tid==0 || pid==0 || pid==self || !IsWindowVisible(hwnd) || IsIconic(hwnd))return true;
            int cloak;
            if(DwmGetWindowAttribute(hwnd,14,out cloak,4)>=0 && cloak!=0)return true;
            if(GetWindowText(hwnd,caption,caption.Capacity)<1)return true;
            string name=caption.ToString().Replace('\r',' ').Replace('\n',' ').Trim();
            if(name.Length==0)return true;
            Bounds box;
            if(!GetWindowRect(hwnd,out box) || box.Right-box.X<16 || box.Bottom-box.Y<16)return true;
            items.Add(new StudioWindow(hwnd,pid,tid,name));
            return true;
        };
        if(!EnumWindows(add,IntPtr.Zero))throw new Win32Exception();
        return items;
    }
    internal void Validate()
    {
        uint pid;
        if(GetWindowThreadProcessId(Handle,out pid)!=thread || pid!=process ||
            !IsWindowVisible(Handle) || IsIconic(Handle))
            throw new InvalidOperationException("Окно закрыто или свёрнуто.");
    }
    internal Rectangle Area()
    {
        Validate();
        Bounds b;
        if(DwmGetWindowAttribute(Handle,9,out b,16)<0 && !GetWindowRect(Handle,out b))
            throw new InvalidOperationException("У окна нет доступной области.");
        return Rectangle.FromLTRB(b.X,b.Y,b.Right,b.Bottom);
    }
    internal bool Owns(Point cursor)
    {
        return GetAncestor(WindowFromPoint(cursor),2)==Handle;
    }
    internal static Point Map(Point p,Rectangle area,Size target,bool fit)
    {
        if(!area.Contains(p) || target.Width<1 || target.Height<1)return new Point(-1,-1);
        double x=target.Width/(double)area.Width,y=target.Height/(double)area.Height;
        if(fit)x=y=Math.Min(x,y);
        return new Point(Math.Min(target.Width-1,(int)((p.X-area.X)*x+(target.Width-area.Width*x)*.5)),
                         Math.Min(target.Height-1,(int)((p.Y-area.Y)*y+(target.Height-area.Height*y)*.5)));
    }
}

// Windows.Graphics.Capture. All WinRT objects are created, consumed and
// released on the same MTA. Only this HWND is captured. No GDI fallback.
sealed partial class DesktopDuplication
{
    [StructLayout(LayoutKind.Sequential)] struct CaptureSize
    {
        internal int Width,Height;
        internal void Validate()
        {
            if(Width<1 || Height<1 || Width>16384 || Height>16384 || (long)Width*Height>16777216)
                throw new InvalidOperationException("Проверьте размер окна. Максимум 16 Мп.");
        }
    }
    [DllImport("combase.dll",ExactSpelling=true)]static extern int RoInitialize(int mode);
    [DllImport("combase.dll",ExactSpelling=true)]static extern void RoUninitialize();
    [DllImport("combase.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    static extern int WindowsCreateString(string name,int length,out IntPtr text);
    [DllImport("combase.dll",ExactSpelling=true)]static extern int WindowsDeleteString(IntPtr text);
    [DllImport("combase.dll",ExactSpelling=true)]
    static extern int RoGetActivationFactory(IntPtr name,ref Guid iid,out IntPtr factory);
    [DllImport("d3d11.dll",ExactSpelling=true)]
    static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr input,out IntPtr output);
    delegate int MakeItem(IntPtr self,IntPtr hwnd,ref Guid iid,out IntPtr item);
    delegate int Resource(IntPtr self,ref Guid iid,out IntPtr output);
    delegate int SetBoolean(IntPtr self,byte value);
    delegate int TakeObject(IntPtr self,out IntPtr value);
    delegate int Dimensions(IntPtr self,out CaptureSize value);
    delegate int Timestamp(IntPtr self,out long value);
    delegate int MakePool(IntPtr self,IntPtr graphics,int format,int count,CaptureSize size,out IntPtr pool);
    delegate int ResizePool(IntPtr self,IntPtr graphics,int format,int count,CaptureSize size);
    delegate int MakeSession(IntPtr self,IntPtr item,out IntPtr session);
    delegate int ProtectContext(IntPtr self,int value);
    delegate void TextureDescription(IntPtr self,out Texture desc);
    StudioWindow selected;
    CaptureSize itemSize;
    IntPtr item,pool,session,graphics;
    bool runtime;
    long after;
    TakeObject take;
    static IntPtr Factory(string name,string id)
    {
        IntPtr text=IntPtr.Zero,value;
        var iid=new Guid(id);
        Check(WindowsCreateString(name,name.Length,out text));
        try{Check(RoGetActivationFactory(text,ref iid,out value));return value;}
        finally{WindowsDeleteString(text);}
    }
    static void Close(ref IntPtr handle)
    {
        if(handle==IntPtr.Zero)return;
        IntPtr close=IntPtr.Zero;
        try
        {
            var id=new Guid("30d5a829-7fa4-4026-83bb-d75bae4ea99e"); // IClosable
            int hr=Marshal.QueryInterface(handle,ref id,out close);
            if(hr>=0)hr=Method<End>(close,6)(close);
            if(hr<0 && hr!=unchecked((int)0x80000013))Trace.WriteLine("Capture Close "+hr.ToString("X8"));
        }
        finally{Free(ref close);Free(ref handle);}
    }
    void StartWindow(StudioWindow window)
    {
        window.Validate();
        selected=window;
        Check(RoInitialize(1));runtime=true;
        IntPtr factory=IntPtr.Zero,cursor=IntPtr.Zero,interop=IntPtr.Zero,device1=IntPtr.Zero;
        IntPtr protect=IntPtr.Zero;
        try
        {
            // IGraphicsCaptureItemInterop inherits IUnknown. WinRT interfaces
            // below inherit IInspectable and start at slot 6.
            factory=Factory("Windows.Graphics.Capture.GraphicsCaptureItem","3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
            var iid=new Guid("79c3f95b-31f7-4ec2-a464-632ef5d30760");
            Check(Method<MakeItem>(factory,3)(factory,window.Handle,ref iid,out item));
            Free(ref factory);
            Check(Method<Dimensions>(item,7)(item,out itemSize));
            itemSize.Validate();
            int level;
            Check(D3D11CreateDevice(IntPtr.Zero,1,IntPtr.Zero,0x20,IntPtr.Zero,0,7,out device,out level,out context));
            protect=As(context,"9b7e4e00-342c-4106-a19f-4f2704f689f0"); // ID3D11Multithread
            Method<ProtectContext>(protect,5)(protect,1);
            device1=As(device,"54ec77fa-1377-44e6-8c32-88fd5f44c84c"); // IDXGIDevice
            Check(CreateDirect3D11DeviceFromDXGIDevice(device1,out interop));
            graphics=As(interop,"a37624ab-8d5f-4650-9d3e-9eae3d9bc670");
            factory=Factory("Windows.Graphics.Capture.Direct3D11CaptureFramePool","589b103f-6bbc-5df5-a991-02e28b3b66d5");
            Check(Method<MakePool>(factory,6)(factory,graphics,87,2,itemSize,out pool));
            take=Method<TakeObject>(pool,7);
            Check(Method<MakeSession>(pool,10)(pool,item,out session));
            cursor=As(session,"2c39ae40-7d2e-5044-804e-8b6799d4cf9e");
            Check(Method<SetBoolean>(cursor,7)(cursor,0)); // cursor remains editable
            window.Validate();
            Check(Method<End>(session,6)(session));
        }
        finally
        {
            Free(ref cursor);Free(ref factory);Free(ref protect);Free(ref interop);Free(ref device1);
        }
    }
    internal void IgnoreBefore(long stamp)
    {
        // WGC timestamps and Stopwatch use QPC. Never emit a queued frame
        // originating before the first active interval or while paused.
        after=(long)Math.Ceiling(stamp*(10000000.0/Stopwatch.Frequency));
        // A refresh after warm-up or resume must wait for a new WGC frame.
        // Otherwise an empty pool would cause Read(refresh:true) to copy the
        // last staging texture even though its timestamp predates this run.
        valid=false;
    }
    bool WindowFrame()
    {
        selected.Validate();
        long entered=Stopwatch.GetTimestamp();
        do
        {
            IntPtr frame=IntPtr.Zero,surface=IntPtr.Zero,access=IntPtr.Zero,texture=IntPtr.Zero;
            try
            {
                Check(take(pool,out frame));
                if(frame!=IntPtr.Zero)
                {
                    // Drain one obsolete frame at most. A two-buffer pool
                    // bounds both memory and the age of a pending sample.
                    IntPtr recent;
                    Check(take(pool,out recent));
                    if(recent!=IntPtr.Zero){Close(ref frame);frame=recent;}
                    CaptureSize size;
                    Check(Method<Dimensions>(frame,8)(frame,out size));
                    size.Validate();
                    if(size.Width!=itemSize.Width || size.Height!=itemSize.Height)
                    {
                        Close(ref frame);
                        Check(Method<ResizePool>(pool,6)(pool,graphics,87,2,size));
                        ResizeInput(size.Width,size.Height);
                        itemSize=size;
                    }
                    else
                    {
                        long stamp;
                        Check(Method<Timestamp>(frame,7)(frame,out stamp));
                        if(stamp>=after)
                        {
                            Check(Method<TakeObject>(frame,6)(frame,out surface));
                            access=As(surface,"a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
                            var iid=new Guid("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
                            Check(Method<Resource>(access,3)(access,ref iid,out texture));
                            Texture desc;
                            Method<TextureDescription>(texture,10)(texture,out desc);
                            if(desc.width<size.Width || desc.height<size.Height || desc.format!=87 || desc.samples!=1)
                                throw new InvalidOperationException("Изменился формат окна.");
                            crop=new Box{right=size.Width,bottom=size.Height,back=1};
                            Stage(texture);
                            return true;
                        }
                    }
                }
            }
            finally{Free(ref texture);Free(ref access);Free(ref surface);Close(ref frame);}
            if(valid)return false;
            Thread.Sleep(3);
        }while(Stopwatch.GetTimestamp()-entered<2*Stopwatch.Frequency);
        throw new TimeoutException("Окно не передаёт изображение.");
    }
    void StopWindow()
    {
        Close(ref session);
        Close(ref pool);
        Free(ref item);
        Close(ref graphics);
    }
}
