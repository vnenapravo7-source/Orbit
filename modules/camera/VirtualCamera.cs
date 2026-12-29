using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// Count completed transfers, not the requested rate or the number of offers.
// The producer can deliver a new frame, repeat it or fail closed to black.
sealed class CameraDelivery
{
    readonly object gate=new object();
    int start,unique,repeats,empty;
    string last="";
    internal void Reset(int now)
    {
        lock(gate){start=now;last="";unique=repeats=empty=0;}
    }
    internal void Written(bool valid,bool first)
    {
        lock(gate)
        {
            if(!valid)empty++;
            else if(first)unique++;
            else repeats++;
        }
    }
    internal string Read(int now)
    {
        lock(gate)
        {
            uint elapsed=unchecked((uint)(now-start));
            if(elapsed<750)return last;
            double hz=1000.0/elapsed;
            last=unique+repeats+empty==0?"Нет запросов от Windows.":
                String.Format("Новые {0:0.#} к/с",unique*hz)+
                (repeats==0?"":String.Format(" · Повторы {0:0.#}",repeats*hz))+
                (empty==0?"":String.Format(" · Чёрные {0:0.#}",empty*hz));
            start=now;unique=repeats=empty=0;
            return last;
        }
    }
}

// Session-only virtual device. All MF calls, including shutdown, stay on
// the same MTA. Frame Server pulls frames only when an app asks for video.
sealed class VirtualCameraSession : IDisposable
{
    internal const string Name="sTools Camera";
    internal readonly VirtualFrames Frames;
    internal readonly int TargetHeight,Rate;
    internal readonly uint Format;
    Guid channel;
    readonly Thread worker;
    readonly object gate=new object();
    readonly Action<string> note,failed;
    // A second MFCreateVirtualCamera with the same identity can reopen the
    // old pipeline, including its stale channel. Serialize through Shutdown.
    static readonly SemaphoreSlim device=new SemaphoreSlim(1,1);
    NamedPipeServerStream active;
    volatile bool closing,running,connected;
    volatile string lastError;
    int asyncError;
    internal bool Running {get{return running && !closing;}}
    internal bool Connected {get{return Running && connected;}}
    internal string LastError {get{return lastError;}}
    internal int ConsumerHeight {get{return Connected?Frames.Height:0;}}
    internal readonly CameraDelivery Delivery=new CameraDelivery();
    internal readonly DirectConsent Consent;
    internal bool IsDirect {get{return Consent!=null;}}
    internal bool CanOfferDirect {get;private set;}
    internal string DisplayName {get{return IsDirect?DirectRegistration.Name:Name;}}
    internal static void Attributes(IntPtr obj,Guid id,uint pid,uint session,uint mode)
    {
        VirtualMedia.Apply(obj,id,pid,session,mode);
    }
    internal VirtualCameraSession(int height,bool fast,Action<string> message,Action<string> failure)
        :this(height,fast,message,failure,new VirtualMedia()){}
    // A test double supplies only the MF lifecycle. Access checks, cancellation
    // and stream ownership always use the same path as a real session.
    internal VirtualCameraSession(int height,bool fast,Action<string> message,Action<string> failure,
        VirtualMedia media,bool directShow=false)
    {
        if(media==null || message==null || failure==null)throw new ArgumentNullException();
        Format=VirtualFrames.Format(height,fast);
        TargetHeight=height;
        Rate=(Format&2)!=0?60:30;
        Frames=new VirtualFrames(height*16/9,height);
        note=message;
        failed=failure;
        if(directShow)Consent=new DirectConsent(note);
        worker=new Thread(()=>Run(media)){Name="sTools virtual camera",IsBackground=true};
        worker.SetApartmentState(ApartmentState.MTA);
        try {worker.Start();}
        catch {Frames.Dispose();throw;}
    }

