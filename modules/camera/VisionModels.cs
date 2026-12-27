using System;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;

// Downloaded only when requested. All model sources are pinned to immutable
// revisions by name, exact length and SHA-256. See docs/media.md and docs/quality.md.
sealed class VisionModel
{
    const string BaseUrl="https://media.githubusercontent.com/media/opencv/opencv_zoo/"+
                         "48b10fa505aeb51fbd127fc60a5c660040e823b7/models/";
    internal static readonly VisionModel Person = OpenCv(
        "human_segmentation_pphumanseg","2023mar",6163938,
        "552d8a984054e59b5d773d24b9b12022b22046ceb2bbc4c9aaeaceb36a9ddf24",
        new long[]{1,3,192,192},"x",new[]{"save_infer_model/scale_0.tmp_1"},new[]{2*192*192});
    internal static readonly VisionModel Palm = OpenCv(
        "palm_detection_mediapipe","2023feb",3905734,
        "78ff51c38496b7fc8b8ebdb6cc8c1abb02fa6c38427c6848254cdaba57fcce7c",
        new long[]{1,192,192,3},"input_1",new[]{"Identity","Identity_1"},new[]{2016*18,2016});
    internal static readonly VisionModel Hand = OpenCv(
        "handpose_estimation_mediapipe","2023feb",4099621,
        "db0898ae717b76b075d9bf563af315b29562e11f8df5027a1ef07b02bef6d81c",
        new long[]{1,224,224,3},"input_1",new[]{"Identity","Identity_1"},new[]{63,1});
    internal readonly long[] Shape;
    internal readonly int[] Lengths;
    internal readonly string InputName;
    internal readonly string[] OutputNames;
    internal readonly string FileName;
    readonly string sha,url;
    readonly int bytes;
    static VisionModel OpenCv(string name,string revision,int size,string digest,long[] shape,string input,string[] outputs,int[] lengths)
    {
        string filename=name+"_"+revision+".onnx";
        return new VisionModel(filename,BaseUrl+name+"/"+filename,size,digest,shape,input,outputs,lengths);
    }
    internal VisionModel(string filename,string address,int size,string digest,long[] shape,string input,string[] outputs,int[] lengths)
    {
        if (Path.GetFileName(filename)!=filename || !address.StartsWith("https://",StringComparison.Ordinal)
            || size<=0 || digest.Length!=64 || outputs.Length!=lengths.Length)
            throw new ArgumentException("Неверное описание модели.");
        bytes=size; sha=digest; Shape=shape; InputName=input; OutputNames=outputs; Lengths=lengths;
        FileName=filename; url=address;
    }
    internal int SizeBytes { get {return bytes;} }
    internal VisionModel ForFrame(long[] shape, int outputLength)
    {
        if (OutputNames.Length!=1 || outputLength<=0 || outputLength>3*4096*2304)
            throw new InvalidDataException("Слишком большой кадр для модели.");
        return new VisionModel(FileName,url,bytes,sha,shape,InputName,OutputNames,new[]{outputLength});
    }
    internal bool Valid(Stream file)
    {
        if (file.Length!=bytes) return false;
        file.Position=0;
        using (var hash=SHA256.Create())
            return BitConverter.ToString(hash.ComputeHash(file)).Replace("-","").ToLowerInvariant()==sha;
    }
    internal FileStream Verified(string folder)
    {
        var file=File.Open(Path.Combine(folder,FileName),FileMode.Open,FileAccess.Read,FileShare.Read);
        try
        {
            if (!Valid(file)) throw new InvalidDataException("Проверьте модель "+FileName+".");
            file.Position=0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }
    internal bool Installed(string folder)
    {
        try
        {
            if (!File.Exists(Path.Combine(folder,FileName))) return false;
            using (var file=File.OpenRead(Path.Combine(folder,FileName))) return Valid(file);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
    internal void Fetch(string folder, CancellationToken token)
    {
        Fetch(folder,token,null);
    }
    internal void Fetch(string folder, CancellationToken token, Action<int> progress)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(folder);
        if ((new DirectoryInfo(folder).Attributes&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Проверьте папку моделей камеры.");
        string target=Path.Combine(folder,FileName);
        if (File.Exists(target) && (File.GetAttributes(target)&FileAttributes.ReparsePoint)!=0)
            throw new IOException("Ссылка вместо модели камеры.");
        if (File.Exists(target))
            using (var f=File.OpenRead(target)) if (Valid(f)) return;
        TransferWithRetry(()=>Download(target,token,progress),token);
    }
    // A group of effects can require several independently pinned files. A
    // dropped keep-alive connection on the next file must not discard the
    // selection or force the user to start the entire group again.
    internal static void TransferWithRetry(Action download,CancellationToken token)
    {
        for(int attempt=0;;attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { download();return; }
            catch(WebException error)
            {
                var response=error.Response as HttpWebResponse;
                int status=response==null?0:(int)response.StatusCode;
                if(error.Response!=null)error.Response.Close();
                token.ThrowIfCancellationRequested();
                if(attempt>=2 || !Transient(error.Status,status))throw;
                if(token.WaitHandle.WaitOne(400*(1<<attempt)))token.ThrowIfCancellationRequested();
            }
        }
    }
    internal static bool Transient(WebExceptionStatus reason,int status)
    {
        switch(reason)
        {
            case WebExceptionStatus.ProtocolError:
                return status==408 || status==500 || status==502 || status==503 || status==504;
            case WebExceptionStatus.Timeout:case WebExceptionStatus.ConnectFailure:
            case WebExceptionStatus.NameResolutionFailure:case WebExceptionStatus.KeepAliveFailure:
            case WebExceptionStatus.ReceiveFailure:case WebExceptionStatus.SendFailure:
            case WebExceptionStatus.ConnectionClosed:return true;
            default:return false;
        }
    }
    void Download(string target,CancellationToken token,Action<int> progress)
    {
        string tmp=target+"."+Guid.NewGuid().ToString("N")+".download";
        try
        {
            // Git LFS and Hugging Face may return a signed HTTPS redirect.
            // Never forward credentials, relax TLS or persist temporary URLs.
            ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
            Uri address=new Uri(url,UriKind.Absolute);
            for (int hop=0;;hop++)
            {
                token.ThrowIfCancellationRequested();
                if (hop>=6 || address.Scheme!=Uri.UriSchemeHttps || !String.IsNullOrEmpty(address.UserInfo))
                    throw new InvalidDataException("Недопустимый адрес модели.");
                var request=(HttpWebRequest)WebRequest.Create(address);
                request.CachePolicy=new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
                request.AllowAutoRedirect=false;
                request.Timeout=request.ReadWriteTimeout=45000;
                request.UserAgent="sTools Camera";
                using (token.Register(request.Abort))
                using (var response=(HttpWebResponse)request.GetResponse())
                {
                    if ((int)response.StatusCode>=300 && (int)response.StatusCode<400)
                    {
                        var next=response.Headers["Location"];
                        if (String.IsNullOrWhiteSpace(next)) throw new InvalidDataException("Нет адреса модели.");
                        address=new Uri(address,next);
                        continue;
                    }
                    if (response.StatusCode!=HttpStatusCode.OK ||
                        (response.ContentLength>=0 && response.ContentLength!=bytes))
                        throw new InvalidDataException("Неверный размер модели.");
                    using (var input=response.GetResponseStream())
                    using (var output=File.Open(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                    {
                        var block=new byte[65536];
                        int n,percent=-1;
                        while (true)
                        {
                            token.ThrowIfCancellationRequested();
                            try { n=input.Read(block,0,block.Length); }
                            catch(IOException ex)
                            {
                                throw new WebException("Прервано получение модели.",ex,WebExceptionStatus.ReceiveFailure,null);
                            }
                            if(n==0)break;
                            if (output.Length+n>bytes) throw new InvalidDataException("Загрузка превышает размер модели.");
                            output.Write(block,0,n);
                            int value=(int)(output.Length*100L/bytes);
                            if (progress!=null && value!=percent) { progress(value);percent=value; }
                        }
                        if(output.Length<bytes)throw new WebException("Получена неполная модель.",WebExceptionStatus.ConnectionClosed);
                        if (!Valid(output)) throw new InvalidDataException("Контрольная сумма модели не совпала.");
                    }
                }
                break;
            }
            token.ThrowIfCancellationRequested();
            if (File.Exists(target)) File.Replace(tmp,target,null);
            else File.Move(tmp,target);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}

// Windows ML is present on Windows 11. If it cannot open a newer single-input
// model, an already downloaded runtime can handle the same computation.
// Every model, tensor and result is owned by a single dedicated MTA thread.
sealed partial class WinModel : IDisposable
{
    const string Namespace="Windows.AI.MachineLearning.";
    [DllImport("combase.dll", ExactSpelling=true)] static extern int RoInitialize(uint mode);
    [DllImport("combase.dll", ExactSpelling=true)] static extern void RoUninitialize();
    [DllImport("combase.dll", ExactSpelling=true, CharSet=CharSet.Unicode)]
    static extern int WindowsCreateString(string text,int length,out IntPtr value);
    [DllImport("combase.dll", ExactSpelling=true)] static extern int WindowsDeleteString(IntPtr value);
    [DllImport("combase.dll", ExactSpelling=true)]
    static extern int RoGetActivationFactory(IntPtr name,ref Guid iid,out IntPtr factory);
    delegate int Make(IntPtr obj, IntPtr param, out IntPtr value);
    delegate int Device(IntPtr obj,int kind,out IntPtr value);
    delegate int Pair(IntPtr obj, IntPtr first, IntPtr second, out IntPtr value);
    delegate int Tensor(IntPtr obj,int dims,[In] long[] shape,int size,[In] float[] input,out IntPtr tensor);
    delegate int Bind(IntPtr obj, IntPtr name, IntPtr tensor);
    delegate int Reset(IntPtr obj);
    delegate int Get(IntPtr obj, out IntPtr value);
    delegate int Number(IntPtr obj,out int value);
    delegate int Many(IntPtr obj,int start,int capacity,[Out] float[] values,out int count);
    static T Method<T>(IntPtr obj,int slot) where T:class
    {
        if (obj==IntPtr.Zero) throw new InvalidOperationException("Пустой ответ Windows ML.");
        IntPtr p=Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),slot*IntPtr.Size);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(p,typeof(T));
    }
    static void Check(int hr) { if (hr<0) Marshal.ThrowExceptionForHR(hr); }
    static void Free(ref IntPtr p)
    {
        if (p==IntPtr.Zero) return;
        Marshal.Release(p); p=IntPtr.Zero;
    }
    static IntPtr Handle(string value)
    {
        IntPtr p;
        Check(WindowsCreateString(value,value.Length,out p));
        return p;
    }
    static IntPtr Factory(string name,string id)
    {
        IntPtr key=Handle(Namespace+name),obj;
        var iid=new Guid(id);
        try { Check(RoGetActivationFactory(key,ref iid,out obj)); return obj; }
        finally { WindowsDeleteString(key); }
    }
    readonly VisionModel spec;
    readonly float[][] results;
    IntPtr session,binding,tensorClass;
    NativeInference portable;
    bool initialized;
    internal WinModel(string folder, VisionModel model, bool gpu)
    {
        spec=model;
        // Windows ML can open the dynamic RVM graph and fail only when
        // binding its recurrent states. Prefer our tested six-input path
        // when the user has fetched the RVM package with the local runtime.
        if(model.FileName==PortraitEngine.VideoModel.FileName &&
            File.Exists(Path.Combine(folder,ProModels.Runtime.FileName)))
        {
            portable=new NativeInference(folder,model,gpu);
            return;
        }
        results=new float[model.Lengths.Length][];
        for (int i=0;i<results.Length;i++) results[i]=new float[model.Lengths[i]];
        IntPtr ml=IntPtr.Zero,device=IntPtr.Zero,modelFactory=IntPtr.Zero,deviceFactory=IntPtr.Zero,
               sessionFactory=IntPtr.Zero,bindingFactory=IntPtr.Zero;
        try
        {
            Check(RoInitialize(1)); initialized=true;
            modelFactory=Factory("LearningModel","e3b977e8-6952-4e47-8ef4-1f7f07897c6d");
            using (var file=model.Verified(folder))
            {
                IntPtr path=Handle(file.Name);
                try { Check(Method<Make>(modelFactory,8)(modelFactory,path,out ml)); }
                finally { WindowsDeleteString(path); }
            }
            deviceFactory=Factory("LearningModelDevice","9cffd74d-b1e5-4f20-80ad-0a56690db06b");
            // LearningModelDeviceKind.Cpu or DirectXHighPerformance.
            Check(Method<Device>(deviceFactory,6)(deviceFactory,gpu?3:1,out device));
            sessionFactory=Factory("LearningModelSession","0f6b881d-1c9b-47b6-bfe0-f1cf62a67579");
            Check(Method<Pair>(sessionFactory,7)(sessionFactory,ml,device,out session));
            bindingFactory=Factory("LearningModelBinding","c95f7a7a-e788-475e-8917-23aa381faf0b");
            Check(Method<Make>(bindingFactory,6)(bindingFactory,session,out binding));
            tensorClass=Factory("TensorFloat","24610bc1-5e44-5713-b281-8f4ad4d555e8");
        }
        catch(Exception winmlError)
        {
            Free(ref binding); Free(ref session); Free(ref tensorClass);
            if(!File.Exists(Path.Combine(folder,ProModels.Runtime.FileName)))throw;
            try {portable=new NativeInference(folder,model,gpu);}
            catch(Exception runtimeError) {
                throw new InvalidOperationException("Windows ML · "+winmlError.Message+
                    " / ONNX Runtime · "+runtimeError.Message, runtimeError);
            }
        }
        finally
        {
            Free(ref ml); Free(ref device); Free(ref modelFactory);
            Free(ref deviceFactory); Free(ref sessionFactory); Free(ref bindingFactory);
            if (tensorClass==IntPtr.Zero && initialized) { RoUninitialize(); initialized=false; }
        }
    }
    void Read(IntPtr map,int index)
    {
        IntPtr key=Handle(spec.OutputNames[index]),inspectable=IntPtr.Zero,tensor=IntPtr.Zero,vector=IntPtr.Zero;
        try
        {
            Check(Method<Make>(map,6)(map,key,out inspectable)); // IMapView<HSTRING,IInspectable>.Lookup
            var id=new Guid("f2282d82-aa02-42c8-a0c8-df1efc9676e1");
            Check(Marshal.QueryInterface(inspectable,ref id,out tensor));
            Check(Method<Get>(tensor,6)(tensor,out vector)); // ITensorFloat.GetAsVectorView
            int n, count;
            Check(Method<Number>(vector,7)(vector,out n));
            if (n!=results[index].Length) throw new InvalidDataException("Модель вернула другой размер данных.");
            Check(Method<Many>(vector,9)(vector,0,n,results[index],out count));
            if (count!=n) throw new InvalidDataException("Получены не все значения тензора.");
        }
        finally
        {
            Free(ref vector); Free(ref tensor); Free(ref inspectable); WindowsDeleteString(key);
        }
    }
    // The returned arrays are reused by the next call.
    internal float[][] Evaluate(float[] input)
    {
        if(portable!=null)return portable.Evaluate(input);
        long expected=1;
        foreach(long n in spec.Shape) expected=checked(expected*n);
        if (input.Length!=expected) throw new ArgumentException("Размер входного кадра.");
        if (!initialized) throw new ObjectDisposedException("WinModel");
        IntPtr name=Handle(spec.InputName),tensor=IntPtr.Zero,result=IntPtr.Zero,map=IntPtr.Zero;
        try
        {
            Check(Method<Tensor>(tensorClass,6)(tensorClass,spec.Shape.Length,spec.Shape,input.Length,input,out tensor));
            Check(Method<Reset>(binding,8)(binding));
            Check(Method<Bind>(binding,6)(binding,name,tensor));
            Check(Method<Pair>(session,11)(session,binding,IntPtr.Zero,out result));
            int hr;
            Check(Method<Number>(result,7)(result,out hr)); Check(hr);
            Check(Method<Get>(result,9)(result,out map));
            for (int i=0;i<results.Length;i++) Read(map,i);
            return results;
        }
        finally { Free(ref map); Free(ref result); Free(ref tensor); WindowsDeleteString(name); }
    }
    public void Dispose()
    {
        if(portable!=null){portable.Dispose();portable=null;}
        Free(ref binding); Free(ref session); Free(ref tensorClass);
        if (initialized) { RoUninitialize(); initialized=false; }
    }
}
