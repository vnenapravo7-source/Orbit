using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

// Direct3D 11 hardware. Each instance has one private immediate context,
// used serially by the preview worker. No camera access or persistent storage here.
sealed partial class GpuEnhance : IDisposable
{
    // GDI+ BGRA bytes stay in their original order through the RGBA texture.
    const string Code = @"
Texture2D<float4> video : register(t0);
Texture2D<float> matte : register(t1);
Texture2D<float4> background : register(t2);
Texture2D<float4> history : register(t3);
Texture2D<float4> pyramid : register(t4);
Texture2D<float4> defocus : register(t5);
Texture2D<float> depthImage : register(t6);
Texture2D<float4> backdropAverage : register(t7);
SamplerState edgeClamp : register(s0);
RWTexture2D<unorm float4> result : register(u0);
RWTexture2D<unorm float4> accumulated : register(u1);
RWTexture2D<float4> sourceBlur : register(u2);
cbuffer Settings : register(b0)
{
    float4 levels;
    float4 detail;
    float4 stages;
    float4 neutral;
    float4 motion;
    float4 flags;
};
// Premultiplied background samples. Generating mip levels for the raw video
// would spread foreground colours over the wall around the subject.
float4 backgroundTap(float2 uv,float2 e)
{
    float a = matte.SampleLevel(edgeClamp,uv,0);
    // A bilinear tap can cover foreground texels even if its centre is
    // transparent. Check both diagonals before feeding the blur pyramid.
    float hi = max(max(matte.SampleLevel(edgeClamp,uv-e,0),matte.SampleLevel(edgeClamp,uv+e,0)),
                   max(matte.SampleLevel(edgeClamp,uv+float2(-e.x,e.y),0),
                       matte.SampleLevel(edgeClamp,uv+float2(e.x,-e.y),0)));
    float v = saturate(1.0-max(3.0*a,1.8*hi));
    // Keep sparse support representable through the FP16 pyramid.
    float support = v*v + (a<1.0 ? 1.0/4096.0 : 0.0);
    return float4(video.SampleLevel(edgeClamp,uv,0).rgb,1.0)*support;
}
[numthreads(16,16,1)]
void PrepareBackground(uint3 id : SV_DispatchThreadID)
{
    uint width,height;
    video.GetDimensions(width,height);
    // Centre every tap between a 2x2 group of camera pixels, even for
    // odd image sizes. Rescaling the grid to the rounded dimensions here
    // can alias a one-pixel checkerboard into broad dark/bright bands.
    float2 d=1.0/float2(width,height);
    float2 e=.5*d;
    if(id.x>=(width+3)/4 || id.y>=(height+3)/4)return;
    float2 uv=(float2(id.xy)*4.0+2.0)*d;
    sourceBlur[id.xy]=.25*(backgroundTap(uv+d,e)+backgroundTap(uv-d,e)+
        backgroundTap(uv+float2(d.x,-d.y),e)+backgroundTap(uv+float2(-d.x,d.y),e));
}
// Do not treat the support floor of a semitransparent foreground
// as enough evidence to paint its colour back into the backdrop.
static const float minimumSupport = .00075;
// A 1 x 1 mip can discard an entire edge column when a 3 x 3
// mip shrinks. Average the trusted samples on a slightly finer level
// instead. The loop stays at most 16 x 16 samples per frame.
[numthreads(1,1,1)]
void ReduceBackground(uint3 id : SV_DispatchThreadID)
{
    uint width,height;
    pyramid.GetDimensions(width,height);
    uint level=0;
    while(max(width,height)>16)
    {
        width=max(1,width/2);
        height=max(1,height/2);
        level++;
    }
    float4 total=0;
    for(uint y=0;y<height;y++)
    for(uint x=0;x<width;x++)
    {
        float4 value=pyramid.Load(int3(x,y,level));
        if(value.a>=minimumSupport)total+=value;
    }
    sourceBlur[id.xy]=total.a>0?float4(total.rgb/total.a,1):float4(0,0,0,0);
}
// The previous four corners produced paired edges and bright rings on
// high-contrast backgrounds. Filter the reduced mip pyramid with a centred
// binomial kernel. Colour and support must stay premultiplied until display.
float4 blurAt(float2 uv, float2 dim, float sigma)
{
    float2 d = sigma*1.18/dim;
    float lod = max(0.0,log2(max(1.0,sigma*.25)));
    float4 value = 4.0*pyramid.SampleLevel(edgeClamp,uv,lod);
    value += 2.0*(pyramid.SampleLevel(edgeClamp,uv+float2(d.x,0),lod)+
                  pyramid.SampleLevel(edgeClamp,uv-float2(d.x,0),lod)+
                  pyramid.SampleLevel(edgeClamp,uv+float2(0,d.y),lod)+
                  pyramid.SampleLevel(edgeClamp,uv-float2(0,d.y),lod));
    value += pyramid.SampleLevel(edgeClamp,uv+d,lod)+pyramid.SampleLevel(edgeClamp,uv-d,lod)+
             pyramid.SampleLevel(edgeClamp,uv+float2(-d.x,d.y),lod)+
             pyramid.SampleLevel(edgeClamp,uv+float2(d.x,-d.y),lod);
    return value*(1.0/16.0);
}
[numthreads(16,16,1)]
void SmoothBackground(uint3 id : SV_DispatchThreadID)
{
    uint width,height;
    video.GetDimensions(width,height);
    uint2 grid = (uint2(width,height)+3)/4;
    if(id.x>=grid.x || id.y>=grid.y)return;
    float2 dim = 4.0*float2(grid);
    float2 uv = (float2(id.xy)+.5)/float2(grid);
    float4 value = blurAt(uv,dim,stages.z);
    if(flags.z>0)
    {
        float amount = flags.z * depthImage.SampleLevel(edgeClamp,uv,0);
        float4 farSample = blurAt(uv,dim,max(2.6*stages.z,dim.y/29.0));
        if(farSample.a>=minimumSupport && value.a>=minimumSupport)
            value.rgb = lerp(value.rgb,farSample.rgb*(value.a/farSample.a),amount);
        else if(value.a<minimumSupport && amount>0)value=farSample;
    }
    if(flags.y>0 || value.a<minimumSupport)
    {
        // Fill holes in a narrow kernel from the whole background before
        // upsampling. Leave the image alone if no real background exists.
        float4 avg = backdropAverage.Load(int3(0,0,0));
        if(avg.a>=minimumSupport)
        {
            if(value.a<=.000001)value=avg*minimumSupport;
            else
            {
                float3 base = avg.rgb/avg.a;
                float mixAmount = flags.y;
                if(value.a<minimumSupport)
                {
                    float3 difference = abs(value.rgb/value.a-base);
                    float d = max(difference.x,max(difference.y,difference.z));
                    mixAmount = max(mixAmount,saturate((255.0*d-8.0)/24.0));
                    value=float4(lerp(value.rgb/value.a,base,mixAmount),1.0)*minimumSupport;
                }
                else value.rgb = lerp(value.rgb,base*value.a,mixAmount);
            }
        }
    }
    sourceBlur[id.xy] = value;
}
float luminance(float3 c)
{
    return dot(c,float3(.07421875,.71484375,.2109375));
}
float3 tone(float3 c)
{
    if(stages.x<.5) return c;
    float y=luminance(c);
    float light=levels.x*y/(1.0+(levels.x-1.0)*y);
    light+=2.0*light*(1.0-light)*lerp(detail.x,detail.y,y);
    float adjusted=(light-.5)*levels.y+.5;
    float high=max(adjusted-.76,0);
    if(neutral.w>.5)adjusted+=high/(1+.65*high)-high;
    float sat=levels.y*levels.z;
    // Values are stored in B,G,R order, matching the DirectShow bitmap.
    float skin=0;
    if(flags.x>.5)
    {
        float warmth=c.z-c.x+y*(neutral.z-neutral.x);
        skin=saturate((c.z-c.y)*85-1)*saturate((c.y-c.x)*85+1)*
             saturate((warmth-.045)*28)*saturate((.67-warmth)*16)*saturate(c.x*32);
    }
    sat=lerp(sat,min(sat,1.05),skin);
    return adjusted+(c-y)*sat+y*neutral.xyz*(1.0-.685*skin)+light*levels.w*float3(-1,0,1);
}
[numthreads(16,16,1)]
void Enhance(uint3 id : SV_DispatchThreadID)
{
    uint width, height;
    video.GetDimensions(width,height);
    if(id.x >= width || id.y >= height) return;
    int2 at = int2(id.xy);
    float2 dim = float2(width,height);
    float2 uv = (float2(at)+.5)/dim;
    float3 c=video.Load(int3(at,0)).rgb;
    if(stages.w>0)
    {
        if(motion.x>.5)
        {
            float3 before=history.Load(int3(at,0)).rgb;
            float3 delta=abs(before-c);
            float diff=max(max(delta.x,delta.y),delta.z);
            float t=saturate(2.0*diff/motion.y-1.0);
            c=lerp(c,before,stages.w*(1.0-t*t*(3.0-2.0*t)));
        }
        // Never feed user effects, blur or a composited background into
        // subsequent frames. Stationary areas retain only sensor history.
        accumulated[id.xy]=float4(c,1);
    }
    float edge=0;
    if(stages.x>.5 && motion.w<1.5 && (detail.z>0 || detail.w>0))
    {
        float3 sum=c*2.0;
        float3 mean=0.0;
        float weights=2.0;
        float total=0.0;
        float highest=0.0;
        float luma=luminance(c);
        for(int j=-1;j<=1;j++)
        for(int i=-1;i<=1;i++)
        {
            if(motion.w>.5 && i!=0 && j!=0)continue;
            int2 p=clamp(at+int2(i,j),int2(0,0),int2(width-1,height-1));
            float3 v=video.Load(int3(p,0)).rgb;
            float3 delta=v-c;
            float w=1.0/(1.0+120.0*dot(delta,delta));
            sum+=w*v;
            weights+=w;
            mean+=v;
            total+=1;
            highest=max(highest,abs(luminance(v)-luma));
        }
        // Keep the temporal result on textured but stationary areas.
        c=lerp(c,sum/weights,detail.z*(1.0-.7*stages.w));
        float d=luminance(c-mean/total);
        float support=saturate((.20-highest)*10.0);
        float amount=max(abs(d)-motion.z,0.0)*1.3;
        edge=clamp(amount*support*detail.w,0.0,.0353)*(d<0?-1.0:1.0);
    }
    float3 rgb=saturate(tone(c)+edge);
    float alpha = 1;
    if(stages.y>.5)
    {
        float a = matte.SampleLevel(edgeClamp,uv,0);
        if(stages.y<1.5)
        {
            alpha = a;
            if(a<=.5/255.0){alpha=0;rgb=0;}
        }
        else if(a<1)
        {
            float3 bg;
            if(stages.y>2.5) bg = background.Load(int3(at,0)).rgb;
            else
            {
                float2 extent = 4.0*ceil(dim*.25);
                float4 value = defocus.SampleLevel(edgeClamp,uv*dim/extent,0);
                bg = value.a>.000001 ? saturate(tone(value.rgb/value.a)) : rgb;
            }
            rgb = lerp(rgb,bg,1.0-a);
        }
    }
    result[id.xy] = float4(rgb,alpha);
}";
    [StructLayout(LayoutKind.Sequential)]
    struct Uniforms
    {
        public int bytes, usage, bind, cpu, misc, stride;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Texture
    {
        public int width, height, levels, array, format, samples, quality, usage, bind, cpu, misc;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Sampling
    {
        public int filter,u,v,w;
        public float bias;
        public int anisotropy,comparison;
        public float r,g,b,a,min,max;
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
    delegate int MakeSampler(IntPtr self,ref Sampling desc,out IntPtr sampler);
    delegate void GenerateMips(IntPtr self,IntPtr resource);
    delegate int MakeBuffer(IntPtr self,ref Uniforms desc,IntPtr data,out IntPtr buffer);
    delegate int Enqueue(IntPtr self,IntPtr signal);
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

    IntPtr device, context, shader, input, output, stage, srv, uav, constants, dxgi;
    IntPtr prepare,weighted,weightedIn,weightedOut;
    IntPtr reduce,average,averageIn,averageOut;
    IntPtr smooth,filtered,filteredIn,filteredOut,depthMap,depthView;
    byte[] previousDepth;
    int blurWidth,blurHeight;
    SetShader setShader;
    IntPtr sampler,mask,maskView,photo,photoView;
    readonly IntPtr[] history=new IntPtr[2],historyIn=new IntPtr[2],historyOut=new IntPtr[2];
    int matteSize,read;
    bool valid;
    SetResources setResource;
    SetOutputs setOutput;
    string photoPath;
    PersonMask lastMask;
    Backdrop kind;
    GenerateMips generate;
    readonly AutoResetEvent done = new AutoResetEvent(false);
    Enqueue enqueue;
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
    IntPtr Compile(string entry,string program=Code)
    {
        IntPtr code=IntPtr.Zero,error=IntPtr.Zero,compiled;
        try
        {
            byte[] source=Encoding.ASCII.GetBytes(program);
            int hr=D3DCompile(source,(UIntPtr)source.Length,null,IntPtr.Zero,IntPtr.Zero,entry,"cs_5_0",0,
                0,out code,out error);
            if(hr<0 && error!=IntPtr.Zero)
                throw new InvalidOperationException(Marshal.PtrToStringAnsi(Method<BlobPtr>(error,3)(error)));
            Marshal.ThrowExceptionForHR(hr);
            Marshal.ThrowExceptionForHR(Method<MakeShader>(device,18)(device,Method<BlobPtr>(code,3)(code),
                Method<BlobLength>(code,4)(code),IntPtr.Zero,out compiled));
            return compiled;
        }
        finally { Release(ref error);Release(ref code); }
    }
    internal readonly string AdapterName;
    internal GpuEnhance()
    {
        if (Environment.OSVersion.Platform != PlatformID.Win32NT)
            throw new PlatformNotSupportedException("Нужны Windows и Direct3D 11.");
        try
        {
            int feature;
            using(var adapter=new CameraAdapter())
            {
                bool selected=adapter.Handle!=IntPtr.Zero;
                int hr=D3D11CreateDevice(adapter.Handle,selected?0:1,IntPtr.Zero,0,IntPtr.Zero,0,7,
                    out device,out feature,out context);
                if(selected && (hr<0 || feature<0xb000))
                {
                    Release(ref context);Release(ref device);
                    selected=false;
                    hr=D3D11CreateDevice(IntPtr.Zero,1,IntPtr.Zero,0,IntPtr.Zero,0,7,
                        out device,out feature,out context);
                }
                Marshal.ThrowExceptionForHR(hr);
                AdapterName=selected?adapter.Name:"";
            }
            if (feature < 0xb000)
                throw new NotSupportedException("Требуется Direct3D 11, уровень 11.0.");
            shader=Compile("Enhance");
            setShader=Method<SetShader>(context,69);
            var iid=new Guid("05008617-fbfd-4051-a790-144884b4f6a9"); // IDXGIDevice2
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(device,ref iid,out dxgi));
            enqueue=Method<Enqueue>(dxgi,16);
            // D3D11_FILTER_MIN_MAG_MIP_LINEAR with clamp at all edges.
            var options=new Sampling{filter=0x15,u=3,v=3,w=3,anisotropy=1,comparison=1,max=32};
            Marshal.ThrowExceptionForHR(Method<MakeSampler>(device,23)(device,ref options,out sampler));
            generate=Method<GenerateMips>(context,54);
            setResource=Method<SetResources>(context,67);
            setOutput=Method<SetOutputs>(context,68);
            var uniformDesc=new Uniforms{bytes=96,bind=4};
            Marshal.ThrowExceptionForHR(Method<MakeBuffer>(device,3)(device,ref uniformDesc,IntPtr.Zero,out constants));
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
    }
    void ResizeMask(int side)
    {
        // Transitioning between RVM, MODNet and the compact segmenter
        // changes only the alpha texture. Keep video, photo and history.
        var desc=new Texture{width=side,height=side,levels=1,array=1,format=61,samples=1,bind=8};
        IntPtr texture=IntPtr.Zero,view=IntPtr.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(Method<MakeTexture>(device,5)(device,ref desc,IntPtr.Zero,out texture));
            Marshal.ThrowExceptionForHR(Method<MakeView>(device,7)(device,texture,IntPtr.Zero,out view));
            setResource(context,1,1,ref view);
            Release(ref maskView);Release(ref mask);
            mask=texture;maskView=view;texture=view=IntPtr.Zero;
            matteSize=side;lastMask=null;
        }
        finally { Release(ref view);Release(ref texture); }
    }
    void Allocate(int w,int h,Backdrop mode,int side)
    {
        if (width==w && height==h && mode==kind)
        {
            if(matteSize!=side && mode!=Backdrop.Off)ResizeMask(side);
            return;
        }
        if (w < 1 || h < 1 || (long)w * h > 9000000)
            throw new NotSupportedException("Для фильтра требуется кадр до 9 Мп.");
        FreeFrames();
        var desc = new Texture { width = w, height = h, levels = 1, array = 1, format = 28, samples = 1, bind = 8 };
        var create = Method<MakeTexture>(device, 5);
        kind=mode;matteSize=side;
        if(mode==Backdrop.Blur)
        {
            if(prepare==IntPtr.Zero)prepare=Compile("PrepareBackground");
            if(smooth==IntPtr.Zero)smooth=Compile("SmoothBackground");
            if(reduce==IntPtr.Zero)reduce=Compile("ReduceBackground");
            blurWidth=(w+3)/4;blurHeight=(h+3)/4;
            // DXGI_FORMAT_R16G16B16A16_FLOAT avoids quantisation when only
            // a small fraction of a cell contains background.
            var down=new Texture { width=blurWidth,height=blurHeight,levels=0,array=1,format=10,
                samples=1,bind=8|32|128,misc=1 };
            Marshal.ThrowExceptionForHR(create(device,ref down,IntPtr.Zero,out weighted));
            Marshal.ThrowExceptionForHR(Method<MakeView>(device,7)(device,weighted,IntPtr.Zero,out weightedIn));
            Marshal.ThrowExceptionForHR(Method<MakeView>(device,8)(device,weighted,IntPtr.Zero,out weightedOut));
            down.levels=1;down.bind=8|128;down.misc=0;
            Marshal.ThrowExceptionForHR(create(device,ref down,IntPtr.Zero,out filtered));
            Marshal.ThrowExceptionForHR(Method<MakeView>(device,7)(device,filtered,IntPtr.Zero,out filteredIn));
            Marshal.ThrowExceptionForHR(Method<MakeView>(device,8)(device,filtered,IntPtr.Zero,out filteredOut));
            down.width=down.height=1;
            down.format=2;
            Marshal.ThrowExceptionForHR(create(device,ref down,IntPtr.Zero,out average));
            Marshal.ThrowExceptionForHR(Method<MakeView>(device,7)(device,average,IntPtr.Zero,out averageIn));
            Marshal.ThrowExceptionForHR(Method<MakeView>(device,8)(device,average,IntPtr.Zero,out averageOut));
        }
        Marshal.ThrowExceptionForHR(create(device, ref desc, IntPtr.Zero, out input));
        desc.bind=8|128;desc.levels=1;desc.misc=0;
        Marshal.ThrowExceptionForHR(create(device, ref desc, IntPtr.Zero, out output));
        desc.bind = 0;
        desc.usage = 3;
        desc.cpu = 0x20000;
        Marshal.ThrowExceptionForHR(create(device, ref desc, IntPtr.Zero, out stage));
        Marshal.ThrowExceptionForHR(Method<MakeView>(device, 7)(device, input, IntPtr.Zero, out srv));
        Marshal.ThrowExceptionForHR(Method<MakeView>(device, 8)(device, output, IntPtr.Zero, out uav));
        setShader(context,shader,IntPtr.Zero,0);
        Method<SetResources>(context, 71)(context,0,1,ref constants);
        Method<SetResources>(context,70)(context,0,1,ref sampler);
        var bind=Method<SetResources>(context,67);
        bind(context,0,1,ref srv);
        if(mode!=Backdrop.Off)
        {
            ResizeMask(side);
            if(mode==Backdrop.Picture)
            {
                desc.bind=8;desc.usage=0;desc.cpu=0;
                Marshal.ThrowExceptionForHR(create(device,ref desc,IntPtr.Zero,out photo));
                Marshal.ThrowExceptionForHR(Method<MakeView>(device,7)(device,photo,IntPtr.Zero,out photoView));
                bind(context,2,1,ref photoView);
            }
        }
        Method<SetOutputs>(context, 68)(context, 0, 1, ref uav, IntPtr.Zero);
        width = w;
        height = h;
    }
    void Scene(PersonMask matte,string file,int[] prepared)
    {
        if(kind==Backdrop.Off)return;
        if(matte==null || matte.Matte.Length!=matteSize*matteSize)
            throw new InvalidOperationException("Маска фона недоступна.");
        if(matte!=lastMask)
        {
            var data=GCHandle.Alloc(matte.Matte,GCHandleType.Pinned);
            try{upload(context,mask,0,IntPtr.Zero,data.AddrOfPinnedObject(),matteSize,0);}
            finally{data.Free();}
            lastMask=matte;
        }
        if(kind==Backdrop.Picture && (photoPath==null || photoPath!=file))
        {
            var pixels=prepared??BackdropMixer.Decode(file,width,height);
            if(pixels.Length!=width*height)throw new ArgumentException("prepared");
            var data=GCHandle.Alloc(pixels,GCHandleType.Pinned);
            try{upload(context,photo,0,IntPtr.Zero,data.AddrOfPinnedObject(),width*4,0);}
            finally{data.Free();}
            photoPath=file;
        }
    }
    void UploadDepth(byte[] values)
    {
        if(values==null)
        {
            if(depthMap==IntPtr.Zero)return;
            IntPtr none=IntPtr.Zero;
            setResource(context,6,1,ref none);
            Release(ref depthView);Release(ref depthMap);previousDepth=null;
            return;
        }
        if(values.Length!=256*256)throw new ArgumentException("distance");
        if(depthMap==IntPtr.Zero)
        {
            var desc=new Texture{width=256,height=256,levels=1,array=1,format=61,samples=1,bind=8};
            Marshal.ThrowExceptionForHR(Method<MakeTexture>(device,5)(device,ref desc,IntPtr.Zero,out depthMap));
            Marshal.ThrowExceptionForHR(Method<MakeView>(device,7)(device,depthMap,IntPtr.Zero,out depthView));
            setResource(context,6,1,ref depthView);
        }
        if(previousDepth==values)return;
        var data=GCHandle.Alloc(values,GCHandleType.Pinned);
        try{upload(context,depthMap,0,IntPtr.Zero,data.AddrOfPinnedObject(),256,0);}
        finally{data.Free();}
        previousDepth=values;
    }
    void PrepareHistory()
    {
        if(history[0]==IntPtr.Zero)
        {
            var desc=new Texture{width=width,height=height,levels=1,array=1,format=28,samples=1,bind=8|128};
            for(int i=0;i<2;i++)
            {
                Marshal.ThrowExceptionForHR(Method<MakeTexture>(device,5)(device,ref desc,IntPtr.Zero,out history[i]));
                Marshal.ThrowExceptionForHR(Method<MakeView>(device,7)(device,history[i],IntPtr.Zero,out historyIn[i]));
                Marshal.ThrowExceptionForHR(Method<MakeView>(device,8)(device,history[i],IntPtr.Zero,out historyOut[i]));
            }
        }
        setResource(context,3,1,ref historyIn[read]);
        setOutput(context,1,1,ref historyOut[1-read],IntPtr.Zero);
    }
    void FinishHistory()
    {
        // Explicitly remove both bindings before swapping read and write.
        IntPtr none=IntPtr.Zero;
        setResource(context,3,1,ref none);
        setOutput(context,1,1,ref none,IntPtr.Zero);
        valid=true;read=1-read;
    }
    void FreeHistory()
    {
        for(int i=0;i<2;i++)
        {
            Release(ref historyIn[i]);Release(ref historyOut[i]);Release(ref history[i]);
        }
        read=0;valid=false;
    }
    internal void Apply(Bitmap image,Adjustment settings,int compensation,Backdrop mode,PersonMask matte,string file,int blur,int power=0)
    {
        Apply(image,settings,new FrameTone{Compensation=compensation},mode,matte,file,blur,power);
    }
    // A null result means the unscaled bitmap was updated in place.
    internal Bitmap Apply(Bitmap image,Adjustment settings,FrameTone tone,Backdrop mode,PersonMask matte,string file,int blur,int power=0,int[] prepared=null,
        byte[] distance=null,int depth=0,Size target=default(Size))
    {
        int compensation=tone.Compensation;
        if (context == IntPtr.Zero)
            throw new ObjectDisposedException("GPU");
        Allocate(image.Width,image.Height,mode,mode==Backdrop.Off || matte==null?0:matte.Side);
        bool scaling=PrepareScale(target);
        Scene(matte,file,prepared);
        bool temporal=settings!=null && settings.Temporal>0;
        if(!temporal && valid)FreeHistory();
        float[] parameters=new float[24];
        if(settings!=null)
        {
            settings.Parameters(compensation).CopyTo(parameters,0);
            parameters[8]=1;
            parameters[11]=settings.Temporal*.00859375f;
            parameters[12]=tone.Blue/256f;parameters[13]=tone.Green/256f;parameters[14]=tone.Red/256f;
            parameters[15]=settings.Protect?1:0;
            parameters[16]=valid && !tone.Reset?1:0;
            parameters[17]=tone.MotionLimit/255f;
            parameters[18]=tone.DetailFloor/255f;
            parameters[19]=tone.Quality;
            parameters[20]=settings.ProtectSkin?1:0;
        }
        parameters[9]=(int)mode;
        parameters[21]=Math.Max(0,Math.Min(100,power))*(250f/25600);
        if(mode==Backdrop.Blur && distance!=null && depth>0)parameters[22]=Math.Min(100,depth)*.01f;
        UploadDepth(parameters[22]>0?distance:null);
        parameters[10]=BackdropMixer.Sigma(blur,height);
        var values=GCHandle.Alloc(parameters,GCHandleType.Pinned);
        try { upload(context,constants,0,IntPtr.Zero,values.AddrOfPinnedObject(),0,0); }
        finally { values.Free(); }
        var bits = Pixels.Lock(image,ImageLockMode.ReadWrite);
        try
        {
            if (bits.Stride < width * 4)
                throw new NotSupportedException("Неподдерживаемая развёртка кадра.");
            upload(context, input, 0, IntPtr.Zero, bits.Scan0, bits.Stride, 0);
            if(mode==Backdrop.Blur)
            {
                IntPtr none=IntPtr.Zero;
                setResource(context,4,1,ref none);
                setResource(context,5,1,ref none);
                setResource(context,7,1,ref none);
                setShader(context,prepare,IntPtr.Zero,0);
                setOutput(context,2,1,ref weightedOut,IntPtr.Zero);
                dispatch(context,(blurWidth+15)/16,(blurHeight+15)/16,1);
                setOutput(context,2,1,ref none,IntPtr.Zero);
                generate(context,weightedIn);
                setResource(context,4,1,ref weightedIn);
                setShader(context,reduce,IntPtr.Zero,0);
                setOutput(context,2,1,ref averageOut,IntPtr.Zero);
                dispatch(context,1,1,1);
                setOutput(context,2,1,ref none,IntPtr.Zero);
                setResource(context,7,1,ref averageIn);
                setShader(context,smooth,IntPtr.Zero,0);
                setOutput(context,2,1,ref filteredOut,IntPtr.Zero);
                dispatch(context,(blurWidth+15)/16,(blurHeight+15)/16,1);
                setOutput(context,2,1,ref none,IntPtr.Zero);
                setResource(context,5,1,ref filteredIn);
                setShader(context,shader,IntPtr.Zero,0);
            }
            if(temporal)PrepareHistory();
            dispatch(context, (width + 15) / 16, (height + 15) / 16, 1);
            if(temporal)FinishHistory();
            if(scaling)DispatchScale();
            else ReadBack(bits,stage,output);
        }
        finally
        {
            image.UnlockBits(bits);
        }
        if(!scaling)return null;
        var grown=new Bitmap(target.Width,target.Height,PixelFormat.Format32bppArgb);
        try
        {
            var dst=Pixels.Lock(grown,ImageLockMode.WriteOnly);
            try {ReadBack(dst,scaleStage,scaleOutput);}
            finally {grown.UnlockBits(dst);}
            return grown;
        }
        catch {grown.Dispose();throw;}
    }

    void ReadBack(BitmapData bits,IntPtr stage,IntPtr output)
    {
        int width=bits.Width,height=bits.Height;
        transfer(context, stage, output);
        // Signal as soon as the staging copy finishes. Sleeping one Windows
        // timer tick for every readback used to cost up to 15.6 ms per frame.
        // Some compatibility drivers expose IDXGIDevice2 but return
        // E_NOTIMPL for EnqueueSetEvent. A blocking staging Map on this
        // dedicated worker is the standard D3D11 synchronization path.
        if(enqueue!=null)
        {
            int hr=enqueue(dxgi,done.SafeWaitHandle.DangerousGetHandle());
            if(hr==unchecked((int)0x80004001))enqueue=null;
            else
            {
                Marshal.ThrowExceptionForHR(hr);
                if(!done.WaitOne(350))throw new TimeoutException("Видеокарта не ответила за 350 мс.");
            }
        }
        MapInfo view;
        int mapped=map(context,stage,0,1,enqueue==null?0:0x100000,out view);
        // The DXGI event can be observed just before the staging resource
        // is ready to map. Wait on this worker for that copy, not on the UI.
        if(mapped==unchecked((int)0x887A000A))mapped=map(context,stage,0,1,0,out view);
        Marshal.ThrowExceptionForHR(mapped);
        try
        {
            if (view.pointer == IntPtr.Zero || view.pitch < width * 4 || (long)view.pitch*height>Int32.MaxValue ||
                bits.Stride<width*4 || (long)bits.Stride*height>Int32.MaxValue)
                throw new InvalidOperationException("Пустой ответ GPU.");
            if(view.pitch==width*4 && bits.Stride==view.pitch)
                Copy(bits.Scan0,view.pointer,(UIntPtr)(view.pitch*height));
            else for (int y = 0; y < height; y++)
                Copy(IntPtr.Add(bits.Scan0, y * bits.Stride), IntPtr.Add(view.pointer, y * view.pitch),
                     (UIntPtr)(width * 4));
        }
        finally
        {
            unmap(context, stage, 0);
        }
    }
    void FreeFrames()
    {
        if (context != IntPtr.Zero)
            Method<Clear>(context, 110)(context);
        FreeScale();
        FreeHistory();
        previousDepth=null;Release(ref depthView);Release(ref depthMap);
        lastMask=null;photoPath=null;
        Release(ref maskView);Release(ref mask);
        Release(ref photoView);Release(ref photo);
        Release(ref filteredIn);Release(ref filteredOut);Release(ref filtered);
        Release(ref weightedIn);Release(ref weightedOut);Release(ref weighted);
        Release(ref averageIn);Release(ref averageOut);Release(ref average);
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
        Release(ref sampler);
        Release(ref dxgi);
        Release(ref constants);
        Release(ref scaleShader);
        Release(ref smooth);
        Release(ref reduce);
        Release(ref prepare);
        Release(ref shader);
        Release(ref context);
        Release(ref device);
        done.Dispose();
    }
}
