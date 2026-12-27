using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;

// Session-only virtual device. All MF calls, including shutdown, stay on
// the same MTA. Frame Server pulls frames only when an app asks for video.
sealed class VirtualCameraSession : IDisposable
{
    internal const string Name="sTools Camera";
    internal readonly VirtualFrames Frames;
    readonly Guid channel=Guid.NewGuid();
    readonly uint format;
    readonly Thread worker;
    readonly object gate=new object();
    readonly Action<string> note,failed;
    NamedPipeServerStream active;
    volatile bool closing;
    volatile bool running;
    internal bool Running {get{return running;}}

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mfplat.dll",ExactSpelling=true)]
    static extern int MFStartup(uint version,uint flags);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mfplat.dll",ExactSpelling=true)]
    static extern int MFShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("mfsensorgroup.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    static extern int MFCreateVirtualCamera(int type,int lifetime,int access,string name,string source,
        IntPtr categories,uint count,out IntPtr camera);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int SetNumber(IntPtr self,ref Guid key,uint value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int SetGuid(IntPtr self,ref Guid key,ref Guid value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int StartStream(IntPtr self,IntPtr callback);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate int Unary(IntPtr self);

    static T Method<T>(IntPtr obj,int slot) where T:class
    {
        if(obj==IntPtr.Zero)throw new InvalidOperationException("Windows не создала виртуальную камеру.");
        IntPtr table=Marshal.ReadIntPtr(obj);
        IntPtr fn=Marshal.ReadIntPtr(table,slot*IntPtr.Size);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(fn,typeof(T));
    }
    static void Check(int result){if(result<0)Marshal.ThrowExceptionForHR(result);}
    // IMFAttributes slots include three entries inherited from IUnknown.
    internal static void Attributes(IntPtr obj,Guid id,uint pid,uint session,uint mode)
    {
        if(id==Guid.Empty || pid==0 || session==0 || mode>6)throw new ArgumentOutOfRangeException();
        Guid pipeKey=new Guid("98f79cd3-346f-478d-8a29-e00742bb3ce8"),
            processKey=new Guid("e273a436-76f0-4475-b0dd-621434491c4b"),
            sessionKey=new Guid("3daa89c3-abc0-4809-9c19-f78c3b44dcd4"),
            formatKey=new Guid("42828700-b8a9-43f8-80b1-019df56a68e8");
        Check(Method<SetGuid>(obj,24)(obj,ref pipeKey,ref id));
        var set=Method<SetNumber>(obj,21);
        Check(set(obj,ref processKey,pid));
        Check(set(obj,ref sessionKey,session));
        Check(set(obj,ref formatKey,mode));
    }
    internal VirtualCameraSession(int height,bool fast,Action<string> message,Action<string> failure)
    {
        format=VirtualFrames.Format(height,fast);
        Frames=new VirtualFrames(height*16/9,height);
        note=message;failed=failure;
        worker=new Thread(Run){Name="sTools virtual camera",IsBackground=true};
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }
    void Run()
    {
        IntPtr camera=IntPtr.Zero;
        bool started=false,mf=false;
        string error=null;
        try
        {
            Check(MFStartup(0x00020070,0));mf=true;
            // SoftwareCameraSource, Session, CurrentUser. Never select
            // System/AllUsers: the COM class is shared, this device isn't.
            Check(MFCreateVirtualCamera(0,0,0,Name,VirtualSetup.SourceId,IntPtr.Zero,0,out camera));
            using(var here=Process.GetCurrentProcess())
            {
                uint session;
                if(!ProcessIdToSessionId((uint)here.Id,out session) || session==0)
                    throw new InvalidOperationException("Виртуальная камера доступна только в сеансе пользователя.");
                Attributes(camera,channel,(uint)here.Id,session,format);
            }
            if(!closing)
            {
                Check(Method<StartStream>(camera,36)(camera,IntPtr.Zero));
                started=true;
                if(!closing)
                {
                    running=true;
                    note("Выберите «sTools Camera» в приложении для звонков. Окно можно свернуть.");
                    Serve();
                }
            }
        }
        catch(Exception ex)
        {
            if(!closing)error=ex.HResult==unchecked((int)0x80070005)?
                "Разрешите доступ к камере в настройках конфиденциальности Windows.":
                "Виртуальная камера недоступна. "+ex.GetBaseException().Message;
        }
        finally
        {
            running=false;
            Frames.Dispose();
            int result=0;
            if(camera!=IntPtr.Zero)
            {
                if(started)result=Method<Unary>(camera,37)(camera);
                int shutdown=Method<Unary>(camera,43)(camera);
                if(result>=0)result=shutdown;
                Marshal.Release(camera);
            }
            if(mf)
            {
                int finish=MFShutdown();
                if(result>=0)result=finish;
            }
            if(result<0 && error==null)error="Не удалось освободить виртуальную камеру. Код 0x"+result.ToString("X8")+".";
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
    [DllImport("kernel32.dll")]
    static extern bool CancelIoEx(SafePipeHandle file,IntPtr overlapped);
    [DllImport("kernel32.dll")]
    static extern bool ProcessIdToSessionId(uint process,out uint session);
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
    static PipeSecurity Access()
    {
        var acl=new PipeSecurity();
        acl.SetAccessRuleProtection(true,false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
            PipeAccessRights.FullControl,AccessControlType.Deny));
        using(var user=WindowsIdentity.GetCurrent())
            acl.AddAccessRule(new PipeAccessRule(user.User,PipeAccessRights.FullControl,AccessControlType.Allow));
        foreach(var group in new[]{WellKnownSidType.LocalServiceSid,WellKnownSidType.LocalSystemSid})
            acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(group,null),
                PipeAccessRights.ReadData|PipeAccessRights.WriteData|PipeAccessRights.ReadAttributes|
                PipeAccessRights.Synchronize,AccessControlType.Allow));
        return acl;
    }
    internal static string PipeName(Guid id){return "sTools.Camera."+id.ToString("N");}
    void Serve()
    {
        var acl=Access();
        byte[] request=new byte[1],output=new byte[0];
        bool rejected=false;
        try
        {
            while(!closing)
            using(var pipe=new NamedPipeServerStream(PipeName(channel),PipeDirection.InOut,1,
                PipeTransmissionMode.Byte,PipeOptions.Asynchronous,4096,65536,acl))
            {
                lock(gate)
                {
                    if(closing)return;
                    active=pipe;
                }
                try
                {
                    pipe.WaitForConnection();
                    if(closing)return;
                    if(!IsFrameServer(pipe))
                    {
                        if(!rejected)note("Подключение отклонено. Не удалось подтвердить службу камеры Windows.");
                        rejected=true;
                        continue;
                    }
                    if(rejected)note("Служба камеры Windows подключена.");
                    rejected=false;
                    while(!closing && pipe.Read(request,0,1)==1 && Frames.Select(request[0]))
                    {
                        if(output.Length!=Frames.Length)
                        {
                            Array.Clear(output,0,output.Length);
                            output=new byte[Frames.Length];
                        }
                        Frames.Pull(output);
                        if(closing)return;
                        pipe.Write(output,0,output.Length);
                    }
                }
                catch(IOException ex)
                {
                    // Frame Server releases and reconnects when the last
                    // client closes its camera or its stream restarts.
                    int reason=ex.HResult&65535;
                    if(!closing && reason!=109 && reason!=232 && reason!=233 && reason!=995)throw;
                }
                finally{lock(gate){active=null;}}
            }
        }
        finally{Array.Clear(output,0,output.Length);}
    }
    public void Dispose()
    {
        NamedPipeServerStream previous;
        lock(gate)
        {
            closing=true;
            previous=active;
            // Interrupt an idle WaitForConnection or a slow client before
            // closing its handle. The server clears active under this lock.
            if(previous!=null && !previous.SafePipeHandle.IsClosed)
                CancelIoEx(previous.SafePipeHandle,IntPtr.Zero);
        }
        Frames.Dispose();
        if(previous!=null)previous.Dispose();
        worker.Join(900);
    }
}
