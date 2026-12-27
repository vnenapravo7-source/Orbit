using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Diagnostics;
using System.Threading;

// Direct3D 11 hardware or Windows WARP. Each instance has one private immediate context,
// used serially by the preview worker. No camera access or persistent storage here.
sealed class GpuEnhance : IDisposable
{
    // GDI+ BGRA bytes stay in their original order through the RGBA texture.
    const string Code = @"
Texture2D<float4> video : register(t0);
RWTexture2D<unorm float4> result : register(u0);
[numthreads(16,16,1)]
void Enhance(uint3 id : SV_DispatchThreadID)
{
    uint width, height;
    video.GetDimensions(width,height);
    if(id.x >= width || id.y >= height) return;
    int2 at = int2(id.xy);
    float3 c = video.Load(int3(at,0)).rgb;
    float3 sum = c * 2.0;
    float3 mean = 0.0;
    float weights = 2.0;
    for(int j=-1;j<=1;j++)
    for(int i=-1;i<=1;i++)
    {
        int2 p = clamp(at+int2(i,j), int2(0,0), int2(width-1,height-1));
        float3 v = video.Load(int3(p,0)).rgb;
        float3 delta = v-c;
        float w = 1.0 / (1.0 + 100.0*dot(delta,delta));
        sum += w*v;
        weights += w;
        mean += v;
    }
    float3 clean = sum/weights;
    float3 edge = clamp(clean-mean/9.0,-0.1,0.1);
    // BGRA luminance, shadow recovery with protected highlights and vibrance.
    float y = dot(clean,float3(.0722,.7152,.2126));
    float3 lit = clean + .38 * clean * (1-clean) * (1-y);
    float3 chroma = clean - y;
    float vibrance = .18 * (1-saturate(length(chroma)*2));
    result[id.xy] = float4(saturate((lit-.5)*1.06 + .5 + vibrance*chroma + .55*edge),1);
}";
    [StructLayout(LayoutKind.Sequential)]
    struct Texture
    {
        public int width, height, levels, array, format, samples, quality, usage, bind, cpu, misc;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct MapInfo
    {
        public IntPtr pointer;
        public int pitch, depth;
    }

    [DllImport("d3d11.dll")]
    static extern int D3D11CreateDevice(IntPtr adapter, int type, IntPtr software, uint flags, IntPtr levels,
                                        uint count, uint sdk, out IntPtr device, out int level, out IntPtr immediate);
    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    static extern int D3DCompile(byte[] source, UIntPtr length, string name, IntPtr macros, IntPtr include,
                                 string entry, string profile, uint flags, uint flags2, out IntPtr code,
                                 out IntPtr error);
    [DllImport("kernel32.dll", EntryPoint = "RtlMoveMemory")]
    static extern void Copy(IntPtr destination, IntPtr source, UIntPtr bytes);
    delegate IntPtr BlobPtr(IntPtr blob);
    delegate UIntPtr BlobLength(IntPtr blob);
    delegate int MakeShader(IntPtr self, IntPtr code, UIntPtr length, IntPtr linkage, out IntPtr shader);
    delegate int MakeTexture(IntPtr self, ref Texture desc, IntPtr data, out IntPtr texture);
    delegate int MakeView(IntPtr self, IntPtr resource, IntPtr desc, out IntPtr view);
    delegate void SetShader(IntPtr self, IntPtr shader, IntPtr classes, int count);
    delegate void SetResources(IntPtr self, int slot, int count, ref IntPtr input);
    delegate void SetOutputs(IntPtr self, int slot, int count, ref IntPtr output, IntPtr counts);
    delegate void Upload(IntPtr self, IntPtr texture, int level, IntPtr box, IntPtr data, int pitch, int depth);
    delegate void Dispatch(IntPtr self, int x, int y, int z);
    delegate void Transfer(IntPtr self, IntPtr dest, IntPtr from);
    delegate int Map(IntPtr self, IntPtr texture, int subresource, int mode, int flags, out MapInfo info);
    delegate void Unmap(IntPtr self, IntPtr texture, int subresource);
    delegate void Clear(IntPtr self);

