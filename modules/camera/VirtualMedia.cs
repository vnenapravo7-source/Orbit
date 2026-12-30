using System;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Threading;

// IMFAsyncCallback. The callback never owns the physical device or takes a
// UI lock. After stop the native pipeline can only call a detached receiver.
[ComVisible(true), Guid("A27003CF-2354-4F2A-8D6A-AB7CFF15437E")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IVirtualVideoEvents
{
    [PreserveSig] int GetParameters(out uint flags,out uint queue);
    [PreserveSig] int Invoke(IntPtr result);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class VirtualVideoEvents : IVirtualVideoEvents
{
    Action<int> failure;

    internal VirtualVideoEvents(Action<int> callback){failure=callback;}
    internal void Detach(){Interlocked.Exchange(ref failure,null);}
    public int GetParameters(out uint flags,out uint queue)
    {
        flags=queue=0;
        return unchecked((int)0x80004001); // E_NOTIMPL requests the default MF queue.
    }
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetStatus(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetObject(IntPtr self,out IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetNumber(IntPtr self,out int value);

    internal static int ReadStatus(IntPtr result)
    {
        if(result==IntPtr.Zero)return VirtualMedia.Pointer;
        int hr=VirtualMedia.Method<GetStatus>(result,4)(result);
        if(hr<0)return hr;
        IntPtr value=IntPtr.Zero,mediaEvent=IntPtr.Zero;
        try
        {
            // An IMFAsyncResult can carry an IMFMediaEvent, a different
            // object or no object at all. Query the interface before use.
            if(VirtualMedia.Method<GetObject>(result,6)(result,out value)<0 || value==IntPtr.Zero)return 0;
            Guid iid=new Guid("DF598932-F10C-4E39-BBA2-C308F101DAA3");
            if(Marshal.QueryInterface(value,ref iid,out mediaEvent)<0 || mediaEvent==IntPtr.Zero)return 0;
            int type,code;
            hr=VirtualMedia.Method<GetNumber>(mediaEvent,33)(mediaEvent,out type);
            if(hr<0 || type!=1)return hr; // MEError
            hr=VirtualMedia.Method<GetNumber>(mediaEvent,35)(mediaEvent,out code);
            if(hr<0)return hr;
            return code<0?code:unchecked((int)0x80004005);
        }
        finally
        {
            if(mediaEvent!=IntPtr.Zero)Marshal.Release(mediaEvent);
            if(value!=IntPtr.Zero)Marshal.Release(value);
        }
    }
    public int Invoke(IntPtr result)
    {
        if(Volatile.Read(ref failure)==null)return 0;
        int code;
        try {code=ReadStatus(result);}
        catch(Exception ex){code=ex.HResult;}
        if(code<0)
        {
            var send=Interlocked.Exchange(ref failure,null);
            try {if(send!=null)send(code);}
            catch(Exception ex){return ex.HResult;}
        }
        return 0;
    }
}

// The Frame Server loads a separate copy of the COM server, normally as
// Local Service in session 0. Progress is advisory, never an access check.
// No image, identifier or account name is sent back to the desktop.
sealed class CameraPublication : IDisposable
{
    // Bits 0..4 describe activation and descriptors. Bits 5..14 cover
    // the association, minimal source and the proxy's discovery requests.
    internal const int Phases=16;
    readonly EventWaitHandle[] marks=new EventWaitHandle[Phases];
    internal static string Name(Guid id,int phase)
    {return @"Global\sTools.Camera."+id.ToString("N")+".m"+phase;}
    internal static EventWaitHandleSecurity Permissions()
    {
        var acl=new EventWaitHandleSecurity();
        acl.SetAccessRuleProtection(true,false);
        using(var user=WindowsIdentity.GetCurrent())
        {
            if(user.User==null)throw new UnauthorizedAccessException("Нет пользователя Windows.");
            acl.AddAccessRule(new EventWaitHandleAccessRule(user.User,EventWaitHandleRights.FullControl,AccessControlType.Allow));
        }
        foreach(var type in new[]{WellKnownSidType.LocalServiceSid,WellKnownSidType.LocalSystemSid})
            acl.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(type,null),
                EventWaitHandleRights.Modify,AccessControlType.Allow));
        try
        {
            var service=new NTAccount("NT SERVICE","FrameServer").Translate(typeof(SecurityIdentifier));
            acl.AddAccessRule(new EventWaitHandleAccessRule(service,EventWaitHandleRights.Modify,AccessControlType.Allow));
        }
        catch(IdentityNotMappedException){/* Some systems do not provision a service SID. */}
        return acl;
    }
    internal static CameraPublication Listen(Guid id)
    {
        var result=new CameraPublication();
        try
        {
            var acl=Permissions();
            for(int i=0;i<result.marks.Length;i++)
            {
                bool created;
                result.marks[i]=new EventWaitHandle(false,EventResetMode.ManualReset,Name(id,i+1),out created,acl);
                if(!created)throw new InvalidOperationException("Событие запуска занято.");
            }
        }
        catch(Exception ex)
        {
            // Restricted desktops may not permit global events. A missing
            // progress readout must not prevent a real MF Start or Stop.
            Console.Error.WriteLine("Этапы публикации камеры: "+ex.GetBaseException().Message);
            result.Dispose();
        }
        return result;
    }
    internal int Read()
    {
        if(marks[0]==null)return -1;
        int flags=0;
        for(int i=0;i<marks.Length;i++)if(marks[i].WaitOne(0))flags|=1<<i;
        return flags;
    }
    public void Dispose()
    {
        for(int i=0;i<marks.Length;i++)
        {
            if(marks[i]!=null)marks[i].Dispose();
            marks[i]=null;
        }
    }
}

// One session owns the MTA, MFStartup credit, camera, and callback reference.
// The lifecycle is also used by the no-device regression suite.
class VirtualMedia
{
    internal const string AlternateName="sTools Camera MF";
    bool scalarMode;
    int firstPhase=-1,secondPhase=-1;
    internal string DeviceName {get{return scalarMode?AlternateName:VirtualCameraSession.Name;}}
    internal static string PublicationStep(int primary,int alternate)
    {
        // Distinguish "nothing observed" from an assertion about Windows.
        int flags=Math.Max(0,primary)|Math.Max(0,alternate);
        string info=(flags&0x4000)!=0?"Вызов службы камеры с пустым параметром.":
            (flags&0x2000)!=0?"Windows запросила запуск потока.":
            (flags&0x800)!=0?"Windows вызвала настройку буферов.":
            (flags&0x400)!=0?"Windows запросила параметры буферов.":
            (flags&0x8000)!=0?"Дескриптор потока NV12 проверен в службе.":
            (flags&16)!=0?"Windows запросила дескриптор видео.":
            (flags&8)!=0?"Windows запросила параметры потока.":
            (flags&4)!=0?"Windows запросила параметры источника.":
            (flags&2)!=0?"Источник создал поток для Windows.":
            (flags&1)!=0?"Windows вызвала источник. Поток не подтверждён.":
            primary<0 && alternate<0?"Проверка этапов недоступна.":"Нет подтверждения вызова источника.";
        return "MF "+(primary<0?"–":primary.ToString("X2"))+"/"+(alternate<0?"–":alternate.ToString("X2"))+". "+info;
    }
    internal const int Pointer=unchecked((int)0x80004003);
    internal const string Publish="Запуск источника Windows";
    internal const string Channel="Канал кадров";
    internal static readonly Guid[] Categories={
        new Guid("E5323777-F976-4F5B-9B55-B94699C46E44"), // KSCATEGORY_VIDEO_CAMERA
        new Guid("6994AD05-93EF-11D0-A3CC-00A0C9223196"), // KSCATEGORY_VIDEO
        new Guid("65E8773D-8F56-11D0-A3B9-00A0C9223196")  // KSCATEGORY_CAPTURE
    };
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll",ExactSpelling=true)]
    static extern int CoInitializeEx(IntPtr reserved,uint apartment);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll",ExactSpelling=true)]
    static extern void CoUninitialize();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll",ExactSpelling=true)]
    static extern int CoCreateInstance(ref Guid clsid,IntPtr outer,uint context,ref Guid iid,out IntPtr value);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mfplat.dll",ExactSpelling=true)]
    static extern int MFStartup(uint version,uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mfplat.dll",ExactSpelling=true)]
    static extern int MFShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mfsensorgroup.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    static extern int MFCreateVirtualCamera(int type,int lifetime,int access,string name,string source,
        [In,MarshalAs(UnmanagedType.LPArray,SizeParamIndex=6)] Guid[] categories,uint count,out IntPtr camera);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mfsensorgroup.dll",ExactSpelling=true)]
    static extern int MFIsVirtualCameraTypeSupported(int type,out int supported);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool ProcessIdToSessionId(uint process,out uint session);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int SetNumber(IntPtr self,ref Guid key,uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int SetGuid(IntPtr self,ref Guid key,ref Guid value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int StartStream(IntPtr self,IntPtr callback);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int Unary(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int Activate(IntPtr self,ref Guid iid,out IntPtr source);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int GetObject(IntPtr self,out IntPtr value);

    internal static T Method<T>(IntPtr obj,int slot) where T:class
    {
        if(obj==IntPtr.Zero)throw new COMException("Нет объекта камеры.",Pointer);
        IntPtr table=Marshal.ReadIntPtr(obj);
        if(table==IntPtr.Zero)throw new COMException("Нет таблицы интерфейса камеры.",Pointer);
        IntPtr fn=Marshal.ReadIntPtr(table,slot*IntPtr.Size);
        if(fn==IntPtr.Zero)throw new COMException("Метод камеры недоступен.",unchecked((int)0x80004002));
        return (T)(object)Marshal.GetDelegateForFunctionPointer(fn,typeof(T));
    }
    internal static string Explain(string stage,int result)
    {
        string advice;
        switch((uint)result)
        {
            case 0x80070005:
                advice=stage==Channel?"Проверьте доступ службы FrameServer к каналу.":
                    "Разрешите приложениям доступ к камере в настройках Windows.";break;
            case 0x80040154:case 0x8007007e:case 0x80070002:
                advice="Проверьте установку источника sTools Camera и компоненты Media Foundation.";break;
            case 0x80070020:case 0x800700aa:case 0xc00d3704:
                advice="Закройте приложения, занявшие камеру, и повторите.";break;
            case 0x80070422:case 0x80070426:
                advice="Проверьте доступность службы камеры Windows (FrameServer).";break;
            case 0x80004003:
                advice="Windows не вернула ожидаемые данные. Проверьте версию источника и перезапустите передачу.";break;
            case 0x80070057:case 0xc00d36b4:
                advice="Проверьте выбранное разрешение и частоту кадров.";break;
            case 0x80070032:case 0x80004002:case 0x80131523:case 0x80131524:
                advice="Нужна Windows 11 x64 с поддержкой виртуальных камер.";break;
            case 0x800705b4:case 0x80131505:
                advice="Предыдущий сеанс ещё завершается. Повторите запуск.";break;
            default:
                advice="Остановите передачу в других программах и повторите.";break;
        }
        return stage+" · 0x"+result.ToString("X8")+". "+advice;
    }
    // Marshal.ThrowExceptionForHR(E_POINTER) becomes a misleading managed
    // NullReferenceException. Preserve the native status and the failed call.
    internal static void Check(int result,string stage)
    {
        if(result<0)throw new CameraError(stage,result);
    }
    sealed class CameraError:COMException
    {
        internal CameraError(string stage,int code):base(Explain(stage,code),code){}
    }
    internal static string Describe(Exception error,string stage)
    {
        var native=error as CameraError;
        if(native!=null)return native.Message;
        var win=error as System.ComponentModel.Win32Exception;
        if(win!=null)return Explain(stage,unchecked((int)0x80070000)|(win.NativeErrorCode&65535));
        if(error is NullReferenceException)
            return stage+" · ошибка sTools (0x"+error.HResult.ToString("X8")+"). Остановите и включите модуль камеры.";
        return Explain(stage,error.HResult);
    }
    // IMFAttributes slots include three entries inherited from IUnknown.
    static readonly Guid[] Words={
        new Guid("6beef6ba-ddbf-420a-91e1-49c4bc1e3582"),
        new Guid("c9f36044-c1e6-4e27-8702-57cd157a40f3"),
        new Guid("b9b74d83-04a1-425c-8734-673e4e6cb6a2"),
        new Guid("11d6007e-dcc7-4892-a9ab-074ce75a78a6")
    };
    internal static void Apply(IntPtr obj,Guid id,uint pid,uint session,uint mode,bool scalars=false)
    {
        if(id==Guid.Empty || pid==0 || session==0 || mode>6)throw new ArgumentOutOfRangeException();
        Guid pipeKey=new Guid("98f79cd3-346f-478d-8a29-e00742bb3ce8"),
            processKey=new Guid("e273a436-76f0-4475-b0dd-621434491c4b"),
            sessionKey=new Guid("3daa89c3-abc0-4809-9c19-f78c3b44dcd4"),
            formatKey=new Guid("42828700-b8a9-43f8-80b1-019df56a68e8");
        var set=Method<SetNumber>(obj,21);
        if(scalars)
        {
            // Same 128 bits, no pointer-bearing VT_CLSID value in the
            // configuration sent across the service boundary.
            string hex=id.ToString("N");
            for(int i=0;i<Words.Length;i++)
            {
                Guid key=Words[i];
                Check(set(obj,ref key,Convert.ToUInt32(hex.Substring(8*i,8),16)),"Идентификатор потока");
            }
        }
        else Check(Method<SetGuid>(obj,24)(obj,ref pipeKey,ref id),"Идентификатор канала");
        Check(set(obj,ref processKey,pid),"Процесс камеры");
        Check(set(obj,ref sessionKey,session),"Сеанс Windows");
        Check(set(obj,ref formatKey,mode),"Формат вывода");
    }

    internal virtual int Initialize(){return CoInitializeEx(IntPtr.Zero,0);}
    internal virtual int Startup(){return MFStartup(0x00020070,0);}
    internal virtual int Support()
    {
        int supported,hr=MFIsVirtualCameraTypeSupported(0,out supported);
        return hr<0 || supported!=0?hr:unchecked((int)0x80070032);
    }
    internal virtual int Create(bool systemDefaults,out IntPtr camera)
    {
        // The SDK sample uses a null list and count=0 to request the
        // default categories. Some builds fail inside the sensor service
        // only after creation, so the retry uses that exact ABI as well.
        // MF keys the registration by its arguments. The second attempt
        // must not reopen an existing registration with stale attributes.
        return MFCreateVirtualCamera(0,0,0,DeviceName,VirtualSetup.SourceId,
            systemDefaults?null:Categories,systemDefaults?0u:(uint)Categories.Length,out camera);
    }
    internal static uint InteractiveSession(uint pid)
    {
        uint session;
        if(!ProcessIdToSessionId(pid,out session))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        Check(session==0?unchecked((int)0x80070005):0,"Нет пользовательского сеанса");
        return session;
    }
    internal virtual void Configure(IntPtr camera,Guid id,uint mode)
    {
        using(var here=Process.GetCurrentProcess())
            Apply(camera,id,(uint)here.Id,InteractiveSession((uint)here.Id),mode,scalarMode);
    }
    internal virtual IntPtr Callback(VirtualVideoEvents sink)
    {
        return Marshal.GetComInterfaceForObject(sink,typeof(IVirtualVideoEvents));
    }
    internal virtual int Start(IntPtr camera,IntPtr callback)
    {
        return Method<StartStream>(camera,36)(camera,callback);
    }
    internal virtual int Stop(IntPtr camera){return Method<Unary>(camera,37)(camera);}
    internal virtual int Shutdown(IntPtr camera){return Method<Unary>(camera,43)(camera);}
    internal virtual void Release(IntPtr obj){Marshal.Release(obj);}
    internal virtual int Finish(){return MFShutdown();}
    internal virtual void Uninitialize(){CoUninitialize();}

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mfplat.dll",ExactSpelling=true)]
    static extern int MFCreateCollection(out IntPtr collection);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mfsensorgroup.dll",ExactSpelling=true)]
    static extern int MFCreateSensorStream(uint stream,IntPtr attributes,IntPtr types,out IntPtr sensor);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int Number(IntPtr self,out uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int Indexed(IntPtr self,uint index,out IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int Pin(IntPtr self,uint index,out int selected,out IntPtr stream);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int AddElement(IntPtr self,IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int EqualType(IntPtr self,IntPtr other,out uint flags);

    // Every successful COM out-parameter owns a reference, even if the
    // descriptor and its attribute store happen to share an identity.
    sealed class SensorObjects:IDisposable
    {
        readonly System.Collections.Generic.Stack<IntPtr> refs=new System.Collections.Generic.Stack<IntPtr>();
        internal IntPtr Take(int hr,IntPtr value)
        {
            Check(hr,"MF");
            Check(value==IntPtr.Zero?Pointer:0,"MF");
            refs.Push(value);
            return value;
        }
        public void Dispose(){while(refs.Count>0)Marshal.Release(refs.Pop());}
    }

    // Only metadata is submitted to mfsensorgroup. No device discovery,
    // underlying camera, media source Start, or request for a frame.
    static string SensorCheck(IntPtr source,IntPtr pd)
    {
        string step="source";
        try
        {
            using(var refs=new SensorObjects())
            {
                IntPtr p;uint count,id;int selected;
                refs.Take(Method<GetObject>(source,13)(source,out p),p);
                step="pin";
                Check(Method<Number>(pd,33)(pd,out count),step);
                if(count!=1)return "pin-count";
                var pin=refs.Take(Method<Pin>(pd,34)(pd,0,out selected,out p),p);
                Check(Method<Number>(pin,33)(pin,out id),step);
                if(selected==0 || id!=0)return "pin-id";
                step="attrs";
                var attrs=refs.Take(Method<Indexed>(source,14)(source,id,out p),p);
                step="types";
                var handler=refs.Take(Method<GetObject>(pin,34)(pin,out p),p);
                Check(Method<Number>(handler,4)(handler,out count),step);
                // Bounded even in the event of a corrupt descriptor.
                if(count==0 || count>32)return "type-count";
                var types=refs.Take(MFCreateCollection(out p),p);
                var originals=new IntPtr[count];
                for(uint i=0;i<count;i++)
                {
                    var mt=refs.Take(Method<Indexed>(handler,5)(handler,i,out p),p);
                    originals[i]=mt;
                    Check(Method<AddElement>(types,5)(types,mt),step);
                }
                step="create";
                var sensor=refs.Take(MFCreateSensorStream(id,attrs,types,out p),p);
                step="clone";
                var clone=refs.Take(Method<GetObject>(sensor,35)(sensor,out p),p);
                step="read";
                uint copied;
                Check(Method<Number>(clone,33)(clone,out copied),step);
                if(copied!=count)return "clone-count";
                for(uint i=0;i<count;i++)
                {
                    var mt=refs.Take(Method<Indexed>(clone,34)(clone,i,out p),p);
                    // IMFMediaType::IsEqual may report S_FALSE (not an HRESULT failure).
                    uint flags;
                    int hr=Method<EqualType>(mt,35)(mt,originals[i],out flags);
                    Check(hr,step);
                    if(hr!=0)return "type-changed";
                }
                return "ok"+count;
            }
        }
        catch(Exception ex){return step+":"+ex.HResult.ToString("X8");}
    }

    // Run after both registrations have failed and their objects are gone.
    // The existing scalar descriptor check alone gates the DirectShow offer.
    internal virtual string Probe(Guid id,uint mode)
    {
        bool verified;
        string report=SensorReport(id,mode,out verified);
        ProbeSucceeded=verified;
        if(report=="unavailable")return "Проверьте установку источника sTools Camera.";
        return (verified?"Дескриптор DLL получен. ":"Проверка DLL не пройдена. ")+
            "Sensor "+report;
    }
    internal static string SensorReport(Guid id,uint mode,out bool verified)
    {
        verified=false;
        if(VirtualSetup.Status()!=VirtualSetup.Availability.Ready)
            return "unavailable";
        bool unused;
        string scalar=ProbeOne(id,mode,true,out verified);
        string primary=ProbeOne(id,mode,false,out unused);
        return primary+"/"+scalar;
    }
    static string ProbeOne(Guid id,uint mode,bool scalar,out bool verified)
    {
        string step="com",error=null,summary=null;
        bool clean=true;
        IntPtr activation=IntPtr.Zero,source=IntPtr.Zero,descriptor=IntPtr.Zero;
        try
        {
            Guid cls=new Guid(VirtualSetup.SourceId);
            Guid activate=new Guid("7FEE9E9A-4A89-47A6-899C-B6A53A70FB67");
            Guid extended=new Guid("3C9B2EB9-86D5-4514-A394-F56664F9F0D8");
            Check(CoCreateInstance(ref cls,IntPtr.Zero,1,ref activate,out activation),step);
            step="config";
            using(var here=Process.GetCurrentProcess())
                Apply(activation,id,(uint)here.Id,InteractiveSession((uint)here.Id),mode,scalar);
            step="activate";
            Check(Method<Activate>(activation,33)(activation,ref extended,out source),step);
            step="pd";
            Check(Method<GetObject>(source,8)(source,out descriptor),step);
            Check(descriptor==IntPtr.Zero?Pointer:0,step);
            summary=SensorCheck(source,descriptor);
        }
        catch(Exception ex){error=step+":"+ex.HResult.ToString("X8");}
        finally
        {
            if(descriptor!=IntPtr.Zero)clean&=Cleanup(ref error,step,()=>Marshal.Release(descriptor));
            if(source!=IntPtr.Zero)clean&=Cleanup(ref error,step,()=>Marshal.Release(source));
            if(activation!=IntPtr.Zero)
            {
                clean&=Cleanup(ref error,"Завершение проверки",()=>Check(Method<Unary>(activation,34)(activation),"Остановка проверки"));
                clean&=Cleanup(ref error,"Выгрузка проверки",()=>Marshal.Release(activation));
            }
        }
        verified=clean && error==null;
        return clean?(error??summary):"cleanup";
    }

    static bool Cleanup(ref string error,string stage,Action close)
    {
        try{close();return true;}
        catch(Exception ex)
        {
            string detail=Describe(ex,stage);
            error=error==null?detail:error+" "+detail;
            return false;
        }
    }
    // Both Microsoft SDK examples and IMFVirtualCamera::Start permit
    // publishing a session without an optional IMFAsyncCallback. Retry
    // only a synchronous E_POINTER from Start, after complete teardown.
    internal bool RetryWithoutEvents {get;private set;}
    protected bool ProbeSucceeded {get;set;}
    internal bool CanOfferDirect {get;private set;}
    internal string Run(Guid id,uint mode,Func<bool> cancelled,Action<int> onFault,Action publish,
        bool withoutEvents=false)
    {
        RetryWithoutEvents=ProbeSucceeded=CanOfferDirect=false;
        scalarMode=withoutEvents;
        if(!scalarMode)firstPhase=secondPhase=-1;
        IntPtr camera=IntPtr.Zero,callback=IntPtr.Zero;
        bool apartment=false,mf=false,started=false,retry=false,probe=false,clean=true;
        string error=null,stage="Подготовка COM";
        var sink=new VirtualVideoEvents(onFault);
        try
        {
            Check(Initialize(),stage);apartment=true; // S_FALSE also owns one CoUninitialize.
            stage="Запуск Media Foundation";
            Check(Startup(),stage);mf=true;
            stage="Поддержка виртуальных камер Windows";
            if(!cancelled())Check(Support(),stage);
            if(!cancelled())
            {
                stage="Создание виртуальной камеры";
                Check(Create(withoutEvents,out camera),stage);
                Check(camera==IntPtr.Zero?Pointer:0,stage);
                stage="Параметры источника";
                Configure(camera,id,mode);
                if(!withoutEvents && !cancelled())
                {
                    stage="Оповещения Windows";
                    callback=Callback(sink);
                    Check(callback==IntPtr.Zero?Pointer:0,stage);
                }
                if(!cancelled())
                {
                    stage=withoutEvents?"Запуск без уведомлений Windows":Publish;
                    int hr;
                    using(var marks=CameraPublication.Listen(id))
                    {
                        hr=Start(camera,callback);
                        if(hr==Pointer)
                        {
                            int phase=marks.Read();
                            if(scalarMode)secondPhase=phase;else firstPhase=phase;
                        }
                    }
                    retry=hr==Pointer && !withoutEvents;
                    probe=hr==Pointer && withoutEvents;
                    Check(hr,stage);
                    started=true;
                    stage=Channel;
                    if(!cancelled())publish();
                }
            }
        }
        catch(Exception ex){if(!cancelled() && error==null)error=Describe(ex,stage);}
        finally
        {
            sink.Detach();
            if(started)clean&=Cleanup(ref error,"Остановка камеры",()=>Check(Stop(camera),"Остановка камеры"));
            if(camera!=IntPtr.Zero)
            {
                clean&=Cleanup(ref error,"Закрытие источника",()=>Check(Shutdown(camera),"Закрытие источника"));
                clean&=Cleanup(ref error,"Освобождение источника",()=>Release(camera));
            }
            if(callback!=IntPtr.Zero)clean&=Cleanup(ref error,"Отключение оповещений",()=>Release(callback));
            if(probe && clean && !cancelled())
                clean&=Cleanup(ref error,"Проверка источника",()=>{
                    error="Камера не запущена · 0x80004003 · "+PublicationStep(firstPhase,secondPhase)+" "+Probe(id,mode);
                });
            if(mf)clean&=Cleanup(ref error,"Остановка Media Foundation",()=>Check(Finish(),"Остановка Media Foundation"));
            if(apartment)clean&=Cleanup(ref error,"Завершение COM",Uninitialize);
            GC.KeepAlive(sink);
        }
        RetryWithoutEvents=retry && clean && !cancelled();
        CanOfferDirect=probe && ProbeSucceeded && clean && !cancelled();
        return error;
    }
}
