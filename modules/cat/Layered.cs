using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

// One reusable top-down BGRA surface. The desktop compositor blends subpixel
// coverage itself. Never call SetLayeredWindowAttributes on this HWND.
internal sealed class Layered : IDisposable
{
    [StructLayout(LayoutKind.Sequential)] struct Info
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, Bits;
        public uint Compression, ImageSize, XPixels, YPixels, Colors, Important;
    }
    [StructLayout(LayoutKind.Sequential, Pack=1)] struct Blend
    {
        public byte Operation, Flags, Alpha, Format;
    }
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc,ref Info info,uint usage,out IntPtr bits,IntPtr map,uint offset);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc,IntPtr bmp);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr bmp);
    [DllImport("user32.dll",SetLastError=true)]
    static extern bool UpdateLayeredWindow(IntPtr window,IntPtr display,ref Point pos,ref Size size,IntPtr memory,ref Point source,uint key,ref Blend blend,uint flags);
    IntPtr memory,handle,original;
    public Bitmap Frame {get;private set;}
    public Layered(Size size)
    {
        memory=CreateCompatibleDC(IntPtr.Zero);
        Info info=new Info{Size=(uint)Marshal.SizeOf(typeof(Info)),Width=size.Width, Height=-size.Height,Planes=1,Bits=32};
        try
        {
            IntPtr buf;
            handle=CreateDIBSection(memory,ref info,0,out buf,IntPtr.Zero,0);
            if(memory==IntPtr.Zero || handle==IntPtr.Zero || buf==IntPtr.Zero)throw new InvalidOperationException("Не удалось создать прозрачное окно");
            original=SelectObject(memory,handle);
            if(original==IntPtr.Zero || original==new IntPtr(-1))throw new InvalidOperationException("Не удалось выбрать поверхность окна");
            Frame=new Bitmap(size.Width,size.Height,size.Width*4,PixelFormat.Format32bppPArgb,buf);
        }
        catch{Dispose();throw;}
    }
    public void Show(IntPtr window,Point pos,int alpha)
    {
        var zero=Point.Empty;
        var size=Frame.Size;
        var blend=new Blend{Alpha=(byte)(alpha*255/100),Format=1};
        if(!UpdateLayeredWindow(window,IntPtr.Zero,ref pos,ref size,memory,ref zero,0,ref blend,2))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
    public void Dispose()
    {
        if(Frame!=null){Frame.Dispose();Frame=null;}
        if(original!=IntPtr.Zero){SelectObject(memory,original);original=IntPtr.Zero;}
        if(handle!=IntPtr.Zero){DeleteObject(handle);handle=IntPtr.Zero;}
        if(memory!=IntPtr.Zero){DeleteDC(memory);memory=IntPtr.Zero;}
    }
}