    IntPtr device, context, shader, input, output, stage, srv, uav;
    int width, height;
    Upload upload;
    Dispatch dispatch;
    Transfer transfer;
    Map map;
    Unmap unmap;
    static T Method<T>(IntPtr obj, int slot)
        where T : class
    {
        IntPtr address = Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj), slot * IntPtr.Size);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(address, typeof(T));
    }
    static void Release(ref IntPtr p)
    {
        if (p == IntPtr.Zero)
            return;
        Marshal.Release(p);
        p = IntPtr.Zero;
    }
    internal GpuEnhance(bool cpu = false)
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            throw new PlatformNotSupportedException("Нужны Windows и Direct3D 11.");
        IntPtr code = IntPtr.Zero, error = IntPtr.Zero;
        try
        {
            int feature;
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(IntPtr.Zero, cpu ? 5 : 1, IntPtr.Zero, 0, IntPtr.Zero, 0, 7, out device,
                                                          out feature, out context));
            if (feature < 0xb000)
                throw new NotSupportedException("Требуется Direct3D 11, уровень 11.0.");
            byte[] source = Encoding.ASCII.GetBytes(Code);
            int hr = D3DCompile(source, (UIntPtr)source.Length, null, IntPtr.Zero, IntPtr.Zero, "Enhance", "cs_5_0", 0,
                                0, out code, out error);
            if (hr < 0 && error != IntPtr.Zero)
                throw new InvalidOperationException(Marshal.PtrToStringAnsi(Method<BlobPtr>(error, 3)(error)));
            Marshal.ThrowExceptionForHR(hr);
            Marshal.ThrowExceptionForHR(Method<MakeShader>(device, 18)(
                device, Method<BlobPtr>(code, 3)(code), Method<BlobLength>(code, 4)(code), IntPtr.Zero, out shader));
            upload = Method<Upload>(context, 48);
            dispatch = Method<Dispatch>(context, 41);
            transfer = Method<Transfer>(context, 47);
            map = Method<Map>(context, 14);
            unmap = Method<Unmap>(context, 15);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Release(ref error);
            Release(ref code);
        }
    }
    void Allocate(int w, int h)
    {
        if (width == w && height == h)
            return;
        if (w < 1 || h < 1 || (long)w * h > 9000000)
            throw new NotSupportedException("Для фильтра требуется кадр до 9 Мп.");
        FreeFrames();
        var desc = new Texture { width = w, height = h, levels = 1, array = 1, format = 28, samples = 1, bind = 8 };
        var create = Method<MakeTexture>(device, 5);
        Marshal.ThrowExceptionForHR(create(device, ref desc, IntPtr.Zero, out input));
        desc.bind = 128;
        Marshal.ThrowExceptionForHR(create(device, ref desc, IntPtr.Zero, out output));
        desc.bind = 0;
        desc.usage = 3;
        desc.cpu = 0x20000;
        Marshal.ThrowExceptionForHR(create(device, ref desc, IntPtr.Zero, out stage));
        Marshal.ThrowExceptionForHR(Method<MakeView>(device, 7)(device, input, IntPtr.Zero, out srv));
        Marshal.ThrowExceptionForHR(Method<MakeView>(device, 8)(device, output, IntPtr.Zero, out uav));
        Method<SetShader>(context, 69)(context, shader, IntPtr.Zero, 0);
        Method<SetResources>(context, 67)(context, 0, 1, ref srv);
        Method<SetOutputs>(context, 68)(context, 0, 1, ref uav, IntPtr.Zero);
        width = w;
        height = h;
    }
    internal void Apply(Bitmap image)
    {
        if (context == IntPtr.Zero)
            throw new ObjectDisposedException("GPU");
        Allocate(image.Width, image.Height);
        var bits = image.LockBits(new Rectangle(Point.Empty, image.Size), ImageLockMode.ReadWrite,
                                  PixelFormat.Format32bppArgb);
        try
        {
            if (bits.Stride < width * 4)
                throw new NotSupportedException("Неподдерживаемая развёртка кадра.");
            upload(context, input, 0, IntPtr.Zero, bits.Scan0, bits.Stride, 0);
            dispatch(context, (width + 15) / 16, (height + 15) / 16, 1);
            transfer(context, stage, output);
            var time = Stopwatch.StartNew();
            MapInfo view;
            while (true)
            {
                int hr = map(context, stage, 0, 1, 0x100000, out view);
                if (hr != unchecked((int)0x887A000A))
                {
                    Marshal.ThrowExceptionForHR(hr);
                    break;
                }
                if (time.ElapsedMilliseconds >= 350)
                    throw new TimeoutException("Видеокарта не ответила за 350 мс.");
                Thread.Sleep(1);
            }
            try
            {
                if (view.pointer == IntPtr.Zero || view.pitch < width * 4)
                    throw new InvalidOperationException("Пустой ответ GPU.");
                for (int y = 0; y < height; y++)
                    Copy(IntPtr.Add(bits.Scan0, y * bits.Stride), IntPtr.Add(view.pointer, y * view.pitch),
                         (UIntPtr)(width * 4));
            }
            finally
            {
                unmap(context, stage, 0);
            }
        }
        finally
        {
            image.UnlockBits(bits);
        }
    }
    void FreeFrames()
    {
        if (context != IntPtr.Zero)
            Method<Clear>(context, 110)(context);
        Release(ref srv);
        Release(ref uav);
        Release(ref input);
        Release(ref output);
        Release(ref stage);
        width = height = 0;
    }
    public void Dispose()
    {
        FreeFrames();
        Release(ref shader);
        Release(ref context);
        Release(ref device);
    }
}
