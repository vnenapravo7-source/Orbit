using System;
using System.IO;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

// Late-bound, synchronous NVIDIA Video Effects API. Only the installed
// runtime in Program Files is used. It is never redistributed or installed by
// this module. The processing thread owns the effect handles and CUDA images.
sealed class Maxine : IDisposable
{
    const int Bgr=5,Rgba=6,Bgra=7,U8=1,F32=7;
    const string Video="NVVideoEffects.dll",Images="NVCVImage.dll";
    internal static string Location
    {
        get
        {
            string root=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if(String.IsNullOrEmpty(root))return null;
            string path=Path.Combine(root,"NVIDIA Corporation","NVIDIA Video Effects");
            return File.Exists(Path.Combine(path,Video)) && File.Exists(Path.Combine(path,Images)) ? path:null;
        }
    }
    internal static Size Output(Effect effect,Size input,Size wanted)
    {
        if(input.Width<160 || input.Height<90 || input.Width>3840 || input.Height>2160)
            throw new NotSupportedException("Для RTX нужен кадр от 160 × 90 до 3840 × 2160.");
        if(CameraAssets.Has(effect,Effect.NvidiaClean) && (input.Width>1920 || input.Height>1080))
            throw new NotSupportedException("Очистка RTX поддерживает исходный кадр до 1080p.");
        if(!CameraAssets.Has(effect,Effect.NvidiaSuper|Effect.NvidiaScale))return input;
        if(wanted.Height<=input.Height || wanted.Width<=input.Width)
            throw new NotSupportedException("Выберите разрешение выше исходного.");
        if((long)wanted.Width*wanted.Height>9000000)throw new NotSupportedException("Размер больше 4K.");
        if(CameraAssets.Has(effect,Effect.NvidiaScale))return wanted;
        foreach(int numerator in new[]{3,4,6,8})
        {
            int w=input.Width*numerator,h=input.Height*numerator;
            if(w%2!=0 || h%2!=0 || (long)w*h>36000000)continue;
            if(w>=wanted.Width*2 && h>=wanted.Height*2)return new Size(w/2,h/2);
        }
        throw new NotSupportedException("RTX Super Resolution требует ×1,5, ×2, ×3 или ×4 до 4K. Выберите RTX Upscale для другого размера.");
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr LoadLibraryExW(string path,IntPtr file,int flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true,SetLastError=true)]
    static extern IntPtr GetProcAddress(IntPtr library,string function);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr library);
    delegate int Allocate(IntPtr im,int w,int h,int format,int type,int planar,int gpu,int align);
    delegate int Initialize(IntPtr im,int w,int h,int pitch,IntPtr pixels,int format,int type,int layout,int location);
    delegate int Copy(IntPtr a,IntPtr b,float scale,IntPtr stream,IntPtr staging);
    delegate int Make(string selector,out IntPtr effect);
    delegate int SetUint(IntPtr effect,string key,int value);
    delegate int SetFloat(IntPtr effect,string key,float value);
    delegate int SetText(IntPtr effect,string key,string text);
    delegate int SetImage(IntPtr effect,string key,IntPtr pixels);
    delegate int Execute(IntPtr effect,int asyncFlag);
    delegate int Load(IntPtr effect);
    delegate void Free(IntPtr item);
    internal readonly Effect Mode;
    internal readonly int CleanMode,SuperMode,Sharpness;
    internal readonly Size Input,Target,Result;
    readonly string folder;
    IntPtr images,vfx;
    IntPtr origin,cleaned,rgba,scaled,temporary,host,cleanFilter,scaleFilter;
    readonly Allocate alloc;
    readonly Initialize init;
    readonly Copy transfer;
    readonly Execute run;
    readonly Free drop,release;
    static T Api<T>(IntPtr dll,string name) where T:class
    {
        IntPtr symbol=GetProcAddress(dll,name);
        if(symbol==IntPtr.Zero)throw new MissingMethodException("Обновите NVIDIA Video Effects · "+name);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(symbol,typeof(T));
    }
    static void Check(int status,string step)
    {
        if(status!=0)throw new InvalidOperationException("NVIDIA · "+step+" ("+status+"). Проверьте драйвер, модель RTX и размер кадра.");
    }
    static IntPtr Open(string folder,string name)
    {
        // LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32
        var p=LoadLibraryExW(Path.Combine(folder,name),IntPtr.Zero,0x900);
        if(p==IntPtr.Zero)throw new IOException("Проверьте установку NVIDIA Video Effects · "+name+" ("+Marshal.GetLastWin32Error()+").");
        return p;
    }
    static IntPtr Descriptor()
    {
        // NvCVImage x64 is 64 bytes. All ownership fields must be zero
        // before the runtime first allocates or reshapes its device storage.
        var p=Marshal.AllocHGlobal(128);
        for(int i=0;i<128;i+=8)Marshal.WriteInt64(p,i,0);
        return p;
    }
    void Image(ref IntPtr p,Size size,bool packed)
    {
        p=Descriptor();
        Check(alloc(p,size.Width,size.Height,packed?Rgba:Bgr,packed?U8:F32,packed?0:1,1,packed?32:1),"память GPU");
    }
    void Create(ref IntPtr filter,string id,int mode,IntPtr src,IntPtr dst)
    {
        Check(Api<Make>(vfx,"NvVFX_CreateEffect")(id,out filter),id);
        if(id=="Upscale")
            Check(Api<SetFloat>(vfx,"NvVFX_SetF32")(filter,"Strength",Sharpness/100f),"резкость");
        else
        {
            Check(Api<SetText>(vfx,"NvVFX_SetString")(filter,"ModelDir",Path.Combine(folder,"models")),"модели");
            Check(Api<SetUint>(vfx,"NvVFX_SetU32")(filter,"Mode",mode),"режим");
        }
        var bind=Api<SetImage>(vfx,"NvVFX_SetImage");
        Check(bind(filter,"SrcImage0",src),"вход");
        Check(bind(filter,"DstImage0",dst),"выход");
        Check(Api<Load>(vfx,"NvVFX_Load")(filter),"загрузка "+id);
    }
    internal Maxine(Effect mode,Size input,Size target,int cleanMode,int superMode,int sharpness)
    {
        Mode=mode&CameraAssets.Maxine;Input=input;Target=target;
        Result=Output(Mode,input,target);
        CleanMode=FrameOps.Clamp(cleanMode,1);SuperMode=FrameOps.Clamp(superMode,1);
        Sharpness=FrameOps.Clamp(sharpness,100);
        folder=Location;
        if(folder==null)throw new NotSupportedException("Требуется NVIDIA Video Effects для вашей RTX.");
        try
        {
            images=Open(folder,Images);vfx=Open(folder,Video);
            alloc=Api<Allocate>(images,"NvCVImage_Alloc");release=Api<Free>(images,"NvCVImage_Dealloc");
            init=Api<Initialize>(images,"NvCVImage_Init");transfer=Api<Copy>(images,"NvCVImage_Transfer");
            drop=Api<Free>(vfx,"NvVFX_DestroyEffect");run=Api<Execute>(vfx,"NvVFX_Run");
            host=Descriptor();temporary=Descriptor();
            bool clean=CameraAssets.Has(Mode,Effect.NvidiaClean),up=CameraAssets.Has(Mode,Effect.NvidiaScale);
            Image(ref origin,Input,!clean && up);
            if(clean)
            {
                Image(ref cleaned,Input,false);
                Create(ref cleanFilter,"ArtifactReduction",CleanMode,origin,cleaned);
            }
            if(up || CameraAssets.Has(Mode,Effect.NvidiaSuper))
            {
                if(clean && up)Image(ref rgba,Input,true);
                Image(ref scaled,Result,up);
                Create(ref scaleFilter,up?"Upscale":"SuperRes",SuperMode,
                        clean?(up?rgba:cleaned):origin,scaled);
            }
        }
        catch{Dispose();throw;}
    }
    internal unsafe Bitmap Process(Bitmap frame)
    {
        if(frame.Size!=Input || host==IntPtr.Zero)throw new ArgumentException("Изменился формат входа RTX.");
        Bitmap target=new Bitmap(Result.Width,Result.Height,PixelFormat.Format32bppArgb);
        BitmapData src=null,dst=null;
        try
        {
            try
            {
                src=Pixels.Lock(frame,ImageLockMode.ReadOnly);
                Check(init(host,Input.Width,Input.Height,src.Stride,src.Scan0,Bgra,U8,0,0),"исходный кадр");
                bool packed=CameraAssets.Has(Mode,Effect.NvidiaScale);
                Check(transfer(host,origin,packed && cleanFilter==IntPtr.Zero?1:1f/255,IntPtr.Zero,temporary),"передача на GPU");
                if(cleanFilter!=IntPtr.Zero)
                {
                    Check(run(cleanFilter,0),"очистка");
                    if(rgba!=IntPtr.Zero)Check(transfer(cleaned,rgba,255,IntPtr.Zero,temporary),"формат");
                }
                if(scaleFilter!=IntPtr.Zero)Check(run(scaleFilter,0),"масштабирование");
                dst=Pixels.Lock(target,ImageLockMode.WriteOnly);
                Check(init(host,Result.Width,Result.Height,dst.Stride,dst.Scan0,Bgra,U8,0,0),"выходной кадр");
                Check(transfer(scaled!=IntPtr.Zero?scaled:cleaned,host,packed?1:255,IntPtr.Zero,temporary),"возврат кадра");
                // NvCV does not define the alpha bytes after RGB conversion.
                Parallel.For(0,Result.Height,Pixels.Options,y=>{
                    byte* p=(byte*)dst.Scan0+y*dst.Stride;
                    byte* line=(byte*)src.Scan0+(y*Input.Height/Result.Height)*src.Stride;
                    for(int x=0;x<Result.Width;x++,p+=4)
                    {
                        p[3]=line[4*(x*Input.Width/Result.Width)+3];
                        if(p[3]==0)*(int*)p=0;
                    }
                });
            }
            finally{if(src!=null)frame.UnlockBits(src);if(dst!=null)target.UnlockBits(dst);}
            return target;
        }
        catch{target.Dispose();throw;}
    }
    void Delete(ref IntPtr reference,bool effect)
    {
        if(reference==IntPtr.Zero)return;
        if(effect)drop(reference);
        else{release(reference);Marshal.FreeHGlobal(reference);}
        reference=IntPtr.Zero;
    }
    public void Dispose()
    {
        Delete(ref scaleFilter,true);Delete(ref cleanFilter,true);
        Delete(ref temporary,false);Delete(ref scaled,false);Delete(ref rgba,false);
        Delete(ref cleaned,false);Delete(ref origin,false);
        if(host!=IntPtr.Zero){Marshal.FreeHGlobal(host);host=IntPtr.Zero;}
        if(vfx!=IntPtr.Zero){FreeLibrary(vfx);vfx=IntPtr.Zero;}
        if(images!=IntPtr.Zero){FreeLibrary(images);images=IntPtr.Zero;}
    }
}
