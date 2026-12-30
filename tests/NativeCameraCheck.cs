// One-use Win11 x64 test. No enumeration, system-wide installation, UI, or real input.
using System;
using System.IO;
using System.IO.Pipes;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Security.Principal;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
static class NativeCameraCheck
{
    const int Width=1280, Height=720, Y=Width*Height;
    const uint Video=0xfffffffc; // MF_SOURCE_READER_FIRST_VIDEO_STREAM
    const int Pointer=unchecked((int)0x80004003);
    const string Clsid="{8073F0CF-C152-4FF2-B4B5-176F0CB289A4}";
    static Guid Link=new Guid("58f0aad8-22bf-4f8a-bb3d-d2c4978c6e2f"),
        TypeKey=new Guid("c60ac5fe-252a-478f-a0ef-bc8fa5f7cad3"),
        VideoCapture=new Guid("8ac3587a-4ae7-42d8-99e0-0a6013eef90f"),
        Subtype=new Guid("f7e34c9a-42e8-4714-b74b-cb29d72c35e5"),
        Nv12=new Guid("3231564e-0000-0010-8000-00aa00389b71"),
        SizeKey=new Guid("1652c33d-d6b2-4012-b834-72030849a37d");
    static readonly IntPtr Nil=IntPtr.Zero;
    static Assembly module;
    static string phase="preflight";
    static bool clean=true;
    const BindingFlags Flags=BindingFlags.NonPublic|BindingFlags.Public|BindingFlags.Static;
    static object Call(string type,string method,params object[] args)
    {
        return module.GetType(type,true).GetMethod(method,Flags).Invoke(null,args);
    }
    static T Slot<T>(IntPtr obj,int i) where T:class
    {
        if(obj==Nil)throw new COMException("",Pointer);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(
            Marshal.ReadIntPtr(Marshal.ReadIntPtr(obj),i*IntPtr.Size),typeof(T));
    }
    static void Check(int hr){if(hr<0)throw new COMException("",hr);}
    static void Require(bool ok){if(!ok)throw new InvalidDataException();}
    static void Release(IntPtr p){if(p!=Nil)Marshal.Release(p);}
    static void Cleanup(string label,int hr)
    {
        Console.WriteLine("{0}=0x{1:X8}",label,hr);
        if(hr<0)clean=false;
    }
    [DllImport("ole32.dll")] static extern int CoInitializeEx(IntPtr p,uint flags);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("mfplat.dll")] static extern int MFStartup(uint version,uint flags);
    [DllImport("mfplat.dll")] static extern int MFShutdown();
    [DllImport("mfplat.dll")] static extern int MFCreateAttributes(out IntPtr attrs,uint count);
    [DllImport("mf.dll")] static extern int MFCreateDeviceSource(IntPtr attrs,out IntPtr source);
    [DllImport("mfreadwrite.dll")] static extern int MFCreateSourceReaderFromMediaSource(IntPtr source,IntPtr attrs,out IntPtr reader);
    [DllImport("mfsensorgroup.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int MFCreateVirtualCamera(int type,int life,int access,string name,string clsid,
        [In,MarshalAs(UnmanagedType.LPArray,SizeParamIndex=6)]Guid[] categories,uint count,out IntPtr vc);
    [DllImport("kernel32.dll",SetLastError=true)] static extern bool CancelIoEx(Microsoft.Win32.SafeHandles.SafePipeHandle file,IntPtr overlapped);
    delegate int Unary(IntPtr p);
    delegate int Start(IntPtr p,IntPtr callback);
    delegate int GetString(IntPtr p,ref Guid key,out IntPtr str,out uint length);
    delegate int SetString(IntPtr p,ref Guid key,[MarshalAs(UnmanagedType.LPWStr)] string str);
    delegate int SetGuid(IntPtr p,ref Guid key,ref Guid value);
    delegate int GetGuid(IntPtr p,ref Guid key,out Guid value);
    delegate int GetSize(IntPtr p,ref Guid key,out ulong value);
    delegate int CurrentType(IntPtr reader,uint stream,out IntPtr type);
    delegate int Read(IntPtr reader,uint stream,uint flags,out uint actual,out uint status,out long time,out IntPtr sample);
    delegate int Buffer(IntPtr sample,out IntPtr data);
    delegate int Lock(IntPtr data,out IntPtr addr,out uint max,out uint length);
    static string SymbolicLink(IntPtr obj)
    {
        IntPtr text=Nil;uint n;
        try {
            Check(Slot<GetString>(obj,13)(obj,ref Link,out text,out n));
            Require(text!=Nil && n>0 && n<=32767);
            string result=Marshal.PtrToStringUni(text,(int)n);
            Require(!String.IsNullOrWhiteSpace(result) && result.IndexOf('\0')<0);
            return result;
        } finally {Marshal.FreeCoTaskMem(text);}
    }
    // A private, per-attempt NV12 pattern. Never print or store samples or symbolic links.
    static byte[] Pattern(Guid token)
    {
        byte[] code=token.ToByteArray(),frame=new byte[Y*3/2];
        for(int x=0;x<Width;x++)frame[x]=(byte)(32+code[x/80]%190);

        for(int y=1;y<Height;y++)System.Buffer.BlockCopy(frame,0,frame,y*Width,Width);
        for(int i=Y;i<frame.Length;i++)frame[i]=128;
        return frame;
    }
    static bool Match(IntPtr ptr,uint length,byte[] expected)
    {
        if(ptr==Nil || length<expected.Length)return false;
        for(int x=40;x<Width;x+=80)
            if(Math.Abs(Marshal.ReadByte(ptr,x)-expected[x])>3)return false;
        return true;
    }
    sealed class Feed:IDisposable
    {
        readonly NamedPipeServerStream pipe;
        readonly Thread worker;
        internal readonly byte[] Frame;
        internal int Sent,Rejected,Error;
        volatile bool closed;
        internal Feed(Guid id)
        {
            Frame=Pattern(Guid.NewGuid());
            var acl=(PipeSecurity)Call("VirtualCameraSession","Access",false);
            string name=(string)Call("VirtualCameraSession","PipeName",id);
            pipe=new NamedPipeServerStream(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,4096,65536,acl);
            worker=new Thread(Serve){IsBackground=true};
            worker.Start();
        }
        void Serve()
        {
            try {
                while(!closed)
                {
                    pipe.WaitForConnection();
                    try {
                        if(!(bool)Call("VirtualCameraSession","IsFrameServer",pipe)){Rejected++;continue;}
                        while(!closed && pipe.ReadByte()==1){pipe.Write(Frame,0,Frame.Length);Sent++;}
                    } catch(IOException){if(closed)return;}
                    finally{if(!closed)pipe.Disconnect();}
                }
            } catch(Exception e){if(!closed)Error=e.GetBaseException().HResult;}
        }
        public void Dispose()
        {
            closed=true;
            var wait=Stopwatch.StartNew();
            while(!worker.Join(40) && wait.ElapsedMilliseconds<2000) {
                if(!CancelIoEx(pipe.SafePipeHandle,Nil) && Marshal.GetLastWin32Error()!=1168)break;
            }
            pipe.Dispose();
            if(!worker.Join(500))clean=false;
            if(Error<0)clean=false;
            Console.WriteLine("sent={0} rejected={1} pipe=0x{2:X8}",Sent,Rejected,Error);
        }
    }
    static bool CheckSample(IntPtr sample,byte[] expected)
    {
        IntPtr data=Nil;
        try {
            Check(Slot<Buffer>(sample,41)(sample,out data));
            IntPtr ptr;uint capacity,length;
            Check(Slot<Lock>(data,3)(data,out ptr,out capacity,out length));
            try{return length<=capacity && Match(ptr,length,expected);}
            finally{Check(Slot<Unary>(data,4)(data));}
        } finally {Release(data);}
    }
    static void CheckFormat(IntPtr reader)
    {
        IntPtr type=Nil;
        try {
            Check(Slot<CurrentType>(reader,6)(reader,Video,out type));
            Guid subtype;ulong size;
            Check(Slot<GetGuid>(type,10)(type,ref Subtype,out subtype));
            Check(Slot<GetSize>(type,8)(type,ref SizeKey,out size));
            Require(subtype==Nv12 && size==(((ulong)Width<<32)|Height));
        } finally{Release(type);}
    }
    static void Receive(IntPtr vc,Feed feed)
    {
        IntPtr attrs=Nil,source=Nil,reader=Nil;
        try {
            phase="link";
            string id=SymbolicLink(vc);
            Check(MFCreateAttributes(out attrs,2));
            Check(Slot<SetGuid>(attrs,24)(attrs,ref TypeKey,ref VideoCapture));
            Check(Slot<SetString>(attrs,25)(attrs,ref Link,id));
            Require(SymbolicLink(attrs)==id);
            phase="open-own-device";
            Check(MFCreateDeviceSource(attrs,out source));
            phase="reader";
            Check(MFCreateSourceReaderFromMediaSource(source,Nil,out reader));
            phase="NV12-720p";
            CheckFormat(reader);
            phase="sample";
            var clock=Stopwatch.StartNew();
            for(int i=0;i<240 && clock.ElapsedMilliseconds<12000;i++)
            {
                IntPtr sample=Nil;
                try {
                    uint actual,status;long time;
                    Check(Slot<Read>(reader,9)(reader,Video,0,out actual,out status,out time,out sample));
                    Require((status&3)==0);
                    if((status&0x30)!=0)CheckFormat(reader);
                    if(sample!=Nil && CheckSample(sample,feed.Frame)){
                        Console.WriteLine("verified=NV12-1280x720");return;
                    }
                } finally{Release(sample);}
            }
            throw new TimeoutException();
        } finally {
            if(source!=Nil)Cleanup("source-shutdown",Slot<Unary>(source,12)(source));
            Release(reader);Release(source);Release(attrs);
        }
    }
    static int Run(bool scalar)
    {
        Guid id=Guid.NewGuid();
        string name="sTools Test "+Guid.NewGuid().ToString("N");
        IntPtr camera=Nil,callback=Nil;
        bool started=false;
        int asyncHr=0;
        var media=module.GetType("VirtualMedia",true);
        Guid[] categories=scalar?null:(Guid[])media.GetField("Categories",Flags).GetValue(null);
        phase="pipe";
        using(var feed=new Feed(id))
        try {
            phase="create";
            Check(MFCreateVirtualCamera(0,0,0,name,Clsid,categories,scalar?0u:(uint)categories.Length,out camera));
            Require(camera!=Nil);
            phase="attributes";
            using(var here=Process.GetCurrentProcess())
                Call("VirtualMedia","Apply",camera,id,(uint)here.Id,(uint)here.SessionId,0u,scalar);
            if(!scalar)
            {
                var t=module.GetType("VirtualVideoEvents",true);
                Action<int> onFault=hr=>Interlocked.Exchange(ref asyncHr,hr);
                object sink=Activator.CreateInstance(t,BindingFlags.NonPublic|BindingFlags.Instance,null,new object[]{onFault},null);
                callback=Marshal.GetComInterfaceForObject(sink,module.GetType("IVirtualVideoEvents",true));
            }
            phase="start";
            using(var marks=(IDisposable)Call("CameraPublication","Listen",id))
            {
                int hr=Slot<Start>(camera,36)(camera,callback);
                started=hr>=0;
                int mask=(int)marks.GetType().GetMethod("Read",BindingFlags.NonPublic|BindingFlags.Instance).Invoke(marks,null);
                Console.WriteLine("encoding={0} start=0x{1:X8} MF={2}",scalar?"scalar":"guid",hr,mask<0?"--":mask.ToString("X2"));
                if(!started)return hr;
                Receive(camera,feed);
                phase="callback";
                Check(Volatile.Read(ref asyncHr));
                return 0;
            }
        } finally {
            if(camera!=Nil){
                if(started){
                    Cleanup("stop",Slot<Unary>(camera,37)(camera));
                    Cleanup("remove",Slot<Unary>(camera,38)(camera));
                }
                Cleanup("shutdown",Slot<Unary>(camera,43)(camera));
            }
            Release(camera);Release(callback);
        }
    }
    [DllImport("mfplat.dll")] static extern int MFCreateSample(out IntPtr sample);
    [DllImport("mfplat.dll")] static extern int MFCreateMemoryBuffer(uint length,out IntPtr buffer);
    delegate int SetLength(IntPtr data,uint length);
    delegate int AddBuffer(IntPtr sample,IntPtr buffer);
    static int Test()
    {
        byte[] frame=Pattern(Guid.NewGuid());IntPtr p=Marshal.AllocHGlobal(frame.Length);
        try {
            Marshal.Copy(frame,0,p,frame.Length);
            Require(Match(p,(uint)frame.Length,frame));
            Require(!Match(p,(uint)frame.Length-1,frame));
            Marshal.WriteByte(p,120,0);
            Require(!Match(p,(uint)frame.Length,frame));
        } finally{Marshal.FreeHGlobal(p);}
        phase="self-test";
        Check(MFStartup(0x00020070,0));
        IntPtr sample=Nil,data=Nil,attrs=Nil;
        try {
            Check(MFCreateAttributes(out attrs,2));
            Check(Slot<SetString>(attrs,25)(attrs,ref Link,"synthetic-only"));
            Require(SymbolicLink(attrs)=="synthetic-only");
            Check(MFCreateSample(out sample));
            Check(MFCreateMemoryBuffer((uint)frame.Length,out data));
            IntPtr ptr;uint capacity,length;
            Check(Slot<Lock>(data,3)(data,out ptr,out capacity,out length));
            try{Require(capacity>=frame.Length);Marshal.Copy(frame,0,ptr,frame.Length);}
            finally{Check(Slot<Unary>(data,4)(data));}
            Check(Slot<SetLength>(data,6)(data,(uint)frame.Length));
            Check(Slot<AddBuffer>(sample,42)(sample,data));
            Require(CheckSample(sample,frame));
            Require(!CheckSample(sample,new byte[frame.Length]));
        } finally {Release(attrs);Release(sample);Release(data);Check(MFShutdown());}
        Console.WriteLine("self-test=ok");return 0;
    }
    [MTAThread] static int Main(string[] args)
    {
        // Do not forward localized exceptions, user paths, pipe names or device IDs.
        Console.SetError(TextWriter.Null);
        try {
            if(args.Length==1 && args[0]=="--self-test")return Test();
            Require(args.Length==2 && Environment.Is64BitProcess);
            phase="requires-non-elevated-user";
            using(var user=WindowsIdentity.GetCurrent())
                Require(!new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator));
            phase="module";
            string file=Path.GetFullPath(args[0]);
            Require(Path.GetFileName(file).Equals("camera.exe",StringComparison.OrdinalIgnoreCase));
            byte[] binary=File.ReadAllBytes(file);
            phase="module-digest";
            using(var sha=System.Security.Cryptography.SHA256.Create())
                Require(BitConverter.ToString(sha.ComputeHash(binary)).Replace("-","")
                    .Equals(args[1],StringComparison.OrdinalIgnoreCase));
            phase="load";
            module=Assembly.Load(binary);
            phase="installation";
            var setup=module.GetType("VirtualSetup",true);
            Require((string)setup.GetField("SourceId",Flags).GetRawConstantValue()==Clsid);
            var status=setup.GetMethod("Status",Flags,null,new[]{typeof(string).MakeByRefType()},null);
            object[] output={null};
            string result=status.Invoke(null,output).ToString();
            Console.WriteLine("installation="+result);
            Require(result=="Ready");
            using(File.OpenRead((string)output[0]))
            {
                phase="COM";
                Check(CoInitializeEx(Nil,0));
                try {
                    phase="MF";
                    Check(MFStartup(0x00020070,0));
                    try {
                        int hr=Run(false);
                        if(hr==Pointer && clean)
                        {
                            hr=Run(true);
                            if(hr==Pointer && clean)
                            {
                                // The module verifies the installed DLL again. This local
                                // diagnostic never changes the original Start HRESULT.
                                try
                                {
                                    var report=(string)Call("VirtualMedia","SensorReport",Guid.NewGuid(),0u,false);
                                    Console.WriteLine("sensor="+report);
                                }
                                catch(Exception e)
                                {
                                    Console.WriteLine("sensor=unavailable 0x{0:X8}",e.GetBaseException().HResult);
                                }
                            }
                        }
                        Check(hr);
                    } finally{Cleanup("MF-shutdown",MFShutdown());}
                } finally{CoUninitialize();}
            }
            Console.WriteLine(clean?"PASS":"CLEANUP FAILED");
            return clean?0:3;
        } catch(Exception e) {
            Console.WriteLine("failed={0} hr=0x{1:X8}",phase,e.GetBaseException().HResult);
            return 1;
        }
    }
}