    void PipelineError(int code)
    {
        if(Interlocked.CompareExchange(ref asyncError,code,0)==0)Interrupt();
    }
    void Run(VirtualMedia media)
    {
        bool owned=false;
        string error=null;
        string step="Ожидание отключения камеры";
        try
        {
            var wait=Stopwatch.StartNew();
            while(!closing && !(owned=device.Wait(75)))
                if(wait.ElapsedMilliseconds>12000)throw new TimeoutException();
            if(owned && !closing && IsDirect)
            {
                step="Подключение DirectShow";
                DirectConsent.Require();
                var acl=Access(true);
                channel=Guid.NewGuid();
                using(var current=Process.GetCurrentProcess())
                using(var listener=Listen(acl))
                using(DirectRegistration.Start(channel,(uint)current.Id,VirtualMedia.InteractiveSession((uint)current.Id),Format))
                {
                    if(!closing)
                    {
                        running=true;
                        note("Выберите «"+DisplayName+"» в приложении и подтвердите запрос здесь.");
                        Serve(listener,acl);
                    }
                }
            }
            else if(owned && !closing)
            {
                step=VirtualMedia.Channel;
                var acl=Access();
                for(int attempt=0;attempt<2 && !closing;attempt++)
                {
                    bool direct=attempt!=0;
                    if(direct)note("Windows вернула 0x80004003. Повторяю запуск без уведомлений.");
                    // A service may open the source synchronously in Start.
                    // Never reuse a possibly connected listener after failure.
                    channel=Guid.NewGuid();
                    using(var listener=Listen(acl))
                        error=media.Run(channel,Format,()=>closing,PipelineError,()=>{
                            running=true;
                            note(direct?"Передача в режиме совместимости. В звонке выберите sTools Camera.":
                                "Выберите «sTools Camera» в приложении для звонков. Окно можно свернуть.");
                            Serve(listener,acl);
                        },direct);
                    if(!media.RetryWithoutEvents)
                    {
                        CanOfferDirect=direct && media.CanOfferDirect && Volatile.Read(ref asyncError)==0;
                        break;
                    }
                }
            }
        }
        catch(Exception ex)
        {
            if(!closing)error=IsDirect && (ex is IOException || ex is UnauthorizedAccessException)?
                step+". "+ex.Message:VirtualMedia.Describe(ex,step);
            else if(IsDirect && ex is IOException && (ex.HResult&65535)!=995)
                error="Закрытие DirectShow. "+ex.Message;
        }
        finally
        {
            running=connected=false;
            if(Consent!=null)Consent.Revoke();
            Frames.Dispose();
            if(owned)device.Release();
            int fault=Volatile.Read(ref asyncError);
            if(fault<0)error=VirtualMedia.Explain("Служба камеры Windows",fault);
            lastError=error;
            if(error!=null)failed(error);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ServiceStatus
    {
        public uint Type,State,Accepted,Error,Specific,Checkpoint,Wait,ProcessId,Flags;
    }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)]
    static extern IntPtr OpenSCManager(string host,string database,uint access);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)]
    static extern IntPtr OpenService(IntPtr manager,string name,uint access);
    [DllImport("advapi32.dll")]
    static extern bool QueryServiceStatusEx(IntPtr service,int level,out ServiceStatus state,int size,out int needed);
    [DllImport("advapi32.dll")]
    static extern bool CloseServiceHandle(IntPtr handle);
    [DllImport("kernel32.dll",SetLastError=true)]
    static extern bool CancelIoEx(SafePipeHandle file,IntPtr overlapped);
    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle,out uint pid);
    [DllImport("kernel32.dll")]
    static extern bool GetNamedPipeClientSessionId(SafePipeHandle handle,out uint session);

    static uint FrameServerPid()
    {
        IntPtr manager=OpenSCManager(null,null,1); // SC_MANAGER_CONNECT
        if(manager==IntPtr.Zero)return 0;
        try
        {
            IntPtr service=OpenService(manager,"FrameServer",4); // SERVICE_QUERY_STATUS
            if(service==IntPtr.Zero)return 0;
            try
            {
                ServiceStatus status;
                int needed;
                return QueryServiceStatusEx(service,0,out status,Marshal.SizeOf(typeof(ServiceStatus)),out needed)
                    && status.State==4?status.ProcessId:0;
            }
            finally{CloseServiceHandle(service);}
        }
        finally{CloseServiceHandle(manager);}
    }
    internal static bool ValidClient(uint pid,uint session,uint service)
    {
        return pid!=0 && session==0 && pid==service;
    }
    static bool IsFrameServer(NamedPipeServerStream pipe)
    {
        uint pid,session;
        return GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid) &&
            GetNamedPipeClientSessionId(pipe.SafePipeHandle,out session) &&
            ValidClient(pid,session,FrameServerPid());
    }
    internal static PipeSecurity Access(bool direct=false)
    {
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        using(var user=WindowsIdentity.GetCurrent())
        {
            var sid=user==null?null:user.User;
            if(sid==null)throw new UnauthorizedAccessException("Нет пользователя Windows.");
            acl.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.FullControl,AccessControlType.Allow));
        }
        if(direct)return acl;
        const PipeAccessRights transfer=PipeAccessRights.ReadData|PipeAccessRights.WriteData|
            PipeAccessRights.ReadAttributes|PipeAccessRights.Synchronize;
        foreach(var group in new[]{WellKnownSidType.LocalServiceSid,WellKnownSidType.LocalSystemSid})
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(group,null),transfer,AccessControlType.Allow));
        // Restricted service tokens may additionally require the service SID.
        // Never trust the SID alone. Every connection also has a PID/session check.
        try
        {
            var service=new NTAccount("NT SERVICE","FrameServer").Translate(typeof(SecurityIdentifier));
            acl.AddAccessRule(new PipeAccessRule(service,transfer,AccessControlType.Allow));
        }
        catch(IdentityNotMappedException)
        {
            // Systems without a registered service SID still use LocalService.
        }
        return acl;
    }
    internal static string PipeName(Guid id){return "sTools.Camera."+id.ToString("N");}
    NamedPipeServerStream Listen(PipeSecurity acl)
    {
        return new NamedPipeServerStream(IsDirect?DirectRegistration.PipeName(channel):PipeName(channel),PipeDirection.InOut,1,
            PipeTransmissionMode.Byte,PipeOptions.Asynchronous,4096,65536,acl);
    }
    void Serve(NamedPipeServerStream listener,PipeSecurity acl)
    {
        byte[] request=new byte[1],output=new byte[0];
        bool rejected=false;
        try
        {
            while(!closing)
            using(var pipe=listener??Listen(acl))
            {
                listener=null;
                try
                {
                    IAsyncResult pending;
                    // Register each overlapped operation under the same gate as
                    // CancelIoEx. Shutdown cannot miss a just-starting wait.
                    lock(gate)
                    {
                        if(closing)return;
                        active=pipe;
                        pending=pipe.BeginWaitForConnection(null,null);
                    }
                    pipe.EndWaitForConnection(pending);
                    if(closing)return;
                    DirectConsent.Viewer viewer=null;
                    uint clientSession=0;
                    int policyAt=Environment.TickCount;
                    if(IsDirect)
                    {
                        uint pid;
                        if(!GetNamedPipeClientProcessId(pipe.SafePipeHandle,out pid) ||
                           !GetNamedPipeClientSessionId(pipe.SafePipeHandle,out clientSession))continue;
                        viewer=DirectConsent.Identify(pid,clientSession);
                        if(viewer==null)
                        {
                            if(!rejected)note("Не удалось подтвердить программу. Видео остаётся скрытым.");
                            rejected=true;
                            continue;
                        }
                        DirectConsent.Require(viewer.Path);
                        if(!Consent.Request(viewer))continue;
                    }
                    else if(!IsFrameServer(pipe))
                    {
                        if(!rejected)note("Подключение отклонено. Не удалось подтвердить службу камеры Windows.");
                        rejected=true;
                        continue;
                    }
                    rejected=false;
                    while(!closing)
                    {
                        lock(gate)
                        {
                            if(closing)return;
                            pending=pipe.BeginRead(request,0,1,null,null);
                        }
                        if(pipe.EndRead(pending)!=1)break;
                        if(IsDirect)
                        {
                            if(!Consent.IsGranted(viewer))break;
                            int now=Environment.TickCount;
                            if(unchecked((uint)(now-policyAt))>=500)
                            {
                                DirectConsent.Require(viewer.Path);
                                if(!viewer.Same(DirectConsent.Identify(viewer.Pid,clientSession)))break;
                                policyAt=now;
                            }
                        }
                        if(!Frames.Select(request[0]))break;
                        if(output.Length!=Frames.Length)
                        {
                            Array.Clear(output,0,output.Length);
                            output=new byte[Frames.Length];
                            Delivery.Reset(Environment.TickCount);
                        }
                        if(!connected)
                        {
                            Delivery.Reset(Environment.TickCount);
                            connected=true;
                            note((IsDirect?viewer.Title:"Служба камеры Windows")+" · "+Frames.Height+"p.");
                        }
                        bool first;
                        bool valid=Frames.Pull(output,out first);
                        lock(gate)
                        {
                            if(closing)return;
                            if(IsDirect && !Consent.IsGranted(viewer))break;
                            pending=pipe.BeginWrite(output,0,output.Length,null,null);
                        }
                        pipe.EndWrite(pending);
                        Delivery.Written(valid,first);
                    }
                }
                catch(IOException ex)
                {
                    int reason=ex.HResult&65535;
                    if(!closing && reason!=109 && reason!=232 && reason!=233 && reason!=995)throw;
                }
                finally
                {
                    lock(gate){active=null;}
                    if(connected)
                    {
                        connected=false;
                        Frames.Detach();
                        Array.Clear(output,0,output.Length);
                        if(!closing)note(DisplayName+" · жду подключения программы.");
                    }
                }
            }
        }
        finally{Array.Clear(output,0,output.Length);}
    }
    void Interrupt()
    {
        lock(gate)
        {
            if(closing)return;
            closing=true;
            if(active!=null && !active.SafePipeHandle.IsClosed && !CancelIoEx(active.SafePipeHandle,IntPtr.Zero))
            {
                int code=Marshal.GetLastWin32Error();
                // ERROR_NOT_FOUND is normal between two completed operations.
                if(code!=1168)Interlocked.CompareExchange(ref asyncError,unchecked((int)0x80070000)|(code&65535),0);
            }
        }
        Frames.Dispose();
    }
    internal bool Wait(int milliseconds)
    {
        return Thread.CurrentThread!=worker && worker.Join(milliseconds);
    }
    public void Dispose()
    {
        Interrupt();
        // Keep the UI responsive even if a service is slow in Start/Stop.
        // The worker retains its references and the lease until COM teardown.
        Wait(IsDirect?550:120);
    }
}
