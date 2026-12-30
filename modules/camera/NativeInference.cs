using System;
using System.IO;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Linq;

// ONNX Runtime C API 1.24.4. This separate optional runtime handles newer
// opsets on Windows versions where the bundled Windows ML cannot load them.
// No PATH search, global provider change, or process-wide inference service.
sealed unsafe class NativeInference : IDisposable
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    static extern IntPtr LoadLibraryExW(string path,IntPtr file,int flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Ansi,ExactSpelling=true,SetLastError=true)]
    static extern IntPtr GetProcAddress(IntPtr library,string function);
    [DllImport("kernel32.dll")] static extern bool FreeLibrary(IntPtr library);
    delegate IntPtr BaseFn();
    delegate IntPtr GetApiFn(uint version);
    delegate IntPtr EnvFn(int severity,string name,out IntPtr env);
    delegate IntPtr ValueFn(IntPtr obj);
    delegate IntPtr NewFn(out IntPtr value);
    delegate IntPtr PairFn(IntPtr obj,out IntPtr result);
    delegate IntPtr SetIntFn(IntPtr obj,int i);
    delegate IntPtr SetStringFn(IntPtr obj,string key,string value);
    delegate IntPtr SessionFn(IntPtr env,[MarshalAs(UnmanagedType.LPWStr)]string file,IntPtr options,out IntPtr session);
    delegate IntPtr MemFn(int allocator,int memory,out IntPtr info);
    delegate IntPtr TensorFn(IntPtr memory,float* data,UIntPtr bytes,long* dims,UIntPtr rank,int type,out IntPtr tensor);
    delegate IntPtr RunFn(IntPtr session,IntPtr settings,IntPtr* names,IntPtr* values,UIntPtr inputs,
                          IntPtr* outputNames,UIntPtr outputs,IntPtr* result);
    delegate IntPtr TypeFn(IntPtr info,out int dtype);
    delegate IntPtr SizeFn(IntPtr info,out UIntPtr count);
    delegate void ReleaseFn(IntPtr ptr);
    IntPtr lib,api,env,session,memory,dml;
    readonly VisionModel spec;
    readonly float[][] results;
    readonly IntPtr[] names,outputs;
    readonly int elements;
    TensorFn tensor;
    RunFn run;
    TypeFn type;
    PairFn shape,data;
    SizeFn length;
    ReleaseFn freeValue,freeShape;
    readonly IntPtr inputName;
    readonly IntPtr[] recurrent=new IntPtr[4];
    IntPtr[] matteInputs,matteOutputs;
    public readonly bool Gpu;
    static T Method<T>(IntPtr p) where T:class
    {
        if(p==IntPtr.Zero)throw new EntryPointNotFoundException(typeof(T).Name);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(p,typeof(T));
    }
    // Published stable OrtApi indices, in pointer units from onnxruntime_c_api.h.
    T Slot<T>(int slot) where T:class {return Method<T>(Marshal.ReadIntPtr(api,slot*IntPtr.Size));}
    void Check(IntPtr status)
    {
        if(status==IntPtr.Zero)return;
        try
        {
            string error=Marshal.PtrToStringAnsi(Slot<ValueFn>(2)(status));
            throw new InvalidOperationException("ONNX Runtime · "+error);
        }
        finally {Slot<ReleaseFn>(93)(status);}
    }
    void Release(ref IntPtr p,int index)
    {
        if(p!=IntPtr.Zero){Slot<ReleaseFn>(index)(p);p=IntPtr.Zero;}
    }
    static IntPtr Open(string file)
    {
        // LOAD_LIBRARY_SEARCH_SYSTEM32 applies to dependencies. The main
        // library is opened by full path while the verified file is locked.
        IntPtr result=LoadLibraryExW(file,IntPtr.Zero,0x800);
        if(result==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error(),
            "Не удалось открыть "+Path.GetFileName(file)+". Проверьте компоненты Windows и Visual C++ x64.");
        return result;
    }
    internal NativeInference(string folder,VisionModel model,bool gpu)
    {
        if(IntPtr.Size!=8)throw new PlatformNotSupportedException("Нужна 64-разрядная версия Windows.");
        Gpu=gpu;spec=model;elements=1;
        foreach(long value in spec.Shape) elements=checked(elements*(int)value);
        names=new IntPtr[model.OutputNames.Length];
        outputs=new IntPtr[names.Length];
        results=new float[names.Length][];
        try
        {
            using(var f=ProModels.Runtime.Verified(folder)) lib=Open(f.Name);
            var factory=Method<BaseFn>(GetProcAddress(lib,"OrtGetApiBase"))();
            api=Method<GetApiFn>(Marshal.ReadIntPtr(factory))(24);
            if(api==IntPtr.Zero)throw new InvalidDataException("Проверьте версию ONNX Runtime.");
            Check(Slot<EnvFn>(3)(3,"sTools",out env));
            Check(Slot<ValueFn>(6)(env)); // DisableTelemetryEvents
            IntPtr opt=IntPtr.Zero;
            try
            {
                Check(Slot<NewFn>(10)(out opt));
                Check(Slot<SetIntFn>(24)(opt,Math.Min(4,Math.Max(1,Environment.ProcessorCount/2))));
                Check(Slot<SetIntFn>(25)(opt,1));
                var config=Slot<SetStringFn>(130);
                Check(config(opt,"session.intra_op.allow_spinning","0"));
                Check(config(opt,"session.inter_op.allow_spinning","0"));
                if(gpu)
                {
                    dml=Open(Path.Combine(Environment.SystemDirectory,"DirectML.dll"));
                    Check(Slot<ValueFn>(17)(opt)); // DisableMemPattern
                    using(var adapter=new CameraAdapter())
                        Check(Method<SetIntFn>(GetProcAddress(lib,"OrtSessionOptionsAppendExecutionProvider_DML"))(opt,adapter.Index));
                }
                using(var f=model.Verified(folder))
                    Check(Slot<SessionFn>(7)(env,f.Name,opt,out session));
            }
            finally{Release(ref opt,100);}
            Check(Slot<MemFn>(69)(1,0,out memory));
            inputName=Marshal.StringToHGlobalAnsi(model.InputName);
            for(int i=0;i<results.Length;i++)
            {
                names[i]=Marshal.StringToHGlobalAnsi(model.OutputNames[i]);
                results[i]=new float[model.Lengths[i]];
            }
            tensor=Slot<TensorFn>(49);run=Slot<RunFn>(9);shape=Slot<PairFn>(65);type=Slot<TypeFn>(60);
            length=Slot<SizeFn>(64);data=Slot<PairFn>(51);freeValue=Slot<ReleaseFn>(96);freeShape=Slot<ReleaseFn>(99);
        }
        catch{Dispose();throw;}
    }
    internal float[][] Evaluate(float[] values)
    {
        if(session==IntPtr.Zero)throw new ObjectDisposedException("NativeInference");
        if(values==null || values.Length!=elements)throw new ArgumentException("Размер входного кадра.");
        IntPtr input=IntPtr.Zero,source=inputName;
        fixed(float* pixels=values)
        fixed(long* dims=spec.Shape)
        fixed(IntPtr* labels=names)
        fixed(IntPtr* dest=outputs)
        {
            try
            {
                Check(tensor(memory,pixels,(UIntPtr)checked(elements*4),dims,(UIntPtr)spec.Shape.Length,1,out input));
                Check(run(session,IntPtr.Zero,&source,&input,(UIntPtr)1,labels,(UIntPtr)names.Length,dest));
                for(int i=0;i<outputs.Length;i++)
                {
                    IntPtr info=IntPtr.Zero,ptr;
                    int dtype; UIntPtr count;
                    try
                    {
                        Check(shape(outputs[i],out info));Check(type(info,out dtype));Check(length(info,out count));
                        if(dtype!=1 || count.ToUInt64()!=(ulong)results[i].Length)
                            throw new InvalidDataException("Неверный формат выхода нейросети "+spec.OutputNames[i]);
                        Check(data(outputs[i],out ptr));
                        Marshal.Copy(ptr,results[i],0,results[i].Length);
                    }
                    finally{if(info!=IntPtr.Zero)freeShape(info);}
                }
                return results;
            }
            finally
            {
                for(int i=0;i<outputs.Length;i++)
                    if(outputs[i]!=IntPtr.Zero){freeValue(outputs[i]);outputs[i]=IntPtr.Zero;}
                if(input!=IntPtr.Zero)freeValue(input);
            }
        }
    }
    bool disposed;
    static IntPtr[] Keys(params string[] labels)
    {
        var result=new IntPtr[labels.Length];
        for(int i=0;i<result.Length;i++)result[i]=Marshal.StringToHGlobalAnsi(labels[i]);
        return result;
    }
    internal void ClearVideo()
    {
        for(int i=0;i<4;i++)
        {
            if(recurrent[i]!=IntPtr.Zero)freeValue(recurrent[i]);
            recurrent[i]=IntPtr.Zero;
        }
    }
    // Keep state tensors resident. Input and output bindings differ between
    // the first frame and later frames, so DML memory patterns stay disabled.
    internal float[][] VideoFrame(float[] image,float ratio)
    {
        if(disposed)throw new ObjectDisposedException("NativeInference");
        if(spec.InputName!="src" || spec.OutputNames.Length!=1 || spec.OutputNames[0]!="pha" ||
            image.Length!=elements)throw new ArgumentException("Ожидается модель RVM.");
        if(matteInputs==null)matteInputs=Keys("src","r1i","r2i","r3i","r4i","downsample_ratio");
        if(matteOutputs==null)matteOutputs=Keys("pha","r1o","r2o","r3o","r4o");
        float initial=0;
        long* dim=stackalloc long[4];
        for(int i=0;i<4;i++)dim[i]=1;
        IntPtr* input=stackalloc IntPtr[6];
        IntPtr* output=stackalloc IntPtr[5];
        IntPtr first=IntPtr.Zero,source=IntPtr.Zero,scale=IntPtr.Zero;
        for(int i=0;i<5;i++)output[i]=IntPtr.Zero;
        fixed(float* pixels=image)
        fixed(long* layout=spec.Shape)
        fixed(IntPtr* labels=matteInputs)
        fixed(IntPtr* requested=matteOutputs)
        try
        {
            Check(tensor(memory,pixels,(UIntPtr)(elements*4),layout,(UIntPtr)4,1,out source));
            Check(tensor(memory,&ratio,(UIntPtr)4,dim,(UIntPtr)1,1,out scale));
            if(recurrent[0]==IntPtr.Zero)
                Check(tensor(memory,&initial,(UIntPtr)4,dim,(UIntPtr)4,1,out first));
            input[0]=source;input[5]=scale;
            for(int i=0;i<4;i++)input[1+i]=first!=IntPtr.Zero?first:recurrent[i];
            Check(run(session,IntPtr.Zero,labels,input,(UIntPtr)6,requested,(UIntPtr)5,output));
            for(int i=0;i<5;i++)if(output[i]==IntPtr.Zero)throw new InvalidDataException("Пустой ответ RVM.");
            IntPtr info=IntPtr.Zero,ptr;
            try
            {
                int dtype;UIntPtr count;
                Check(shape(output[0],out info));Check(type(info,out dtype));Check(length(info,out count));
                if(dtype!=1 || count.ToUInt64()!=(ulong)results[0].Length)
                    throw new InvalidDataException("Неверный размер маски RVM.");
                Check(data(output[0],out ptr));Marshal.Copy(ptr,results[0],0,results[0].Length);
            }
            finally{if(info!=IntPtr.Zero)freeShape(info);}
            ClearVideo();
            for(int i=0;i<4;i++){recurrent[i]=output[i+1];output[i+1]=IntPtr.Zero;}
            return results;
        }
        finally
        {
            for(int i=0;i<5;i++)if(output[i]!=IntPtr.Zero)freeValue(output[i]);
            if(source!=IntPtr.Zero)freeValue(source);
            if(first!=IntPtr.Zero)freeValue(first);
            if(scale!=IntPtr.Zero)freeValue(scale);
        }
    }
    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        ClearVideo();
        if(matteInputs!=null)foreach(var key in matteInputs)Marshal.FreeHGlobal(key);
        if(matteOutputs!=null)foreach(var key in matteOutputs)Marshal.FreeHGlobal(key);
        foreach(var name in names)if(name!=IntPtr.Zero)Marshal.FreeHGlobal(name);
        if(inputName!=IntPtr.Zero)Marshal.FreeHGlobal(inputName);
        Release(ref session,95);Release(ref memory,94);Release(ref env,92);
        if(lib!=IntPtr.Zero)FreeLibrary(lib);
        if(dml!=IntPtr.Zero)FreeLibrary(dml);
    }
}
